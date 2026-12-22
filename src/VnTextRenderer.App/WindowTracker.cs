using System.Windows;
using System.Windows.Interop;

namespace VnTextRenderer.App;

public readonly record struct WindowBounds(int Left, int Top, int Width, int Height, bool IsTopMost, bool IsVisible);

public sealed class WindowTracker : IDisposable
{
    private const string MagpieWindowClass = "Window_Magpie_967EB565-6F73-4E94-AE53-00CC42592A22";

    private readonly IntPtr _overlayHwnd;
    private readonly List<IntPtr> _hooks = new();
    private NativeMethods.WinEventDelegate? _hookDelegate;

    private IntPtr _targetHwnd;
    private IntPtr _knownMagpieHwnd;
    private bool _magpieLostFocus;
    private bool _isTopMost;
    private IntPtr _lastOwner = IntPtr.Zero;

    private int _lastLeft = int.MinValue;
    private int _lastTop = int.MinValue;
    private int _lastWidth = -1;
    private int _lastHeight = -1;

    public WindowTracker(IntPtr overlayHwnd)
    {
        _overlayHwnd = overlayHwnd;
        InstallHooks();
    }

    public void Track(IntPtr targetHwnd)
    {
        _targetHwnd = targetHwnd;
        _knownMagpieHwnd = IntPtr.Zero;
        _magpieLostFocus = false;
        ResetCache();
    }

    public void Stop()
    {
        _targetHwnd = IntPtr.Zero;
        _knownMagpieHwnd = IntPtr.Zero;
        SetTopMost(false);
        SetOwner(IntPtr.Zero);
    }

    public void NotifyMagpieScalingChanged(int evt, IntPtr lParam)
    {
        if (evt == 0)
        {
            if (lParam == IntPtr.Zero)
            {
                _knownMagpieHwnd = IntPtr.Zero;
                _magpieLostFocus = false;
            }
            else
            {
                _magpieLostFocus = true;
            }
        }
        else if (evt == 1)
        {
            _knownMagpieHwnd = lParam;
            _magpieLostFocus = false;
        }
    }

    public WindowBounds ComputeBounds()
    {
        if (_targetHwnd == IntPtr.Zero || !NativeMethods.IsWindow(_targetHwnd))
        {
            return new WindowBounds(0, 0, 0, 0, false, false);
        }

        IntPtr magpieHwnd = _knownMagpieHwnd;
        if (magpieHwnd == IntPtr.Zero || !NativeMethods.IsWindow(magpieHwnd))
        {
            magpieHwnd = NativeMethods.FindWindow(MagpieWindowClass, null);
        }

        bool isMagpie = magpieHwnd != IntPtr.Zero
            && NativeMethods.IsWindow(magpieHwnd)
            && NativeMethods.IsWindowVisible(magpieHwnd)
            && !NativeMethods.IsIconic(magpieHwnd)
            && NativeMethods.GetProp(magpieHwnd, "Magpie.SrcHWND") == _targetHwnd;

        if (isMagpie)
        {
            _knownMagpieHwnd = magpieHwnd;
            IntPtr fg = NativeMethods.GetForegroundWindow();
            bool focused = !_magpieLostFocus && (fg == magpieHwnd || fg == _targetHwnd || fg == _overlayHwnd);
            if (!focused)
            {
                return new WindowBounds(0, 0, 0, 0, false, false);
            }

            int srcL = NativeMethods.GetProp(magpieHwnd, "Magpie.SrcLeft").ToInt32();
            int srcT = NativeMethods.GetProp(magpieHwnd, "Magpie.SrcTop").ToInt32();
            int srcR = NativeMethods.GetProp(magpieHwnd, "Magpie.SrcRight").ToInt32();
            int srcB = NativeMethods.GetProp(magpieHwnd, "Magpie.SrcBottom").ToInt32();
            int dstL = NativeMethods.GetProp(magpieHwnd, "Magpie.DestLeft").ToInt32();
            int dstT = NativeMethods.GetProp(magpieHwnd, "Magpie.DestTop").ToInt32();
            int dstR = NativeMethods.GetProp(magpieHwnd, "Magpie.DestRight").ToInt32();
            int dstB = NativeMethods.GetProp(magpieHwnd, "Magpie.DestBottom").ToInt32();

            int srcW = srcR - srcL;
            int srcH = srcB - srcT;
            int dstW = dstR - dstL;
            int dstH = dstB - dstT;

            if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0)
            {
                return new WindowBounds(0, 0, 0, 0, false, false);
            }

            int pxL = dstL;
            int pxT = dstT;
            int pxW = dstW;
            int pxH = dstH;

            if (NativeMethods.GetClientRect(_targetHwnd, out var cr) && cr.Right > cr.Left && cr.Bottom > cr.Top)
            {
                var pt = new NativeMethods.POINT { X = 0, Y = 0 };
                NativeMethods.ClientToScreen(_targetHwnd, ref pt);

                double sx = (double)dstW / srcW;
                double sy = (double)dstH / srcH;
                pxL = (int)Math.Round(dstL + (pt.X - srcL) * sx);
                pxT = (int)Math.Round(dstT + (pt.Y - srcT) * sy);
                pxW = (int)Math.Round((cr.Right - cr.Left) * sx);
                pxH = (int)Math.Round((cr.Bottom - cr.Top) * sy);
            }

            return new WindowBounds(pxL, pxT, pxW, pxH, true, pxW > 0 && pxH > 0);
        }

