using System.Text;
using VnTextRenderer.Core;

namespace VnTextRenderer.Adapter.Dc3;

public sealed class Dc3Adapter : IGameAdapter
{
    // 来自 FUN_00418640 (0x3ff+1, 0x23f+1) 和 FUN_00422730 (0x400, 0x240)
    private const int LogicalWidth = 1024;
    private const int LogicalHeight = 576;

    // 场景根基址 (由 FUN_004016e0 / FUN_00401780 / FUN_00402820 / FUN_004023e0 交叉验证)
    private const uint ADDR_SCENE_BASE = 0x0048C820;
    private const uint OFFSET_SCENE_MODE = 0x442BC;       // 1/3/6/7 不画正文层; 5 只画 DAT_00b90a30; 10/11 画 layer 14
    private const uint OFFSET_LAYER0_ACTIVE = 0x442C4;    // > 0 才画 layer 0
    private const uint OFFSET_LAYER8_ACTIVE = 0x44334;    // != 0 才画 layer 8
    private const uint OFFSET_LAYER10_ACTIVE = 0x44338;   // != 0 才画 layer 10
    private const uint OFFSET_LAYER13_ACTIVE = 0x44358;   // DAT_004d0b78: != 0 且无隐藏UI 时画 layer 13 (对话框)
    private const uint ADDR_MODE5_LAYER = 0x00B90A30;     // sceneMode == 5 时绘制的图层索引

    // 图层与渲染对象表
    private const uint ADDR_LAYER_BASE = ADDR_SCENE_BASE + 0x80; // 0x0048C8A0
    private const uint LAYER_STRIDE = 0x58;
    private const int MAX_LAYERS = 15; // FUN_00422730 绘制范围 0..14

    private const uint ADDR_OBJ_BASE = ADDR_SCENE_BASE + 0x600;  // 0x0048CE20
    private const uint OBJ_STRIDE = 0x4C;

    // 静态文字通道池 (FUN_004016e0清零长度 0x36268 / 0x1154 = 50 个通道)
    private const uint ADDR_CHANNEL_POOL_BASE = 0x00498F18;
    private const uint OFFSET_CHANNEL_STRIDE = 0x1154;
    private const uint OFFSET_CHAR_COUNT = 0x04;   // 0x00498F1C
    private const uint OFFSET_CHAR_ARRAY = 0x1A4;  // 0x004990BC
    private const int MAX_CHANNELS = 50;
    private const int MAX_CHARS_PER_CHANNEL = 199; // FUN_00401f50 限制 iVar2 < 199

    private const uint ADDR_HIDE_UI_FLAG = 0x00BD18D8; // != 0 表示隐藏 UI
    private const uint ADDR_PALETTE = 0x00482700;      // (G, R, B, 0)

    // FUN_00402270 内调用 FUN_00413e30 的两处补丁点
    private const uint ADDR_PATCH_SHADOW = 0x0040238C;
    private const uint ADDR_PATCH_BODY = 0x004023AE;
    private static readonly byte[] ExpectedShadowCall = [0xE8, 0x9F, 0x1A, 0x01, 0x00];
    private static readonly byte[] ExpectedBodyCall = [0xE8, 0x7D, 0x1A, 0x01, 0x00];
    private static readonly byte[] Nop5 = [0x90, 0x90, 0x90, 0x90, 0x90];

    private static readonly Encoding Sjis;

    private ProcessMemory? _memory;
    private PatchManager? _patches;
    private bool _suppressOriginal = true;

    public string Id => "dc3";
    public string DisplayName => "D.C. III R";
    public string WindowClassName => "DC3RX_WIN_Class";

    static Dc3Adapter()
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

        byte[] shadowBuf = new byte[5];
        byte[] bodyBuf = new byte[5];

        if (!_memory.ReadBytes(ADDR_PATCH_SHADOW, shadowBuf, 5, out _) ||
            !_memory.ReadBytes(ADDR_PATCH_BODY, bodyBuf, 5, out _))
        {
            error = "读取补丁点内存失败";
            return false;
        }

        if (!shadowBuf.SequenceEqual(ExpectedShadowCall) || !bodyBuf.SequenceEqual(ExpectedBodyCall))
        {
            error = "补丁点机器码不匹配";
            return false;
        }

        if (!_patches.ApplyPatch(ADDR_PATCH_SHADOW, Nop5) ||
            !_patches.ApplyPatch(ADDR_PATCH_BODY, Nop5))
        {
            error = "写入 NOP 补丁失败";
            _patches.RestoreAll();
            return false;
        }

