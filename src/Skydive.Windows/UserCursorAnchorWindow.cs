using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Skydive.Core;
using WpfPath = System.Windows.Shapes.Path;

namespace Skydive.Windows;

/// <summary>
/// Stationary, click-through, non-activating Contract 1 overlay pinning a crisp black-with-white-outline arrow
/// at the user's pre-takeover cursor anchor (<c>savedUserCursorPixel</c>) while Skydive temporarily borrows
/// the real OS pointer (aligned with macOS PR #91 <c>UserCursorAnchorPanel</c>).
/// Strictly 0 FPS idle (zero timers/animations) and exact <c>(0, 0)</c> tip alignment across mixed-DPI monitors.
/// </summary>
public sealed class UserCursorAnchorWindow : Window
{
    internal const double TipPadDip = 4.0;
    private const double WindowWidthDip = 36.0;
    private const double WindowHeightDip = 44.0;

    private bool _capturable = ScreenCaptureService.DefaultOverlayCapturable;
    private bool _hwndConfigured;
    private bool _isDisposed;
    private long _visibleEpoch;
    internal long VisibleEpoch => _visibleEpoch;

    public UserCursorAnchorWindow()
    {
        ShowActivated = false;
        ShowInTaskbar = false;
        Focusable = false;
        IsHitTestVisible = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Width = WindowWidthDip;
        Height = WindowHeightDip;

        var canvas = new Canvas
        {
            Width = WindowWidthDip,
            Height = WindowHeightDip,
            IsHitTestVisible = false,
            Background = Brushes.Transparent
        };

        // Standard crisp pointer arrow with local tip at (0, 0), offset by TipPadDip so stroke & subtle shadow never clip.
        var arrowGeometry = Geometry.Parse("M 0,0 L 0,19.5 L 4.8,15.3 L 8.2,22.4 L 11.2,21.0 L 7.8,13.9 L 14.2,13.7 Z");
        var arrow = new WpfPath
        {
            Data = arrowGeometry,
            IsHitTestVisible = false,
            Fill = new SolidColorBrush(Color.FromRgb(0x0B, 0x0F, 0x19)),
            Stroke = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)),
            StrokeThickness = 1.6,
            StrokeLineJoin = PenLineJoin.Round,
            Effect = new DropShadowEffect
            {
                Color = Color.FromRgb(0x02, 0x06, 0x17),
                Opacity = 0.28,
                BlurRadius = 3.0,
                ShadowDepth = 1.0,
                Direction = 270
            }
        };
        Canvas.SetLeft(arrow, TipPadDip);
        Canvas.SetTop(arrow, TipPadDip);
        canvas.Children.Add(arrow);

        Content = canvas;
    }

    public bool Capturable
    {
        get => _capturable;
        set => ApplyCaptureAffinity(value);
    }

    internal nint EnsureHandleForTesting() =>
        Dispatcher.CheckAccess() ? EnsureAnchorWindowReadyOnUi() : Dispatcher.Invoke(EnsureAnchorWindowReadyOnUi);

    public void ApplyCaptureAffinity(bool capturable)
    {
        _capturable = capturable;
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished || _isDisposed)
            return;

        void ApplyOnUi()
        {
            if (_isDisposed)
                return;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != nint.Zero)
                ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, capturable);
        }

        if (Dispatcher.CheckAccess())
            ApplyOnUi();
        else
            Dispatcher.Invoke(ApplyOnUi);
    }

    /// <summary>
    /// Computes exact physical top-left window coordinates so the local arrow tip at <c>(TipPadDip, TipPadDip)</c>
    /// lands with sub-pixel accuracy on <paramref name="pixel"/> under <paramref name="dpiScale"/>.
    /// </summary>
    public static (int PhysicalLeft, int PhysicalTop) ComputePhysicalTopLeft(DesktopPixel pixel, double dpiScale)
    {
        double scale = double.IsFinite(dpiScale) && dpiScale > 0.1 ? dpiScale : 1.0;
        int tipPhys = (int)Math.Round(TipPadDip * scale);
        return (pixel.X - tipPhys, pixel.Y - tipPhys);
    }

    public void PinAtPixel(DesktopPixel pixel, long epoch)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished || _isDisposed)
            return;

        void ShowOnUi()
        {
            if (_isDisposed)
                return;
            _visibleEpoch = epoch;
            nint hwnd = EnsureAnchorWindowReadyOnUi();
            PositionAtPhysicalPixelOnUi(hwnd, pixel);
            if (!IsVisible)
            {
                Show();
                // Re-position once after Show in case WPF cross-monitor DPI updated on initial realize.
                PositionAtPhysicalPixelOnUi(hwnd, pixel);
            }
        }

        if (Dispatcher.CheckAccess())
            ShowOnUi();
        else
            _ = Dispatcher.BeginInvoke(ShowOnUi);
    }

    public void HideAnchor(long? requiredEpoch = null)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished || _isDisposed)
            return;

        void HideOnUi()
        {
            if (_isDisposed)
                return;
            if (requiredEpoch is { } req && _visibleEpoch != req)
                return;
            if (IsVisible)
                Hide();
        }

        if (Dispatcher.CheckAccess())
            HideOnUi();
        else
            _ = Dispatcher.BeginInvoke(HideOnUi);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isDisposed = true;
        base.OnClosed(e);
    }

    private nint EnsureAnchorWindowReadyOnUi()
    {
        var helper = new WindowInteropHelper(this);
        nint hwnd = helper.Handle;
        if (hwnd == nint.Zero)
            hwnd = helper.EnsureHandle();

        if (!_hwndConfigured && hwnd != nint.Zero)
        {
            int exStyle = GetWindowLongW(hwnd, GWL_EXSTYLE);
            exStyle |= WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW;
            _ = SetWindowLongW(hwnd, GWL_EXSTYLE, exStyle);

            var source = HwndSource.FromHwnd(hwnd);
            source?.AddHook(WndProc);
            ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, _capturable);
            _hwndConfigured = true;
        }

        return hwnd;
    }

    private void PositionAtPhysicalPixelOnUi(nint hwnd, DesktopPixel pixel)
    {
        double targetScale = ResolveTargetMonitorDpiScale(pixel);
        var (physLeft, physTop) = ComputePhysicalTopLeft(pixel, targetScale);
        if (hwnd != nint.Zero)
        {
            _ = SetWindowPos(
                hwnd,
                HWND_TOPMOST,
                physLeft,
                physTop,
                0,
                0,
                SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }

        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is { } target)
        {
            var dipPt = target.TransformFromDevice.Transform(new Point(physLeft, physTop));
            Left = dipPt.X;
            Top = dipPt.Y;
        }
        else
        {
            Left = physLeft / targetScale;
            Top = physTop / targetScale;
        }
    }

    private static double ResolveTargetMonitorDpiScale(DesktopPixel pixel)
    {
        try
        {
            nint hmon = MonitorFromPoint(new POINT { X = pixel.X, Y = pixel.Y }, MONITOR_DEFAULTTONEAREST);
            if (hmon != nint.Zero && GetDpiForMonitor(hmon, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX >= 48)
                return dpiX / 96.0;
        }
        catch { }
        return 1.0;
    }

    private static nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_MOUSEACTIVATE)
        {
            handled = true;
            return new nint(MA_NOACTIVATE);
        }
        if (msg == WM_NCHITTEST)
        {
            handled = true;
            return new nint(HTTRANSPARENT);
        }
        return nint.Zero;
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int MA_NOACTIVATE = 3;
    private const int WM_NCHITTEST = 0x0084;
    private const int HTTRANSPARENT = -1;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private static readonly nint HWND_TOPMOST = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint hWnd, int nIndex);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int SetWindowLongW(nint hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll", ExactSpelling = true)]
    private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
