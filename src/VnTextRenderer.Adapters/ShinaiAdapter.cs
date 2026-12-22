using System.Text;
using VnTextRenderer.Core;

namespace VnTextRenderer.Adapter.Shinai;

public sealed class ShinaiAdapter : IGameAdapter
{
    private const int LogicalWidth = 640;
    private const int LogicalHeight = 480;

    // 主引擎对象与模式索引 (FUN_0040b920 / FUN_004045d0 / FUN_004065b0)
    private const uint ADDR_GAME_PTR = 0x00452088;
    private const uint GAME_OFFSET_MODE = 0x2048;
    private const uint GAME_OFFSET_MSG_OBJ = 0x13FC; // 0x13D4 + mode * 4, (0x13FC-0x13D4)/4 = 10
    private const int DIALOGUE_MODE_INDEX = 10;

    // 对话框对象偏移 (0x0040EADF..0x0040EC0E)
    private const uint MSG_OFFSET_LINE_COUNT = 0x4C;
    private const uint MSG_OFFSET_SHOWN_COLS = 0x54;     // int[4], stride 4
    private const uint MSG_OFFSET_PREV_SHOWN = 0xA4;     // EBP + 0x50
    private const uint MSG_OFFSET_TEXT_LINES = 0xF4;     // char[0x80] per line
    private const uint LINE_TEXT_STRIDE = 0x80;
    private const int MAX_LINES = 8;

    // 排版参数 (0x0040EAFC..0x0040EB8B)
    private const int BASE_X = 0x42;      // 66
    private const int BASE_Y = 0x160;     // 352
    private const int FONT_SIZE = 0x18;   // 24
    private const int CHAR_SPACING = 1;   // 步进 = 25
    private const int LINE_HEIGHT = 0x1E; // 30

    // 主对话框绘制调用点（保留 Backlog/音乐鉴赏/选项原字）
    private const uint ADDR_CALL_FULL_LINE = 0x0040EB49;
    private static readonly byte[] ExpectedFullCall = [0xE8, 0x52, 0xC9, 0x02, 0x00];
    private static readonly byte[] StubRet2C = [0xC2, 0x2C, 0x00]; // ret 0x2c

    private const uint ADDR_CALL_PARTIAL = 0x0040EB8F;
    private static readonly byte[] ExpectedPartialCall = [0xE8, 0x7C, 0xC3, 0x02, 0x00];
    private static readonly byte[] StubRet34Zero = [0x33, 0xC0, 0xC2, 0x34, 0x00]; // xor eax, eax; ret 0x34

    private static readonly ArgbColor DefaultWhite = new(255, 255, 255, 255);
    private static readonly Encoding Sjis;

    private ProcessMemory? _memory;
    private PatchManager? _patches;
    private bool _suppressOriginal = true;

    public string Id => "shinai";
    public string DisplayName => "Shinai (SystemNNN)";
    public string WindowClassName => "shinaibytinyan";