        return true;
    }

    public OverlayFrame? ReadFrame()
    {
        if (_memory == null || !_memory.IsOpen) return null;

        int hideFlag = _memory.ReadInt32OrDefault(ADDR_HIDE_UI_FLAG);
        if (hideFlag != 0)
            return OverlayFrame.Hidden(LogicalWidth, LogicalHeight);

        int sceneMode = _memory.ReadInt32OrDefault(ADDR_SCENE_BASE + OFFSET_SCENE_MODE);
        if (sceneMode is 1 or 3 or 6 or 7)
            return OverlayFrame.Hidden(LogicalWidth, LogicalHeight);

        // 读取调色板 (FUN_004130c0 / FUN_00413c00: +0=G, +1=R, +2=B)
        byte[] paletteBuf = new byte[64 * 4];
        _memory.ReadBytes(ADDR_PALETTE, paletteBuf, paletteBuf.Length, out _);

        var allGlyphs = new List<RenderedGlyph>();
        var bodySb = new StringBuilder();
        var seenChannels = new HashSet<int>();
        int lastTop = int.MinValue;

        if (sceneMode == 5)
        {
            int mode5Layer = _memory.ReadInt32OrDefault(ADDR_MODE5_LAYER);
            ReadLayer(mode5Layer, paletteBuf, seenChannels, allGlyphs, bodySb, ref lastTop);
        }
        else
        {
            if (_memory.ReadInt32OrDefault(ADDR_SCENE_BASE + OFFSET_LAYER0_ACTIVE) > 0)
                ReadLayer(0, paletteBuf, seenChannels, allGlyphs, bodySb, ref lastTop);

            ReadLayer(1, paletteBuf, seenChannels, allGlyphs, bodySb, ref lastTop);
            if (sceneMode == 10)
                ReadLayer(14, paletteBuf, seenChannels, allGlyphs, bodySb, ref lastTop);

            ReadLayer(2, paletteBuf, seenChannels, allGlyphs, bodySb, ref lastTop);
            for (int l = 3; l <= 6; l++)
                ReadLayer(l, paletteBuf, seenChannels, allGlyphs, bodySb, ref lastTop);

            if (sceneMode == 11)
                ReadLayer(14, paletteBuf, seenChannels, allGlyphs, bodySb, ref lastTop);

            ReadLayer(7, paletteBuf, seenChannels, allGlyphs, bodySb, ref lastTop);
            if (_memory.ReadInt32OrDefault(ADDR_SCENE_BASE + OFFSET_LAYER8_ACTIVE) != 0)
                ReadLayer(8, paletteBuf, seenChannels, allGlyphs, bodySb, ref lastTop);

            ReadLayer(9, paletteBuf, seenChannels, allGlyphs, bodySb, ref lastTop);
            if (_memory.ReadInt32OrDefault(ADDR_SCENE_BASE + OFFSET_LAYER10_ACTIVE) != 0)
                ReadLayer(10, paletteBuf, seenChannels, allGlyphs, bodySb, ref lastTop);

            ReadLayer(11, paletteBuf, seenChannels, allGlyphs, bodySb, ref lastTop);
            ReadLayer(12, paletteBuf, seenChannels, allGlyphs, bodySb, ref lastTop);

            if (_memory.ReadInt32OrDefault(ADDR_SCENE_BASE + OFFSET_LAYER13_ACTIVE) != 0)
                ReadLayer(13, paletteBuf, seenChannels, allGlyphs, bodySb, ref lastTop);
        }

        if (allGlyphs.Count == 0)
            return OverlayFrame.Hidden(LogicalWidth, LogicalHeight);

        return new OverlayFrame(true, LogicalWidth, LogicalHeight, string.Empty, bodySb.ToString(), allGlyphs);
    }

    private void ReadLayer(
        int layerIdx,
        byte[] paletteBuf,
        HashSet<int> seenChannels,
        List<RenderedGlyph> allGlyphs,
        StringBuilder bodySb,
        ref int lastTop)
    {
        if (_memory == null || layerIdx < 0 || layerIdx >= MAX_LAYERS) return;

        uint layerAddr = ADDR_LAYER_BASE + (uint)layerIdx * LAYER_STRIDE;

        // FUN_00402820: layer + 0x0C (scene + layer*0x58 + 0x8C) == 0 才可见
        if (_memory.ReadInt32OrDefault(layerAddr + 0x0C) != 0) return;

        int startObj = _memory.ReadInt32OrDefault(layerAddr + 0x00);
        int endObj = _memory.ReadInt32OrDefault(layerAddr + 0x04);
        if (startObj < 0 || endObj <= startObj || endObj - startObj > 256) return;

        // FUN_004023e0: param_2 = layer + 0x0C, offsetX = *(param_2 + 0x30), offsetY = *(param_2 + 0x34)
        int offsetX = _memory.ReadInt32OrDefault(layerAddr + 0x3C);
        int offsetY = _memory.ReadInt32OrDefault(layerAddr + 0x40);

        for (int objIdx = startObj; objIdx < endObj; objIdx++)
        {
            uint objAddr = ADDR_OBJ_BASE + (uint)objIdx * OBJ_STRIDE;

            // *piVar2 == 0 才绘制
            if (_memory.ReadInt32OrDefault(objAddr + 0x00) != 0) continue;

            // param_1[2] == 4 表示文字通道
            int objType = _memory.ReadInt32OrDefault(objAddr + 0x08);
            if (objType != 4) continue;

            int ch = _memory.ReadInt32OrDefault(objAddr + 0x0C);
            if (ch < 0 || ch >= MAX_CHANNELS || !seenChannels.Add(ch)) continue;

            ReadChannel(ch, offsetX, offsetY, paletteBuf, allGlyphs, bodySb, ref lastTop);
        }
    }

    private void ReadChannel(
        int ch,
        int offsetX,
        int offsetY,
        byte[] paletteBuf,
        List<RenderedGlyph> allGlyphs,
        StringBuilder bodySb,
        ref int lastTop)
    {
        if (_memory == null) return;

        uint channelBase = ADDR_CHANNEL_POOL_BASE + (uint)ch * OFFSET_CHANNEL_STRIDE;
        int charCount = _memory.ReadInt32OrDefault(channelBase + OFFSET_CHAR_COUNT);
        if (charCount <= 0) return;
        if (charCount > MAX_CHARS_PER_CHANNEL) charCount = MAX_CHARS_PER_CHANNEL;

        const int structSize = 0x14;
        byte[] rawArray = new byte[charCount * structSize];
        if (!_memory.ReadBytes(channelBase + OFFSET_CHAR_ARRAY, rawArray, rawArray.Length, out int bytesRead) ||
            bytesRead < structSize)
        {
            return;
        }

        int actualCount = bytesRead / structSize;
        for (int i = 0; i < actualCount; i++)
        {
            int offset = i * structSize;

            byte b0 = rawArray[offset + 0x10];
            // FUN_00402270: 遇到 '\0' 直接结束当前通道
            if (b0 == 0) break;

            int flagsInt = BitConverter.ToInt32(rawArray, offset + 0x0C);
            if (flagsInt == -1) continue;

            // 0x7F 是点击翻页等待光标
            if (b0 == 0x7F) continue;

            // FUN_00402270: *(char *)(piVar3 + 0x13) == '\0' 才绘制
            if (rawArray[offset + 0x13] != 0) continue;

            byte b1 = rawArray[offset + 0x11];
            int left = BitConverter.ToInt32(rawArray, offset + 0x00) + offsetX;
            int top = BitConverter.ToInt32(rawArray, offset + 0x04) + offsetY;
            int fontSize = Math.Abs(BitConverter.ToInt32(rawArray, offset + 0x08));
            if (fontSize == 0) fontSize = 0x16; // 引擎默认正文字号 22

            int charBytesLen = (b1 == 0) ? 1 : 2;
            bool isRuby = fontSize <= 16;

            string chStr = (isRuby && b0 == 0x81 && (b1 == 0x9C || b1 == 0x45))
                ? "・"
                : Sjis.GetString(rawArray, offset + 0x10, charBytesLen);

            // (G, R, B, 0)
            int colorIdx = flagsInt & 0x3F;
            byte g = paletteBuf[colorIdx * 4 + 0];
            byte r = paletteBuf[colorIdx * 4 + 1];
            byte b = paletteBuf[colorIdx * 4 + 2];

            var color = (r == 0 && g == 0 && b == 0)
                ? new ArgbColor(255, 255, 255, 255)
                : new ArgbColor(255, r, g, b);

            bool hasShadow = (flagsInt & 0x80) != 0;
            allGlyphs.Add(new RenderedGlyph(left, top, fontSize, color, hasShadow, chStr, isRuby));

            if (!isRuby)
            {
                if (lastTop != int.MinValue && Math.Abs(top - lastTop) > 12)
                    bodySb.AppendLine();
                bodySb.Append(chStr);
                lastTop = top;
            }
        }
    }

    public void Detach()
    {
        _patches?.Dispose();
        _patches = null;
        _memory = null;
    }

    public void Dispose() => Detach();
}