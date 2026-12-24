using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Pure, unit-testable high-contrast monochrome palette for the Bottom Narration Capsule &amp; hover close button,
/// matching macOS PR #23 `NarrationCapsuleAppearance` 1:1 across dark (`luma &lt; 0.35`) and light (`luma &gt;= 0.35`) backdrops.
/// </summary>
public readonly record struct NarrationCapsuleAppearance(
    bool UsesLightPill,
    Color TextColor,
    Color PillFillColor,
    Color DotHoleColor,
    Color CloseButtonFill,
    Color CloseButtonHoverFill,
    Color CloseButtonBorder,
    Color CloseButtonHoverBorder,
    Color CloseButtonIconColor)
{
    public static NarrationCapsuleAppearance Resolve(bool usesLightPill) =>
        usesLightPill
            ? new NarrationCapsuleAppearance(
                UsesLightPill: true,
                TextColor: Colors.Black,
                PillFillColor: Colors.White,
                DotHoleColor: Colors.Black,
                CloseButtonFill: Color.FromArgb(0xEB, 0xFF, 0xFF, 0xFF),
                CloseButtonHoverFill: Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF),
                CloseButtonBorder: Color.FromArgb(0x38, 0x00, 0x00, 0x00),
                CloseButtonHoverBorder: Color.FromArgb(0x61, 0x00, 0x00, 0x00),
                CloseButtonIconColor: Color.FromArgb(0xE0, 0x00, 0x00, 0x00))
            : new NarrationCapsuleAppearance(
                UsesLightPill: false,
                TextColor: Colors.White,
                PillFillColor: Colors.Black,
                DotHoleColor: Colors.White,
                CloseButtonFill: Color.FromArgb(0xD6, 0x00, 0x00, 0x00),
                CloseButtonHoverFill: Color.FromArgb(0xF0, 0x00, 0x00, 0x00),
                CloseButtonBorder: Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF),
                CloseButtonHoverBorder: Color.FromArgb(0x7A, 0xFF, 0xFF, 0xFF),
                CloseButtonIconColor: Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF));
}

/// <summary>
/// Bottom-center non-activating, permanently click-through floating narration capsule with configurable capture affinity,
/// dark/light backdrop monochrome auto-contrast, 20pt multi-line wrapping, hover-pause + 24x24 close button satellite,
/// and dual-mode auto-dismiss (220ms soft blur+fade+0.96x scale on NaturalTimeout vs 67ms L-to-R wipe on ActiveInterrupt),
/// aligned 1:1 with macOS 93bea0a PR #13 + PR #23 (`b009efb` + `dc25410`).
/// </summary>
public sealed class NarrationCapsuleWindow : Window, IDisposable
{
    public const double BottomWorkAreaOffsetDip = NarrationCapsuleLayout.BottomOffsetAboveVisibleFrame;
    private static readonly FontFamily UiFontFamily = new("Segoe UI, Microsoft YaHei UI, Segoe UI Emoji");
    private const double OuterMarginDip = 18.0;
    private const int HoverLeaveGraceMs = 200;

    private readonly NarrationCapsuleStateMachine _stateMachine;
    private readonly Grid _rootGrid;
    private readonly Border _capsuleBorder;
    private readonly TextBlock _textBlock;
    private readonly ScaleTransform _capsuleScale;
    private readonly BlurEffect _exitBlur;
    private readonly DispatcherTimer _dwellTimer;
    private readonly DispatcherTimer _hoverTimer;
    private readonly DispatcherTimer _hoverLeaveGraceTimer;

    private CloseButtonSatelliteWindow? _closeSatellite;
    private nint? _targetMonitorHandle;
    private nint _hwnd;
    private bool _capturable = ScreenCaptureService.DefaultOverlayCapturable;
    private bool _usesLightPill;
    private bool _hwndConfigured;
    private bool _disposed;
    private long _activeGeneration;
    private DateTimeOffset _dwellStartedUtc;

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
        _exitBlur = new BlurEffect { Radius = 0.0, RenderingBias = RenderingBias.Performance };

