using System.Text.Json;

namespace VnTextRenderer.Core;

public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public string FilePath { get; }

    public ConfigStore(string? filePath = null)
    {
        FilePath = filePath ?? Path.Combine(AppContext.BaseDirectory, "config.json");
    }

    public AppConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                string json = File.ReadAllText(FilePath);
                AppConfig? cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (cfg != null)
                {
                    cfg.LocaleEmulatorDirectory ??= string.Empty;
                    cfg.GlobalSettings ??= new RenderSettings();
                    cfg.Profiles ??= new List<GameProfile>();
                    foreach (var p in cfg.Profiles)
                    {
                        p.ExecutablePath ??= string.Empty;
                        p.LocaleEmulatorProfileGuid ??= string.Empty;
                    }
                    return cfg;
                }
            }
        }
        catch
        {
        }

        return new AppConfig();
    }

    public void Save(AppConfig config)
    {
        string? dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(config, JsonOptions);
        File.WriteAllText(FilePath, json);
    }

    public static GameProfile EnsureProfile(AppConfig config, IGameAdapter adapter)
    {
        GameProfile? profile = config.Profiles.FirstOrDefault(p =>
            string.Equals(p.AdapterId, adapter.Id, StringComparison.OrdinalIgnoreCase));

        if (profile == null)
        {
            profile = new GameProfile
            {
                AdapterId = adapter.Id,
                DisplayName = adapter.DisplayName,
                Enabled = true,
                UseLocaleEmulator = false,
                LocaleEmulatorProfileGuid = string.Empty,
                UseCustomSettings = false
            };
            config.Profiles.Add(profile);
        }

        return profile;
    }

    public static RenderSettings ResolveSettings(AppConfig config, GameProfile profile) =>
        profile.UseCustomSettings && profile.Settings != null
            ? profile.Settings
            : config.GlobalSettings;
}