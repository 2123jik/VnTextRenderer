using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace VnTextRenderer.Core;

public sealed class ProcessMemory : IDisposable
{
    private const uint PROCESS_VM_READ = 0x0010;
    private const uint PROCESS_VM_WRITE = 0x0020;
    private const uint PROCESS_VM_OPERATION = 0x0008;
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint PAGE_EXECUTE_READWRITE = 0x40;
    private const uint MEM_COMMIT = 0x1000;
    private const uint MEM_RESERVE = 0x2000;
    private const uint MEM_RELEASE = 0x8000;
    private const uint STILL_ACTIVE = 259;

    private IntPtr _handle;

    public int ProcessId { get; private set; }
    public bool IsOpen => _handle != IntPtr.Zero;

    public bool IsAlive
    {
        get
        {
            if (_handle == IntPtr.Zero) return false;
            return GetExitCodeProcess(_handle, out uint code) && code == STILL_ACTIVE;
        }
    }

    public static ProcessMemory? Open(int processId, out string error)
    {
        error = string.Empty;
        if (processId <= 0)
        {
            error = "无效的进程 ID。";
            return null;
        }

        uint access = PROCESS_VM_READ | PROCESS_VM_WRITE | PROCESS_VM_OPERATION | PROCESS_QUERY_INFORMATION;
        IntPtr handle = OpenProcess(access, false, processId);
        if (handle == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            error = $"OpenProcess 失败 (错误码 {err})，若游戏为管理员权限，请以管理员身份运行本程序。";
            return null;
        }

        return new ProcessMemory { _handle = handle, ProcessId = processId };
    }

    public bool ReadBytes(uint address, byte[] buffer, int length, out int bytesRead)
    {
        bytesRead = 0;
        if (_handle == IntPtr.Zero) return false;
        return ReadProcessMemory(_handle, (IntPtr)address, buffer, length, out bytesRead);
    }

    public bool ReadInt32(uint address, out int value)
    {
        value = 0;
        byte[] buf = new byte[4];
        if (!ReadBytes(address, buf, 4, out int read) || read != 4) return false;
        value = BitConverter.ToInt32(buf, 0);
        return true;
    }

    public int ReadInt32OrDefault(uint address, int fallback = 0) =>
        ReadInt32(address, out int v) ? v : fallback;

    public string ReadNullTerminatedString(uint address, int maxLen, Encoding encoding)
    {
        byte[] buf = new byte[maxLen];
        if (!ReadBytes(address, buf, maxLen, out int read) || read <= 0) return string.Empty;

        int len = Array.IndexOf(buf, (byte)0, 0, read);
        if (len < 0) len = read;
        return len == 0 ? string.Empty : encoding.GetString(buf, 0, len);
    }

    public bool WriteProtected(uint address, byte[] data)
    {
        if (_handle == IntPtr.Zero) return false;

        if (!VirtualProtectEx(_handle, (IntPtr)address, (UIntPtr)data.Length, PAGE_EXECUTE_READWRITE, out uint oldProtect))
            return false;

        bool ok = WriteProcessMemory(_handle, (IntPtr)address, data, data.Length, out int written)
                  && written == data.Length;

        VirtualProtectEx(_handle, (IntPtr)address, (UIntPtr)data.Length, oldProtect, out _);
        return ok;
    }

    public IntPtr AllocExecutable(uint size) =>
        _handle == IntPtr.Zero ? IntPtr.Zero : VirtualAllocEx(_handle, IntPtr.Zero, size, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);

    public void FreeMemory(IntPtr address)
    {
        if (_handle != IntPtr.Zero && address != IntPtr.Zero)
        {
            VirtualFreeEx(_handle, address, 0, MEM_RELEASE);
        }
    }

    public uint? FindPattern(uint startAddress, int length, string pattern)
    {
        string[] tokens = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return null;

        byte[] needle = new byte[tokens.Length];
        bool[] mask = new bool[tokens.Length];
        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i] == "??" || tokens[i] == "?")
            {
                mask[i] = false;
            }
            else
            {
                mask[i] = true;
                needle[i] = byte.Parse(tokens[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
        }

        byte[] haystack = new byte[length];
        if (!ReadBytes(startAddress, haystack, length, out int read) || read < needle.Length)
            return null;

        for (int i = 0; i <= read - needle.Length; i++)
        {
            bool matched = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (mask[j] && haystack[i + j] != needle[j])
                {
                    matched = false;
                    break;
                }
            }
            if (matched) return startAddress + (uint)i;
        }
        return null;
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(
        IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int dwSize, out int lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(
        IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int nSize, out int lpNumberOfBytesWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtectEx(
        IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(
        IntPtr hProcess, IntPtr lpAddress, uint dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(
        IntPtr hProcess, IntPtr lpAddress, uint dwSize, uint dwFreeType);
}