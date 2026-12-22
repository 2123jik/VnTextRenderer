using System.Text;
using VnTextRenderer.Core;

namespace VnTextRenderer.Adapter.Dc2;

public sealed class Dc2Adapter : IGameAdapter
{
    private const int LogicalWidth = 800;
    private const int LogicalHeight = 600;

    private const uint ADDR_MOVIE_FLAG = 0x0096c344;     // DAT_0096c344
    private const uint ADDR_GAME_STATE = 0x00a091a8;     // DAT_00a091a8
    private const uint ADDR_HIDE_UI_FLAG = 0x00be8b9c;   // DAT_00be8b9c
    private const uint ADDR_TEXTBOX_VIS = 0x00be8bd8;    // DAT_00be8bd8
    private const uint ADDR_MODAL_FLAG = 0x00be8bfc;     // DAT_00be8bfc
    private const uint ADDR_NVL_MODE = 0x00a0ac34;       // DAT_00a0ac34
    private const uint ADDR_CHAR_COUNT = 0x00be8ccc;     // DAT_00be8ccc
    private const uint ADDR_CHAR_ARRAY = 0x00be0e80;     // DAT_00be0e80 (stride 0x20)
    private const uint ADDR_SPEAKER_BUF = 0x009fce68;    // DAT_009fce68
    private const uint ADDR_PALETTE = 0x00451728;        // DAT_00451728 (G, R, B, 0)

    private const uint ADDR_DRAW_FUNC_START = 0x00419350;   // FUN_00419350
    private const int DRAW_FUNC_SCAN_LEN = 0x390;           // 到 FUN_004196e0 为止
    private const uint ADDR_GLYPH_CALL_TARGET = 0x00409bb0; // FUN_00409bb0

    private static readonly Encoding Sjis;

    private ProcessMemory? _memory;
    private PatchManager? _patches;
    private bool _suppressOriginal = true;

    public string Id => "dc2";
    public string DisplayName => "D.C. II";
    public string WindowClassName => "DC2_CLASS";

    static Dc2Adapter()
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

        byte[] funcBytes = new byte[DRAW_FUNC_SCAN_LEN];
        if (!_memory.ReadBytes(ADDR_DRAW_FUNC_START, funcBytes, funcBytes.Length, out int read)
            || read != funcBytes.Length)
        {
            error = "读取 FUN_00419350 失败，请确认游戏版本是否匹配。";
            return false;
        }

        byte[] glyphFuncBytes = new byte[0x90];
        bool isStdcall20 = false;
        if (_memory.ReadBytes(ADDR_GLYPH_CALL_TARGET, glyphFuncBytes, glyphFuncBytes.Length, out int gRead))
        {
            for (int k = 0; k <= gRead - 3; k++)
            {
                if (glyphFuncBytes[k] == 0xC2 && glyphFuncBytes[k + 1] == 0x14 && glyphFuncBytes[k + 2] == 0x00)
                {
                    isStdcall20 = true;
                    break;
                }
            }
        }

        IntPtr stubAddr = IntPtr.Zero;
        if (isStdcall20)
        {
            stubAddr = _patches.AllocStub(new byte[] { 0xC2, 0x14, 0x00 });
            if (stubAddr == IntPtr.Zero)
            {
                error = "分配 stub 内存失败。";
                return false;
            }
        }

        int patchedCount = 0;
        for (int i = 0; i <= funcBytes.Length - 5; i++)
        {
            if (funcBytes[i] != 0xE8) continue;

            int rel = BitConverter.ToInt32(funcBytes, i + 1);
            uint callSite = ADDR_DRAW_FUNC_START + (uint)i;
            uint target = unchecked(callSite + 5u + (uint)rel);
            if (target != ADDR_GLYPH_CALL_TARGET) continue;

            byte[] replacement;
            if (isStdcall20)
            {
                int newRel = unchecked((int)((uint)stubAddr.ToInt32() - (callSite + 5u)));
                replacement = new byte[5];
                replacement[0] = 0xE8;
                Array.Copy(BitConverter.GetBytes(newRel), 0, replacement, 1, 4);
            }
            else
            {
                replacement = new byte[] { 0x90, 0x90, 0x90, 0x90, 0x90 };
            }

            if (!_patches.ApplyPatch(callSite, replacement))
            {
                error = $"写入补丁失败 @ 0x{callSite:X8}";
                _patches.RestoreAll();
                return false;
            }

            patchedCount++;
        }

        if (patchedCount == 0)
        {
            error = "未在 FUN_00419350 中找到对 FUN_00409bb0 的调用，可能是版本不匹配或已被修改。";
            return false;
        }

        return true;
    }

    public OverlayFrame? ReadFrame()
    {
        if (_memory == null || !_memory.IsOpen) return null;

        int gameState = _memory.ReadInt32OrDefault(ADDR_GAME_STATE);
        int hideUi = _memory.ReadInt32OrDefault(ADDR_HIDE_UI_FLAG);
        int textboxVis = _memory.ReadInt32OrDefault(ADDR_TEXTBOX_VIS);
        int modalFlag = _memory.ReadInt32OrDefault(ADDR_MODAL_FLAG);
        int movieFlag = _memory.ReadInt32OrDefault(ADDR_MOVIE_FLAG);
        int charCount = _memory.ReadInt32OrDefault(ADDR_CHAR_COUNT);

        bool shouldShow = hideUi == 0
                       && textboxVis != 0
                       && modalFlag == 0
                       && movieFlag == 0
                       && charCount > 0
                       && gameState != 0x0a
                       && gameState != 0x0b
                       && gameState != 0x1c
                       && gameState != 0x38
                       && gameState != 0x43;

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

        bool isNvlMode = _memory.ReadInt32OrDefault(ADDR_NVL_MODE) != 0;
        string speakerRaw = isNvlMode ? string.Empty : _memory.ReadNullTerminatedString(ADDR_SPEAKER_BUF, 256, Sjis);
        int speakerCharLen = CountDisplayChars(speakerRaw);
        int nonRubyIndex = 0;

        var speakerSb = new StringBuilder();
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

            bool isRuby = fontSize == 0x0c;
            string ch;
            int drawLeft = left;
            int drawTop = top;
            int drawSize = fontSize;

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
                if (nonRubyIndex < speakerCharLen)
                {
                    speakerSb.Append(ch);
                }
                else
                {
                    if (lastBodyTop != int.MinValue && Math.Abs(drawTop - lastBodyTop) > 10)
                        bodySb.AppendLine();
                    bodySb.Append(ch);
                    lastBodyTop = drawTop;
                }
                nonRubyIndex++;
            }
        }

        return new OverlayFrame(true, LogicalWidth, LogicalHeight, speakerSb.ToString(), bodySb.ToString(), glyphs);
    }

    private static int CountDisplayChars(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '@' && i + 1 < text.Length) { i++; continue; }
            if (text[i] == '\n' || text[i] == '\r') continue;
            count++;
        }
        return count;
    }

    public void Detach()
    {
        _patches?.Dispose();
        _patches = null;
        _memory = null;
    }

    public void Dispose() => Detach();
}