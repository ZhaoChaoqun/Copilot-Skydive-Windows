using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Skydive.Core;
using WpfPath = System.Windows.Shapes.Path;

namespace Skydive.Windows;

/// <summary>
/// Small, click-through, non-activating floating agent cursor with click-ripple feedback and configurable capture affinity.
/// </summary>
public sealed class AgentCursorWindow : Window
{
    private const double WindowDipSize = 72.0;
    private const double HotspotDip = 36.0;
    private static readonly TimeSpan AutoHideDelay = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan PulseDuration = TimeSpan.FromSeconds(0.35);

    private readonly Ellipse _rippleRing;
    private readonly ScaleTransform _rippleScale;
    private readonly ScaleTransform _pointerScale;
    private readonly DispatcherTimer _autoHideTimer;

    private bool _capturable = ScreenCaptureService.DefaultOverlayCapturable;
    private bool _hwndConfigured;
    private bool _isDisposed;
    private long _visibleEpoch;
    internal long VisibleEpoch => _visibleEpoch;

    public AgentCursorWindow()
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
        Width = WindowDipSize;
        Height = WindowDipSize;

        var canvas = new Canvas
        {
            Width = WindowDipSize,
            Height = WindowDipSize,
            IsHitTestVisible = false,
            Background = Brushes.Transparent
        };

