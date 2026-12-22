using System.Text;
using VnTextRenderer.Core;

namespace VnTextRenderer.Adapters;

public sealed class Dc2PcAdapter : IGameAdapter
{
    private const int LogicalWidth = 800;
    private const int LogicalHeight = 600;

    private const uint ADDR_GAME_STATE = 0x00B0AB34;     // DAT_00b0ab34
    private const uint ADDR_HIDE_UI_FLAG = 0x00CEBA44;   // DAT_00ceba44 (0=隐藏, 非0=显示)
    private const uint ADDR_MODAL_FLAG_1 = 0x00CEBA68;   // DAT_00ceba68
    private const uint ADDR_MODAL_FLAG_2 = 0x00CEB9FC;   // DAT_00ceb9fc
    private const uint ADDR_NVL_MODE = 0x00B0CE14;       // DAT_00b0ce14 (0=ADV)
    private const uint ADDR_CHAR_COUNT = 0x00AFA048;     // DAT_00afa048
    private const uint ADDR_CHAR_ARRAY = 0x00B025E0;     // DAT_00b025e0 (stride 0x20)
    private const uint ADDR_PALETTE = 0x0050E7B4;        // DAT_0050e7b4 (G, R, B, 0)

    private static readonly (uint Address, byte[] Expected)[] SuppressSites =
    [
        (0x00421CD5, [0xE8, 0x16, 0xCD, 0xFE, 0xFF]),
        (0x00421CF9, [0xE8, 0xF2, 0xCC, 0xFE, 0xFF]),
        (0x00421E0F, [0xE8, 0x2C, 0xC9, 0xFE, 0xFF]),
        (0x00421E2B, [0xE8, 0x10, 0xC9, 0xFE, 0xFF]),
        (0x00421E65, [0xE8, 0x86, 0xCB, 0xFE, 0xFF]),
        (0x00421E83, [0xE8, 0x68, 0xCB, 0xFE, 0xFF]),
    ];

    private static readonly byte[] Nop5 = [0x90, 0x90, 0x90, 0x90, 0x90];
    private static readonly Encoding Sjis;

    private ProcessMemory? _memory;
    private PatchManager? _patches;
    private bool _suppressOriginal = true;

    public string Id => "dc2pc";
    public string DisplayName => "D.C. II P.C.";
    public string WindowClassName => "DC2PC_CLASS";