        _textBlock = new TextBlock
        {
            Foreground = new SolidColorBrush(Colors.White),
            FontFamily = UiFontFamily,
            FontSize = NarrationCapsuleLayout.FontSize,
            FontWeight = FontWeights.Regular,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            MaxWidth = NarrationCapsuleLayout.MaxTextWidth(1440.0),
            VerticalAlignment = VerticalAlignment.Center
        };

        _capsuleBorder = new Border
        {
            CornerRadius = new CornerRadius(22),
            Background = new SolidColorBrush(Colors.Black),
            Padding = new Thickness(
                NarrationCapsuleLayout.HorizontalPadding,
                NarrationCapsuleLayout.VerticalPadding,
                NarrationCapsuleLayout.HorizontalPadding,
                NarrationCapsuleLayout.VerticalPadding),
            Margin = new Thickness(OuterMarginDip),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _capsuleScale,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                Opacity = 0.28,
                BlurRadius = 16,
                ShadowDepth = 4,
                Direction = 270
            },
            Child = _textBlock
        };

        _rootGrid = new Grid
        {
            Background = Brushes.Transparent,
            IsHitTestVisible = false,
            Effect = _exitBlur
        };
        _rootGrid.Children.Add(_capsuleBorder);
        Content = _rootGrid;

        ApplyAppearanceOnUi(NarrationCapsuleAppearance.Resolve(usesLightPill: false));
        SizeChanged += (_, _) => PositionOnTargetDisplayOnUi();

        _dwellTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
        _dwellTimer.Tick += OnDwellTimerTick;

        _hoverTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(60)
        };
        _hoverTimer.Tick += OnHoverPollTick;

        _hoverLeaveGraceTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(HoverLeaveGraceMs)
        };
        _hoverLeaveGraceTimer.Tick += OnHoverLeaveGraceTick;
    }

    public NarrationCapsuleStateMachine StateMachine => _stateMachine;
    public NarrationPhase CurrentPhase => _stateMachine.Phase;
    public NarrationExitKind? LastExitKind { get; private set; }
    public NarrationInterruptReason? LastInterruptReason => _stateMachine.LastInterruptReason;
    public bool UsesLightPill => _usesLightPill;

    internal double CapsuleFontSize => _textBlock.FontSize;
    internal TextWrapping CapsuleTextWrapping => _textBlock.TextWrapping;
    internal Color PillFillColor => ((SolidColorBrush)_capsuleBorder.Background).Color;
    internal Color PillTextColor => ((SolidColorBrush)_textBlock.Foreground).Color;
    internal string VisibleText => _textBlock.Text;
    internal nint EnsureHandleForTesting()
    {
        nint handle = nint.Zero;
        RunOnUi(() =>
        {
            EnsureWindowReadyOnUi();
            handle = new WindowInteropHelper(this).Handle;
        });
        return handle;
    }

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
            _closeSatellite?.ApplyCaptureAffinity(capturable);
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
    /// Shows or replaces the single-slot bottom narration text in place, applying locked dark/light
    /// monochrome backdrop auto-contrast and resetting the auto-dismiss timer cleanly.
    /// </summary>
    public void ShowNarration(
        string text,
        bool hasVisualAnswer = false,
        bool isMidTask = false,
        nint? monitorHandle = null,
        bool usesLightPill = false,
        bool isStreaming = false)
    {
        RunOnUi(() =>
        {
            if (_disposed)
                return;

            if (monitorHandle.HasValue)
                _targetMonitorHandle = monitorHandle.Value == 0 ? null : monitorHandle.Value;

            double dwellSec = _stateMachine.ShowOrReplace(text, hasVisualAnswer, isMidTask, isStreaming);
            if (dwellSec <= 0)
                return;

            _activeGeneration = _stateMachine.Generation;
            _dwellTimer.Stop();
            _hoverLeaveGraceTimer.Stop();

            // Lock high-contrast monochrome palette per narration publication (PR #23: zero mid-sentence flicker).
            _usesLightPill = usesLightPill;
            ApplyAppearanceOnUi(NarrationCapsuleAppearance.Resolve(usesLightPill));

            // Cancel any in-flight exit animation and restore crisp visible state in place.
            _capsuleBorder.BeginAnimation(OpacityProperty, null);
            _capsuleScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _capsuleScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _exitBlur.BeginAnimation(BlurEffect.RadiusProperty, null);
            _capsuleBorder.Clip = null;
            _capsuleBorder.Opacity = 1.0;
            _capsuleScale.ScaleX = 1.0;
            _capsuleScale.ScaleY = 1.0;
            _exitBlur.Radius = 0.0;

            var workPhys = ResolveTargetWorkAreaPhysical();
            var (m11, _) = GetDeviceToDipScaleOnUi();
            double workWidthDip = workPhys.Width * m11;
            _textBlock.MaxWidth = NarrationCapsuleLayout.MaxTextWidth(workWidthDip);
            _textBlock.Text = _stateMachine.Text;

            EnsureWindowReadyOnUi();
            UpdateLayout();
            PositionOnTargetDisplayOnUi();

            if (!isStreaming)
                StartDwellTimerOnUi(dwellSec);

            if (!_hoverTimer.IsEnabled)
                _hoverTimer.Start();
        });
    }

    /// <summary>
    /// Marks active streaming narration as completed so the post-stream dwell timer begins cleanly.
    /// </summary>
    public void CompleteNarrationStream(bool hasVisualAnswer, bool isMidTask)
    {
        RunOnUi(() =>
        {
            if (_disposed || _stateMachine.Phase != NarrationPhase.Visible)
                return;

            double dwellSec = _stateMachine.CompleteStream(hasVisualAnswer, isMidTask);
            if (dwellSec > 0 && !_stateMachine.IsHovered)
                StartDwellTimerOnUi(dwellSec);
        });
    }

    /// <summary>
    /// Triggers crisp 67ms left-to-right clip-mask wipe exit on active interrupt (new voice turn, new task, Esc, clear, manual close).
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
            _hoverTimer.Stop();
            _hoverLeaveGraceTimer.Stop();
            HideCloseSatelliteOnUi();

            _activeGeneration = _stateMachine.Generation;
            LastExitKind = NarrationExitKind.ActiveInterrupt;
            StartActiveInterruptWipeOnUi(_activeGeneration);
        });
    }

    private void ApplyAppearanceOnUi(NarrationCapsuleAppearance appearance)
    {
        _capsuleBorder.Background = new SolidColorBrush(appearance.PillFillColor);
        _textBlock.Foreground = new SolidColorBrush(appearance.TextColor);
        _closeSatellite?.ApplyAppearance(appearance);
    }

    private void StartDwellTimerOnUi(double dwellSeconds)
    {
        _dwellTimer.Stop();
        _dwellStartedUtc = DateTimeOffset.UtcNow;
        _dwellTimer.Interval = TimeSpan.FromSeconds(Math.Max(0.05, dwellSeconds));
        _dwellTimer.Start();
    }

    private void OnDwellTimerTick(object? sender, EventArgs e)
    {
        _dwellTimer.Stop();
        if (_disposed || _stateMachine.Phase != NarrationPhase.Visible || _stateMachine.IsHovered || _stateMachine.IsStreaming)
            return;

        _hoverTimer.Stop();
        _hoverLeaveGraceTimer.Stop();
        HideCloseSatelliteOnUi();

        long gen = _activeGeneration;
        _stateMachine.Advance(_stateMachine.RemainingDwellSeconds + 0.001);
        LastExitKind = NarrationExitKind.NaturalTimeout;
        StartNaturalTimeoutExitOnUi(gen);
    }

    private void OnHoverPollTick(object? sender, EventArgs e)
    {
        if (_disposed || _stateMachine.Phase != NarrationPhase.Visible || !IsVisible)
        {
            _hoverTimer.Stop();
            HideCloseSatelliteOnUi();
            return;
        }

        if (!GetCursorPos(out var pt))
            return;

        bool inside = IsPhysicalPointHoveringPillOrCloseOnUi(pt.X, pt.Y);
        if (inside)
        {
            _hoverLeaveGraceTimer.Stop();
            ShowCloseSatelliteOnUi();
            if (!_stateMachine.IsHovered)
            {
                if (_dwellTimer.IsEnabled)
                {
                    double elapsedSec = (DateTimeOffset.UtcNow - _dwellStartedUtc).TotalSeconds;
                    _dwellTimer.Stop();
                    if (elapsedSec > 0 && !_stateMachine.IsStreaming)
                    {
                        double remaining = Math.Max(0.05, _stateMachine.RemainingDwellSeconds - elapsedSec);
                        _stateMachine.Advance(Math.Max(0.0, _stateMachine.RemainingDwellSeconds - remaining));
                    }
                }
                _stateMachine.SetHovered(true);
            }
        }
        else if (_stateMachine.IsHovered || (_closeSatellite?.IsVisible ?? false))
        {
            if (!_hoverLeaveGraceTimer.IsEnabled)
                _hoverLeaveGraceTimer.Start();
        }
    }

    private void OnHoverLeaveGraceTick(object? sender, EventArgs e)
    {
        _hoverLeaveGraceTimer.Stop();
        if (_disposed || _stateMachine.Phase != NarrationPhase.Visible)
            return;

        if (GetCursorPos(out var pt) && IsPhysicalPointHoveringPillOrCloseOnUi(pt.X, pt.Y))
            return;

        HideCloseSatelliteOnUi();
        if (_stateMachine.IsHovered)
        {
            _stateMachine.SetHovered(false);
            if (!_stateMachine.IsStreaming && _stateMachine.Phase == NarrationPhase.Visible)
                StartDwellTimerOnUi(_stateMachine.RemainingDwellSeconds);
        }
    }

    private bool IsPhysicalPointHoveringPillOrCloseOnUi(int physX, int physY)
    {
        nint hwnd = Volatile.Read(ref _hwnd);
        if (hwnd != nint.Zero && GetWindowRect(hwnd, out var rc))
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            int padX = (int)Math.Round(OuterMarginDip * dpi.DpiScaleX);
            int padY = (int)Math.Round(OuterMarginDip * dpi.DpiScaleY);
            if (physX >= rc.Left + padX && physX <= rc.Right - padX &&
                physY >= rc.Top + padY && physY <= rc.Bottom - padY)
            {
                return true;
            }
        }

        if (_closeSatellite is { IsVisible: true } sat)
        {
            var satRect = sat.GetPhysicalBounds();
            if (satRect is { IsValid: true } sr)
            {
                int slop = (int)Math.Round(NarrationCapsuleLayout.CloseButtonHoverSlop * VisualTreeHelper.GetDpi(this).DpiScaleX);
                if (physX >= sr.Left - slop && physX <= sr.Right + slop &&
                    physY >= sr.Top - slop && physY <= sr.Bottom + slop)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void ShowCloseSatelliteOnUi()
    {
        if (_disposed || !IsVisible)
            return;

        if (_closeSatellite is null)
        {
            _closeSatellite = new CloseButtonSatelliteWindow(() => Interrupt(NarrationInterruptReason.ManualClose))
            {
                Capturable = _capturable
            };
            _closeSatellite.ApplyAppearance(NarrationCapsuleAppearance.Resolve(_usesLightPill));
        }

        PositionCloseSatelliteOnUi();
        if (!_closeSatellite.IsVisible)
            _closeSatellite.ShowNonActivating();
    }

    private void PositionCloseSatelliteOnUi()
    {
        if (_closeSatellite is null || _disposed)
            return;

        double pillRightDip = Left + (ActualWidth > 0 ? ActualWidth : DesiredSize.Width) - OuterMarginDip;
        double pillTopDip = Top + OuterMarginDip;
        double sz = NarrationCapsuleLayout.CloseButtonSize;
        _closeSatellite.Left = pillRightDip - sz * 0.5 + 2.0;
        _closeSatellite.Top = pillTopDip - sz * 0.5 - 2.0;
    }

    private void HideCloseSatelliteOnUi()
    {
        if (_closeSatellite is { IsVisible: true } sat)
            sat.Hide();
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
        _exitBlur.BeginAnimation(BlurEffect.RadiusProperty, blur);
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
        _hoverTimer.Stop();
        _hoverLeaveGraceTimer.Stop();
        HideCloseSatelliteOnUi();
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
        if (winH <= 0) winH = 64.0;

        Left = workLeftDip + (workWidthDip - winW) * 0.5;
        Top = Math.Max(workPhys.Top * m22 + 12.0, workBottomDip - BottomWorkAreaOffsetDip - winH + OuterMarginDip);

        if (_closeSatellite is { IsVisible: true })
            PositionCloseSatelliteOnUi();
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
        _hoverTimer.Stop();
        _hoverLeaveGraceTimer.Stop();
        try { _closeSatellite?.Close(); } catch { }
        _closeSatellite = null;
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
            _hoverTimer.Stop();
            _hoverLeaveGraceTimer.Stop();
            try { _closeSatellite?.Close(); } catch { }
            _closeSatellite = null;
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

    /// <summary>
    /// Tiny 24x24 interactive non-activating circular close-button satellite window anchored at the
    /// top-right corner of the narration pill on hover, keeping the main narration window 100% click-through.
    /// </summary>
    private sealed class CloseButtonSatelliteWindow : Window
    {
        private readonly Border _circle;
        private readonly System.Windows.Shapes.Path _xMark;
        private NarrationCapsuleAppearance _appearance = NarrationCapsuleAppearance.Resolve(false);
        private bool _isHovered;
        private bool _hwndConfigured;
        private bool _capturable = ScreenCaptureService.DefaultOverlayCapturable;
        private nint _hwnd;

        public CloseButtonSatelliteWindow(Action onCloseClick)
        {
            ShowActivated = false;
            ShowInTaskbar = false;
            Focusable = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Width = NarrationCapsuleLayout.CloseButtonSize;
            Height = NarrationCapsuleLayout.CloseButtonSize;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Cursor = Cursors.Hand;
            ToolTip = "关闭播报";

            _xMark = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 3,3 L 9,9 M 9,3 L 3,9"),
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Width = 12,
                Height = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            _circle = new Border
            {
                Width = 20,
                Height = 20,
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(0.8),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = _xMark
            };

            Content = _circle;
            MouseEnter += (_, _) => { _isHovered = true; RefreshBrushes(); };
            MouseLeave += (_, _) => { _isHovered = false; RefreshBrushes(); };
            MouseLeftButtonDown += (_, e) => { e.Handled = true; onCloseClick(); };
            ApplyAppearance(_appearance);
        }

        public bool Capturable
        {
            get => _capturable;
            set => ApplyCaptureAffinity(value);
        }

        public void ApplyCaptureAffinity(bool capturable)
        {
            _capturable = capturable;
            if (_hwnd != nint.Zero)
                ScreenCaptureService.ApplyOverlayCaptureAffinity(_hwnd, capturable);
        }

        public void ApplyAppearance(NarrationCapsuleAppearance appearance)
        {
            _appearance = appearance;
            RefreshBrushes();
        }

        private void RefreshBrushes()
        {
            _circle.Background = new SolidColorBrush(_isHovered ? _appearance.CloseButtonHoverFill : _appearance.CloseButtonFill);
            _circle.BorderBrush = new SolidColorBrush(_isHovered ? _appearance.CloseButtonHoverBorder : _appearance.CloseButtonBorder);
            _xMark.Stroke = new SolidColorBrush(_appearance.CloseButtonIconColor);
        }

        public void ShowNonActivating()
        {
            var hwnd = new WindowInteropHelper(this).EnsureHandle();
            Volatile.Write(ref _hwnd, hwnd);
            if (!_hwndConfigured)
            {
                if (HwndSource.FromHwnd(hwnd) is { } src)
                    src.AddHook(SatelliteWndProc);
                int style = GetWindowLongW(hwnd, GWL_EXSTYLE);
                SetWindowLongW(hwnd, GWL_EXSTYLE, style | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
                ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, _capturable);
                _hwndConfigured = true;
            }
            if (!IsVisible)
            {
                Show();
                ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, _capturable);
            }
        }

        public PixelRect? GetPhysicalBounds()
        {
            nint hwnd = Volatile.Read(ref _hwnd);
            if (hwnd == nint.Zero || !IsWindowVisible(hwnd) || !GetWindowRect(hwnd, out var rc))
                return null;
            return PixelRect.TryEnclose(rc.Left, rc.Top, rc.Right, rc.Bottom, out var r) && r.IsValid ? r : null;
        }

        private static nint SatelliteWndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
        {
            if (msg == WM_MOUSEACTIVATE)
            {
                handled = true;
                return MA_NOACTIVATE;
            }
            return nint.Zero;
        }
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
