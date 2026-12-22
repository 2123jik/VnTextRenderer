using System.Diagnostics;
using System.Text;
using VnTextRenderer.Core;

namespace VnTextRenderer.Adapter.Aozora;

public sealed class AozoraAdapter : IGameAdapter
{
    // 动态逻辑分辨率（FUN_004194d0 -> FUN_00437870）
    private const uint ADDR_LOGICAL_WIDTH = 0x00A86F08;
    private const uint ADDR_LOGICAL_HEIGHT = 0x00A86F0C;

    // 引擎全局状态（FUN_0041a070）
    private const uint ADDR_GAME_MODE = 0x004A79C0;      // 1=ADV, 0x10000=Auto, 0x20000=Skip
    private const uint ADDR_ACTIVE_DIALOG = 0x00A874E4;  // 当前对话框对象指针
    private const uint ADDR_RUBY_HEIGHT = 0x00A8715C;    // FUN_00430560 中 @r 注音字高

    // 鼠标轮询函数与状态字节（FUN_0043d6a0 / FUN_004046c0）
    private const uint ADDR_MOUSE_POLL_FUNC = 0x0043D6A0;
    private const int MOUSE_POLL_SCAN_LEN = 0x220;
    private const uint ADDR_MOUSE_BTN_BYTES = 0x004A79FC; // +0=M, +1=R, +2=L
    private const uint ADDR_MOUSE_WHEEL = 0x004A7A04;
    private static readonly byte[] MouseBlockPatch = [0x33, 0xC0, 0xC2, 0x14, 0x00]; // xor eax, eax; ret 0x14
    private static readonly byte[] Zero3 = [0, 0, 0];
    private static readonly byte[] Zero4 = [0, 0, 0, 0];

    // 对话框对象偏移（FUN_004313e0 / FUN_00430560）
    private const uint DLG_OFFSET_X = 0x20;
    private const uint DLG_OFFSET_Y = 0x24;
    private const uint DLG_OFFSET_GLYPH_LIST = 0x64;
    private const uint DLG_OFFSET_SPACING = 0xA0;

    // 链表节点偏移：+0x00=next, +0x04=prev, +0x08=glyph*
    private const uint NODE_OFFSET_NEXT = 0x00;
    private const uint NODE_OFFSET_DATA = 0x08;
    private const uint LIST_OFFSET_HEAD = 0x04;

    // 字形对象偏移（FUN_00403450 / FUN_004038d0 / FUN_00403f90）
    private const uint GLYPH_OFFSET_SCREEN_X = 0x20;
    private const uint GLYPH_OFFSET_SCREEN_Y = 0x24;
    private const uint GLYPH_OFFSET_STATE = 0x48;        // 0=待画, 1=淡入, 2=显示, 3/4=淡出, 5/7=待删
    private const uint GLYPH_OFFSET_TEXT = 0x64;         // Shift-JIS 字符（\0 结尾）
    private const uint GLYPH_OFFSET_COLOR = 0x68;        // B=+0x68, G=+0x69, R=+0x6A
    private const uint GLYPH_OFFSET_WIDTH = 0x6C;
    private const uint GLYPH_OFFSET_HEIGHT = 0x70;
    private const uint GLYPH_OFFSET_FLAG = 0x74;         // 0x10=Backlog
    private const uint GLYPH_OFFSET_GAIJI = 0x98;

    private const int MAX_GLYPHS = 1024;

    // 拦截对话路径对 FUN_004038d0 (__fastcall, RET [C3]) 的调用：
    // 故意保留 0x004040B3 (存档缩略图) 和 0x00430049 (Backlog 滚屏渲染)。
    private static readonly (uint Address, byte[] Expected)[] SuppressSites =
    [
        (0x00403FCB, [0xE8, 0x00, 0xF9, 0xFF, 0xFF]), // FUN_00403f90 逐字打字机 (内部已排除 0x10)
        (0x004040FA, [0xE8, 0xD1, 0xF7, 0xFF, 0xFF]), // FUN_004040f0 瞬间显示/跳过
        (0x0042FC02, [0xE8, 0xC9, 0x3C, 0xFD, 0xFF]), // FUN_0042fbe0 整行绘制
        (0x0042FC79, [0xE8, 0x52, 0x3C, 0xFD, 0xFF]), // FUN_0042fc50 重绘
    ];