        // 普通窗口模式
        _knownMagpieHwnd = IntPtr.Zero;
        _magpieLostFocus = false;

        if (!NativeMethods.IsWindowVisible(_targetHwnd) || NativeMethods.IsIconic(_targetHwnd))
            return new WindowBounds(0, 0, 0, 0, false, false);

        if (!NativeMethods.GetClientRect(_targetHwnd, out var r))
            return new WindowBounds(0, 0, 0, 0, false, false);

        var tl = new NativeMethods.POINT { X = r.Left, Y = r.Top };
        var br = new NativeMethods.POINT { X = r.Right, Y = r.Bottom };
        NativeMethods.ClientToScreen(_targetHwnd, ref tl);
        NativeMethods.ClientToScreen(_targetHwnd, ref br);

        int w = br.X - tl.X;
        int h = br.Y - tl.Y;
        if (w <= 0 || h <= 0)
            return new WindowBounds(0, 0, 0, 0, false, false);

        return new WindowBounds(tl.X, tl.Y, w, h, false, true);
        
    }

    public void ApplyPlacement(WindowBounds b, bool forceZOrder = false)
    {
        if (!b.IsVisible)
        {
            SetTopMost(false);
            return;
        }

        IntPtr desiredOwner = b.IsTopMost ? IntPtr.Zero : _targetHwnd;
        bool ownerChanged = _lastOwner != desiredOwner;
        SetOwner(desiredOwner);

        bool posChanged = b.Left != _lastLeft || b.Top != _lastTop || b.Width != _lastWidth || b.Height != _lastHeight;
        bool zChanged = _isTopMost != b.IsTopMost || ownerChanged || forceZOrder;

        if (!posChanged && !zChanged) return;

        // 首次显示/owner变化时不要带 SWP_NOZORDER，确保 overlay 位于游戏窗口正上方
        uint flags = NativeMethods.SWP_NOACTIVATE | (zChanged ? 0u : NativeMethods.SWP_NOZORDER);
        IntPtr after = b.IsTopMost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_TOP;

        NativeMethods.SetWindowPos(_overlayHwnd, after, b.Left, b.Top, b.Width, b.Height, flags);

        _lastLeft = b.Left;
        _lastTop = b.Top;
        _lastWidth = b.Width;
        _lastHeight = b.Height;
        _isTopMost = b.IsTopMost;
    }
    private void SetOwner(IntPtr owner)
    {
        if (_lastOwner == owner) return;
        NativeMethods.SetWindowLong(_overlayHwnd, NativeMethods.GWLP_HWNDPARENT, owner);
        _lastOwner = owner;
    }

    private void SetTopMost(bool topMost)
    {
        if (_isTopMost == topMost) return;
        NativeMethods.SetWindowPos(_overlayHwnd, topMost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_NOTOPMOST,
            0, 0, 0, 0, NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        _isTopMost = topMost;
    }

    public void ResetCache()
    {
        _lastLeft = int.MinValue;
        _lastTop = int.MinValue;
        _lastWidth = -1;
        _lastHeight = -1;
    }

    private void InstallHooks()
    {
        _hookDelegate = (_, evt, hwnd, idObj, _, _, _) =>
        {
            if (evt == NativeMethods.EVENT_SYSTEM_FOREGROUND || idObj == NativeMethods.OBJID_WINDOW)
            {
                if (hwnd == _targetHwnd || (_knownMagpieHwnd != IntPtr.Zero && hwnd == _knownMagpieHwnd))
                {
                    ApplyPlacement(ComputeBounds());
                }
            }
        };

        uint flags = NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS;
        _hooks.Add(NativeMethods.SetWinEventHook(NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _hookDelegate, 0, 0, flags));
        _hooks.Add(NativeMethods.SetWinEventHook(NativeMethods.EVENT_SYSTEM_MINIMIZESTART, NativeMethods.EVENT_SYSTEM_MINIMIZEEND, IntPtr.Zero, _hookDelegate, 0, 0, flags));
        _hooks.Add(NativeMethods.SetWinEventHook(NativeMethods.EVENT_OBJECT_LOCATIONCHANGE, NativeMethods.EVENT_OBJECT_LOCATIONCHANGE, IntPtr.Zero, _hookDelegate, 0, 0, flags));
    }

    public void Dispose()
    {
        foreach (var h in _hooks)
        {
            if (h != IntPtr.Zero) NativeMethods.UnhookWinEvent(h);
        }
        _hooks.Clear();
        _hookDelegate = null;
    }
}