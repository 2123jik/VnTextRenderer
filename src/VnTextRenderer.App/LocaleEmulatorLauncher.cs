using System.Diagnostics;
using System.IO;
using System.Xml.Linq;

namespace VnTextRenderer.App;

public sealed record LeProfileOption(string Guid, string Name, string Location)
{
    public string DisplayLabel =>
        string.IsNullOrEmpty(Guid)
            ? Name
            : string.IsNullOrEmpty(Location) ? Name : $"{Name} ({Location})";
}

public static class LocaleEmulatorLauncher
{
    private const string LeProcExeName = "LEProc.exe";
    private const string LeConfigFileName = "LEConfig.xml";
    private static readonly string[] RequiredCoreDlls = ["LoaderDll.dll", "LocaleEmulator.dll"];

    public static readonly LeProfileOption DefaultOption = new(string.Empty, "默认（自动 / ja-JP）", string.Empty);

    public static bool ValidateDirectory(string? leDir, out string leProcPath, out string error)
    {
        leProcPath = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(leDir))
        {
            error = "未配置 Locale Emulator 目录";
            return false;
        }

        string trimmed = leDir.Trim();
        if (!Directory.Exists(trimmed))
        {
            error = "目录不存在";
            return false;
        }

        leProcPath = Path.Combine(trimmed, LeProcExeName);
        if (!File.Exists(leProcPath))
        {
            error = $"缺少 {LeProcExeName}";
            return false;
        }

        foreach (string dll in RequiredCoreDlls)
        {
            if (!File.Exists(Path.Combine(trimmed, dll)))
            {
                error = $"缺少 {dll}";
                return false;
            }
        }

        return true;
    }

    public static List<LeProfileOption> LoadProfiles(string? leDir)
    {
        var list = new List<LeProfileOption> { DefaultOption };
        if (!ValidateDirectory(leDir, out _, out _))
            return list;

        string configPath = Path.Combine(leDir!.Trim(), LeConfigFileName);
        if (!File.Exists(configPath))
            return list;

        try
        {
            XDocument doc = XDocument.Load(configPath);
            var profiles = doc.Descendants("LEConfig")
                .Elements("Profiles")
                .Elements("Profile");

            foreach (XElement p in profiles)
            {
                string? guid = p.Attribute("Guid")?.Value;
                string? name = p.Attribute("Name")?.Value;
                string location = p.Element("Location")?.Value ?? string.Empty;

                if (!string.IsNullOrWhiteSpace(guid) && !string.IsNullOrWhiteSpace(name))
                {
                    list.Add(new LeProfileOption(guid.Trim(), name.Trim(), location.Trim()));
                }
            }
        }
        catch
        {
        }

        return list;
    }

    public static bool Launch(string exePath, bool useLe, string? leDir, string? profileGuid, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            error = "请先设置有效的游戏 exe 路径";
            return false;
        }

        string fullExePath = Path.GetFullPath(exePath.Trim());
        string workDir = Path.GetDirectoryName(fullExePath) ?? string.Empty;

        try
        {
            if (!useLe)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = fullExePath,
                    WorkingDirectory = workDir,
                    UseShellExecute = true
                });
                return true;
            }

            if (!ValidateDirectory(leDir, out string leProcPath, out string leErr))
            {
                error = $"无法转区启动：{leErr}";
                return false;
            }

            string trimmedGuid = profileGuid?.Trim() ?? string.Empty;
            string arguments = string.IsNullOrEmpty(trimmedGuid)
                ? $"\"{fullExePath}\""
                : $"-runas \"{trimmedGuid}\" \"{fullExePath}\"";

            Process.Start(new ProcessStartInfo
            {
                FileName = leProcPath,
                Arguments = arguments,
                WorkingDirectory = workDir,
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex)
        {
            error = $"启动失败：{ex.Message}";
            return false;
        }
    }
}