using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using VnTextRenderer.Core;

namespace VnTextRenderer.App;

public partial class OverlayWindow : Window
{
    private IGameAdapter? _adapter;
    private ProcessMemory? _memory;
    private IntPtr _gameHwnd;
    private RenderSettings _settings = new();

    private IntPtr _myHwnd;
    private uint _wmMagpieScalingChanged;
    private WindowTracker? _tracker;
    private readonly TextSelectionManager _selection = new();

    private int _logicalWidth = 800;
    private int _logicalHeight = 600;
    private string _lastLineHeadSig = string.Empty;
    private string _lastFrameSig = string.Empty;
    private OverlayFrame? _lastFrame;

    private Point _mouseDownPos;
    private bool _isDragging;
    private bool _movedDuringDrag;
    private bool _inputBlocked;

    public bool IsAttached => _adapter != null && _memory != null && _gameHwnd != IntPtr.Zero && NativeMethods.IsWindow(_gameHwnd);
    public string? AttachedAdapterId => _adapter?.Id;
    public event Action? DetachedByGameExit;

    public OverlayWindow()
    {
        InitializeComponent();
        Closing += (_, _) =>
        {
            CompositionTarget.Rendering -= OnFrameRendering;
            _tracker?.Dispose();
            Detach();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _myHwnd = new WindowInteropHelper(this).Handle;
        int exStyle = NativeMethods.GetWindowLong(_myHwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLong(_myHwnd, NativeMethods.GWL_EXSTYLE, (IntPtr)(exStyle | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW));

        _wmMagpieScalingChanged = NativeMethods.RegisterWindowMessage("MagpieScalingChanged");
        NativeMethods.ChangeWindowMessageFilterEx(_myHwnd, _wmMagpieScalingChanged, NativeMethods.MSGFLT_ADD, IntPtr.Zero);
        HwndSource.FromHwnd(_myHwnd)?.AddHook(WndProc);

        _tracker = new WindowTracker(_myHwnd);
        CompositionTarget.Rendering += OnFrameRendering;
    }

    public void Attach(IGameAdapter adapter, ProcessMemory memory, IntPtr gameHwnd, RenderSettings settings)
    {
        Detach();
        _adapter = adapter;
        _memory = memory;
        _gameHwnd = gameHwnd;
        _settings = settings.Clone();

        if (_myHwnd == IntPtr.Zero)
        {
            _myHwnd = new WindowInteropHelper(this).EnsureHandle();
        }

        _tracker?.Track(_gameHwnd);
        _lastFrameSig = string.Empty;
        _lastLineHeadSig = string.Empty;
        UpdatePlacement();
    }

    public void UpdateSettings(RenderSettings settings)
    {
        _settings = settings.Clone();
        _adapter?.ApplySettings(_settings);

        if (!_settings.EnableTextSelection)
        {
            CancelDragAndUnblock();
            _selection.Clear(SelectionCanvas);
            HitBox.Visibility = Visibility.Collapsed;
        }

        if (_lastFrame != null && _lastFrame.ShouldShow)
        {
            Redraw(_lastFrame, preserveSelection: _settings.EnableTextSelection && (_selection.HasSelection || _isDragging));
        }
    }

    public void Detach()
    {
        CancelDragAndUnblock();

        _adapter?.Detach();
        _memory?.Dispose();
        _tracker?.Stop();

        _adapter = null;
        _memory = null;
        _gameHwnd = IntPtr.Zero;
        _lastFrame = null;

        ClearCanvas();
        Hide();
    }

    private void SetInputBlocked(bool blocked)
    {
        if (_inputBlocked == blocked) return;
        _inputBlocked = blocked;
        _adapter?.SetInputBlocked(blocked);
    }

    private void CancelDragAndUnblock()
    {
        if (_isDragging)
        {
            _isDragging = false;
            HitBox.ReleaseMouseCapture();
        }
        SetInputBlocked(false);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_MOUSEACTIVATE)
        {
            handled = true;
            return (IntPtr)NativeMethods.MA_NOACTIVATE;
        }

        if (_wmMagpieScalingChanged != 0 && msg == (int)_wmMagpieScalingChanged)
        {
            _tracker?.NotifyMagpieScalingChanged(wParam.ToInt32(), lParam);
            UpdatePlacement();
        }

        return IntPtr.Zero;
    }

    private void OnFrameRendering(object? sender, EventArgs e)
    {
        if (!IsAttached) return;

        if (!NativeMethods.IsWindow(_gameHwnd) || !_memory!.IsAlive)
        {
            Detach();
            DetachedByGameExit?.Invoke();
            return;
        }

        UpdatePlacement();
        if (Visibility != Visibility.Visible) return;

        OverlayFrame? frame = _adapter!.ReadFrame();
        if (frame == null || !frame.ShouldShow || frame.Glyphs.Count == 0)
        {
            if (_lastFrameSig != "HIDDEN")
            {
                ClearCanvas();
                _lastFrame = null;
                _lastFrameSig = "HIDDEN";
            }
            return;
        }

        var first = frame.Glyphs[0];
        var last = frame.Glyphs[^1];
        string headSig = $"{first.Left}|{first.Top}|{first.Text}";
        string frameSig = $"{headSig}|{frame.Glyphs.Count}|{last.Left}|{last.Top}|{frame.DialogueText.Length}";

        if (frameSig == _lastFrameSig) return;

        bool isNewLine = headSig != _lastLineHeadSig;
        if (isNewLine)
        {
            _selection.Clear(SelectionCanvas);
            _lastLineHeadSig = headSig;
        }

        _lastFrameSig = frameSig;
        _lastFrame = frame;
        Redraw(frame, preserveSelection: !isNewLine && (_isDragging || _selection.HasSelection));
    }

    private void UpdatePlacement()
    {
        if (_tracker == null) return;
        var b = _tracker.ComputeBounds();
        if (b.IsVisible)
        {
            bool wasHidden = Visibility != Visibility.Visible;
            if (wasHidden) Show();

            _tracker.ApplyPlacement(b, forceZOrder: wasHidden);

            uint dpi = NativeMethods.GetDpiForWindow(_myHwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            double wDip = b.Width / scale;
            double hDip = b.Height / scale;
            if (Math.Abs(Width - wDip) > 0.5) Width = wDip;
            if (Math.Abs(Height - hDip) > 0.5) Height = hDip;
        }
        else
        {
            if (Visibility == Visibility.Visible)
            {
                CancelDragAndUnblock();
                Hide();
                _tracker.ResetCache();
            }
        }
    }

    private void SetCanvasSize(int w, int h)
    {
        if (w <= 0 || h <= 0 || (_logicalWidth == w && _logicalHeight == h)) return;
        _logicalWidth = w;
        _logicalHeight = h;
        RootGrid.Width = w; RootGrid.Height = h;
        BackdropCanvas.Width = w; BackdropCanvas.Height = h;
        SelectionCanvas.Width = w; SelectionCanvas.Height = h;
        RenderCanvas.Width = w; RenderCanvas.Height = h;
        HitCanvas.Width = w; HitCanvas.Height = h;
    }

    private void Redraw(OverlayFrame frame, bool preserveSelection)
    {
        SetCanvasSize(frame.LogicalWidth, frame.LogicalHeight);
        BackdropCanvas.Children.Clear();
        RenderCanvas.Children.Clear();

        if (!preserveSelection)
        {
            _selection.UpdateGlyphs(frame.Glyphs);
        }

        var font = new FontFamily(string.IsNullOrWhiteSpace(_settings.FontFamily) ? "MS Gothic" : _settings.FontFamily);
        var weight = _settings.FontWeightName switch
        {
            "Medium" => FontWeights.Medium,
            "SemiBold" => FontWeights.SemiBold,
            "Bold" => FontWeights.Bold,
            _ => FontWeights.Normal
        };
        var fmt = string.Equals(_settings.FormattingMode, "Display", StringComparison.OrdinalIgnoreCase)
            ? TextFormattingMode.Display
            : TextFormattingMode.Ideal;
        Brush? overrideBrush = _settings.OverrideTextColor
            ? new SolidColorBrush(ParseColor(_settings.TextColorHex, Colors.White))
            : null;

        Effect? shadow = _settings.EnableShadow ? new DropShadowEffect
        {
            Color = ParseColor(_settings.ShadowColorHex, Colors.Black),
            Direction = 315,
            ShadowDepth = _settings.ShadowDepth,
            BlurRadius = _settings.ShadowBlur,
            Opacity = Math.Clamp(_settings.ShadowOpacity, 0, 1)
        } : null;

        double minL = double.MaxValue, minT = double.MaxValue, maxR = double.MinValue, maxB = double.MinValue;

        foreach (var g in frame.Glyphs)
        {
            if (g.IsRuby && !_settings.ShowRuby) continue;

            double s = Math.Max(4, g.FontSize * Math.Clamp(_settings.FontSizeScale, 0.5, 2.0));
            double x = g.Left + _settings.OffsetX;
            double y = g.Top + _settings.OffsetY;

            var tb = new TextBlock
            {
                Text = g.Text,
                FontFamily = font,
                FontWeight = weight,
                FontSize = s,
                Foreground = overrideBrush ?? new SolidColorBrush(Color.FromArgb(g.Color.A, g.Color.R, g.Color.G, g.Color.B)),
                IsHitTestVisible = false,
                Effect = (g.HasShadow && shadow != null) ? shadow : null
            };
            TextOptions.SetTextFormattingMode(tb, fmt);

            if (Math.Abs(g.ScaleX - 1.0) > 0.01)
            {
                tb.RenderTransform = new ScaleTransform(g.ScaleX, 1.0);
            }

            Canvas.SetLeft(tb, x);
            Canvas.SetTop(tb, y);
            RenderCanvas.Children.Add(tb);

            if (!g.IsRuby)
            {
                double w = s * Math.Clamp(g.ScaleX, 0.5, 1.5);
                if (x < minL) minL = x;
                if (y < minT) minT = y;
                if (x + w > maxR) maxR = x + w;
                if (y + s > maxB) maxB = y + s;
            }
        }

        if (minL < maxR)
        {
            double bx = Math.Max(0, minL - 16), by = Math.Max(0, minT - 12);
            double bw = Math.Min(_logicalWidth - bx, maxR - minL + 32), bh = Math.Min(_logicalHeight - by, maxB - minT + 24);

            if (_settings.BackgroundBoxOpacity > 0.005)
            {
                var bg = new Rectangle
                {
                    Width = bw, Height = bh, RadiusX = 6, RadiusY = 6,
                    Fill = new SolidColorBrush(Color.FromArgb((byte)(Math.Clamp(_settings.BackgroundBoxOpacity, 0, 1) * 255), 10, 10, 14))
                };
                Canvas.SetLeft(bg, bx); Canvas.SetTop(bg, by);
                BackdropCanvas.Children.Add(bg);
            }

            if (_settings.EnableTextSelection)
            {
                if (!_isDragging)
                {
                    Canvas.SetLeft(HitBox, bx); Canvas.SetTop(HitBox, by);
                    HitBox.Width = Math.Max(0, bw); HitBox.Height = Math.Max(0, bh);
                    HitBox.Visibility = Visibility.Visible;
                }
            }
            else if (!_isDragging)
            {
                HitBox.Visibility = Visibility.Collapsed;
            }
        }
        else if (!_isDragging)
        {
            HitBox.Visibility = Visibility.Collapsed;
        }
    }

    private void HitBox_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_settings.EnableTextSelection) return;

        _mouseDownPos = e.GetPosition(RootGrid);
        _isDragging = true;
        _movedDuringDrag = false;
        HitBox.CaptureMouse();
        SetInputBlocked(true);
        e.Handled = true;
    }