    static Dc2PcAdapter()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Sjis = Encoding.GetEncoding(932);
    }

    public bool TryAttach(IntPtr gameHwnd, ProcessMemory memory, RenderSettings settings, out string error)
    {
        error = string.Empty;
        Detach();

        _memory = memory;
        _patches = new PatchManager(memory);
        _suppressOriginal = settings.SuppressOriginalText;

        if (_suppressOriginal && !ApplySuppressPatches(out error))
        {
            Detach();
            return false;
        }

        return true;
    }

    public void ApplySettings(RenderSettings settings)
    {
        _suppressOriginal = settings.SuppressOriginalText;
        if (_memory == null || _patches == null || !_memory.IsAlive) return;

        if (_suppressOriginal && !_patches.IsPatched)
        {
            ApplySuppressPatches(out _);
        }
        else if (!_suppressOriginal && _patches.IsPatched)
        {
            _patches.RestoreAll();
        }
    }

    private bool ApplySuppressPatches(out string error)
    {
        error = string.Empty;
        if (_memory == null || _patches == null)
        {
            error = "内存句柄未就绪。";
            return false;
        }

        byte[] buf = new byte[5];
        foreach (var (addr, expected) in SuppressSites)
        {
            if (!_memory.ReadBytes(addr, buf, 5, out int read) || read != 5 || !buf.SequenceEqual(expected))
            {
                error = $"补丁点机器码不匹配 @ 0x{addr:X8}";
                return false;
            }
        }

        foreach (var (addr, _) in SuppressSites)
        {
            if (!_patches.ApplyPatch(addr, Nop5))
            {
                error = $"写入补丁失败 @ 0x{addr:X8}";
                _patches.RestoreAll();
                return false;
            }
        }

        return true;
    }

    public OverlayFrame? ReadFrame()
    {
        if (_memory == null || !_memory.IsOpen) return null;

        int showUi = _memory.ReadInt32OrDefault(ADDR_HIDE_UI_FLAG);
        int modal1 = _memory.ReadInt32OrDefault(ADDR_MODAL_FLAG_1);
        int modal2 = _memory.ReadInt32OrDefault(ADDR_MODAL_FLAG_2);
        int charCount = _memory.ReadInt32OrDefault(ADDR_CHAR_COUNT);

        bool shouldShow = showUi != 0
                       && modal1 == 0
                       && modal2 == 0
                       && charCount > 0;

        if (!shouldShow)
            return OverlayFrame.Hidden(LogicalWidth, LogicalHeight);

        if (charCount > 1000) charCount = 1000;

        byte[] paletteBuf = new byte[64 * 4];
        _memory.ReadBytes(ADDR_PALETTE, paletteBuf, paletteBuf.Length, out _);

        const int structSize = 0x20;
        byte[] rawArray = new byte[charCount * structSize];
        if (!_memory.ReadBytes(ADDR_CHAR_ARRAY, rawArray, rawArray.Length, out int bytesRead) || bytesRead < structSize)
            return null;

        int actualCount = bytesRead / structSize;
        var glyphs = new List<RenderedGlyph>(actualCount);
        var bodySb = new StringBuilder();
        int lastBodyTop = int.MinValue;

        for (int i = 0; i < actualCount; i++)
        {
            int offset = i * structSize;
            int left = BitConverter.ToInt32(rawArray, offset + 0x00);
            int top = BitConverter.ToInt32(rawArray, offset + 0x04);
            int fontSize = BitConverter.ToInt32(rawArray, offset + 0x10);
            uint colorFlags = BitConverter.ToUInt32(rawArray, offset + 0x14);
            uint edgeFlags = BitConverter.ToUInt32(rawArray, offset + 0x18);

            byte b0 = rawArray[offset + 0x1C];
            byte b1 = rawArray[offset + 0x1D];
            int charBytesLen = (b0 == 0) ? 0 : (b1 == 0 ? 1 : 2);
            if (charBytesLen == 0) continue;

            bool isRuby = fontSize <= 16;
            string ch;
            int drawLeft = left;
            int drawTop = top;
            int drawSize = fontSize == 0 ? 28 : fontSize;

            if (isRuby && b0 == 0x81 && (b1 == 0x9c || b1 == 0x45))
            {
                ch = "・";
                drawLeft -= 8;
                drawTop -= 5;
                drawSize = 0x1c;
            }
            else
            {
                if (!isRuby && (colorFlags & 0x40) != 0)
                {
                    if ((edgeFlags & 1) != 0) drawLeft += 2;
                    drawTop += 2;
                }
                ch = Sjis.GetString(rawArray, offset + 0x1C, charBytesLen);
            }

            int colorIdx = (int)(colorFlags & 0x3f);
            byte g = paletteBuf[colorIdx * 4 + 0];
            byte r = paletteBuf[colorIdx * 4 + 1];
            byte b = paletteBuf[colorIdx * 4 + 2];
            var color = (colorIdx == 7 && r == 0 && g == 0 && b == 0)
                ? new ArgbColor(255, 255, 255, 255)
                : new ArgbColor(255, r, g, b);

            bool hasShadow = (colorFlags & 0x80) != 0;
            glyphs.Add(new RenderedGlyph(drawLeft, drawTop, drawSize, color, hasShadow, ch, isRuby));

            if (!isRuby)
            {
                if (lastBodyTop != int.MinValue && Math.Abs(drawTop - lastBodyTop) > 10)
                    bodySb.AppendLine();
                bodySb.Append(ch);
                lastBodyTop = drawTop;
            }
        }

        return new OverlayFrame(true, LogicalWidth, LogicalHeight, string.Empty, bodySb.ToString(), glyphs);
    }

    public void Detach()
    {
        _patches?.Dispose();
        _patches = null;
        _memory = null;
    }

    public void Dispose() => Detach();
}