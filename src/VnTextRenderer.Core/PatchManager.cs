namespace VnTextRenderer.Core;

public sealed class PatchManager : IDisposable
{
    private readonly ProcessMemory _memory;
    private readonly List<(uint Address, byte[] Original)> _patches = new();
    private readonly List<IntPtr> _stubs = new();

    public bool IsPatched => _patches.Count > 0;

    public PatchManager(ProcessMemory memory)
    {
        _memory = memory;
    }

    public IntPtr AllocStub(byte[] code)
    {
        IntPtr addr = _memory.AllocExecutable((uint)Math.Max(16, code.Length));
        if (addr == IntPtr.Zero) return IntPtr.Zero;

        if (!_memory.WriteProtected((uint)addr.ToInt32(), code))
        {
            _memory.FreeMemory(addr);
            return IntPtr.Zero;
        }

        _stubs.Add(addr);
        return addr;
    }

    public bool ApplyPatch(uint address, byte[] replacement)
    {
        byte[] original = new byte[replacement.Length];
        if (!_memory.ReadBytes(address, original, original.Length, out int read) || read != original.Length)
            return false;

        if (!_memory.WriteProtected(address, replacement))
            return false;

        _patches.Add((address, original));
        return true;
    }

    public void RestoreAll()
    {
        if (_memory.IsAlive)
        {
            for (int i = _patches.Count - 1; i >= 0; i--)
            {
                var (addr, orig) = _patches[i];
                _memory.WriteProtected(addr, orig);
            }

            foreach (var stub in _stubs)
            {
                _memory.FreeMemory(stub);
            }
        }

        _patches.Clear();
        _stubs.Clear();
    }

    public void Dispose() => RestoreAll();
}