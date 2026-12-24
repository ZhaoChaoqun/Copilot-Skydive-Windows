using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Windows native WPF click-through Top-Bar &lt;-&gt; Taskbar flight carrier controller with directional multi-tap
/// motion-blur shutter compositing, monotonic generation cancellation/mid-flight reversal, Reduce Motion instant
/// settle, safety timeout fallback, and strict 0 FPS teardown (aligned with macOS PR #61 <c>ComposerFlightController</c>).
/// </summary>
public sealed class ComposerFlightController : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Stopwatch _clock = new();
    private FlightCarrierWindow? _carrierWindow;
    private DispatcherTimer? _timeoutTimer;

    private ulong _flightGeneration;
    private bool _isFlightActive;
    private bool _renderingHooked;
    private bool _capturable;
    private bool _disposed;
    private bool _hasReduceMotionOverride;
    private bool _reduceMotionOverride;

    private ComposerFlightTrajectory _activeTrajectory;
    private ComposerFlightSample _lastSample;
    private (double Width, double Height) _carrierSize = (220.0, 220.0);
    private double _capsuleWidth = 280.0;
    private double _capsuleHeight = 44.0;
    private double _blossomDiameter = 68.0;
    private Action? _activeCompletion;

    public ComposerFlightController(Dispatcher dispatcher, bool capturable = true)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _capturable = capturable;
    }

    public bool IsFlightActive => _isFlightActive;
    internal bool IsRenderingHookedForTesting => _renderingHooked;
    internal ulong FlightGenerationForTesting => _flightGeneration;
    internal ComposerFlightSample LastSampleForTesting => _lastSample;

    private bool EffectiveReduceMotion =>
        _hasReduceMotionOverride ? _reduceMotionOverride : !SystemParameters.ClientAreaAnimation;

    internal void SetReduceMotionOverrideForTesting(bool? reduceMotion)
    {
        if (reduceMotion.HasValue)
        {
            _hasReduceMotionOverride = true;
            _reduceMotionOverride = reduceMotion.Value;
        }
        else
        {
            _hasReduceMotionOverride = false;
        }
    }

    public void ApplyCaptureAffinity(bool capturable)
    {
        _capturable = capturable;
        if (_carrierWindow is { } win && _dispatcher.CheckAccess())
            win.ApplyCaptureAffinity(capturable);
    }

    /// <summary>
    /// Starts a hide (<see cref="ComposerFlightDirection.ToTaskbar"/>) or reveal (<see cref="ComposerFlightDirection.FromTaskbar"/>)
    /// flight. Supports seamless mid-flight reversal preserving instantaneous center, velocity, scale, opacity, and morph progress.
    /// </summary>
    public void StartFlight(
        ComposerFlightDirection direction,
        OverlayPoint composerCenter,
        OverlayRect monitorRect,
        OverlayRect workArea,
        double capsuleWidth,
        double capsuleHeight,
        double blossomDiameter,
        double? startBlossomProgress = null,
        double? endBlossomProgress = null,
        Action? onComplete = null)
    {
        if (_disposed)
        {
            onComplete?.Invoke();
            return;
        }

        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.Invoke(() => StartFlight(
                direction, composerCenter, monitorRect, workArea,
                capsuleWidth, capsuleHeight, blossomDiameter,
                startBlossomProgress, endBlossomProgress, onComplete));
            return;
        }

        // Reduce Motion: instant settle at 0 FPS without ever opening the flight carrier window!
        if (EffectiveReduceMotion)
        {
            CancelActiveFlight(invokeCompletion: false);
            onComplete?.Invoke();
            return;
        }

        OverlayPoint? reversalCenter = null;
        (double Vx, double Vy)? reversalVelocity = null;
        double? reversalScale = null;
        double? reversalOpacity = null;
        double? reversalBlossom = startBlossomProgress;

        if (_isFlightActive)
        {
            var current = _activeTrajectory.Sample(_clock.Elapsed.TotalSeconds, _carrierSize.Width, _carrierSize.Height);
            reversalCenter = new OverlayPoint(current.CenterX, current.CenterY);
            reversalVelocity = (current.VelocityX, current.VelocityY);
            reversalScale = current.Scale;
            reversalOpacity = current.Opacity;
            reversalBlossom = current.BlossomProgress;
        }

        CancelActiveFlight(invokeCompletion: false);

        unchecked { _flightGeneration++; }
        ulong generation = _flightGeneration;

        _capsuleWidth = Math.Max(40.0, double.IsFinite(capsuleWidth) ? capsuleWidth : 280.0);
        _capsuleHeight = Math.Max(32.0, double.IsFinite(capsuleHeight) ? capsuleHeight : 44.0);
        _blossomDiameter = Math.Max(32.0, double.IsFinite(blossomDiameter) ? blossomDiameter : 68.0);
        _carrierSize = ComposerFlightTrajectory.ComputeCarrierSize(_capsuleWidth, _capsuleHeight, _blossomDiameter);

        _activeTrajectory = ComposerFlightTrajectory.Make(
            direction: direction,
            composerCenter: composerCenter,
            monitorRect: monitorRect,
            workArea: workArea,
            startCenterOverride: reversalCenter,
            startVelocityOverride: reversalVelocity,
            startBlossomProgress: reversalBlossom,
            endBlossomProgress: endBlossomProgress,
            startScaleOverride: reversalScale,
            startOpacityOverride: reversalOpacity);
        _activeCompletion = onComplete;
        _isFlightActive = true;
        _clock.Restart();

        var carrier = EnsureCarrierWindowOnUi();
        carrier.SetCarrierSize(_carrierSize.Width, _carrierSize.Height);

        _lastSample = _activeTrajectory.Sample(0.0, _carrierSize.Width, _carrierSize.Height);
        PositionAndRenderCarrierOnUi(carrier, _lastSample);
        if (!carrier.IsVisible)
            carrier.Show();
        carrier.ApplyCaptureAffinity(_capturable);

        HookRenderingOnUi();
        ArmTimeoutWatchdogOnUi(generation, _activeTrajectory.DurationSeconds + 0.150);
    }

    public void CancelActiveFlight(bool invokeCompletion = false)
    {
        if (!_dispatcher.CheckAccess())
        {
            if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
                _dispatcher.Invoke(() => CancelActiveFlight(invokeCompletion));
            return;
        }

        unchecked { _flightGeneration++; }
        Action? completion = _activeCompletion;
        _activeCompletion = null;
        _isFlightActive = false;
        _clock.Stop();
        StopTimeoutWatchdogOnUi();
        UnhookRenderingOnUi();

        if (_carrierWindow is { } win)
        {
            win.ClearSurface();
            if (win.IsVisible)
                win.Hide();
        }

        if (invokeCompletion)
            completion?.Invoke();
    }

    internal void StepFrameForTesting(double elapsedSeconds)
    {
        if (!_isFlightActive || _carrierWindow is null)
            return;
        _lastSample = _activeTrajectory.Sample(elapsedSeconds, _carrierSize.Width, _carrierSize.Height);
        PositionAndRenderCarrierOnUi(_carrierWindow, _lastSample);
        if (_lastSample.IsComplete)
            CompleteActiveFlightOnUi(_flightGeneration);
    }

    private FlightCarrierWindow EnsureCarrierWindowOnUi()
    {
        if (_carrierWindow is null)
            _carrierWindow = new FlightCarrierWindow(_capturable);
        return _carrierWindow;
    }

    private void HookRenderingOnUi()
    {
        if (_renderingHooked)
            return;
        _renderingHooked = true;
        CompositionTarget.Rendering += OnCompositionRendering;
    }

    private void UnhookRenderingOnUi()
    {
        if (!_renderingHooked)
            return;
        _renderingHooked = false;
        CompositionTarget.Rendering -= OnCompositionRendering;
    }

    private void ArmTimeoutWatchdogOnUi(ulong expectedGeneration, double timeoutSeconds)
    {
        StopTimeoutWatchdogOnUi();
        _timeoutTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(Math.Max(0.1, timeoutSeconds))
        };
        _timeoutTimer.Tick += (_, _) =>
        {
            StopTimeoutWatchdogOnUi();
            if (_isFlightActive && _flightGeneration == expectedGeneration)
                CompleteActiveFlightOnUi(expectedGeneration);
        };
        _timeoutTimer.Start();
    }

    private void StopTimeoutWatchdogOnUi()
    {
        if (_timeoutTimer is not null)
        {
            _timeoutTimer.Stop();
            _timeoutTimer = null;
        }
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (!_isFlightActive || _disposed || _carrierWindow is null)
        {
            UnhookRenderingOnUi();
            return;
        }

        double elapsed = _clock.Elapsed.TotalSeconds;
        _lastSample = _activeTrajectory.Sample(elapsed, _carrierSize.Width, _carrierSize.Height);
        PositionAndRenderCarrierOnUi(_carrierWindow, _lastSample);

        if (_lastSample.IsComplete)
            CompleteActiveFlightOnUi(_flightGeneration);
    }

    private void CompleteActiveFlightOnUi(ulong expectedGeneration)
    {
        if (!_isFlightActive || _flightGeneration != expectedGeneration)
            return;

        Action? completion = _activeCompletion;
        _activeCompletion = null;
        _isFlightActive = false;
        _clock.Stop();
        StopTimeoutWatchdogOnUi();
        UnhookRenderingOnUi();

        if (_carrierWindow is { } win)
        {
            win.ClearSurface();
            if (win.IsVisible)
                win.Hide();
        }

        completion?.Invoke();
    }

    private void PositionAndRenderCarrierOnUi(FlightCarrierWindow carrier, ComposerFlightSample sample)
    {
        carrier.Left = sample.CenterX - _carrierSize.Width * 0.5;
        carrier.Top = sample.CenterY - _carrierSize.Height * 0.5;
        carrier.RenderFlightSample(sample, _carrierSize.Width, _carrierSize.Height, _capsuleWidth, _capsuleHeight, _blossomDiameter);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        void CleanupOnUi()
        {
            CancelActiveFlight(invokeCompletion: false);
            if (_carrierWindow is { } win)
            {
                _carrierWindow = null;
                try { win.Close(); } catch { }
            }
        }

        if (_dispatcher.CheckAccess())
            CleanupOnUi();
        else if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            _dispatcher.Invoke(CleanupOnUi);
    }

    /// <summary>
    /// Permanently click-through, non-activating transparent WPF flight carrier hosting a directional
    /// multi-tap motion-blur DrawingVisual surface (PR #61 Windows native equivalent of FlightCarrierPanel).
    /// </summary>
    private sealed class FlightCarrierWindow : Window
    {
        private const int GwlExStyle = -20;
        private const int WsExTransparent = 0x00000020;
        private const int WsExToolWindow = 0x00000080;
        private const int WsExNoActivate = 0x08000000;
        private const int WmMouseActivate = 0x0021;
        private const int MaNoActivate = 3;
        private const int WmNcHitTest = 0x0084;
        private const int HtTransparent = -1;

        private readonly FlightSurfaceVisualElement _surface = new();
        private bool _capturable;
        private nint _carrierHwnd;

        public FlightCarrierWindow(bool capturable)
        {
            _capturable = capturable;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            IsHitTestVisible = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Content = _surface;
            SourceInitialized += OnSourceInitialized;
        }

        public void SetCarrierSize(double width, double height)
        {
            Width = width;
            Height = height;
            _surface.Width = width;
            _surface.Height = height;
        }

        private void OnSourceInitialized(object? sender, EventArgs e)
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == nint.Zero)
                return;
            _carrierHwnd = hwnd;
            if (HwndSource.FromHwnd(hwnd) is { } source)
                source.AddHook(CarrierWndProc);
            int exStyle = GetWindowLongW(hwnd, GwlExStyle);
            _ = SetWindowLongW(hwnd, GwlExStyle, exStyle | WsExNoActivate | WsExTransparent | WsExToolWindow);
            ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, _capturable);
        }

        private static nint CarrierWndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
        {
            if (msg == WmMouseActivate)
            {
                handled = true;
                return (nint)MaNoActivate;
            }
            if (msg == WmNcHitTest)
            {
                handled = true;
                return (nint)HtTransparent;
            }
            return nint.Zero;
        }

        protected override void OnClosed(EventArgs e)
        {
            if (_carrierHwnd != nint.Zero && HwndSource.FromHwnd(_carrierHwnd) is { } source)
                source.RemoveHook(CarrierWndProc);
            _carrierHwnd = nint.Zero;
            SourceInitialized -= OnSourceInitialized;
            base.OnClosed(e);
        }

        public void ApplyCaptureAffinity(bool capturable)
        {
            _capturable = capturable;
            nint hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != nint.Zero)
                ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, capturable);
        }

        public void RenderFlightSample(
            ComposerFlightSample sample,
            double carrierWidth,
            double carrierHeight,
            double capsuleWidth,
            double capsuleHeight,
            double blossomDiameter) =>
            _surface.RenderSample(sample, carrierWidth, carrierHeight, capsuleWidth, capsuleHeight, blossomDiameter);

        public void ClearSurface() => _surface.Clear();

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern int GetWindowLongW(nint hwnd, int index);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern int SetWindowLongW(nint hwnd, int index, int newLong);
    }

    /// <summary>
    /// Tapered directional multi-tap motion-blur shutter renderer blending a crisp 12.5% center highlight
    /// along <c>(ShutterStreakX, ShutterStreakY)</c> with zero-cost stationary bypass (PR #61 dockShutter parity).
    /// </summary>
    private sealed class FlightSurfaceVisualElement : FrameworkElement
    {
        private const int BlurTapHalfCount = 5; // 11 symmetric tapered taps + 12.5% crisp center highlight
        private readonly VisualCollection _children;
        private readonly DrawingVisual _visual = new();

        public FlightSurfaceVisualElement()
        {
            _children = new VisualCollection(this) { _visual };
            IsHitTestVisible = false;
        }

        protected override int VisualChildrenCount => _children.Count;
        protected override Visual GetVisualChild(int index) => _children[index];

        public void Clear()
        {
            using DrawingContext dc = _visual.RenderOpen();
        }

        public void RenderSample(
            ComposerFlightSample sample,
            double carrierWidth,
            double carrierHeight,
            double capsuleWidth,
            double capsuleHeight,
            double blossomDiameter)
        {
            double w = ActualWidth > 0 ? ActualWidth : (double.IsFinite(Width) && Width > 0 ? Width : carrierWidth);
            double h = ActualHeight > 0 ? ActualHeight : (double.IsFinite(Height) && Height > 0 ? Height : carrierHeight);
            if (!double.IsFinite(w) || !double.IsFinite(h) || w < 8 || h < 8 || sample.Opacity <= 0.004)
            {
                Clear();
                return;
            }

            var surfaceState = new BlossomSurfaceState(
                BlossomProgress: sample.BlossomProgress,
                CapsuleWidth: capsuleWidth * sample.Scale,
                CapsuleHeight: capsuleHeight * sample.Scale,
                BlossomDiameter: blossomDiameter * sample.Scale,
                IsVoiceActive: true);
            var contour = new BlossomContour(surfaceState);
            BlossomPoint[] outline = contour.SampleOutline();
            double fit = contour.FitScale(w, h, outline);

            double cx = w * 0.5;
            double cy = h * 0.5;
            double streakLen = double.Hypot(sample.ShutterStreakX, sample.ShutterStreakY);

            using DrawingContext dc = _visual.RenderOpen();

            // Zero-cost stationary bypass when shutter streak is negligible (< 1.0 DIP).
            if (streakLen < 1.0)
            {
                DrawMorphLayer(dc, outline, cx, cy, fit, sample.Opacity, sample.BlossomProgress);
                return;
            }

            // Tapered directional multi-tap shutter pass (87.5% blurred streak + 12.5% crisp center highlight).
            double weightSum = 0.0;
            Span<double> weights = stackalloc double[BlurTapHalfCount * 2 + 1];
            for (int i = -BlurTapHalfCount; i <= BlurTapHalfCount; i++)
            {
                double t = i / (double)BlurTapHalfCount; // -1..+1
                double wt = Math.Exp(-1.6 * t * t);
                weights[i + BlurTapHalfCount] = wt;
                weightSum += wt;
            }

            for (int i = -BlurTapHalfCount; i <= BlurTapHalfCount; i++)
            {
                double t = i / (double)BlurTapHalfCount;
                double ox = cx + sample.ShutterStreakX * t;
                double oy = cy + sample.ShutterStreakY * t;
                double tapOpacity = sample.Opacity * 0.875 * (weights[i + BlurTapHalfCount] / weightSum) * 2.4;
                if (tapOpacity > 0.01)
                    DrawMorphLayer(dc, outline, ox, oy, fit, Math.Min(0.85, tapOpacity), sample.BlossomProgress);
            }

            // Crisp 12.5% center highlight keeps optical specular rim legible mid-flight.
            DrawMorphLayer(dc, outline, cx, cy, fit, Math.Min(1.0, sample.Opacity * 0.45), sample.BlossomProgress);
        }

        private static void DrawMorphLayer(
            DrawingContext dc,
            BlossomPoint[] outline,
            double cx,
            double cy,
            double scale,
            double opacity,
            double blossomProgress)
        {
            if (outline.Length == 0 || opacity <= 0.004)
                return;

            var geo = new StreamGeometry();
            using (StreamGeometryContext ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(cx + outline[0].X * scale, cy - outline[0].Y * scale), isFilled: true, isClosed: true);
                var pts = new Point[outline.Length - 1];
                for (int i = 1; i < outline.Length; i++)
                    pts[i - 1] = new Point(cx + outline[i].X * scale, cy - outline[i].Y * scale);
                ctx.PolyLineTo(pts, isStroked: true, isSmoothJoin: true);
            }
            geo.Freeze();

            byte alpha = (byte)Math.Clamp(Math.Round(opacity * 238.0), 0, 238);
            byte tintR = (byte)Math.Round(246.0 * (1.0 - blossomProgress) + 92.0 * blossomProgress);
            byte tintG = (byte)Math.Round(249.0 * (1.0 - blossomProgress) + 224.0 * blossomProgress);
            byte tintB = (byte)Math.Round(255.0);

            var fill = new RadialGradientBrush
            {
                Center = new Point(0.5, 0.45),
                GradientOrigin = new Point(0.46, 0.35),
                RadiusX = 0.62,
                RadiusY = 0.62
            };
            fill.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 0xFF, 0xFF, 0xFF), 0.0));
            fill.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, tintR, tintG, tintB), 0.72));
            fill.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(alpha * 0.9), 0x38, 0xBD, 0xF8), 1.0));
            fill.Freeze();

            var rim = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(Math.Round(opacity * 220.0), 0, 220), 0xFF, 0xFF, 0xFF));
            rim.Freeze();
            var pen = new Pen(rim, 1.25);
            pen.Freeze();

            dc.DrawGeometry(fill, pen, geo);
        }
    }
}
