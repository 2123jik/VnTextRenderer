namespace VnTextRenderer.Core;

public readonly record struct ArgbColor(byte A, byte R, byte G, byte B);

public sealed record RenderedGlyph(
    int Left,
    int Top,
    int FontSize,
    ArgbColor Color,
    bool HasShadow,
    string Text,
    bool IsRuby,
    double ScaleX = 1.0);

public sealed record OverlayFrame(
    bool ShouldShow,
    int LogicalWidth,
    int LogicalHeight,
    string SpeakerText,
    string DialogueText,
    IReadOnlyList<RenderedGlyph> Glyphs)
{
    public static OverlayFrame Hidden(int width = 800, int height = 600) =>
        new(false, width, height, string.Empty, string.Empty, Array.Empty<RenderedGlyph>());
}

public sealed class RenderSettings
{
    public string FontFamily { get; set; } = "MS Gothic";
    public string FontWeightName { get; set; } = "Normal";
    public double FontSizeScale { get; set; } = 1.0;
    public double OffsetX { get; set; } = 0.0;
    public double OffsetY { get; set; } = 0.0;
    public string FormattingMode { get; set; } = "Ideal";
    public bool EnableTextSelection { get; set; } = true;
    public bool ShowRuby { get; set; } = true;
    public bool SuppressOriginalText { get; set; } = true;

    public bool OverrideTextColor { get; set; } = false;
    public string TextColorHex { get; set; } = "#FFFFFFFF";

    public bool EnableShadow { get; set; } = true;
    public string ShadowColorHex { get; set; } = "#FF000000";
    public double ShadowDepth { get; set; } = 2.0;
    public double ShadowBlur { get; set; } = 1.0;
    public double ShadowOpacity { get; set; } = 0.9;

    public double BackgroundBoxOpacity { get; set; } = 0.0;
    public string SelectionColorHex { get; set; } = "#823399FF";

    public bool UseRightClickCopy { get; set; } = true;
    public bool AutoCopyOnDrag { get; set; } = false;
    public bool ClearSelectionOnLeftClick { get; set; } = true;

    public RenderSettings Clone() => (RenderSettings)MemberwiseClone();
}

public sealed class GameProfile
{
    public string AdapterId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public bool UseLocaleEmulator { get; set; } = false;
    public string LocaleEmulatorProfileGuid { get; set; } = string.Empty;
    public bool UseCustomSettings { get; set; } = false;
    public RenderSettings? Settings { get; set; }
}

public sealed class AppConfig
{
    public string LocaleEmulatorDirectory { get; set; } = string.Empty;
    public RenderSettings GlobalSettings { get; set; } = new();
    public List<GameProfile> Profiles { get; set; } = new();
}