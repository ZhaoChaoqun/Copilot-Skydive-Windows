using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Bottom-center non-activating, permanently click-through floating narration capsule with configurable capture affinity
/// and dual-mode auto-dismiss (220ms soft blur+fade+0.96x scale on NaturalTimeout vs 67ms L-to-R wipe on ActiveInterrupt),
/// aligned with macOS 93bea0a PR #13.
/// </summary>
public sealed class NarrationCapsuleWindow : Window, IDisposable
{
    public const double BottomWorkAreaOffsetDip = 68.0;
    private static readonly FontFamily UiFontFamily = new("Segoe UI, Microsoft YaHei UI, Segoe UI Emoji");

    private readonly NarrationCapsuleStateMachine _stateMachine;
    private readonly Border _capsuleBorder;
    private readonly TextBlock _textBlock;
    private readonly ScaleTransform _capsuleScale;
    private readonly BlurEffect _capsuleBlur;
    private readonly DispatcherTimer _dwellTimer;

    private nint? _targetMonitorHandle;
    private nint _hwnd;
    private bool _capturable = ScreenCaptureService.DefaultOverlayCapturable;
    private bool _hwndConfigured;
    private bool _disposed;
    private long _activeGeneration;

    public NarrationCapsuleWindow(NarrationAutoDismissPolicy? policy = null)
    {
        _stateMachine = new NarrationCapsuleStateMachine(policy);

        ShowActivated = false;
        ShowInTaskbar = false;
        Focusable = false;
        IsHitTestVisible = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = UiFontFamily;

        _capsuleScale = new ScaleTransform(1.0, 1.0);
        _capsuleBlur = new BlurEffect { Radius = 0.0, RenderingBias = RenderingBias.Performance };

        _textBlock = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
            FontFamily = UiFontFamily,
            FontSize = 13.5,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            MaxWidth = 520.0,
            VerticalAlignment = VerticalAlignment.Center
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new System.Windows.Shapes.Ellipse
        {
            Width = 6.5,
            Height = 6.5,
            Fill = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)),
            Margin = new Thickness(0, 0, 9, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        row.Children.Add(_textBlock);

        _capsuleBorder = new Border
        {
            CornerRadius = new CornerRadius(18),
            Background = new SolidColorBrush(Color.FromArgb(0xEC, 0x0F, 0x17, 0x2A)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1.0),
            Padding = new Thickness(14, 8, 16, 8),
            Margin = new Thickness(14, 10, 14, 14),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _capsuleScale,
            Effect = _capsuleBlur,
            Child = row
        };

        Content = _capsuleBorder;
        SizeChanged += (_, _) => PositionOnTargetDisplayOnUi();

        _dwellTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
        _dwellTimer.Tick += OnDwellTimerTick;
    }

    public NarrationCapsuleStateMachine StateMachine => _stateMachine;
    public NarrationPhase CurrentPhase => _stateMachine.Phase;
    public NarrationExitKind? LastExitKind { get; private set; }
    public NarrationInterruptReason? LastInterruptReason => _stateMachine.LastInterruptReason;

    public bool Capturable
    {
        get => _capturable;
        set => ApplyCaptureAffinity(value);
    }