    private void HitBox_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging || !_settings.EnableTextSelection) return;

        Point cur = e.GetPosition(RootGrid);
        if (_movedDuringDrag || (cur - _mouseDownPos).LengthSquared >= 4)
        {
            _movedDuringDrag = true;
            _selection.UpdateSelection(_mouseDownPos, cur, _settings, SelectionCanvas);
        }
    }

    private void HitBox_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;

        CancelDragAndUnblock();

        Point up = e.GetPosition(RootGrid);
        if (!_movedDuringDrag)
        {
            if (_selection.HasSelection && _settings.ClearSelectionOnLeftClick)
                _selection.Clear(SelectionCanvas);
            else
                ForwardClick(up, isRight: false);
        }
        else
        {
            _selection.UpdateSelection(_mouseDownPos, up, _settings, SelectionCanvas);
            if (_selection.HasSelection && _settings.AutoCopyOnDrag)
            {
                try { Clipboard.SetText(_selection.SelectedText); } catch { }
            }
        }
        e.Handled = true;
    }

    private void HitBox_LostMouseCapture(object sender, MouseEventArgs e) => CancelDragAndUnblock();
    private void HitBox_MouseRightButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void HitBox_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_settings.UseRightClickCopy && _selection.HasSelection && !string.IsNullOrEmpty(_selection.SelectedText))
        {
            try { Clipboard.SetText(_selection.SelectedText); } catch { }
            _selection.Clear(SelectionCanvas);
        }
        else
        {
            ForwardClick(e.GetPosition(RootGrid), isRight: true);
        }
        e.Handled = true;
    }

    private void ForwardClick(Point pos, bool isRight)
    {
        if (!IsAttached) return;
        int x = Math.Clamp((int)Math.Round(pos.X), 0, Math.Max(0, _logicalWidth - 1));
        int y = Math.Clamp((int)Math.Round(pos.Y), 0, Math.Max(0, _logicalHeight - 1));
        IntPtr lParam = (IntPtr)((y << 16) | (x & 0xFFFF));

        if (isRight)
        {
            NativeMethods.PostMessage(_gameHwnd, NativeMethods.WM_RBUTTONDOWN, (IntPtr)2, lParam);
            NativeMethods.PostMessage(_gameHwnd, NativeMethods.WM_RBUTTONUP, IntPtr.Zero, lParam);
        }
        else
        {
            NativeMethods.PostMessage(_gameHwnd, NativeMethods.WM_LBUTTONDOWN, (IntPtr)1, lParam);
            NativeMethods.PostMessage(_gameHwnd, NativeMethods.WM_LBUTTONUP, IntPtr.Zero, lParam);
        }
    }

    private void ClearCanvas()
    {
        CancelDragAndUnblock();
        BackdropCanvas.Children.Clear();
        RenderCanvas.Children.Clear();
        _selection.Clear(SelectionCanvas);
        HitBox.Visibility = Visibility.Collapsed;
        _lastLineHeadSig = string.Empty;
        _lastFrameSig = string.Empty;
    }

    private static Color ParseColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try { return (Color)ColorConverter.ConvertFromString(hex.Trim()); }
        catch { return fallback; }
    }
}