        var halo = new Ellipse
        {
            Width = 28,
            Height = 28,
            IsHitTestVisible = false,
            Fill = new RadialGradientBrush
            {
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0x64, 0x38, 0xBD, 0xF8), 0.0),
                    new GradientStop(Color.FromArgb(0x20, 0x3B, 0x82, 0xF6), 0.55),
                    new GradientStop(Color.FromArgb(0x00, 0x3B, 0x82, 0xF6), 1.0)
                }
            }
        };
        Canvas.SetLeft(halo, HotspotDip - 14);
        Canvas.SetTop(halo, HotspotDip - 14);
        canvas.Children.Add(halo);

        _rippleScale = new ScaleTransform(0.25, 0.25);
        _rippleRing = new Ellipse
        {
            Width = 44,
            Height = 44,
            IsHitTestVisible = false,
            Stroke = new SolidColorBrush(Color.FromRgb(0x7D, 0xD3, 0xFC)),
            StrokeThickness = 2.4,
            Fill = new SolidColorBrush(Color.FromArgb(0x2A, 0x38, 0xBD, 0xF8)),
            Opacity = 0.0,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _rippleScale
        };
        Canvas.SetLeft(_rippleRing, HotspotDip - 22);
        Canvas.SetTop(_rippleRing, HotspotDip - 22);
        canvas.Children.Add(_rippleRing);

        _pointerScale = new ScaleTransform(1.0, 1.0, 0.0, 0.0);
        var pointerGeometry = Geometry.Parse("M 0,0 L 0,21.5 L 5.4,16.8 L 9.2,24.8 L 12.6,23.2 L 8.8,15.2 L 15.6,15.0 Z");
        var pointer = new WpfPath
        {
            Data = pointerGeometry,
            IsHitTestVisible = false,
            Fill = new LinearGradientBrush(
                Color.FromRgb(0x38, 0xBD, 0xF8),
                Color.FromRgb(0x25, 0x63, 0xEB),
                new Point(0, 0),
                new Point(1, 1)),
            Stroke = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
            StrokeThickness = 1.6,
            StrokeLineJoin = PenLineJoin.Round,
            RenderTransform = _pointerScale,
            Effect = new DropShadowEffect
            {
                Color = Color.FromRgb(0x38, 0xBD, 0xF8),
                Opacity = 0.85,
                BlurRadius = 12,
                ShadowDepth = 0
            }
        };
        Canvas.SetLeft(pointer, HotspotDip);
        Canvas.SetTop(pointer, HotspotDip);
        canvas.Children.Add(pointer);

        Content = canvas;

        _autoHideTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = AutoHideDelay
        };
        _autoHideTimer.Tick += (_, _) => HideCursorOnUi(_visibleEpoch);
    }

    public bool Capturable
    {
        get => _capturable;
        set => ApplyCaptureAffinity(value);
    }

    internal nint EnsureHandleForTesting() =>
        Dispatcher.CheckAccess() ? EnsureCursorWindowReadyOnUi() : Dispatcher.Invoke(EnsureCursorWindowReadyOnUi);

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

    protected override void OnClosed(EventArgs e)
    {
        _isDisposed = true;
        _autoHideTimer.Stop();
        base.OnClosed(e);
    }

    /// <summary>
    /// Snaps the cursor hotspot immediately to the specified physical desktop pixel and optionally pulses a click ripple.
    /// Positions and styles the HWND strictly BEFORE <c>Show()</c> (PR #91 zero first-frame jump).
    /// </summary>
    public void MoveToPixel(DesktopPixel pixel, bool clickPulse, long? epoch = null)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished || _isDisposed)
            return;

        if (Dispatcher.CheckAccess())
            MoveToPixelOnUi(pixel, clickPulse, epoch);
        else
            Dispatcher.Invoke(() => MoveToPixelOnUi(pixel, clickPulse, epoch));
    }

    public void HideCursor(long? requiredEpoch = null)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished || _isDisposed)
            return;

        if (Dispatcher.CheckAccess())
            HideCursorOnUi(requiredEpoch);
        else
            Dispatcher.Invoke(() => HideCursorOnUi(requiredEpoch));
    }

    private void MoveToPixelOnUi(DesktopPixel pixel, bool clickPulse, long? epoch)
    {
        if (_isDisposed)
            return;
        if (epoch is { } e)
            _visibleEpoch = e;

        var hwnd = EnsureCursorHandleConfiguredOnUi();

        var (m11, m22) = ResolveTargetDeviceToDipScale(pixel);
        PositionWindowForPixel(hwnd, pixel, m11, m22);

        if (!IsVisible)
        {
            Show();
            ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, _capturable);
        }

        // If moving onto a monitor with a different DPI updated the window's TransformFromDevice, align once more.
        var (actualM11, actualM22) = GetWindowDeviceToDipScale();
        if (Math.Abs(actualM11 - m11) > 0.01 || Math.Abs(actualM22 - m22) > 0.01)
            PositionWindowForPixel(hwnd, pixel, actualM11, actualM22);

        if (clickPulse)
            PlayClickPulseOnUi();

        _autoHideTimer.Stop();
        _autoHideTimer.Start();
    }

    private void HideCursorOnUi(long? requiredEpoch = null)
    {
        if (requiredEpoch is { } req && _visibleEpoch != req)
            return;
        _autoHideTimer.Stop();
        if (_isDisposed)
            return;
        if (IsVisible)
            Hide();
    }

    private nint EnsureCursorHandleConfiguredOnUi()
    {
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        if (!_hwndConfigured)
        {
            if (HwndSource.FromHwnd(hwnd) is { } source)
                source.AddHook(WndProc);

            int style = GetWindowLongW(hwnd, GWL_EXSTYLE);
            SetWindowLongW(hwnd, GWL_EXSTYLE, style | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW);
            ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, _capturable);
            _hwndConfigured = true;
        }
        return hwnd;
    }

    private nint EnsureCursorWindowReadyOnUi()
    {
        var hwnd = EnsureCursorHandleConfiguredOnUi();
        if (!IsVisible)
        {
            Show();
            ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, _capturable);
        }
        return hwnd;
    }

    private void PositionWindowForPixel(nint hwnd, DesktopPixel pixel, double m11, double m22)
    {
        double physPerDipX = m11 > 0 ? 1.0 / m11 : 1.0;
        double physPerDipY = m22 > 0 ? 1.0 / m22 : 1.0;

        int hotPhysX = (int)Math.Round(HotspotDip * physPerDipX);
        int hotPhysY = (int)Math.Round(HotspotDip * physPerDipY);
        int widthPhys = Math.Max(16, (int)Math.Round(WindowDipSize * physPerDipX));
        int heightPhys = Math.Max(16, (int)Math.Round(WindowDipSize * physPerDipY));

        SetWindowPos(
            hwnd,
            HWND_TOPMOST,
            pixel.X - hotPhysX,
            pixel.Y - hotPhysY,
            widthPhys,
            heightPhys,
            SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_FRAMECHANGED);
    }

    private (double M11, double M22) ResolveTargetDeviceToDipScale(DesktopPixel pixel)
    {
        try
        {
            nint monitor = MonitorFromPoint(new NativePoint(pixel.X, pixel.Y), MONITOR_DEFAULTTONEAREST);
            if (monitor != nint.Zero &&
                GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY) == 0 &&
                dpiX >= 48 && dpiY >= 48)
            {
                return (96.0 / dpiX, 96.0 / dpiY);
            }
        }
        catch
        {
            // Fall through to WPF PresentationSource TransformFromDevice.
        }

        return GetWindowDeviceToDipScale();
    }

    private (double M11, double M22) GetWindowDeviceToDipScale()
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is { } target)
        {
            var m = target.TransformFromDevice;
            if (m.M11 > 0 && m.M22 > 0)
                return (m.M11, m.M22);
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        double m11 = dpi.DpiScaleX > 0 ? 1.0 / dpi.DpiScaleX : 1.0;
        double m22 = dpi.DpiScaleY > 0 ? 1.0 / dpi.DpiScaleY : 1.0;
        return (m11, m22);
    }

    private void PlayClickPulseOnUi()
    {
        var pressEase = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var releaseEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        var scaleKeyFrames = new DoubleAnimationUsingKeyFrames();
        scaleKeyFrames.KeyFrames.Add(new DiscreteDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        scaleKeyFrames.KeyFrames.Add(new EasingDoubleKeyFrame(0.80, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.08)), pressEase));
        scaleKeyFrames.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(PulseDuration), releaseEase));

        _pointerScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleKeyFrames);
        _pointerScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleKeyFrames.Clone());

        var rippleGrow = new DoubleAnimation(0.22, 1.38, new Duration(PulseDuration))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var rippleFade = new DoubleAnimation(0.95, 0.0, new Duration(PulseDuration))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };

        _rippleScale.BeginAnimation(ScaleTransform.ScaleXProperty, rippleGrow);
        _rippleScale.BeginAnimation(ScaleTransform.ScaleYProperty, rippleGrow.Clone());
        _rippleRing.BeginAnimation(OpacityProperty, rippleFade);
    }

    private static nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_MOUSEACTIVATE)
        {
            handled = true;
            return MA_NOACTIVATE;
        }

        if (msg == WM_NCHITTEST)
        {
            handled = true;
            return HTTRANSPARENT;
        }

        return nint.Zero;
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_NCHITTEST = 0x0084;
    private static readonly nint HWND_TOPMOST = new(-1);
    private static readonly nint MA_NOACTIVATE = new(3);
    private static readonly nint HTTRANSPARENT = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativePoint(int X, int Y);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetWindowLongW(nint hwnd, int index);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int SetWindowLongW(nint hwnd, int index, int value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