    private static readonly byte[] Nop5 = [0x90, 0x90, 0x90, 0x90, 0x90];
    private static readonly Encoding Sjis;

    private ProcessMemory? _memory;
    private PatchManager? _patches;
    private bool _suppressOriginal = true;
    private bool _loggedSample;

    // 独立保存鼠标函数原始 5 字节，不混入 PatchManager
    private byte[]? _mouseOrigBytes;
    private bool _mouseBlocked;

    public string Id => "aozora";
    public string DisplayName => "Aozora";
    public string WindowClassName => "AOZORA";

    static AozoraAdapter()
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
        _loggedSample = false;

        PrepareMouseBlockPatch();

        if (_suppressOriginal && !ApplySuppressPatches(out error))
        {
            Detach();
            return false;
        }

        return true;
    }

    private void PrepareMouseBlockPatch()
    {
        _mouseOrigBytes = null;
        _mouseBlocked = false;
        if (_memory == null) return;

        // 确认 FUN_0043d6a0 确实包含 RET 0x14 (C2 14 00) 后才允许启用屏蔽
        byte[] scan = new byte[MOUSE_POLL_SCAN_LEN];
        if (!_memory.ReadBytes(ADDR_MOUSE_POLL_FUNC, scan, scan.Length, out int read) || read < 5)
            return;

        bool isRet14 = false;
        for (int i = 0; i <= read - 3; i++)
        {
            if (scan[i] == 0xC2 && scan[i + 1] == 0x14 && scan[i + 2] == 0x00)
            {
                isRet14 = true;
                break;
            }
        }
        if (!isRet14) return;

        byte[] orig = new byte[5];
        Array.Copy(scan, 0, orig, 0, 5);
        _mouseOrigBytes = orig;
    }

    public void SetInputBlocked(bool blocked)
    {
        if (_mouseBlocked == blocked) return;
        if (_memory == null || !_memory.IsAlive || _mouseOrigBytes == null)
        {
            _mouseBlocked = false;
            return;
        }

        if (blocked)
        {
            if (_memory.WriteProtected(ADDR_MOUSE_POLL_FUNC, MouseBlockPatch))
            {
                _memory.WriteProtected(ADDR_MOUSE_BTN_BYTES, Zero3);
                _memory.WriteProtected(ADDR_MOUSE_WHEEL, Zero4);
                _mouseBlocked = true;
            }
        }
        else
        {
            _memory.WriteProtected(ADDR_MOUSE_POLL_FUNC, _mouseOrigBytes);
            _mouseBlocked = false;
        }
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
                error = $"写入 NOP 补丁失败 @ 0x{addr:X8}";
                _patches.RestoreAll();
                return false;
            }
        }

        return true;
    }

    public OverlayFrame? ReadFrame()
    {
        if (_memory == null || !_memory.IsOpen) return null;

        int logicalW = _memory.ReadInt32OrDefault(ADDR_LOGICAL_WIDTH, 800);
        int logicalH = _memory.ReadInt32OrDefault(ADDR_LOGICAL_HEIGHT, 600);
        if (logicalW is <= 0 or > 4096) logicalW = 800;
        if (logicalH is <= 0 or > 4096) logicalH = 600;

        int gameMode = _memory.ReadInt32OrDefault(ADDR_GAME_MODE);
        if (gameMode is not (0x1 or 0x10000 or 0x20000))
            return OverlayFrame.Hidden(logicalW, logicalH);

        uint dlgPtr = unchecked((uint)_memory.ReadInt32OrDefault(ADDR_ACTIVE_DIALOG));
        if (dlgPtr == 0)
            return OverlayFrame.Hidden(logicalW, logicalH);

        uint listPtr = unchecked((uint)_memory.ReadInt32OrDefault(dlgPtr + DLG_OFFSET_GLYPH_LIST));
        if (listPtr == 0)
            return OverlayFrame.Hidden(logicalW, logicalH);

        int dlgX = _memory.ReadInt32OrDefault(dlgPtr + DLG_OFFSET_X);
        int dlgY = _memory.ReadInt32OrDefault(dlgPtr + DLG_OFFSET_Y);
        int spacing = _memory.ReadInt32OrDefault(dlgPtr + DLG_OFFSET_SPACING);
        int rubyHeight = _memory.ReadInt32OrDefault(ADDR_RUBY_HEIGHT);

        var glyphs = new List<RenderedGlyph>(128);
        var bodySb = new StringBuilder();
        var visited = new HashSet<uint>();
        byte[] textBuf = new byte[4];
        byte[] colorBuf = new byte[4];
        int lastTop = int.MinValue;

        uint nodePtr = unchecked((uint)_memory.ReadInt32OrDefault(listPtr + LIST_OFFSET_HEAD));
        int steps = 0;

        while (nodePtr != 0 && steps < MAX_GLYPHS && visited.Add(nodePtr))
        {
            steps++;
            uint glyphPtr = unchecked((uint)_memory.ReadInt32OrDefault(nodePtr + NODE_OFFSET_DATA));
            nodePtr = unchecked((uint)_memory.ReadInt32OrDefault(nodePtr + NODE_OFFSET_NEXT));

            if (glyphPtr == 0) continue;

            int state = _memory.ReadInt32OrDefault(glyphPtr + GLYPH_OFFSET_STATE);
            if (state is not (1 or 2 or 6)) continue;

            int glyphFlag = _memory.ReadInt32OrDefault(glyphPtr + GLYPH_OFFSET_FLAG);
            if (glyphFlag == 0x10) continue;

            if (_memory.ReadInt32OrDefault(glyphPtr + GLYPH_OFFSET_GAIJI) != 0) continue;

            if (!_memory.ReadBytes(glyphPtr + GLYPH_OFFSET_TEXT, textBuf, 4, out _)) continue;
            byte b0 = textBuf[0];
            if (b0 == 0 || b0 == (byte)' ') continue;

            int len = 0;
            while (len < 3 && textBuf[len] != 0) len++;
            if (len == 0) continue;

            string chStr = Sjis.GetString(textBuf, 0, len);

            int fontWidth = _memory.ReadInt32OrDefault(glyphPtr + GLYPH_OFFSET_WIDTH);
            int fontHeight = _memory.ReadInt32OrDefault(glyphPtr + GLYPH_OFFSET_HEIGHT);
            if (fontHeight <= 0) fontHeight = 24;
            if (fontWidth <= 0) fontWidth = fontHeight;

            int left = _memory.ReadInt32OrDefault(glyphPtr + GLYPH_OFFSET_SCREEN_X);
            int top = _memory.ReadInt32OrDefault(glyphPtr + GLYPH_OFFSET_SCREEN_Y);

            double targetWidth = fontWidth >= 6 ? (fontWidth / 2 - 1) * 2.0 : fontWidth;
            double scaleX = Math.Clamp(targetWidth / fontHeight, 0.5, 1.5);

            if (!_loggedSample)
            {
                _loggedSample = true;
                Debug.WriteLine(
                    $"[Aozora] res={logicalW}x{logicalH} dlg=({dlgX},{dlgY}) " +
                    $"w={fontWidth} h={fontHeight} sp={spacing} scaleX={scaleX:0.00} " +
                    $"pos=({left},{top}) ch='{chStr}'");
            }

            bool isRuby = rubyHeight > 0 && fontHeight <= rubyHeight;

            ArgbColor color = new(255, 255, 255, 255);
            if (_memory.ReadBytes(glyphPtr + GLYPH_OFFSET_COLOR, colorBuf, 4, out _))
            {
                byte b = colorBuf[0];
                byte g = colorBuf[1];
                byte r = colorBuf[2];
                color = (r == 0 && g == 0 && b == 0)
                    ? new ArgbColor(255, 255, 255, 255)
                    : new ArgbColor(255, r, g, b);
            }

            glyphs.Add(new RenderedGlyph(left, top, fontHeight, color, HasShadow: true, chStr, isRuby, scaleX));

            if (!isRuby)
            {
                if (lastTop != int.MinValue && Math.Abs(top - lastTop) > Math.Max(10, fontHeight / 2))
                    bodySb.AppendLine();
                bodySb.Append(chStr);
                lastTop = top;
            }
        }

        if (glyphs.Count == 0)
            return OverlayFrame.Hidden(logicalW, logicalH);

        return new OverlayFrame(true, logicalW, logicalH, string.Empty, bodySb.ToString(), glyphs);
    }

    public void Detach()
    {
        SetInputBlocked(false);
        _mouseOrigBytes = null;
        _patches?.Dispose();
        _patches = null;
        _memory = null;
        _loggedSample = false;
    }

    public void Dispose() => Detach();
}