    public void ApplyCaptureAffinity(bool capturable)
    {
        _capturable = capturable;
        RunOnUi(() =>
        {
            if (_disposed)
                return;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != nint.Zero)
                ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, capturable);
        });
    }

    /// <summary>
    /// Returns the live physical desktop bounds of the narration capsule while visible (thread-safe via Win32).
    /// </summary>
    public PixelRect? GetPhysicalBounds()
    {
        nint hwnd = Volatile.Read(ref _hwnd);
        if (_disposed || hwnd == nint.Zero || !IsWindowVisible(hwnd) || !GetWindowRect(hwnd, out var rc))
            return null;
        return PixelRect.TryEnclose(rc.Left, rc.Top, rc.Right, rc.Bottom, out var bounds) && bounds.IsValid
            ? bounds
            : null;
    }

    public void SetTargetMonitor(nint? monitorHandle)
    {
        RunOnUi(() =>
        {
            _targetMonitorHandle = monitorHandle == 0 ? null : monitorHandle;
            if (IsVisible)
                PositionOnTargetDisplayOnUi();
        });
    }

    /// <summary>
    /// Shows or replaces the single-slot bottom narration text in place, resetting the auto-dismiss timer cleanly.
    /// </summary>
    public void ShowNarration(
        string text,
        bool hasVisualAnswer = false,
        bool isMidTask = false,
        nint? monitorHandle = null)
    {
        RunOnUi(() =>
        {
            if (_disposed)
                return;

            if (monitorHandle.HasValue)
                _targetMonitorHandle = monitorHandle.Value == 0 ? null : monitorHandle.Value;

            double dwellSec = _stateMachine.ShowOrReplace(text, hasVisualAnswer, isMidTask);
            if (dwellSec <= 0)
                return;

            _activeGeneration = _stateMachine.Generation;
            _dwellTimer.Stop();

            // Cancel any in-flight exit animation and restore crisp visible state in place.
            _capsuleBorder.BeginAnimation(OpacityProperty, null);
            _capsuleScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _capsuleScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _capsuleBlur.BeginAnimation(BlurEffect.RadiusProperty, null);
            _capsuleBorder.Clip = null;
            _capsuleBorder.Opacity = 1.0;
            _capsuleScale.ScaleX = 1.0;
            _capsuleScale.ScaleY = 1.0;
            _capsuleBlur.Radius = 0.0;

            _textBlock.Text = _stateMachine.Text;
            EnsureWindowReadyOnUi();
            UpdateLayout();
            PositionOnTargetDisplayOnUi();

            _dwellTimer.Interval = TimeSpan.FromSeconds(dwellSec);
            _dwellTimer.Start();
        });
    }

    /// <summary>
    /// Triggers crisp 67ms left-to-right clip-mask wipe exit on active interrupt (new voice turn, new task, Esc, clear).
    /// </summary>
    public void Interrupt(NarrationInterruptReason reason)
    {
        RunOnUi(() =>
        {
            if (_disposed)
                return;

            if (!_stateMachine.Interrupt(reason))
                return;

            _dwellTimer.Stop();
            _activeGeneration = _stateMachine.Generation;
            LastExitKind = NarrationExitKind.ActiveInterrupt;
            StartActiveInterruptWipeOnUi(_activeGeneration);
        });
    }

    private void OnDwellTimerTick(object? sender, EventArgs e)
    {
        _dwellTimer.Stop();
        if (_disposed)
            return;

        long gen = _activeGeneration;
        _stateMachine.Advance(_stateMachine.RemainingDwellSeconds + 0.001);
        LastExitKind = NarrationExitKind.NaturalTimeout;
        StartNaturalTimeoutExitOnUi(gen);
    }

    private void StartNaturalTimeoutExitOnUi(long generation)
    {
        int ms = _stateMachine.Policy.NaturalTimeoutExitMs;
        var dur = new Duration(TimeSpan.FromMilliseconds(ms));

        var fade = new DoubleAnimation(1.0, 0.0, dur);
        var scaleX = new DoubleAnimation(1.0, _stateMachine.Policy.NaturalTimeoutEndScale, dur);
        var scaleY = new DoubleAnimation(1.0, _stateMachine.Policy.NaturalTimeoutEndScale, dur);
        var blur = new DoubleAnimation(0.0, _stateMachine.Policy.NaturalTimeoutMaxBlur, dur);

        fade.Completed += (_, _) => FinishExitOnUi(generation);

        _capsuleBorder.BeginAnimation(OpacityProperty, fade);
        _capsuleScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX);
        _capsuleScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
        _capsuleBlur.BeginAnimation(BlurEffect.RadiusProperty, blur);
    }

    private void StartActiveInterruptWipeOnUi(long generation)
    {
        int ms = _stateMachine.Policy.ActiveInterruptExitMs;
        double w = Math.Max(40.0, _capsuleBorder.ActualWidth > 0 ? _capsuleBorder.ActualWidth : 320.0);
        double h = Math.Max(28.0, _capsuleBorder.ActualHeight > 0 ? _capsuleBorder.ActualHeight : 44.0);

        var clip = new RectangleGeometry(new Rect(0, 0, w, h));
        _capsuleBorder.Clip = clip;

        var wipe = new RectAnimation(
            new Rect(0, 0, w, h),
            new Rect(w, 0, 0, h),
            new Duration(TimeSpan.FromMilliseconds(ms)));
        wipe.Completed += (_, _) => FinishExitOnUi(generation);
        clip.BeginAnimation(RectangleGeometry.RectProperty, wipe);
    }

    private void FinishExitOnUi(long generation)
    {
        if (_disposed || _activeGeneration != generation)
            return;

        _stateMachine.Advance(1.0);
        _capsuleBorder.Clip = null;
        if (IsVisible)
            Hide();
    }

    private void EnsureWindowReadyOnUi()
    {
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        Volatile.Write(ref _hwnd, hwnd);
        if (!_hwndConfigured)
        {
            if (HwndSource.FromHwnd(hwnd) is { } source)
                source.AddHook(WndProc);

            int style = GetWindowLongW(hwnd, GWL_EXSTYLE);
            SetWindowLongW(hwnd, GWL_EXSTYLE, style | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW);
            ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, _capturable);
            _hwndConfigured = true;
        }

        if (!IsVisible)
        {
            Show();
            ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, _capturable);
        }
    }

    private void PositionOnTargetDisplayOnUi()
    {
        if (_disposed)
            return;

        var workPhys = ResolveTargetWorkAreaPhysical();
        var (m11, m22) = GetDeviceToDipScaleOnUi();

        double workLeftDip = workPhys.Left * m11;
        double workWidthDip = workPhys.Width * m11;
        double workBottomDip = workPhys.Bottom * m22;

        double winW = ActualWidth > 0 ? ActualWidth : DesiredSize.Width;
        double winH = ActualHeight > 0 ? ActualHeight : DesiredSize.Height;
        if (winW <= 0) winW = 240.0;
        if (winH <= 0) winH = 56.0;

        Left = workLeftDip + (workWidthDip - winW) * 0.5;
        Top = Math.Max(workPhys.Top * m22 + 12.0, workBottomDip - BottomWorkAreaOffsetDip - winH);
    }

    private PixelRect ResolveTargetWorkAreaPhysical()
    {
        nint hMon = _targetMonitorHandle ?? 0;
        if (hMon == 0 && GetCursorPos(out var pt))
            hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
        if (hMon == 0)
            hMon = MonitorFromPoint(new NativePoint { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY);

        if (hMon != 0)
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(hMon, ref info) &&
                PixelRect.TryEnclose(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom, out var work) &&
                work.IsValid)
            {
                return work;
            }
        }

        var fallback = SystemParameters.WorkArea;
        return new PixelRect((int)fallback.Left, (int)fallback.Top, Math.Max(640, (int)fallback.Width), Math.Max(480, (int)fallback.Height));
    }

    private (double M11, double M22) GetDeviceToDipScaleOnUi()
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is { } target)
        {
            var m = target.TransformFromDevice;
            if (m.M11 > 0 && m.M22 > 0)
                return (m.M11, m.M22);
        }
        var dpi = VisualTreeHelper.GetDpi(this);
        return (dpi.DpiScaleX > 0 ? 1.0 / dpi.DpiScaleX : 1.0, dpi.DpiScaleY > 0 ? 1.0 / dpi.DpiScaleY : 1.0);
    }

    private void RunOnUi(Action action)
    {
        if (_disposed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        if (Dispatcher.CheckAccess())
            action();
        else
            Dispatcher.Invoke(action);
    }

    protected override void OnClosed(EventArgs e)
    {
        _disposed = true;
        Volatile.Write(ref _hwnd, nint.Zero);
        _dwellTimer.Stop();
        base.OnClosed(e);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Volatile.Write(ref _hwnd, nint.Zero);

        void CloseSafe()
        {
            _dwellTimer.Stop();
            try { Close(); } catch { }
        }

        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        if (Dispatcher.CheckAccess())
            CloseSafe();
        else
            try { Dispatcher.Invoke(CloseSafe); } catch { }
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
    private const uint MONITOR_DEFAULTTOPRIMARY = 1;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_NCHITTEST = 0x0084;
    private static readonly nint MA_NOACTIVATE = new(3);
    private static readonly nint HTTRANSPARENT = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetWindowLongW(nint hwnd, int index);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int SetWindowLongW(nint hwnd, int index, int value);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect lpRect);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);
}