    static ShinaiAdapter()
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
            error = "内存未就绪";
            return false;
        }

        byte[] buf = new byte[5];
        if (!_memory.ReadBytes(ADDR_CALL_FULL_LINE, buf, 5, out int r1) || r1 != 5 || !buf.SequenceEqual(ExpectedFullCall))
        {
            error = $"补丁点机器码不匹配 @ 0x{ADDR_CALL_FULL_LINE:X8}";
            return false;
        }
        if (!_memory.ReadBytes(ADDR_CALL_PARTIAL, buf, 5, out int r2) || r2 != 5 || !buf.SequenceEqual(ExpectedPartialCall))
        {
            error = $"补丁点机器码不匹配 @ 0x{ADDR_CALL_PARTIAL:X8}";
            return false;
        }

        IntPtr stubFull = _patches.AllocStub(StubRet2C);
        IntPtr stubPartial = _patches.AllocStub(StubRet34Zero);
        if (stubFull == IntPtr.Zero || stubPartial == IntPtr.Zero)
        {
            _patches.RestoreAll();
            error = "分配 stub 内存失败";
            return false;
        }

        if (!_patches.ApplyPatch(ADDR_CALL_FULL_LINE, MakeRelCall(ADDR_CALL_FULL_LINE, stubFull)) ||
            !_patches.ApplyPatch(ADDR_CALL_PARTIAL, MakeRelCall(ADDR_CALL_PARTIAL, stubPartial)))
        {
            _patches.RestoreAll();
            error = "写入补丁失败";
            return false;
        }

        return true;
    }

    private static byte[] MakeRelCall(uint callSite, IntPtr target)
    {
        int rel = unchecked((int)(unchecked((uint)target.ToInt32()) - (callSite + 5u)));
        byte[] code = new byte[5];
        code[0] = 0xE8;
        Array.Copy(BitConverter.GetBytes(rel), 0, code, 1, 4);
        return code;
    }

    public OverlayFrame? ReadFrame()
    {
        if (_memory == null || !_memory.IsOpen) return null;

        uint gamePtr = unchecked((uint)_memory.ReadInt32OrDefault(ADDR_GAME_PTR));
        if (gamePtr == 0)
            return OverlayFrame.Hidden(LogicalWidth, LogicalHeight);

        int mode = _memory.ReadInt32OrDefault(gamePtr + GAME_OFFSET_MODE);
        if (mode != DIALOGUE_MODE_INDEX)
            return OverlayFrame.Hidden(LogicalWidth, LogicalHeight);

        uint msgPtr = unchecked((uint)_memory.ReadInt32OrDefault(gamePtr + GAME_OFFSET_MSG_OBJ));
        if (msgPtr == 0)
            return OverlayFrame.Hidden(LogicalWidth, LogicalHeight);

        int lineCount = _memory.ReadInt32OrDefault(msgPtr + MSG_OFFSET_LINE_COUNT);
        if (lineCount <= 0)
            return OverlayFrame.Hidden(LogicalWidth, LogicalHeight);
        if (lineCount > MAX_LINES) lineCount = MAX_LINES;

        var glyphs = new List<RenderedGlyph>(128);
        var bodySb = new StringBuilder();
        byte[] lineBuf = new byte[LINE_TEXT_STRIDE];

        for (int line = 0; line < lineCount; line++)
        {
            int shownCols = _memory.ReadInt32OrDefault(msgPtr + MSG_OFFSET_SHOWN_COLS + (uint)(line * 4));
            int prevCols = _memory.ReadInt32OrDefault(msgPtr + MSG_OFFSET_PREV_SHOWN + (uint)(line * 4));

            int maxCols = (prevCols != -1 && shownCols >= prevCols) ? int.MaxValue : shownCols;
            if (maxCols <= 0) continue;

            uint lineAddr = msgPtr + MSG_OFFSET_TEXT_LINES + (uint)(line * LINE_TEXT_STRIDE);
            if (!_memory.ReadBytes(lineAddr, lineBuf, lineBuf.Length, out int read) || read <= 0)
                continue;

            string decoded = DecodeLine(lineBuf, read);
            if (decoded.Length == 0) continue;

            if (line > 0 && bodySb.Length > 0) bodySb.AppendLine();

            int x = BASE_X;
            int y = BASE_Y + line * LINE_HEIGHT;
            int colsDrawn = 0;

            foreach (char ch in decoded)
            {
                if (colsDrawn >= maxCols) break;
                string s = ch.ToString();
                glyphs.Add(new RenderedGlyph(x, y, FONT_SIZE, DefaultWhite, HasShadow: true, s, IsRuby: false));
                bodySb.Append(ch);
                x += FONT_SIZE + CHAR_SPACING;
                colsDrawn++;
            }
        }

        if (glyphs.Count == 0)
            return OverlayFrame.Hidden(LogicalWidth, LogicalHeight);

        return new OverlayFrame(true, LogicalWidth, LogicalHeight, string.Empty, bodySb.ToString(), glyphs);
    }

    // 跳过 FUN_0043aff0 的 #xx 控制/变色转义序列（3 字节）
    private static string DecodeLine(byte[] raw, int length)
    {
        var outBytes = new List<byte>(length);
        int i = 0;
        while (i < length)
        {
            byte b = raw[i];
            if (b == 0 || b == 0x0A) break;

            if (b == 0x23) // '#'
            {
                i += 3;
                continue;
            }

            if (b < 0x20)
            {
                i++;
                continue;
            }

            // Shift-JIS 双字节字符
            if ((b >= 0x81 && b <= 0x9F) || (b >= 0xE0 && b <= 0xFC))
            {
                if (i + 1 >= length || raw[i + 1] == 0) break;
                outBytes.Add(b);
                outBytes.Add(raw[i + 1]);
                i += 2;
            }
            else
            {
                outBytes.Add(b);
                i++;
            }
        }

        return outBytes.Count == 0 ? string.Empty : Sjis.GetString(outBytes.ToArray());
    }

    public void Detach()
    {
        _patches?.Dispose();
        _patches = null;
        _memory = null;
    }

    public void Dispose() => Detach();
}