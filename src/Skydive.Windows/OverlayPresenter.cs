using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Rec.709 relative luminance backdrop sampler and pill contrast resolver for desktop `ink text1` replies
/// (aligned 1:1 with macOS c68257b BackdropContrastResolver).
/// </summary>
public static class BackdropContrastResolver
{
    public const double DarkBackdropThreshold = 0.35;

    /// <summary>
    /// Normalized top-left anchor for sampling the backdrop behind the bottom-center narration capsule
    /// (`x = 0.46` centers the 8%-wide patch across `0.46..0.54`; `y = 0.82` samples `0.82..0.86`,
    /// matching the pill's real position ~68 DIP above the taskbar, aligned with macOS PR #23 dc25410).
    /// </summary>
    public const double NarrationCapsuleAnchorX = 0.46;
    public const double NarrationCapsuleAnchorY = 0.82;

    private static readonly HashSet<string> MonochromeTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "white", "black", "白", "黑", "白色", "黑色"
    };

    public static bool IsMonochromeOrDefaultColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
            return true;
        return MonochromeTokens.Contains(color.Trim());
    }

    public static double? SampleRelativeLuminanceBgra(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        double normalizedX,
        double normalizedY)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4 ||
            !double.IsFinite(normalizedX) || !double.IsFinite(normalizedY))
        {
            return null;
        }

        double nx = Math.Clamp(normalizedX, 0.0, 1.0);
        double ny = Math.Clamp(normalizedY, 0.0, 1.0);

        int patchW = Math.Min(width, Math.Clamp((int)Math.Round(width * 0.08), 4, 120));
        int patchH = Math.Min(height, Math.Clamp((int)Math.Round(height * 0.04), 4, 40));

        int x0 = Math.Clamp((int)Math.Floor(nx * width), 0, width - 1);
        int y0 = Math.Clamp((int)Math.Floor(ny * height), 0, height - 1);
        int cropW = Math.Max(1, Math.Min(patchW, width - x0));
        int cropH = Math.Max(1, Math.Min(patchH, height - y0));

        int stepX = Math.Max(1, cropW / 16);
        int stepY = Math.Max(1, cropH / 8);

        double sum = 0.0;
        int count = 0;
        for (int y = y0; y < y0 + cropH; y += stepY)
        {
            int rowOffset = y * width * 4;
            for (int x = x0; x < x0 + cropW; x += stepX)
            {
                int idx = rowOffset + x * 4;
                double b = bgra[idx] / 255.0;
                double g = bgra[idx + 1] / 255.0;
                double r = bgra[idx + 2] / 255.0;
                sum += 0.2126 * r + 0.7152 * g + 0.0722 * b;
                count++;
            }
        }

        return count > 0 ? Math.Clamp(sum / count, 0.0, 1.0) : null;
    }

    public static double? SampleRelativeLuminanceJpeg(byte[]? jpeg, double normalizedX, double normalizedY)
    {
        if (jpeg is not { Length: > 0 } || !double.IsFinite(normalizedX) || !double.IsFinite(normalizedY))
            return null;

        try
        {
            using var ms = new MemoryStream(jpeg, writable: false);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
                return null;
            BitmapSource frame = decoder.Frames[0];
            if (frame.Format != PixelFormats.Bgra32 && frame.Format != PixelFormats.Pbgra32)
                frame = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);

            int w = frame.PixelWidth;
            int h = frame.PixelHeight;
            if (w <= 0 || h <= 0)
                return null;

            byte[] bgra = new byte[w * h * 4];
            frame.CopyPixels(bgra, w * 4, 0);
            return SampleRelativeLuminanceBgra(bgra, w, h, normalizedX, normalizedY);
        }
        catch
        {
            return null;
        }
    }

    public static (string? Color, string? Background) ResolvePillContrast(
        string? entryColor,
        string? entryBackground,
        bool backgroundEnabled,
        bool explicitBackground,
        bool targetCanvasPresent,
        byte[]? backdropJpeg,
        double normalizedX,
        double normalizedY)
    {
        if (!backgroundEnabled || explicitBackground || targetCanvasPresent ||
            !IsMonochromeOrDefaultColor(entryColor) || backdropJpeg is not { Length: > 0 })
        {
            return (entryColor, entryBackground);
        }

        double? luma = SampleRelativeLuminanceJpeg(backdropJpeg, normalizedX, normalizedY);
        if (luma is null)
            return (entryColor, entryBackground);

        return luma.Value < DarkBackdropThreshold
            ? ("black", "white")
            : ("white", "black");
    }

    /// <summary>
    /// Resolves whether the bottom narration capsule should render as a pure white `#FFFFFF` pill
    /// with black text (`true`) over dark backdrops (`luma &lt; 0.35`), or as a pure black `#000000`
    /// pill with white text (`false`) over light backdrops / when no backdrop exists (PR #23).
    /// </summary>
    public static bool ResolveNarrationUsesLightPill(
        byte[]? backdropJpeg,
        double normalizedX = NarrationCapsuleAnchorX,
        double normalizedY = NarrationCapsuleAnchorY)
    {
        if (backdropJpeg is not { Length: > 0 })
            return false;

        double? luma = SampleRelativeLuminanceJpeg(backdropJpeg, normalizedX, normalizedY);
        return luma is { } value && value < DarkBackdropThreshold;
    }

    public static bool ResolveNarrationUsesLightPillBgra(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        double normalizedX = NarrationCapsuleAnchorX,
        double normalizedY = NarrationCapsuleAnchorY)
    {
        double? luma = SampleRelativeLuminanceBgra(bgra, width, height, normalizedX, normalizedY);
        return luma is { } value && value < DarkBackdropThreshold;
    }

    /// <summary>
    /// Reads whether Windows Apps dark theme is currently enabled via HKCU Personalize\AppsUseLightTheme.
    /// </summary>
    public static bool IsWindowsDarkThemeEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int appsUseLight)
                return appsUseLight == 0;
        }
        catch
        {
            // Fall back safely to light theme on restricted environments.
        }
        return false;
    }

    /// <summary>
    /// Resolves whether the backdrop around physical click pixel <paramref name="point"/> is dark
    /// (aligned 1:1 with macOS PR #43 `DesktopSession.resolveClickIsDarkBackdrop(at:)` + cross-display bounds guard).
    /// Points outside <paramref name="activeFrame"/>.<c>DesktopBounds</c> never clamp to the display edges
    /// and instead fall back to Windows system appearance.
    /// </summary>
    public static bool ResolveClickIsDarkBackdrop(
        DesktopPixel point,
        CapturedFrame? activeFrame,
        bool? systemDarkModeOverride = null)
    {
        if (activeFrame is { DesktopBounds.IsValid: true } frame &&
            frame.EffectiveBackdropJpeg is { Length: > 0 } backdrop &&
            ClickEffectWindowFilter.ContainsPixel(frame.DesktopBounds, point))
        {
            var b = frame.DesktopBounds;
            double relX = (point.X - b.Left) / (double)b.Width;
            double relY = (point.Y - b.Top) / (double)b.Height;
            double nx = Math.Clamp(relX - 0.04, 0.0, 1.0);
            double ny = Math.Clamp(relY - 0.02, 0.0, 1.0);
            double? luma = SampleRelativeLuminanceJpeg(backdrop, nx, ny);
            if (luma.HasValue)
                return luma.Value < DarkBackdropThreshold;
        }

        return systemDarkModeOverride ?? IsWindowsDarkThemeEnabled();
    }
}

/// <summary>
/// Coordinates DesktopCanvasWindow and AgentCursorWindow on the WPF Dispatcher, translating
/// screenshot-space overlay WireCommands (including ROI-zoomed frames) into physical desktop pixels.
/// </summary>
public sealed class OverlayPresenter : IOverlayPresenter, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly ConcurrentDictionary<Guid, long> _streamingClearEpochById = new();
    private readonly ClickEffectRippleStore _clickRippleStore = new(ClickEffectStyle.Aurora);
    private readonly InkLayerEngine _inkLayer = new();
    private volatile DesktopCanvasWindow? _canvas;
    private volatile AgentCursorWindow? _cursor;
    private volatile UserCursorAnchorWindow? _userCursorAnchor;
    private long _cursorDismissEpoch;
    private bool _systemEventsSubscribed;
    private volatile bool _overlayCapturable = ScreenCaptureService.DefaultOverlayCapturable;
    private int? _activeExternalAppPid;
    private nint _activeDisplayHandle;
    private PixelRect? _activeDisplayBoundsPhys;
    private ScreenshotMap? _lastCoordinateSpace;
    private long _desktopClearEpoch;
    private bool _disposed;
    private readonly object _faceTrackingGate = new();
    private FaceAnchorTracker? _faceTracker;
    private WinRtScreenFaceDetector? _winRtFaceDetector;
    private ScreenCaptureService? _faceCaptureService;

    internal FaceAnchorTracker? FaceTrackerForTesting
    {
        get { lock (_faceTrackingGate) return _faceTracker; }
    }

    public nint ActiveDisplayHandle => _activeDisplayHandle;
    public InkLayerEngine InkLayer => _inkLayer;
    public ClickEffectRippleStore ClickRipples => _clickRippleStore;
    public ClickEffectStyle ClickEffectStyle
    {
        get => _clickRippleStore.Style;
        set => _clickRippleStore.Style = value;
    }

    /// <summary>When true, live clicks query Win32 window Z-order for crisp window edge-glow bounds (PR #43).</summary>
    public bool UseLiveWindowLookup { get; set; } = true;

    internal Func<DesktopPixel, LiveWindowLookupResult>? LiveWindowLookupOverrideForTesting { get; set; }
    internal bool? SystemDarkModeOverrideForTesting { get; set; }
    internal ScreenshotMap? CurrentCoordinateSpaceForTesting => _lastCoordinateSpace;

    /// <summary>Optional provider returning the frontmost external app for desktop answer ownership.</summary>
    public Func<int?>? ExternalAppPidProvider { get; set; }

    /// <summary>When true, pen/polyline/line/arrow/circle strokes draw progressively at 60fps with cursor nib tracking.</summary>
    public bool AnimateStrokes { get; set; } = true;

    public event Action<IReadOnlySet<string>>? ShapeGroupDismissed;
    public event Action<IReadOnlySet<string>, nint?>? ShapeGroupDismissedWithDisplay;
    public event Action<string>? LabelDismissed;
    public event Action<string, nint?>? PlatterDismissed;
    public event Action<string>? StreamingInkTextDismissed;

    /// <summary>
    /// Controls whether overlay windows (desktop canvas and agent cursor) are visible to screen capture/recording
    /// (<c>WDA_NONE</c> when true, <c>WDA_EXCLUDEFROMCAPTURE</c> when false). Propagates immediately to live windows.
    /// </summary>
    public bool OverlayCapturable
    {
        get => _overlayCapturable;
        set
        {
            _overlayCapturable = value;
            if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
                return;
            if (_canvas is null && _cursor is null && _userCursorAnchor is null)
                return;

            void Propagate()
            {
                if (_disposed)
                    return;
                _canvas?.ApplyCaptureAffinity(value);
                _cursor?.ApplyCaptureAffinity(value);
                _userCursorAnchor?.ApplyCaptureAffinity(value);
            }

            if (_dispatcher.CheckAccess())
                Propagate();
            else
                _ = _dispatcher.BeginInvoke(Propagate);
        }
    }

    /// <summary>
    /// Default stroke playback speed in DPI-independent logical points/DIPs per second (aligned 1:1 with macOS
    /// InkPlayback.defaultSpeed = 800.0 pt/s, automatically scaled by display DPI so visual cm/s matches across 100%/150%/200% displays).
    /// </summary>
    public double DefaultStrokeSpeedPtPerSec { get; set; } = 800.0;

    public event Action<StyleAnswerAction>? AnswerStyleChanged;
    public event Action<CursorDismissReason>? SystemEnvironmentCursorDismissed;
    public event Action<WireCommand>? PersistentVisualMutated;

    public bool HasPendingOverlayPublish => !_disposed && _canvas?.HasPendingPersistentPublish == true;

    public OverlayPresenter(Dispatcher? dispatcher = null)
    {
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        try
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnSystemDisplaySettingsChanged;
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;
            _systemEventsSubscribed = true;
        }
        catch
        {
            _systemEventsSubscribed = false;
        }
    }

    private void OnSystemDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (SystemEnvironmentCursorDismissed is { } handler)
            handler(CursorDismissReason.SystemEnvironmentChanged);
        else
            DismissCursorsForEpoch(Interlocked.Increment(ref _cursorDismissEpoch));
        ForceReconcileFaceAnchors();
    }

    private void OnSystemPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
            StopFaceTracking();
        if (e.Mode is Microsoft.Win32.PowerModes.Suspend or Microsoft.Win32.PowerModes.Resume)
        {
            if (SystemEnvironmentCursorDismissed is { } handler)
                handler(CursorDismissReason.SystemEnvironmentChanged);
            else
                DismissCursorsForEpoch(Interlocked.Increment(ref _cursorDismissEpoch));
        }
    }

    public async Task<ToolExecutionResult> ApplyOverlayAsync(
        WireCommand command,
        CapturedFrame? activeFrame,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        ct.ThrowIfCancellationRequested();

        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return ToolExecutionResult.Failure("overlay_disposed", "Overlay presenter is no longer active.");

        ScreenshotMap? map = ResolveScreenshotMap(activeFrame);
        if (map is { ImageWidth: > 0, ImageHeight: > 0 } m)
            _inkLayer.PictureSize = (m.ImageWidth, m.ImageHeight);
        else if (activeFrame is { ImageWidth: > 0, ImageHeight: > 0 } f)
            _inkLayer.PictureSize = (f.ImageWidth, f.ImageHeight);

        if (AnimateStrokes && command.Action is DrawShapeAction { Gesture: InkGestureKind.Stroke } shape)
            return await ApplyAnimatedShapeAsync(command, shape, map, ct).ConfigureAwait(false);

        return await InvokeOnUiAsync(() => ApplyOverlayOnUi(command, map, activeFrame), ct).ConfigureAwait(false);
    }

    private async Task<ToolExecutionResult> ApplyAnimatedShapeAsync(
        WireCommand sourceCommand,
        DrawShapeAction shape,
        ScreenshotMap? map,
        CancellationToken ct)
    {
        var mappedPoints = new List<(double X, double Y)>(shape.Points.Count);
        foreach (var pt in shape.Points)
            mappedPoints.Add(MapPoint(pt.X, pt.Y, map));

        double? mappedRadius = shape.Radius.HasValue ? MapScalarLength(shape.Radius.Value, map) : null;
        var translated = shape with { Points = mappedPoints, Radius = mappedRadius };
        string kind = (shape.Kind ?? string.Empty).Trim().ToLowerInvariant();

        bool isFilledPolyline = kind == "polyline" && SkydiveWireProtocol.IsVisibleFillToken(shape.Fill);
        bool isFreehandPath = !isFilledPolyline &&
                              (kind.StartsWith("pen", StringComparison.Ordinal) ||
                               kind is "polyline" or "line" or "arrow") &&
                              mappedPoints.Count >= 2;
        bool isCircle = kind == "circle" && mappedPoints.Count >= 1 && mappedRadius is > 4;

        if (!isFreehandPath && !isCircle)
        {
            return await InvokeOnUiAsync(() =>
            {
                string id = EnsureCanvasOnUi().DrawShape(translated, ownerPid: ResolveDesktopOwnerPid());
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new
                {
                    ok = true, tool = "draw_shape", id, kind = shape.Kind, group = shape.Group, points = mappedPoints.Count
                }));
            }, ct).ConfigureAwait(false);
        }

        // Build smooth progressive frames along path length (or circle circumference) at ~60fps using DPI-independent pt/s
        // aligned 1:1 with macOS InkPlayback (default 800 pt/s, optional LLM @1..@10000 pt/s override).
        const double frameMs = 16.0;
        double dpiScale = await InvokeOnUiAsync(() =>
        {
            var canvas = EnsureCanvasOnUi();
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(canvas);
            return Math.Max(1.0, (dpi.DpiScaleX + dpi.DpiScaleY) * 0.5);
        }, ct).ConfigureAwait(false);
        double speedPtPerSec = shape.Speed is { } llmSpeed && double.IsFinite(llmSpeed)
            ? Math.Clamp(llmSpeed, 1.0, 10_000.0)
            : Math.Clamp(DefaultStrokeSpeedPtPerSec, 1.0, 10_000.0);
        double speedPxPerSec = speedPtPerSec * dpiScale;

        ShapeSceneItem? previous = null;
        long cursorEpoch = Volatile.Read(ref _cursorDismissEpoch);
        long clearEpoch = Volatile.Read(ref _desktopClearEpoch);
        bool desktop = string.IsNullOrWhiteSpace(translated.CanvasId);
        Task<bool> DrawFrame(DrawShapeAction frame, DesktopPixel tip) => InvokeOnUiAsync(() =>
        {
            if (_disposed || (desktop && Volatile.Read(ref _desktopClearEpoch) != clearEpoch))
                return false;
            bool first = previous is null;
            int? owner = first ? ResolveDesktopOwnerPid() : previous!.OwnerPid;
            previous = EnsureCanvasOnUi().DrawAnimationFrameOnUi(frame, previous, owner);
            if (previous is null)
                return false;
            if (first)
                PersistentVisualMutated?.Invoke(sourceCommand);
            if (Volatile.Read(ref _cursorDismissEpoch) == cursorEpoch)
                EnsureCursorOnUi().MoveToPixel(tip, clickPulse: false, cursorEpoch);
            return true;
        }, ct);

        if (isCircle)
        {
            var center = mappedPoints[0];
            double radius = mappedRadius!.Value;
            double circumference = 2.0 * Math.PI * radius;
            double totalMs = Math.Clamp(circumference / speedPxPerSec * 1000.0, 80.0, 1500.0);
            int steps = Math.Clamp((int)Math.Round(totalMs / frameMs), 5, 60);
            string shapeId = string.IsNullOrWhiteSpace(translated.Id) ? $"shape-anim-{Guid.NewGuid():N}"[..18] : translated.Id.Trim();
            for (int step = 1; step <= steps; step++)
            {
                ct.ThrowIfCancellationRequested();
                double progress = step / (double)steps;
                double sweepDeg = 360.0 * progress;
                double rad = (sweepDeg - 90.0) * Math.PI / 180.0;
                var nib = new DesktopPixel(
                    (int)Math.Round(center.X + radius * Math.Cos(rad)),
                    (int)Math.Round(center.Y + radius * Math.Sin(rad)));

                var frameAction = step == steps
                    ? translated with { Id = shapeId }
                    : translated with { Id = shapeId, Kind = "arc", StartAngle = -90.0, EndAngle = -90.0 + sweepDeg };

                if (!await DrawFrame(frameAction, nib).ConfigureAwait(false))
                    break;

                if (step < steps)
                    await Task.Delay((int)frameMs, ct).ConfigureAwait(false);
            }

            return ToolExecutionResult.Success(JsonSerializer.Serialize(new
            {
                ok = true, tool = "draw_shape", id = shapeId, kind = shape.Kind, group = shape.Group, points = mappedPoints.Count, speed_pt_s = speedPtPerSec
            }));
        }

        // Progressive path drawing for pen / pen2..7 / polyline / line / arrow
        var segLengths = new double[mappedPoints.Count - 1];
        double totalLength = 0;
        for (int i = 0; i < segLengths.Length; i++)
        {
            double len = double.Hypot(
                mappedPoints[i + 1].X - mappedPoints[i].X,
                mappedPoints[i + 1].Y - mappedPoints[i].Y);
            segLengths[i] = len;
            totalLength += len;
        }

        if (totalLength < 2.0)
        {
            return await InvokeOnUiAsync(() =>
            {
                string id = EnsureCanvasOnUi().DrawShape(translated, ownerPid: ResolveDesktopOwnerPid());
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new
                {
                    ok = true, tool = "draw_shape", id, kind = shape.Kind, group = shape.Group, points = mappedPoints.Count
                }));
            }, ct).ConfigureAwait(false);
        }

        double durationMs = Math.Clamp(totalLength / speedPxPerSec * 1000.0, 80.0, 1500.0);
        int totalSteps = Math.Clamp((int)Math.Round(durationMs / frameMs), 5, 60);
        string assignedId = string.IsNullOrWhiteSpace(translated.Id)
            ? (ShapeSceneItem.IsPenKind(kind) ? $"ink_{Guid.NewGuid():N}"[..12] : $"shape-anim-{Guid.NewGuid():N}"[..18])
            : translated.Id.Trim();

        for (int step = 1; step <= totalSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            double targetDist = totalLength * (step / (double)totalSteps);
            var partial = SamplePathPrefix(mappedPoints, segLengths, targetDist, out var tip);
            var partialAction = translated with { Id = assignedId, Points = partial };
            var tipPixel = new DesktopPixel((int)Math.Round(tip.X), (int)Math.Round(tip.Y));
            if (!await DrawFrame(partialAction, tipPixel).ConfigureAwait(false))
                break;

            if (step < totalSteps)
                await Task.Delay((int)frameMs, ct).ConfigureAwait(false);
        }

        return ToolExecutionResult.Success(JsonSerializer.Serialize(new
        {
            ok = true,
            tool = "draw_shape",
            id = assignedId,
            kind = shape.Kind,
            group = shape.Group,
            points = mappedPoints.Count,
            speed_pt_s = speedPtPerSec
        }));
    }

    private static List<(double X, double Y)> SamplePathPrefix(
        List<(double X, double Y)> points,
        double[] segLengths,
        double targetDist,
        out (double X, double Y) tip)
    {
        var result = new List<(double X, double Y)>(points.Count) { points[0] };
        double accum = 0;
        for (int i = 0; i < segLengths.Length; i++)
        {
            double len = segLengths[i];
            if (accum + len <= targetDist || len <= 1e-6)
            {
                result.Add(points[i + 1]);
                accum += len;
                if (i == segLengths.Length - 1)
                {
                    tip = points[^1];
                    return result;
                }
            }
            else
            {
                double t = Math.Clamp((targetDist - accum) / len, 0.0, 1.0);
                var interp = (
                    X: points[i].X + (points[i + 1].X - points[i].X) * t,
                    Y: points[i].Y + (points[i + 1].Y - points[i].Y) * t);
                result.Add(interp);
                tip = interp;
                return result;
            }
        }
        tip = points[^1];
        return result;
    }

    public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) =>
        ShowAgentCursorAsync(pixel, clickPulse, activeFrame: null, ct);

    public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CapturedFrame? activeFrame, CancellationToken ct) =>
        ShowAgentCursorAsync(pixel, clickPulse, activeFrame, Volatile.Read(ref _cursorDismissEpoch), ct);

    public async Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CapturedFrame? activeFrame, long dismissEpoch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished ||
            !TryAdvanceCursorEpoch(dismissEpoch))
            return;

        ClickRipple? ripple = null;
        if (clickPulse)
        {
            if (_clickRippleStore.Style == ClickEffectStyle.Off)
            {
                _ = _clickRippleStore.Trigger(pixel.X, pixel.Y);
            }
            else
            {
                PixelRect? windowRect = ResolveClickTargetWindowRect(pixel, activeFrame);
                bool isDark = ResolveClickIsDarkBackdrop(pixel, activeFrame);
                ripple = _clickRippleStore.Trigger(pixel.X, pixel.Y, windowRect, isDark);
                if (ripple is not null)
                    ScheduleRippleExpiry(ripple.Id, ripple.DurationSeconds);
            }
        }

        PixelRect? owningDisplayBounds = activeFrame is { DesktopBounds.IsValid: true } f &&
                                         ClickEffectWindowFilter.ContainsPixel(f.DesktopBounds, pixel)
            ? f.DesktopBounds
            : null;

        await InvokeOnUiAsync(() =>
        {
            if (_disposed || Volatile.Read(ref _cursorDismissEpoch) != dismissEpoch)
                return;
            var cursor = EnsureCursorOnUi();
            cursor.MoveToPixel(pixel, clickPulse, dismissEpoch);
            if (ripple is not null)
                EnsureCanvasOnUi().TriggerClickRipple(ripple, owningDisplayBounds);
        }, ct).ConfigureAwait(false);
    }

    public PixelRect? ResolveClickTargetWindowRect(
        DesktopPixel point,
        CapturedFrame? activeFrame = null,
        Func<DesktopPixel, LiveWindowLookupResult>? liveWindowLookup = null)
    {
        var lookup = liveWindowLookup ?? LiveWindowLookupOverrideForTesting ?? ClickEffectWindowResolver.ResolveLiveTargetWindow;
        return ClickEffectWindowFilter.ResolveWithFallback(
            point,
            liveLookupEnabled: UseLiveWindowLookup,
            liveLookup: lookup,
            fallbackWindowBounds: activeFrame?.WindowBounds);
    }

    public bool ResolveClickIsDarkBackdrop(DesktopPixel point, CapturedFrame? activeFrame = null) =>
        BackdropContrastResolver.ResolveClickIsDarkBackdrop(point, activeFrame, SystemDarkModeOverrideForTesting);

    /// <summary>
    /// Triggers a live Aurora / Spark / Classic click effect at physical pixel <paramref name="point"/>
    /// (used by tray "预览点击动效" and deterministic UI tests).
    /// </summary>
    public ClickRipple? TriggerClickRipple(
        DesktopPixel point,
        PixelRect? targetWindowRect = null,
        bool isDarkBackdrop = false,
        ClickEffectStyle? overrideStyle = null,
        PixelRect? owningDisplayBounds = null)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return null;

        var ripple = _clickRippleStore.Trigger(point.X, point.Y, targetWindowRect, isDarkBackdrop, overrideStyle);
        if (ripple is null)
            return null;

        ScheduleRippleExpiry(ripple.Id, ripple.DurationSeconds);

        void RenderOnUi()
        {
            if (_disposed)
                return;
            EnsureCanvasOnUi().TriggerClickRipple(ripple, owningDisplayBounds);
        }

        if (_dispatcher.CheckAccess())
            RenderOnUi();
        else
            _dispatcher.Invoke(RenderOnUi);

        return ripple;
    }

    private void ScheduleRippleExpiry(Guid rippleId, double durationSeconds)
    {
        int delayMs = Math.Max(50, (int)Math.Ceiling((durationSeconds + 0.08) * 1000.0));
        _ = Task.Delay(delayMs).ContinueWith(t =>
        {
            _ = t;
            if (_disposed)
                return;
            _clickRippleStore.TryRemove(rippleId);
            if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
                _ = _dispatcher.InvokeAsync(() => _canvas?.PruneExpiredClickRipples());
        }, TaskScheduler.Default);
    }

    public async Task HideAgentCursorAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        long targetEpoch = Volatile.Read(ref _cursorDismissEpoch);
        await InvokeOnUiAsync(() =>
        {
            _cursor?.HideCursor(targetEpoch);
        }, ct).ConfigureAwait(false);
    }

    public async Task ShowUserCursorAnchorAsync(DesktopPixel pixel, long dismissEpoch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        if (!TryAdvanceCursorEpoch(dismissEpoch))
            return;

        await InvokeOnUiAsync(() =>
        {
            if (_disposed || Volatile.Read(ref _cursorDismissEpoch) > dismissEpoch)
                return;
            EnsureUserCursorAnchorOnUi().PinAtPixel(pixel, dismissEpoch);
        }, ct).ConfigureAwait(false);
    }

    public async Task HideUserCursorAnchorAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        long targetEpoch = Volatile.Read(ref _cursorDismissEpoch);
        await InvokeOnUiAsync(() =>
        {
            _userCursorAnchor?.HideAnchor(targetEpoch);
        }, ct).ConfigureAwait(false);
    }

    private bool TryAdvanceCursorEpoch(long newEpoch)
    {
        long observed;
        do
        {
            observed = Volatile.Read(ref _cursorDismissEpoch);
            if (newEpoch <= observed)
                return newEpoch == observed;
        }
        while (Interlocked.CompareExchange(ref _cursorDismissEpoch, newEpoch, observed) != observed);
        return true;
    }

    public void DismissCursorsForEpoch(long newEpoch)
    {
        if (!TryAdvanceCursorEpoch(newEpoch) || _disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        void HideBothOnUi()
        {
            if (_disposed)
                return;
            // A zero-wait handoff can present the next epoch before this queued dismissal runs.
            if (_cursor is { } cursor && cursor.VisibleEpoch < newEpoch)
                cursor.HideCursor();
            if (_userCursorAnchor is { } anchor && anchor.VisibleEpoch < newEpoch)
                anchor.HideAnchor();
        }

        if (_dispatcher.CheckAccess())
            HideBothOnUi();
        else
            _ = _dispatcher.BeginInvoke(HideBothOnUi);
    }

    public string DescribeVisibleOverlays() => _canvas?.DescribeVisibleOverlays() ?? string.Empty;
    public bool HasEphemeralDesktopInkTexts => _canvas?.HasEphemeralDesktopInkTexts ?? false;

    internal DesktopCanvasWindow? CanvasWindowForTesting => _canvas;
    internal AgentCursorWindow? CursorWindowForTesting => _cursor;
    internal UserCursorAnchorWindow? UserCursorAnchorWindowForTesting => _userCursorAnchor;
    internal bool SystemEventsSubscribedForTesting => _systemEventsSubscribed;

    internal DesktopCanvasWindow EnsureCanvasForTesting() =>
        _dispatcher.CheckAccess() ? EnsureCanvasOnUi() : _dispatcher.Invoke(EnsureCanvasOnUi);

    internal AgentCursorWindow EnsureCursorForTesting() =>
        _dispatcher.CheckAccess() ? EnsureCursorOnUi() : _dispatcher.Invoke(EnsureCursorOnUi);

    internal UserCursorAnchorWindow EnsureUserCursorAnchorForTesting() =>
        _dispatcher.CheckAccess() ? EnsureUserCursorAnchorOnUi() : _dispatcher.Invoke(EnsureUserCursorAnchorOnUi);

    public void UpdateCoordinateSpace(CapturedFrame frame)
    {
        if (frame is null)
            return;
        _lastCoordinateSpace = ResolveScreenshotMap(frame);
        if (frame.DesktopBounds.IsValid)
        {
            _activeDisplayBoundsPhys = frame.DesktopBounds;
            if (_canvas is { } canvas)
                canvas.ActiveDisplayBoundsPhysical = frame.DesktopBounds;
        }
    }

    public void SetActiveDisplay(nint displayHandle)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        void Switch()
        {
            _activeDisplayHandle = displayHandle;
            _inkLayer.ActiveDisplayHandle = displayHandle;
            if (_canvas is not { } canvas)
                return;
            canvas.ActiveDisplayHandle = displayHandle;
            if (_activeDisplayBoundsPhys is { IsValid: true } b)
                canvas.ActiveDisplayBoundsPhysical = b;
        }
        if (_dispatcher.CheckAccess())
            Switch();
        else
            _dispatcher.Invoke(Switch);
    }

    public void SyncOverlayState()
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        _canvas?.SyncOverlayState();
    }

    public Task<bool> EnsurePersistentOverlaysPublishedForCaptureAsync(
        CancellationToken ct = default,
        Action? onRenderCompleteBeforeDwmFlush = null)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return Task.FromResult(false);
        return _canvas is { } canvas
            ? canvas.EnsurePublishedForCaptureAsync(ct, onRenderCompleteBeforeDwmFlush)
            : Task.FromResult(false);
    }

    public bool RemoveShapeGroup(IReadOnlySet<string> shapeIds) => RemoveShapeGroup(shapeIds, desktopOnly: false, displayHandle: null, exactDisplayMatch: false);

    public bool RemoveShapeGroup(IReadOnlySet<string> shapeIds, bool desktopOnly, nint? displayHandle = null, bool exactDisplayMatch = false)
    {
        if (_disposed || shapeIds is null || shapeIds.Count == 0 ||
            _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return false;
        }

        _inkLayer.RemoveStrokesById(shapeIds, displayHandle, desktopOnly: desktopOnly, exactDisplayMatch: exactDisplayMatch);
        return _canvas?.RemoveShapeGroup(shapeIds, desktopOnly: desktopOnly, displayHandle: displayHandle, exactDisplayMatch: exactDisplayMatch) ?? false;
    }

    public bool RemoveLabel(string labelId) => RemoveLabel(labelId, source: null, desktopOnly: false, displayHandle: null, exactDisplayMatch: false);

    public bool RemoveLabel(string labelId, FloatingLabelSource? source) => RemoveLabel(labelId, source, desktopOnly: false, displayHandle: null, exactDisplayMatch: false);

    public bool RemoveLabel(string labelId, FloatingLabelSource? source, bool desktopOnly, nint? displayHandle = null, bool exactDisplayMatch = false, int? ownerPid = null, bool matchOwner = false)
    {
        if (_disposed || string.IsNullOrWhiteSpace(labelId) ||
            _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return false;
        }

        return _canvas?.RemoveLabel(labelId, source, desktopOnly, displayHandle, exactDisplayMatch, ownerPid, matchOwner) ?? false;
    }

    public bool ProjectStreamingInkText1(Guid streamingId, PartialInkText1Preview preview, CapturedFrame? activeFrame)
    {
        if (_disposed || preview is null || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return false;

        ScreenshotMap? map = ResolveScreenshotMap(activeFrame);
        if (map is { ImageWidth: > 0, ImageHeight: > 0 } m)
            _inkLayer.PictureSize = (m.ImageWidth, m.ImageHeight);
        else if (activeFrame is { ImageWidth: > 0, ImageHeight: > 0 } f)
            _inkLayer.PictureSize = (f.ImageWidth, f.ImageHeight);

        bool ApplyOnUi()
        {
            if (_disposed)
                return false;

            var canvas = EnsureCanvasOnUi();
            var pos = MapPoint(preview.X, preview.Y, map);
            // PR #129 R1 P1 #8: Resolve effective CanvasId ONCE from mapped physical position BEFORE writing
            // InkLayerEngine OR DesktopCanvasWindow so both layers always agree on Canvas vs Desktop scope!
            string? effectiveCanvasId = !string.IsNullOrWhiteSpace(preview.CanvasId)
                ? preview.CanvasId.Trim()
                : canvas.FindEnclosingCanvasId(pos.X, pos.Y);
            bool isDesktopScoped = string.IsNullOrWhiteSpace(effectiveCanvasId);

            long currentClearEpoch = Volatile.Read(ref _desktopClearEpoch);
            bool updating = _streamingClearEpochById.TryGetValue(streamingId, out long frozenClearEpoch);
            var prior = updating ? _inkLayer.Texts.FirstOrDefault(t => t.Id == streamingId && t.IsStreaming) : null;
            // A replacement can retire one stream without invalidating other displays' streams.
            if (updating && (prior is null || (isDesktopScoped && currentClearEpoch != frozenClearEpoch)))
                return false;

            int? ownerPid = prior is not null ? prior.OwnerPid : isDesktopScoped ? ResolveDesktopOwnerPid() : null;
            string canonicalId = InkTextRecord.FormatSyncId(streamingId);
            (double resolvedX, double resolvedY) = NormalizePictureCoordinates(preview.X, preview.Y, map);
            if (isDesktopScoped && string.IsNullOrWhiteSpace(preview.Id))
            {
                var preferred = prior is not null ? new OverlayPoint(prior.AnchorX, prior.AnchorY) : (OverlayPoint?)null;
                (resolvedX, resolvedY, _) = ResolveEphemeralDesktopInkText1AnchorOnUi(
                    canvas, resolvedX, resolvedY, preview.Text, preview.Size, preview.Size.HasValue, ownerPid, map, preferred, canonicalId, isStreaming: true);
            }
            bool anchorRelocated = prior is not null &&
                                   Math.Sqrt(Math.Pow(resolvedX - prior.AnchorX, 2) + Math.Pow(resolvedY - prior.AnchorY, 2)) > 0.5;

            OverlayRect? streamPhysBounds = isDesktopScoped
                ? EvaluateDesktopInkActualPhysicalRectOnUi(canvas, resolvedX, resolvedY, preview.Text, preview.Size, preview.Size.HasValue,
                    _inkLayer.ResolveText1Background(preview.Color, preview.Background).Enabled, map, isStreaming: true)
                : null;
            string? streamSpaceKey = isDesktopScoped ? BuildFrameSpaceKey(map) : null;

            InkTextRecord entry;
            try
            {
                entry = _inkLayer.BeginOrUpdateStreamingText1(
                    id: streamingId,
                    x: resolvedX,
                    y: resolvedY,
                    text: preview.Text,
                    color: preview.Color,
                    size: preview.Size,
                    explicitCanvasId: effectiveCanvasId,
                    explicitBackground: preview.Background,
                    ownerPid: ownerPid,
                    persistentName: preview.Id,
                    physicalBounds: streamPhysBounds,
                    frameSpaceKey: streamSpaceKey,
                    trackFace: preview.TrackFace && isDesktopScoped);
            }
            catch (AssistantException)
            {
                return false;
            }
            _streamingClearEpochById[streamingId] = currentClearEpoch;

            var syntheticAction = new LabelAction(
                X: resolvedX,
                Y: resolvedY,
                Text: preview.Text,
                Color: preview.Color,
                Style: null,
                Size: preview.Size,
                Emphasized: preview.Emphasized,
                Background: preview.Background,
                Id: canonicalId,
                CanvasId: effectiveCanvasId,
                HasExplicitPixelSize: preview.Size.HasValue,
                IsInkText: true,
                BackgroundEnabled: !string.Equals(preview.Background, "off", StringComparison.OrdinalIgnoreCase),
                ExplicitBackground: !string.IsNullOrWhiteSpace(preview.Background) && !string.Equals(preview.Background, "off", StringComparison.OrdinalIgnoreCase),
                TrackFace: entry.TrackFace);

            ApplyLabelOnUi(syntheticAction, map, activeFrame, entry, skipAnchorAvoidance: true, anchorRelocated: anchorRelocated, alreadyNormalized: true);
            return true;
        }

        return _dispatcher.CheckAccess() ? ApplyOnUi() : _dispatcher.Invoke(ApplyOnUi);
    }

    public async Task<ToolExecutionResult> FinalizeStreamingInkText1Async(
        Guid streamingId,
        WireCommand command,
        CapturedFrame? activeFrame,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        ct.ThrowIfCancellationRequested();

        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return ToolExecutionResult.Failure("overlay_disposed", "Overlay presenter is no longer active.");

        if (command.Action is not LabelAction { IsInkText: true } label)
            return await ApplyOverlayAsync(command, activeFrame, ct).ConfigureAwait(false);

        ScreenshotMap? map = ResolveScreenshotMap(activeFrame);
        if (map is { ImageWidth: > 0, ImageHeight: > 0 } m)
            _inkLayer.PictureSize = (m.ImageWidth, m.ImageHeight);
        else if (activeFrame is { ImageWidth: > 0, ImageHeight: > 0 } f)
            _inkLayer.PictureSize = (f.ImageWidth, f.ImageHeight);

        string canonicalId = InkTextRecord.FormatSyncId(streamingId);

        // PR #129 R1 P1 #7/#8: Perform effectiveCanvasId resolution, clear-epoch + liveness check,
        // InkLayerEngine finalization, and WPF UI commit atomically inside the Dispatcher so a platter close
        // or user clear-all queued between newline and Final can NEVER resurrect the dismissed pill!
        return await InvokeOnUiAsync(() =>
        {
            if (_disposed)
                return ToolExecutionResult.Failure("overlay_disposed", "Overlay presenter is no longer active.");

            var canvas = EnsureCanvasOnUi();
            var pos = MapPoint(label.X, label.Y, map);
            string? effectiveCanvasId = !string.IsNullOrWhiteSpace(label.CanvasId)
                ? label.CanvasId.Trim()
                : canvas.FindEnclosingCanvasId(pos.X, pos.Y);
            bool isDesktopScoped = string.IsNullOrWhiteSpace(effectiveCanvasId);

            bool hadEpoch = _streamingClearEpochById.TryRemove(streamingId, out long frozenEpoch);
            if (isDesktopScoped && hadEpoch && Volatile.Read(ref _desktopClearEpoch) != frozenEpoch)
            {
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, tool = "ink_text1", id = canonicalId, skipped = "cleared_by_user" }));
            }

            // If this streaming preview was already dismissed or cancelled (e.g. via platter close, hover ×,
            // CancelStreamingInkText1, or desktop clear-all) before Final ran, it is no longer an active streaming
            // entry in InkLayerEngine — NEVER resurrect it!
            var liveStream = _inkLayer.Texts.FirstOrDefault(t => t.Id == streamingId && t.IsStreaming);
            if (liveStream is null)
            {
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, tool = "ink_text1", id = canonicalId, skipped = "dismissed_by_user" }));
            }

            (double resolvedX, double resolvedY) = NormalizePictureCoordinates(label.X, label.Y, map);
            if (isDesktopScoped && string.IsNullOrWhiteSpace(liveStream.PersistentName))
            {
                (resolvedX, resolvedY, _) = ResolveEphemeralDesktopInkText1AnchorOnUi(
                    canvas, resolvedX, resolvedY, label.Text, label.Size, label.HasExplicitPixelSize, liveStream.OwnerPid, map,
                    new OverlayPoint(liveStream.AnchorX, liveStream.AnchorY), canonicalId);
            }
            bool anchorRelocated = Math.Sqrt(Math.Pow(resolvedX - liveStream.AnchorX, 2) + Math.Pow(resolvedY - liveStream.AnchorY, 2)) > 0.5;

            OverlayRect? finalPhysBounds = isDesktopScoped
                ? EvaluateDesktopInkActualPhysicalRectOnUi(canvas, resolvedX, resolvedY, label.Text, label.Size, label.HasExplicitPixelSize,
                    _inkLayer.ResolveText1Background(label.Color, label.Background).Enabled, map)
                : null;
            string? finalSpaceKey = isDesktopScoped ? BuildFrameSpaceKey(map) : null;

            InkTextRecord committed;
            try
            {
                committed = _inkLayer.FinalizeStreamingText1(
                    id: streamingId,
                    x: resolvedX,
                    y: resolvedY,
                    text: label.Text,
                    color: label.Color,
                    size: label.Size,
                    explicitCanvasId: effectiveCanvasId,
                    explicitBackground: label.Background,
                    physicalBounds: finalPhysBounds,
                    frameSpaceKey: finalSpaceKey,
                    trackFace: (label.TrackFace || liveStream.TrackFace) && isDesktopScoped);
            }
            catch (Exception ex)
            {
                CancelStreamingInkText1(streamingId);
                return ToolExecutionResult.Failure("ink_text1.finalize_failed", ex.Message);
            }

            var finalizedLabel = label with
            {
                X = resolvedX,
                Y = resolvedY,
                Id = canonicalId,
                CanvasId = effectiveCanvasId,
                TrackFace = committed.TrackFace
            };
            return ApplyLabelOnUi(finalizedLabel, map, activeFrame, committed, skipAnchorAvoidance: true, anchorRelocated: anchorRelocated, alreadyNormalized: true);
        }, ct).ConfigureAwait(false);
    }

    public bool CancelStreamingInkText1(Guid streamingId)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return false;

        bool Execute()
        {
            _streamingClearEpochById.TryRemove(streamingId, out _);
            bool removedLayer = _inkLayer.CancelStreamingText1(streamingId);
            bool removedCanvas = _canvas?.CancelStreamingInkText(InkTextRecord.FormatSyncId(streamingId)) ?? false;
            return removedLayer || removedCanvas;
        }
        return _dispatcher.CheckAccess() ? Execute() : _dispatcher.Invoke(Execute);
    }

    public int CancelAllStreamingInkTexts()
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return 0;

        int Execute()
        {
            _streamingClearEpochById.Clear();
            var removedLayer = _inkLayer.CancelAllStreamingTexts();
            var removedCanvas = _canvas?.CancelAllStreamingInkTexts();
            return Math.Max(removedLayer.Count, removedCanvas?.Count ?? 0);
        }
        return _dispatcher.CheckAccess() ? Execute() : _dispatcher.Invoke(Execute);
    }

    public bool HasActiveInkTool => !_disposed && _inkLayer.ActiveTool.HasValue;

    public bool HasCommittedInkStrokes => !_disposed && _inkLayer.HasCommittedStrokes;

    public void CancelActiveInkTools() => _ = CancelActiveInkToolsWithOutcome();

    public CancelActiveInkOutcome CancelActiveInkToolsWithOutcome()
    {
        if (_disposed)
            return new CancelActiveInkOutcome(false, false);

        CancelActiveInkOutcome Execute()
        {
            if (_disposed)
                return new CancelActiveInkOutcome(false, false);
            var outcome = _inkLayer.CancelActiveTools();
            if (_canvas is { } canvas)
            {
                if (outcome.DiscardedStrokeKeys is { Count: > 0 } discardKeys)
                    canvas.RemovePreviewShapesBySemanticKeysOnUi(discardKeys);
                if (outcome.SealedStrokeKeys is { Count: > 0 } sealedKeys)
                    canvas.FinalizeSealedStrokeKeysOnUi(sealedKeys);
            }
            return new CancelActiveInkOutcome(outcome.HadActiveGesture, outcome.HasCommittedStrokes);
        }

        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            var fallback = _inkLayer.CancelActiveTools();
            return new CancelActiveInkOutcome(fallback.HadActiveGesture, fallback.HasCommittedStrokes);
        }

        return _dispatcher.CheckAccess() ? Execute() : _dispatcher.Invoke(Execute);
    }

    public bool RemovePlatter(string platterId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(platterId) ||
            _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return false;
        }

        return _canvas?.RemovePlatter(platterId.Trim()) ?? false;
    }

    public bool RemovePlatterAndContainedLabels(string platterId, nint? displayHandle = null) =>
        RemovePlatterAndContainedLabels(platterId, displayHandle, exactDisplayMatch: false);

    public bool RemovePlatterAndContainedLabels(string platterId, nint? displayHandle, bool exactDisplayMatch, int? ownerPid = null, bool matchOwner = false)
    {
        if (_disposed || string.IsNullOrWhiteSpace(platterId) ||
            _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return false;
        }

        return _canvas?.RemovePlatterAndContainedLabels(platterId, displayHandle, exactDisplayMatch, ownerPid, matchOwner).RemovedPlatter ?? false;
    }

    public bool HasDesktopAnnotations
    {
        get
        {
            if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
                return false;

            bool Execute()
            {
                var openCanvasIds = _canvas?.GetOpenCanvasIds();
                if (_inkLayer.HasDesktopInkOrActiveTools(openCanvasIds))
                    return true;
                return _canvas?.HasDesktopAnnotations ?? false;
            }

            return _dispatcher.CheckAccess() ? Execute() : _dispatcher.Invoke(Execute);
        }
    }

    public DesktopAnnotationsClearResult ClearDesktopAnnotationsPreservingCanvases()
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return new DesktopAnnotationsClearResult(false, Array.Empty<string>());

        DesktopAnnotationsClearResult Execute() => ClearDesktopOnUi(null, out _);
        return _dispatcher.CheckAccess() ? Execute() : _dispatcher.Invoke(Execute);
    }

    private DesktopAnnotationsClearResult ClearDesktopOnUi(nint? displayHandle, out int removed)
    {
        if (displayHandle is null)
            Interlocked.Increment(ref _desktopClearEpoch);
        var ink = _inkLayer.ClearDesktopInkAndResetTools(_canvas?.GetOpenCanvasIds(), displayHandle);
        if (_canvas is { } c)
        {
            if (ink.DiscardedStrokeKeys is { Count: > 0 } discarded)
                c.RemovePreviewShapesBySemanticKeysOnUi(discarded);
            if (ink.SealedCanvasStrokeKeys is { Count: > 0 } sealedCanvas)
                c.FinalizeSealedStrokeKeysOnUi(sealedCanvas);
        }
        var scene = _canvas?.ClearDesktopAnnotations(displayHandle);
        removed = scene?.Removed ?? 0;
        bool changed = ink.Changed || scene?.Changed == true;
        if (changed && displayHandle is null)
            _cursor?.HideCursor();
        var streams = ink.RemovedStreamingIds.Union(scene?.RemovedStreamingIds ?? [], StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (string streamingId in streams)
            StreamingInkTextDismissed?.Invoke(streamingId);
        return new DesktopAnnotationsClearResult(changed, streams);
    }

    private int? ResolveDesktopOwnerPid()
    {
        int? pid = ExternalAppPidProvider is { } provider ? provider() : _activeExternalAppPid;
        return pid is > 0 && pid != Environment.ProcessId ? pid : null;
    }

    public void SetActiveExternalAppPid(int? pid)
    {
        int? normalized = pid is > 0 && pid != Environment.ProcessId ? pid : null;
        _activeExternalAppPid = normalized;
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        if (_canvas is { } canvas)
            canvas.ActiveExternalAppPid = normalized;
    }

    public int ClearDesktopInkTexts()
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return 0;

        int Execute()
        {
            _inkLayer.ClearTexts(t => t.CanvasId is not null || t.PersistentName is not null, allDisplays: true);
            return _canvas?.ClearDesktopInkTexts().Count ?? 0;
        }

        return _dispatcher.CheckAccess() ? Execute() : _dispatcher.Invoke(Execute);
    }

    public bool TryDismissDesktopInkTextAt(double imageX, double imageY, CapturedFrame? activeFrame, double tolerance = 8.0)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished ||
            !double.IsFinite(imageX) || !double.IsFinite(imageY))
        {
            return false;
        }

        ScreenshotMap? map = ResolveScreenshotMap(activeFrame);
        double resolvedPicX = imageX;
        double resolvedPicY = imageY;
        if (map is { ImageWidth: > 1, ImageHeight: > 1 } m &&
            resolvedPicX >= 0 && resolvedPicX <= 1 && resolvedPicY >= 0 && resolvedPicY <= 1 &&
            (resolvedPicX is > 0 and < 1 || resolvedPicY is > 0 and < 1))
        {
            resolvedPicX *= m.ImageWidth;
            resolvedPicY *= m.ImageHeight;
        }

        bool Execute()
        {
            if (_canvas is not { } canvas)
                return false;
            // PR #167 R3 P1 #3: Prefer actual mapped physical WPF hit-testing whenever a ScreenshotMap is present
            // so wide heuristic picture estimates (e.g. narrow glyph runs like "iii...") never steal clicks from neighbors!
            if (map is { } m)
            {
                var phys = MapPoint(imageX, imageY, map);
                double tolPhys = Math.Max(0.0, tolerance);
                if (m.ImageWidth > 0 && m.ImageHeight > 0 && m.DesktopWidth > 0 && m.DesktopHeight > 0)
                {
                    double sx = (double)m.DesktopWidth / m.ImageWidth;
                    double sy = (double)m.DesktopHeight / m.ImageHeight;
                    tolPhys *= (sx + sy) * 0.5;
                }
                return canvas.DismissDesktopInkTextAtPhysical(phys.X, phys.Y, tolPhys, toleranceIsPhysical: true) is not null;
            }
            return canvas.DismissDesktopInkTextAtPicture(resolvedPicX, resolvedPicY, tolerance) is not null;
        }

        return _dispatcher.CheckAccess() ? Execute() : _dispatcher.Invoke(Execute);
    }

    public void ResetInkBackground() => _inkLayer.ResetAll();

    public void ClearAll()
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        ResetInkBackground();
        void ExecuteClear()
        {
            _canvas?.ClearAll();
            _cursor?.HideCursor();
        }

        if (_dispatcher.CheckAccess())
            ExecuteClear();
        else
            _dispatcher.Invoke(ExecuteClear);
    }

    public async Task ClearAllAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        ResetInkBackground();
        await InvokeOnUiAsync(() =>
        {
            _canvas?.ClearAll();
            _cursor?.HideCursor();
        }, ct).ConfigureAwait(false);
    }

    private ToolExecutionResult ApplyOverlayOnUi(WireCommand command, ScreenshotMap? map, CapturedFrame? activeFrame)
    {
        if (_disposed)
            return ToolExecutionResult.Failure("overlay_disposed", "Overlay presenter is disposed.");

        switch (command.Action)
        {
            case HighlightAction highlight:
            {
                var p1 = MapPoint(highlight.X1, highlight.Y1, map);
                var p2 = MapPoint(highlight.X2, highlight.Y2, map);
                var translated = highlight with { X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y };
                string id = EnsureCanvasOnUi().AddHighlight(translated, ResolveDesktopOwnerPid());
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new
                {
                    ok = true,
                    tool = "highlight",
                    id,
                    x1 = p1.X,
                    y1 = p1.Y,
                    x2 = p2.X,
                    y2 = p2.Y
                }));
            }

            case ClearHighlightsAction:
            {
                int removed = _canvas?.ClearHighlights() ?? 0;
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, tool = "clear_highlights", removed }));
            }

            case ShowCardAction card:
            {
                string id = EnsureCanvasOnUi().ShowCard(card, ResolveDesktopOwnerPid());
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, tool = "show_card", id }));
            }

            case ClearCardsAction:
            {
                int removed = _canvas?.ClearCards() ?? 0;
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, tool = "clear_cards", removed }));
            }

            case InkBackgroundAction inkBg:
            {
                if (inkBg.Gesture is InkGestureKind.Down or InkGestureKind.Move or InkGestureKind.Up)
                {
                    var bgPoints = NormalizeAbsoluteInkPoints(inkBg.InkPoints ?? [], map);
                    string? bgCanvasId = null;
                    if (inkBg.Gesture == InkGestureKind.Down && bgPoints.Length > 0 && bgPoints[0].IsAbsolute && _canvas is { } existingBgCanvas)
                    {
                        var firstPhys = MapPoint(bgPoints[0].X, bgPoints[0].Y, map, alreadyNormalized: true);
                        bgCanvasId = existingBgCanvas.FindEnclosingCanvasId(firstPhys.X, firstPhys.Y);
                    }
                    var outcome = _inkLayer.Execute(new InkCommandRequest(
                        InkToolKind.Bg,
                        inkBg.Gesture,
                        bgPoints,
                        Color: inkBg.Color,
                        Size: inkBg.Size,
                        Speed: inkBg.Speed,
                        CanvasId: bgCanvasId,
                        OwnerPid: bgCanvasId is null && inkBg.Gesture == InkGestureKind.Down ? ResolveDesktopOwnerPid() : null));
                    var strokeToProject = outcome.CommittedStroke ?? outcome.ActiveStroke;
                    if (strokeToProject is not null && strokeToProject.Points.Count > 0)
                    {
                        var mappedPts = strokeToProject.Points.Select(p => MapPoint(p.X, p.Y, map, alreadyNormalized: true)).ToList();
                        var shapeAction = new DrawShapeAction(
                            Kind: "pen",
                            Points: mappedPts,
                            Color: strokeToProject.Color ?? "white",
                            StrokeWidth: strokeToProject.LineWidth,
                            Id: strokeToProject.Id,
                            Group: strokeToProject.Group,
                            CanvasId: strokeToProject.CanvasId);
                        EnsureCanvasOnUi().ProjectStrokeOnUi(shapeAction, strokeToProject, outcome.CommittedStroke is not null);
                    }
                    return ToolExecutionResult.Success(JsonSerializer.Serialize(new
                    {
                        ok = true,
                        tool = "ink_bg",
                        gesture = inkBg.Gesture.ToString().ToLowerInvariant(),
                        summary = outcome.Summary
                    }));
                }

                var bg = _inkLayer.Execute(new InkCommandRequest(
                    InkToolKind.Bg, inkBg.Enabled ? InkGestureKind.On : InkGestureKind.Off, [], Color: inkBg.Color));
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new
                {
                    ok = true,
                    tool = "ink_bg",
                    enabled = inkBg.Enabled,
                    color = bg.BackgroundColor
                }));
            }

            case InkSelectionAction selection:
            {
                var outcome = _inkLayer.Execute(new InkCommandRequest(
                    InkToolKind.Selection,
                    selection.Gesture,
                    NormalizeAbsoluteInkPoints(selection.Points, map)));
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new
                {
                    ok = true,
                    tool = "ink_selection",
                    gesture = selection.Gesture.ToString().ToLowerInvariant(),
                    selected = _inkLayer.Selection.SelectedStrokeIds.Count,
                    summary = outcome.Summary
                }));
            }

            case LabelAction label:
                return ApplyLabelOnUi(label, map, activeFrame);

            case ClearLabelsAction:
            {
                _inkLayer.ClearTexts(allDisplays: true);
                int removed = _canvas?.ClearLabels() ?? 0;
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, tool = "clear_labels", removed }));
            }

            case DrawShapeAction shape:
            {
                if (shape.Gesture != InkGestureKind.Stroke && InkLayerEngine.TryParsePenTool(shape.Kind, out var penTool))
                {
                    var rawInkPoints = shape.InkPoints ?? shape.Points.Select(static p => new InkPoint(p.X, p.Y)).ToArray();
                    var inkPoints = NormalizeAbsoluteInkPoints(rawInkPoints, map);
                    // PR #108: Resolve spatial canvas ownership ONCE before calling InkLayerEngine so
                    // active gestures migrate and clear identically in both InkLayerEngine and DesktopCanvasWindow!
                    string? resolvedCanvasId = !string.IsNullOrWhiteSpace(shape.CanvasId) ? shape.CanvasId.Trim() : null;
                    if (shape.Gesture == InkGestureKind.Down && resolvedCanvasId is null &&
                        inkPoints.Length > 0 && inkPoints[0].IsAbsolute && _canvas is { } existingCanvas)
                    {
                        var firstPhys = MapPoint(inkPoints[0].X, inkPoints[0].Y, map, alreadyNormalized: true);
                        resolvedCanvasId = existingCanvas.FindEnclosingCanvasId(firstPhys.X, firstPhys.Y);
                    }

                    var outcome = _inkLayer.Execute(new InkCommandRequest(
                        penTool,
                        shape.Gesture,
                        inkPoints,
                        Color: shape.Color,
                        Size: shape.StrokeWidth,
                        Speed: shape.Speed,
                        Id: shape.Id,
                        Group: shape.Group,
                        CanvasId: resolvedCanvasId,
                        OwnerPid: resolvedCanvasId is null && shape.Gesture == InkGestureKind.Down ? ResolveDesktopOwnerPid() : null,
                        TrackFace: shape.TrackFace && resolvedCanvasId is null));

                    var stroke = outcome.CommittedStroke ?? outcome.ActiveStroke;
                    string? projectedId = stroke?.Id;
                    int pointCount = stroke?.Points.Count ?? 0;
                    if (stroke is not null && stroke.Points.Count > 0)
                    {
                        var mappedStrokePts = new List<(double X, double Y)>(stroke.Points.Count);
                        foreach (var pt in stroke.Points)
                            mappedStrokePts.Add(MapPoint(pt.X, pt.Y, map, alreadyNormalized: true));

                        var translatedStroke = new DrawShapeAction(
                            Kind: InkLayerEngine.ToolName(stroke.Tool),
                            Points: mappedStrokePts,
                            Color: stroke.Color,
                            StrokeWidth: stroke.LineWidth,
                            Id: stroke.Id,
                            Group: stroke.Group,
                            CanvasId: stroke.CanvasId,
                            Speed: stroke.Speed,
                            TrackFace: stroke.TrackFace && stroke.CanvasId is null);
                        projectedId = EnsureCanvasOnUi().ProjectStrokeOnUi(translatedStroke, stroke, outcome.CommittedStroke is not null);
                    }

                    return ToolExecutionResult.Success(JsonSerializer.Serialize(new
                    {
                        ok = true,
                        tool = "draw_shape",
                        id = projectedId,
                        kind = shape.Kind,
                        gesture = shape.Gesture.ToString().ToLowerInvariant(),
                        points = pointCount,
                        summary = outcome.Summary
                    }));
                }

                var mappedPoints = new List<(double X, double Y)>(shape.Points.Count);
                foreach (var pt in shape.Points)
                    mappedPoints.Add(MapPoint(pt.X, pt.Y, map));

                double? mappedRadius = shape.Radius.HasValue ? MapScalarLength(shape.Radius.Value, map) : null;
                var translated = shape with { Points = mappedPoints, Radius = mappedRadius };
                string id = EnsureCanvasOnUi().DrawShape(translated, ownerPid: ResolveDesktopOwnerPid());
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new
                {
                    ok = true,
                    tool = "draw_shape",
                    id,
                    kind = shape.Kind,
                    group = shape.Group,
                    points = mappedPoints.Count
                }));
            }

            case EraserAction eraser:
            {
                if (eraser.Gesture != InkGestureKind.Stroke)
                {
                    var rawInkPts = eraser.InkPoints ?? eraser.Points.Select(static p => new InkPoint(p.X, p.Y)).ToArray();
                    var inkPts = NormalizeAbsoluteInkPoints(rawInkPts, map);
                    string? resolvedEraserCanvas = !string.IsNullOrWhiteSpace(eraser.CanvasId) ? eraser.CanvasId.Trim() : null;
                    if (eraser.Gesture == InkGestureKind.Down && resolvedEraserCanvas is null &&
                        inkPts.Length > 0 && inkPts[0].IsAbsolute && _canvas is { } existingBoard)
                    {
                        var firstPhys = MapPoint(inkPts[0].X, inkPts[0].Y, map, alreadyNormalized: true);
                        resolvedEraserCanvas = existingBoard.FindEnclosingCanvasId(firstPhys.X, firstPhys.Y);
                    }
                    int? eraserOwner = resolvedEraserCanvas is null ? ResolveDesktopOwnerPid() : null;
                    Func<InkStrokeRecord, (double DxPic, double DyPic)>? strokeOffsetProvider = null;
                    if (resolvedEraserCanvas is null && _canvas is { } canvasForOffsets &&
                        map is { ImageWidth: > 0, ImageHeight: > 0, DesktopWidth: > 0, DesktopHeight: > 0 } em)
                    {
                        double toPicX = (double)em.ImageWidth / em.DesktopWidth;
                        double toPicY = (double)em.ImageHeight / em.DesktopHeight;
                        strokeOffsetProvider = stroke =>
                        {
                            var (dxPhys, dyPhys) = canvasForOffsets.GetDesktopStrokeFaceOffsetPhysicalOnUi(stroke.Id, stroke.OwnerPid);
                            return (dxPhys * toPicX, dyPhys * toPicY);
                        };
                    }
                    var outcome = _inkLayer.Execute(new InkCommandRequest(
                        InkToolKind.Eraser,
                        eraser.Gesture,
                        inkPts,
                        Size: eraser.Width,
                        CanvasId: resolvedEraserCanvas,
                        OwnerPid: eraserOwner,
                        StrokeOffsetProvider: strokeOffsetProvider));
                    int removedCount = 0;
                    if (outcome.ErasedStrokeInstanceIds is { Count: > 0 } erasedInstanceIds)
                    {
                        if (_canvas?.RemoveShapesByStrokeInstanceIds(erasedInstanceIds, pushUndo: true) == true)
                            removedCount += erasedInstanceIds.Count;
                    }
                    else if (outcome.ErasedStrokeKeys is { Count: > 0 } erasedKeys)
                    {
                        if (_canvas?.RemoveShapesBySemanticKeys(erasedKeys, pushUndo: true) == true)
                            removedCount += erasedKeys.Count;
                    }
                    else if (outcome.ErasedStrokeIds is { Count: > 0 } ids)
                    {
                        var idSet = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
                        if (_canvas?.RemoveShapeGroup(idSet) == true)
                            removedCount += ids.Count;
                    }
                    if (outcome.ResolvedEraserPoints is { Count: > 0 } resolvedPts)
                    {
                        var mappedEraserPts = resolvedPts.Select(p => MapPoint(p.X, p.Y, map, alreadyNormalized: true)).ToList();
                        double mappedW = MapScalarLength(eraser.Width, map);
                        // Skip only exact stroke instances currently managed by InkLayerEngine (already tested above);
                        // one-shot WPF pen shapes and undo_shape-restored strokes remain erasable in pinned scope.
                        var managedIds = _inkLayer.GetCommittedStrokeInstanceIdsSnapshot();
                        removedCount += _canvas?.Erase(
                            eraser with { Points = mappedEraserPts, Width = mappedW, CanvasId = outcome.ResolvedEraserCanvasId },
                            ownerPid: outcome.ResolvedEraserOwnerPid,
                            hasExplicitOwner: true,
                            skipManagedStrokeInstanceIds: managedIds) ?? 0;
                    }
                    return ToolExecutionResult.Success(JsonSerializer.Serialize(new
                    {
                        ok = true,
                        tool = "eraser",
                        gesture = eraser.Gesture.ToString().ToLowerInvariant(),
                        erased = removedCount,
                        summary = outcome.Summary
                    }));
                }

                var mappedPoints = new List<(double X, double Y)>(eraser.Points.Count);
                foreach (var pt in eraser.Points)
                    mappedPoints.Add(MapPoint(pt.X, pt.Y, map));

                double mappedWidth = MapScalarLength(eraser.Width, map);
                var translated = eraser with { Points = mappedPoints, Width = mappedWidth };
                int? directOwner = string.IsNullOrWhiteSpace(eraser.CanvasId) ? ResolveDesktopOwnerPid() : null;
                int erased = _canvas?.Erase(translated, ownerPid: directOwner, hasExplicitOwner: true) ?? 0;
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, tool = "eraser", erased }));
            }

            case PlatterAction platter:
            {
                var p1 = MapPoint(platter.X1, platter.Y1, map);
                var p2 = MapPoint(platter.X2, platter.Y2, map);
                var translated = platter with { X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y };
                int? owner = string.IsNullOrWhiteSpace(platter.CanvasId) ? ResolveDesktopOwnerPid() : null;
                string id = EnsureCanvasOnUi().AddPlatter(translated, owner);
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, tool = "platter", id }));
            }

            case CanvasAction canvas:
            {
                string op = string.IsNullOrWhiteSpace(canvas.Operation) ? "list" : canvas.Operation.Trim().ToLowerInvariant();
                bool isInPlaceTwoArgResize = op == "resize" && !canvas.X.HasValue && !canvas.Y.HasValue;
                if (map is { ImageWidth: > 0, ImageHeight: > 0 } picMap && op is "open" or "move" or "resize" && !isInPlaceTwoArgResize)
                {
                    if (canvas.X.HasValue && (!double.IsFinite(canvas.X.Value) || canvas.X.Value < 0 || canvas.X.Value > picMap.ImageWidth))
                        return ToolExecutionResult.Failure("invalid_coordinates", $"Canvas X ({canvas.X.Value}) is outside picture width {picMap.ImageWidth}.");
                    if (canvas.Y.HasValue && (!double.IsFinite(canvas.Y.Value) || canvas.Y.Value < 0 || canvas.Y.Value > picMap.ImageHeight))
                        return ToolExecutionResult.Failure("invalid_coordinates", $"Canvas Y ({canvas.Y.Value}) is outside picture height {picMap.ImageHeight}.");
                    if (canvas.Width.HasValue && (!double.IsFinite(canvas.Width.Value) || canvas.Width.Value <= 0 || canvas.Width.Value > picMap.ImageWidth))
                        return ToolExecutionResult.Failure("invalid_coordinates", $"Canvas width ({canvas.Width.Value}) is outside picture width {picMap.ImageWidth}.");
                    if (canvas.Height.HasValue && (!double.IsFinite(canvas.Height.Value) || canvas.Height.Value <= 0 || canvas.Height.Value > picMap.ImageHeight))
                        return ToolExecutionResult.Failure("invalid_coordinates", $"Canvas height ({canvas.Height.Value}) is outside picture height {picMap.ImageHeight}.");
                    if (canvas.X.HasValue && canvas.Width.HasValue && canvas.X.Value + canvas.Width.Value > picMap.ImageWidth + 0.5)
                        return ToolExecutionResult.Failure("invalid_coordinates", $"Canvas right edge ({canvas.X.Value + canvas.Width.Value}) exceeds picture width {picMap.ImageWidth}.");
                    if (canvas.Y.HasValue && canvas.Height.HasValue && canvas.Y.Value + canvas.Height.Value > picMap.ImageHeight + 0.5)
                        return ToolExecutionResult.Failure("invalid_coordinates", $"Canvas bottom edge ({canvas.Y.Value + canvas.Height.Value}) exceeds picture height {picMap.ImageHeight}.");
                }

                double? mappedX = null;
                double? mappedY = null;
                if (canvas.X.HasValue && canvas.Y.HasValue)
                {
                    var origin = MapPoint(canvas.X.Value, canvas.Y.Value, map);
                    mappedX = origin.X;
                    mappedY = origin.Y;
                }
                else if (canvas.X.HasValue)
                {
                    mappedX = MapPoint(canvas.X.Value, 0, map).X;
                }
                else if (canvas.Y.HasValue)
                {
                    mappedY = MapPoint(0, canvas.Y.Value, map).Y;
                }

                double? mappedW = null;
                double? mappedH = null;
                if (canvas.Width.HasValue || canvas.Height.HasValue)
                {
                    var size = MapDelta(canvas.Width ?? 0, canvas.Height ?? 0, map);
                    if (canvas.Width.HasValue) mappedW = size.Dx;
                    if (canvas.Height.HasValue) mappedH = size.Dy;
                }

                OverlayRect? frameDesktopBounds = map is { DesktopWidth: > 0, DesktopHeight: > 0 } dm
                    ? new OverlayRect(dm.DesktopLeft, dm.DesktopTop, dm.DesktopWidth, dm.DesktopHeight)
                    : null;
                double? framePicW = map is { ImageWidth: > 0 } pmw ? pmw.ImageWidth : null;
                double? framePicH = map is { ImageHeight: > 0 } pmh ? pmh.ImageHeight : null;

                var translated = canvas with { X = mappedX, Y = mappedY, Width = mappedW, Height = mappedH };
                var result = EnsureCanvasOnUi().HandleCanvas(
                    translated,
                    pictureX: canvas.X,
                    pictureY: canvas.Y,
                    pictureWidth: canvas.Width,
                    pictureHeight: canvas.Height,
                    physicalToPictureRect: (px, py, pw, ph) => UnmapPhysicalRect(px, py, pw, ph, map),
                    frameDesktopBounds: frameDesktopBounds,
                    framePictureWidth: framePicW,
                    framePictureHeight: framePicH);

                if (!string.IsNullOrEmpty(result.ErrorCode))
                {
                    return ToolExecutionResult.Failure(result.ErrorCode, result.ErrorMessage ?? "Canvas operation failed.");
                }

                if ((op is "move" or "resize") && result.UpdatedCanvas is null)
                {
                    return ToolExecutionResult.Failure(
                        "target_window_not_visible",
                        $"Canvas '{canvas.Id ?? "active"}' is not open.");
                }

                if (string.Equals(result.Operation, "clear", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(result.CanvasId))
                {
                    _inkLayer.ClearCanvasInk(result.CanvasId);
                }
                else if (string.Equals(result.Operation, "close", StringComparison.OrdinalIgnoreCase))
                {
                    if (result.ClosedAll)
                    {
                        _inkLayer.ClearAllCanvasInk();
                    }
                    else if (result.PreviousCanvas is not null && !string.IsNullOrWhiteSpace(result.CanvasId))
                    {
                        _inkLayer.ClearCanvasInk(result.CanvasId);
                    }
                }
                else if ((string.Equals(result.Operation, "move", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(result.Operation, "resize", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(result.Operation, "open", StringComparison.OrdinalIgnoreCase)) &&
                         result.PreviousCanvas is { } prevCanvas &&
                         result.UpdatedCanvas is { } nextCanvas)
                {
                    var fromFrame = new OverlayRect(
                        prevCanvas.PictureX ?? prevCanvas.X,
                        prevCanvas.PictureY ?? prevCanvas.Y,
                        prevCanvas.PictureWidth ?? prevCanvas.Width,
                        prevCanvas.PictureHeight ?? prevCanvas.Height);
                    var toFrame = new OverlayRect(
                        nextCanvas.PictureX ?? nextCanvas.X,
                        nextCanvas.PictureY ?? nextCanvas.Y,
                        nextCanvas.PictureWidth ?? nextCanvas.Width,
                        nextCanvas.PictureHeight ?? nextCanvas.Height);
                    if (Math.Abs(fromFrame.Left - toFrame.Left) > 0.01 ||
                        Math.Abs(fromFrame.Top - toFrame.Top) > 0.01 ||
                        Math.Abs(fromFrame.Width - toFrame.Width) > 0.01 ||
                        Math.Abs(fromFrame.Height - toFrame.Height) > 0.01 ||
                        prevCanvas.DisplayHandle != nextCanvas.DisplayHandle)
                    {
                        var migOutcome = _inkLayer.MigrateCanvasInkDetailed(
                            nextCanvas.Id,
                            fromFrame,
                            toFrame,
                            nextCanvas.DisplayHandle ?? _inkLayer.ActiveDisplayHandle);
                        if (migOutcome.DiscardedStrokeKeys.Count > 0)
                            EnsureCanvasOnUi().RemovePreviewShapesBySemanticKeysOnUi(migOutcome.DiscardedStrokeKeys);
                        if (migOutcome.SealedStrokeKeys is { Count: > 0 } migSealed)
                            EnsureCanvasOnUi().FinalizeSealedStrokeKeysOnUi(migSealed);
                    }
                }

                return ToolExecutionResult.Success(JsonSerializer.Serialize(new
                {
                    ok = true,
                    tool = "canvas",
                    operation = result.Operation,
                    id = result.CanvasId,
                    canvases = result.Canvases.Select(c => new
                    {
                        id = c.Id,
                        title = c.Title,
                        focused = c.IsFocused,
                        summary = c.FormatSummary()
                    })
                }));
            }

            case MoveShapesAction move:
            {
                var delta = MapDelta(move.Dx, move.Dy, map);
                int moved = _canvas?.MoveShapes(delta.Dx, delta.Dy, move.Group) ?? 0;
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, tool = "move_shapes", moved }));
            }

            case ScaleShapesAction scale:
            {
                double? dx = null;
                double? dy = null;
                if (scale.Dx.HasValue || scale.Dy.HasValue)
                {
                    var delta = MapDelta(scale.Dx ?? 0, scale.Dy ?? 0, map);
                    if (scale.Dx.HasValue) dx = delta.Dx;
                    if (scale.Dy.HasValue) dy = delta.Dy;
                }

                int scaled = _canvas?.ScaleShapes(scale.Factor, dx, dy, scale.Group) ?? 0;
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, tool = "scale_shapes", scaled }));
            }

            case CopyShapesAction copy:
            {
                int copied = _canvas?.CopyShapes(copy.Group) ?? 0;
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, tool = "copy_shapes", copied }));
            }

            case PasteShapesAction paste:
            {
                double? px = null;
                double? py = null;
                if (paste.X.HasValue && paste.Y.HasValue)
                {
                    var pt = MapPoint(paste.X.Value, paste.Y.Value, map);
                    px = pt.X;
                    py = pt.Y;
                }

                int pasted = EnsureCanvasOnUi().PasteShapes(px, py);
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, tool = "paste_shapes", pasted }));
            }

            case UndoShapeAction:
            {
                bool undone = _canvas?.UndoShape() ?? false;
                if (undone && _canvas is { } c)
                    _inkLayer.SyncCommittedStrokesWithScene(c.GetCommittedInkStrokesSnapshot());
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, tool = "undo_shape", undone }));
            }

            case ClearOverlayAction { TargetId: { } id } item:
            {
                string? board = item.CanvasId;
                int removed = 0;
                if (board is null || _canvas?.GetOpenCanvasIds().Contains(board) == true)
                {
                    int? owner = board is null ? ResolveDesktopOwnerPid() : null;
                    bool stroke = _inkLayer.RemoveStrokeById(id, board, owner, strictOwner: true);
                    removed = _canvas?.ClearByIdOnUi(id, board, owner, stroke) ?? 0;
                    if (stroke && removed == 0)
                        removed = 1;
                }
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new
                {
                    ok = true, tool = "clear_overlay", scope = item.Scope, id, canvas = board, removed,
                    reason = removed == 0 ? "annotation_not_found" : null
                }));
            }

            case ClearOverlayAction clear:
            {
                int removed;
                if (clear.ActiveDesktopOnly)
                {
                    ClearDesktopOnUi(_activeDisplayHandle, out removed);
                }
                else
                {
                    string norm = clear.Scope.Trim().ToLowerInvariant();
                    if (norm == "all")
                        ResetInkBackground();
                    else if (norm is "labels" or "text")
                        _inkLayer.ClearTexts(allDisplays: true);
                    else if (norm is "shapes" or "drawings" or "draw")
                        _inkLayer.ClearAllStrokesAndActiveTools();
                    else if (norm is "canvases" or "whiteboards" or "canvas")
                        _inkLayer.ClearAllCanvasInk();
                    removed = _canvas?.ClearOverlay(clear.Scope, ResolveDesktopOwnerPid(), hasExplicitOwner: true) ?? 0;
                }
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new
                {
                    ok = true,
                    tool = "clear_overlay",
                    scope = clear.Scope,
                    removed
                }));
            }

            case StyleAnswerAction styleAnswer:
            {
                AnswerStyleChanged?.Invoke(styleAnswer);
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new
                {
                    ok = true,
                    tool = "style_answer",
                    color = styleAnswer.Color,
                    size = styleAnswer.Size,
                    scale = styleAnswer.Scale,
                    bold = styleAnswer.Bold,
                    reset = styleAnswer.Reset
                }));
            }

            case SayAction say when say.AtX.HasValue && say.AtY.HasValue:
            {
                var pos = MapPoint(say.AtX.Value, say.AtY.Value, map);
                var label = new LabelAction(
                    X: pos.X,
                    Y: pos.Y,
                    Text: say.Text,
                    Color: say.Color,
                    Size: say.Size,
                    Emphasized: say.Bold,
                    Background: say.Background);
                string id = EnsureCanvasOnUi().AddLabel(label, ResolveDesktopOwnerPid());
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new
                {
                    ok = true,
                    tool = "say",
                    id,
                    x = pos.X,
                    y = pos.Y
                }));
            }

            default:
                return ToolExecutionResult.Failure(
                    "unsupported_overlay",
                    $"Unsupported overlay command: {command.ToolName}");
        }
    }

    private string BuildFrameSpaceKey(ScreenshotMap? map)
    {
        double picW = map is { ImageWidth: > 0 } pmw ? pmw.ImageWidth : (_inkLayer.PictureSize.Width > 0 ? _inkLayer.PictureSize.Width : 1280.0);
        double picH = map is { ImageHeight: > 0 } pmh ? pmh.ImageHeight : (_inkLayer.PictureSize.Height > 0 ? _inkLayer.PictureSize.Height : 720.0);
        double dl = map?.DesktopLeft ?? 0.0;
        double dt = map?.DesktopTop ?? 0.0;
        double dw = map is { DesktopWidth: > 0 } d ? d.DesktopWidth : picW;
        double dh = map is { DesktopHeight: > 0 } h ? h.DesktopHeight : picH;
        return $"{picW:F0}x{picH:F0}|{dl:F0},{dt:F0},{dw:F0}x{dh:F0}";
    }

    private OverlayRect EvaluateDesktopInkActualPhysicalRectOnUi(
        DesktopCanvasWindow canvas,
        double picX,
        double picY,
        string text,
        double? rawSize,
        bool hasExplicitPixelSize,
        bool backgroundEnabled,
        ScreenshotMap? map,
        bool isStreaming = false)
    {
        double dpiScale = ResolveDesktopDpiScaleOnUi(canvas);
        double fontPt = ResolveInkTextFontSizePtOnUi(rawSize, hasExplicitPixelSize, map, dpiScale);
        var physPt = MapPoint(picX, picY, map, alreadyNormalized: true);
        return canvas.EvaluateDesktopInkTextRectPhysicalOnUi(text, physPt.X, physPt.Y, fontPt, backgroundEnabled, isStreaming);
    }

    private (double X, double Y) NormalizePictureCoordinates(double rawX, double rawY, ScreenshotMap? map)
    {
        double picW = map is { ImageWidth: > 0 } pmw ? pmw.ImageWidth : _inkLayer.PictureSize.Width;
        double picH = map is { ImageHeight: > 0 } pmh ? pmh.ImageHeight : _inkLayer.PictureSize.Height;
        if (picW > 1 && picH > 1 &&
            double.IsFinite(rawX) && double.IsFinite(rawY) &&
            rawX >= 0 && rawX <= 1 && rawY >= 0 && rawY <= 1 &&
            (rawX is > 0 and < 1 || rawY is > 0 and < 1))
        {
            return (rawX * picW, rawY * picH);
        }
        return (rawX, rawY);
    }

    private double ResolveDesktopDpiScaleOnUi(DesktopCanvasWindow canvas)
    {
        if (ScreenCaptureService.TryGetMonitorDpiScaleExact(_activeDisplayHandle) is { } monScale &&
            double.IsFinite(monScale) && monScale >= 0.75)
            return monScale;
        var dpi = VisualTreeHelper.GetDpi(canvas);
        return Math.Max(1.0, (dpi.DpiScaleX + dpi.DpiScaleY) * 0.5);
    }

    private double ResolveInkTextFontSizePtOnUi(double? rawSize, bool hasExplicitPixelSize, ScreenshotMap? map, double dpiScale)
    {
        if (hasExplicitPixelSize && rawSize is { } rawPxSize && map is { ImageWidth: > 0, DesktopWidth: > 0 } m)
        {
            double ptScale = (m.DesktopWidth / dpiScale) / m.ImageWidth;
            return Math.Clamp(rawPxSize * ptScale, 8.0, 120.0);
        }
        return rawSize is > 0 && double.IsFinite(rawSize.Value) ? Math.Clamp(rawSize.Value, 8.0, 120.0) : 20.0;
    }

    private (double X, double Y, bool Relocated) ResolveEphemeralDesktopInkText1AnchorOnUi(
        DesktopCanvasWindow canvas,
        double reqX,
        double reqY,
        string text,
        double? size,
        bool hasExplicitPixelSize,
        int? ownerPid,
        ScreenshotMap? map,
        OverlayPoint? preferredExistingAnchor,
        string? excludeLabelId,
        bool isStreaming = false)
    {
        double picW = map is { ImageWidth: > 0 } pmw ? pmw.ImageWidth : _inkLayer.PictureSize.Width;
        double picH = map is { ImageHeight: > 0 } pmh ? pmh.ImageHeight : _inkLayer.PictureSize.Height;
        if (picW <= 0 || picH <= 0 || !double.IsFinite(reqX) || !double.IsFinite(reqY) ||
            reqX < 0 || reqY < 0 || reqX > picW || reqY > picH)
            return (reqX, reqY, false);

        var physPlatters = canvas.GetActiveDesktopPlatterRectsPhysicalOnUi(ownerPid);
        if (physPlatters.Count == 0)
            return (reqX, reqY, false);

        var platterPicRects = new List<OverlayRect>(physPlatters.Count);
        foreach (var r in physPlatters)
        {
            var u = UnmapPhysicalRect(r.Left, r.Top, r.Width, r.Height, map);
            if (u.W > 0 && u.H > 0)
                platterPicRects.Add(new OverlayRect(u.X, u.Y, u.W, u.H));
        }
        if (platterPicRects.Count == 0)
            return (reqX, reqY, false);

        var physCanvases = canvas.GetActiveDisplayCanvasRectsPhysicalOnUi();
        List<OverlayRect>? canvasPicRects = null;
        if (physCanvases.Count > 0)
        {
            canvasPicRects = new List<OverlayRect>(physCanvases.Count);
            foreach (var c in physCanvases)
            {
                var u = UnmapPhysicalRect(c.Left, c.Top, c.Width, c.Height, map);
                if (u.W > 0 && u.H > 0)
                    canvasPicRects.Add(new OverlayRect(u.X, u.Y, u.W, u.H));
            }
        }

        // Reproject already-committed ephemeral desktop `ink text1` physical layout rects into the CURRENT
        // ScreenshotMap so ROI switches, 1x/2x detail changes, and 200% DPI scaling stay 100% consistent!
        var physEphemeral = canvas.GetCommittedEphemeralDesktopInkTextRectsPhysicalOnUi(ownerPid, excludeLabelId);
        var otherEphemeralRects = new List<OverlayRect>(physEphemeral.Count);
        foreach (var r in physEphemeral)
        {
            var u = UnmapPhysicalRect(r.Left, r.Top, r.Width, r.Height, map);
            if (u.W > 0 && u.H > 0)
                otherEphemeralRects.Add(new OverlayRect(u.X, u.Y, u.W, u.H));
        }

        OverlayRect? frameDesktopBounds = map is { DesktopWidth: > 0, DesktopHeight: > 0 } dm
            ? new OverlayRect(dm.DesktopLeft, dm.DesktopTop, dm.DesktopWidth, dm.DesktopHeight)
            : null;
        var safePhys = canvas.ResolveSafeDesktopBoundsPhysicalOnUi(frameDesktopBounds);
        double dpiScale = ResolveDesktopDpiScaleOnUi(canvas);
        double resolvedFontPt = ResolveInkTextFontSizePtOnUi(size, hasExplicitPixelSize, map, dpiScale);
        string probeText = string.IsNullOrWhiteSpace(text) ? "…" : text;
        var (rightReservePhys, edgeInsetPhys) = canvas.GetDesktopInkTextInsetsPhysicalOnUi(safePhys);

        OverlayRect ResolveCandidatePictureRect(double candPicX, double candPicY)
        {
            var candPhys = MapPoint(candPicX, candPicY, map, alreadyNormalized: true);
            var actualPhys = canvas.EvaluateDesktopInkTextRectPhysicalOnUi(
                probeText, candPhys.X, candPhys.Y, resolvedFontPt, backgroundEnabled: true, isStreaming: isStreaming);
            var unmapped = UnmapPhysicalRect(actualPhys.Left, actualPhys.Top, actualPhys.Width, actualPhys.Height, map);
            return new OverlayRect(unmapped.X, unmapped.Y, unmapped.W, unmapped.H);
        }

        var safeUnmapped = UnmapPhysicalRect(safePhys.Left, safePhys.Top, safePhys.Width, safePhys.Height, map);
        var insetPic = UnmapPhysicalRect(safePhys.Left, safePhys.Top, edgeInsetPhys, edgeInsetPhys, map);
        double marginX = Math.Max(8.0, insetPic.W);
        double marginY = Math.Max(8.0, insetPic.H);
        double safeMinX = Math.Clamp(safeUnmapped.X + marginX, 0.0, picW);
        double safeMinY = Math.Clamp(safeUnmapped.Y + marginY, 0.0, picH);
        double safeMaxX = Math.Clamp(safeUnmapped.X + safeUnmapped.W, safeMinX, picW);
        double safeMaxY = Math.Clamp(safeUnmapped.Y + safeUnmapped.H - marginY, safeMinY, picH);
        var safePicRect = (safeMaxX - safeMinX >= 48.0 && safeMaxY - safeMinY >= 24.0)
            ? new OverlayRect(safeMinX, safeMinY, safeMaxX - safeMinX, safeMaxY - safeMinY)
            : new OverlayRect(8.0, 8.0, Math.Max(1.0, picW - 16.0), Math.Max(1.0, picH - 16.0));

        var baselineRect = ResolveCandidatePictureRect(safeMinX, safeMinY);
        var wpfRightReservePic = UnmapPhysicalRect(safePhys.Left, safePhys.Top, rightReservePhys, 1.0, map);
        var est = InkTextLayout.EstimatePictureBounds(reqX, reqY, probeText, size, backgroundEnabled: true, picW);
        double resolvedFont = Math.Max(11.0, size ?? 17.0);
        double pillW = Math.Max(Math.Max(est.Width, resolvedFont * 3.0), baselineRect.Width);
        double pillH = Math.Max(Math.Max(est.Height, resolvedFont * 1.35 + 4.0), baselineRect.Height);

        var adjusted = InkTextLayout.ResolvePlatterAvoidingText1Anchor(
            new OverlayPoint(reqX, reqY),
            pillW,
            pillH,
            platterPicRects,
            additionalObstacleRects: otherEphemeralRects,
            preferredExistingAnchor: preferredExistingAnchor,
            safePictureRect: safePicRect,
            pictureWidth: picW,
            pictureHeight: picH,
            gap: InkTextLayout.DefaultInkPlatterAvoidanceGapPx,
            forbiddenCanvasRects: canvasPicRects,
            minRightReserve: wpfRightReservePic.W,
            candidateBoundsResolver: ResolveCandidatePictureRect);

        bool relocated = Math.Sqrt(Math.Pow(adjusted.X - reqX, 2) + Math.Pow(adjusted.Y - reqY, 2)) > 0.5;
        return relocated ? (adjusted.X, adjusted.Y, true) : (reqX, reqY, false);
    }

    private ToolExecutionResult ApplyLabelOnUi(
        LabelAction label,
        ScreenshotMap? map,
        CapturedFrame? activeFrame,
        InkTextRecord? stream = null,
        bool skipAnchorAvoidance = false,
        bool anchorRelocated = false,
        bool alreadyNormalized = false)
    {
        var canvas = EnsureCanvasOnUi();
        // PR #129 R4 P2: Convert explicit screenshot-pixel font sizes using the target monitor's effective DPI
        // (matching BuildPositionedLabelElement's targetDpiScale) so mixed-DPI monitors never double-scale font size!
        double dpiScale = ResolveDesktopDpiScaleOnUi(canvas);
        (double effectiveRawX, double effectiveRawY) = alreadyNormalized || stream is not null
            ? (label.X, label.Y)
            : NormalizePictureCoordinates(label.X, label.Y, map);
        var pos = MapPoint(effectiveRawX, effectiveRawY, map, alreadyNormalized: true);

        // Preserve already-resolved stream scope verbatim (including explicit desktop null!) so relocated
        // streaming pills can never silently re-attach to an unrelated floating canvas.
        string? effectiveCanvasId = stream is not null
            ? stream.CanvasId
            : (!string.IsNullOrWhiteSpace(label.CanvasId)
                ? label.CanvasId.Trim()
                : (label.IsInkText ? canvas.FindEnclosingCanvasId(pos.X, pos.Y) : null));
        bool targetCanvasPresent = !string.IsNullOrWhiteSpace(effectiveCanvasId);
        int? attachedPid = targetCanvasPresent ? null : stream is null ? ResolveDesktopOwnerPid() : stream.OwnerPid;
        bool isStreaming = stream?.IsStreaming == true;
        string? persistentName = !label.IsInkText ? null : stream is null ? label.Id : stream.PersistentName;

        string? effectiveLabelId = label.Id;
        Guid? effectiveInkId = stream?.Id;

        if (label.IsInkText && stream is null)
        {
            if (!skipAnchorAvoidance && !targetCanvasPresent && string.IsNullOrWhiteSpace(persistentName))
            {
                (effectiveRawX, effectiveRawY, bool moved) = ResolveEphemeralDesktopInkText1AnchorOnUi(
                    canvas, effectiveRawX, effectiveRawY, label.Text, label.Size, label.HasExplicitPixelSize, attachedPid, map,
                    preferredExistingAnchor: null, excludeLabelId: null);
                if (moved)
                {
                    pos = MapPoint(effectiveRawX, effectiveRawY, map, alreadyNormalized: true);
                    anchorRelocated = true;
                }
            }

            // Keep direct non-streaming desktop `ink text1` synchronized in InkLayerEngine so subsequent
            // avoidance, clear, eraser-by-ID, and platter-close operations see identical state across both stores.
            if (!targetCanvasPresent && string.IsNullOrWhiteSpace(persistentName))
            {
                try
                {
                    bool bgOn = _inkLayer.ResolveText1Background(label.Color, label.Background).Enabled;
                    var formalPhysBounds = EvaluateDesktopInkActualPhysicalRectOnUi(
                        canvas, effectiveRawX, effectiveRawY, label.Text, label.Size, label.HasExplicitPixelSize, bgOn, map);
                    var formal = _inkLayer.CommitFormalText1(
                        x: effectiveRawX,
                        y: effectiveRawY,
                        text: label.Text,
                        color: label.Color,
                        size: label.Size,
                        explicitCanvasId: null,
                        explicitBackground: label.Background,
                        ownerPid: attachedPid,
                        persistentName: null,
                        physicalBounds: formalPhysBounds,
                        frameSpaceKey: BuildFrameSpaceKey(map),
                        trackFace: label.TrackFace);
                    effectiveInkId = formal.Id;
                    if (string.IsNullOrWhiteSpace(effectiveLabelId))
                        effectiveLabelId = formal.SyncId;
                }
                catch (AssistantException)
                {
                    // Preserve existing permissive behavior for out-of-range synthetic test coordinates.
                }
            }
        }

        double? resolvedSize = label.Size;
        if (label.HasExplicitPixelSize && label.Size is { } rawPxSize && map is { ImageWidth: > 0, DesktopWidth: > 0 } m)
        {
            double ptScale = (m.DesktopWidth / dpiScale) / m.ImageWidth;
            resolvedSize = Math.Clamp(rawPxSize * ptScale, 8.0, 120.0);
        }
        else if (label.IsInkText && !label.Size.HasValue)
        {
            resolvedSize = 20.0;
        }

        double picW = map is { ImageWidth: > 0 } pmw ? pmw.ImageWidth : 1280.0;
        double picH = map is { ImageHeight: > 0 } pmh ? pmh.ImageHeight : 720.0;
        double picX = effectiveRawX;
        double picY = effectiveRawY;
        double picFont = label.Size ?? 17.0;

        string? resolvedColor = label.Color;
        string? resolvedBg = label.Background;
        bool bgEnabled = label.BackgroundEnabled;
        bool autoContrast = false;
        if (label.IsInkText)
        {
            var bg = _inkLayer.ResolveText1Background(label.Color, label.Background);
            bgEnabled = bg.Enabled;
            resolvedBg = bg.Enabled ? bg.Color : "off";
            autoContrast = bgEnabled && !bg.Explicit;
            string? cacheKey = string.IsNullOrWhiteSpace(effectiveLabelId) ? null : effectiveLabelId.Trim();
            if (!anchorRelocated && autoContrast && cacheKey is not null &&
                canvas.GetCachedInkContrast(cacheKey, persistentName, effectiveCanvasId, attachedPid) is { } cached)
            {
                (resolvedColor, resolvedBg) = cached;
            }
            else if (autoContrast && !targetCanvasPresent &&
                     BackdropContrastResolver.IsMonochromeOrDefaultColor(resolvedColor) &&
                     canvas.TryFindOverlappingDesktopInkContrast(
                         picX, picY, label.Text, label.Size, bgEnabled,
                         picW,
                         _activeDisplayHandle != 0 ? _activeDisplayHandle : null,
                         cacheKey, attachedPid,
                         out var displacedContrast))
            {
                (resolvedColor, resolvedBg) = displacedContrast;
            }
            else
            {
                double nx = map is { ImageWidth: > 0 } mw ? Math.Clamp(picX / mw.ImageWidth, 0.0, 1.0) : 0.5;
                double ny = map is { ImageHeight: > 0 } mh ? Math.Clamp(picY / mh.ImageHeight, 0.0, 1.0) : 0.5;

                (resolvedColor, resolvedBg) = BackdropContrastResolver.ResolvePillContrast(
                    resolvedColor,
                    resolvedBg,
                    backgroundEnabled: bgEnabled,
                    explicitBackground: bg.Explicit,
                    targetCanvasPresent: targetCanvasPresent,
                    backdropJpeg: activeFrame?.EffectiveBackdropJpeg,
                    normalizedX: nx,
                    normalizedY: ny);
            }
        }

        var translated = label with
        {
            X = pos.X,
            Y = pos.Y,
            Id = effectiveLabelId,
            Size = resolvedSize,
            Color = resolvedColor,
            Background = resolvedBg,
            CanvasId = effectiveCanvasId,
            BackgroundEnabled = bgEnabled,
            TrackFace = (stream?.TrackFace ?? label.TrackFace) && !targetCanvasPresent
        };
        string id = canvas.AddLabel(
            translated,
            attachedAppPid: attachedPid,
            pictureX: picX,
            pictureY: picY,
            pictureWidth: picW,
            pictureHeight: picH,
            pictureFontSize: picFont,
            desktopLeft: map?.DesktopLeft ?? 0,
            desktopTop: map?.DesktopTop ?? 0,
            desktopWidth: map?.DesktopWidth ?? picW,
            desktopHeight: map?.DesktopHeight ?? picH,
            isStreaming: isStreaming,
            persistentName: persistentName,
            hasAutoContrast: autoContrast,
            inkId: effectiveInkId,
            allowImplicitCanvasAttachment: false);
        return ToolExecutionResult.Success(JsonSerializer.Serialize(new
        {
            ok = true,
            tool = "label",
            id,
            x = pos.X,
            y = pos.Y,
            color = resolvedColor,
            bg = resolvedBg,
            size = resolvedSize,
            canvas = effectiveCanvasId,
            attached_pid = attachedPid,
            streaming = isStreaming
        }));
    }

    private DesktopCanvasWindow EnsureCanvasOnUi()
    {
        var canvas = _canvas;
        if (canvas == null)
        {
            canvas = new DesktopCanvasWindow
            {
                Capturable = _overlayCapturable,
                ActiveExternalAppPid = _activeExternalAppPid,
                ActiveDisplayHandle = _activeDisplayHandle,
                ActiveDisplayBoundsPhysical = _activeDisplayBoundsPhys
            };
            canvas.DesktopStrokesDismissed += _inkLayer.DismissDesktopStrokes;
            canvas.StrictStrokeReplaced += (display, board, ownerPid, id) =>
                _inkLayer.RemoveStrokeById(id, board, ownerPid, strictOwner: true, displayHandle: display);
            canvas.ShapeGroupDismissedWithDisplay += (ids, display) =>
            {
                ShapeGroupDismissedWithDisplay?.Invoke(ids, display);
                ShapeGroupDismissed?.Invoke(ids);
            };
            canvas.LabelDismissed += OnCanvasLabelDismissed;
            canvas.LabelDismissedWithSource += OnCanvasLabelDismissedWithSource;
            canvas.LabelDismissedWithSourceAndDisplay += OnCanvasLabelDismissedWithSourceAndDisplay;
            canvas.LabelDismissedWithSourceDisplayAndOwner += OnCanvasLabelDismissedWithSourceDisplayAndOwner;
            canvas.PlatterDismissed += OnCanvasPlatterDismissed;
            canvas.PlatterDismissedWithOwner += OnCanvasPlatterDismissedWithOwner;
            canvas.InkTextsRemoved += (display, canvasId, ids) =>
                _inkLayer.RemoveTextsById(ids, display, canvasId);
            canvas.StreamingInkTextDismissed += id => StreamingInkTextDismissed?.Invoke(id);
            canvas.FaceAnchorsChanged += OnCanvasFaceAnchorsChanged;
            _canvas = canvas;
        }
        return canvas;
    }

    public void ConfigureFaceTracking(
        ScreenCaptureService captureService,
        FaceAnchorTracker.FaceDetectorDelegate? detectorOverride = null)
    {
        ArgumentNullException.ThrowIfNull(captureService);
        if (_disposed)
            return;

        FaceAnchorTracker? oldTracker;
        WinRtScreenFaceDetector? oldDetector;
        ScreenCaptureService? oldCapture;

        lock (_faceTrackingGate)
        {
            oldTracker = _faceTracker;
            oldDetector = _winRtFaceDetector;
            oldCapture = _faceCaptureService;

            WinRtScreenFaceDetector? newDetector = detectorOverride is null ? new WinRtScreenFaceDetector() : null;
            FaceAnchorTracker.FaceDetectorDelegate detectorDelegate = detectorOverride ?? newDetector!.DetectFacesAsync;

            var newTracker = new FaceAnchorTracker(
                detector: detectorDelegate,
                streamControl: captureService.SetFaceTrackingTap,
                authorizationRevisionProvider: () => captureService.DesktopRevision);
            newTracker.OffsetsUpdated += OnFaceOffsetsUpdated;

            _faceCaptureService = captureService;
            _winRtFaceDetector = newDetector;
            _faceTracker = newTracker;
            captureService.FaceTrackingRevoked += StopFaceTracking;
        }

        if (oldCapture is not null)
            oldCapture.FaceTrackingRevoked -= StopFaceTracking;
        if (oldTracker is not null)
        {
            oldTracker.OffsetsUpdated -= OnFaceOffsetsUpdated;
            oldTracker.Dispose();
        }
        oldDetector?.Dispose();

        ForceReconcileFaceAnchors();
    }

    internal void ConfigureFaceTrackingForTesting(FaceAnchorTracker tracker)
    {
        ArgumentNullException.ThrowIfNull(tracker);
        if (_disposed)
            return;

        FaceAnchorTracker? oldTracker;
        WinRtScreenFaceDetector? oldDetector;
        ScreenCaptureService? oldCapture;

        lock (_faceTrackingGate)
        {
            oldTracker = _faceTracker;
            oldDetector = _winRtFaceDetector;
            oldCapture = _faceCaptureService;

            tracker.OffsetsUpdated += OnFaceOffsetsUpdated;
            _faceTracker = tracker;
            _winRtFaceDetector = null;
            _faceCaptureService = null;
        }

        if (oldCapture is not null)
            oldCapture.FaceTrackingRevoked -= StopFaceTracking;
        if (oldTracker is not null)
        {
            oldTracker.OffsetsUpdated -= OnFaceOffsetsUpdated;
            oldTracker.Dispose();
        }
        oldDetector?.Dispose();

        ForceReconcileFaceAnchors();
    }

    public void StopFaceTracking()
    {
        FaceAnchorTracker? tracker;
        lock (_faceTrackingGate)
            tracker = _faceTracker;

        tracker?.Stop();

        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        void ClearOnUi() => _canvas?.ClearFaceTrackingOffsetsOnUi();
        if (_dispatcher.CheckAccess())
            ClearOnUi();
        else
            _dispatcher.BeginInvoke(DispatcherPriority.Render, (Action)ClearOnUi);
    }

    public void ForceReconcileFaceAnchors()
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        void ReconcileOnUi()
        {
            _canvas?.ForceReconcileFaceAnchorsOnUi();
            FaceAnchorTracker? tracker;
            lock (_faceTrackingGate)
                tracker = _faceTracker;
            tracker?.ResyncStreamControl();
        }
        if (_dispatcher.CheckAccess())
            ReconcileOnUi();
        else
            _dispatcher.BeginInvoke(DispatcherPriority.Normal, (Action)ReconcileOnUi);
    }

    private void OnCanvasFaceAnchorsChanged(
        IReadOnlyList<FaceTrackedAnchorDescriptor> descriptors,
        FaceDisplayGeometry? geometry)
    {
        if (_disposed)
            return;

        FaceAnchorTracker? tracker;
        lock (_faceTrackingGate)
            tracker = _faceTracker;

        tracker?.ReconcileAnchors(descriptors, geometry);
    }

    private void OnFaceOffsetsUpdated(
        IReadOnlyDictionary<FaceAnchorKey, (double Dx, double Dy)> offsets,
        long epoch)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        // Snapshot into an immutable copy before marshalling onto WPF UI Dispatcher.
        var snapshot = new Dictionary<FaceAnchorKey, (double Dx, double Dy)>(offsets);
        void ApplyOnUi()
        {
            if (_disposed)
                return;
            FaceAnchorTracker? tracker;
            lock (_faceTrackingGate)
                tracker = _faceTracker;
            if (tracker is not null && tracker.TrackingEpoch != epoch)
                return;
            _canvas?.ApplyFaceTrackingOffsetsOnUi(snapshot, epoch);
        }

        if (_dispatcher.CheckAccess())
            ApplyOnUi();
        else
            _dispatcher.BeginInvoke(DispatcherPriority.Render, (Action)ApplyOnUi);
    }

    private void OnCanvasPlatterDismissed(string platterId, nint? displayHandle) =>
        OnCanvasPlatterDismissedCore(platterId, displayHandle, ownerPid: null, matchOwner: false);

    private void OnCanvasPlatterDismissedWithOwner(string platterId, nint? displayHandle, int? ownerPid) =>
        OnCanvasPlatterDismissedCore(platterId, displayHandle, ownerPid, matchOwner: true);

    private void OnCanvasPlatterDismissedCore(string platterId, nint? displayHandle, int? ownerPid, bool matchOwner)
    {
        if (RemovePlatterAndContainedLabels(platterId, displayHandle, exactDisplayMatch: true, ownerPid: ownerPid, matchOwner: matchOwner))
            SyncOverlayState();
        PlatterDismissed?.Invoke(platterId, displayHandle);
    }

    private void OnCanvasLabelDismissed(string labelId) =>
        OnCanvasLabelDismissedCore(labelId, null, null, null, matchOwner: false);

    private void OnCanvasLabelDismissedWithSource(string labelId, FloatingLabelSource? source) =>
        OnCanvasLabelDismissedCore(labelId, source, null, null, matchOwner: false);

    private void OnCanvasLabelDismissedWithSourceAndDisplay(string labelId, FloatingLabelSource? source, nint? displayHandle) =>
        OnCanvasLabelDismissedCore(labelId, source, displayHandle, null, matchOwner: false);

    private void OnCanvasLabelDismissedWithSourceDisplayAndOwner(string labelId, FloatingLabelSource? source, nint? displayHandle, int? ownerPid) =>
        OnCanvasLabelDismissedCore(labelId, source, displayHandle, ownerPid, matchOwner: true);

    private void OnCanvasLabelDismissedCore(string labelId, FloatingLabelSource? source, nint? displayHandle, int? ownerPid, bool matchOwner)
    {
        if (source is not null)
        {
            if (RemoveLabel(labelId, source, desktopOnly: true, displayHandle: displayHandle, exactDisplayMatch: true, ownerPid: ownerPid, matchOwner: matchOwner))
                SyncOverlayState();
            LabelDismissed?.Invoke(labelId);
            return;
        }
        if (LabelDismissed is { } handler)
            handler(labelId);
        else if (RemoveLabel(labelId, source: null, desktopOnly: true, displayHandle: displayHandle, exactDisplayMatch: true, ownerPid: ownerPid, matchOwner: matchOwner))
            SyncOverlayState();
    }

    private AgentCursorWindow EnsureCursorOnUi()
    {
        var cursor = _cursor;
        if (cursor == null)
        {
            cursor = new AgentCursorWindow { Capturable = _overlayCapturable };
            _cursor = cursor;
        }
        return cursor;
    }

    private UserCursorAnchorWindow EnsureUserCursorAnchorOnUi()
    {
        var anchor = _userCursorAnchor;
        if (anchor == null)
        {
            anchor = new UserCursorAnchorWindow { Capturable = _overlayCapturable };
            _userCursorAnchor = anchor;
        }
        return anchor;
    }

    /// <summary>
    /// Resolves the active frame's ScreenshotMap, respecting ROI zoom whether DesktopBounds was
    /// pre-cropped to the zoomed region or still carries full-monitor bounds.
    /// </summary>
    private static ScreenshotMap? ResolveScreenshotMap(CapturedFrame? activeFrame)
    {
        if (activeFrame == null || activeFrame.ImageWidth <= 0 || activeFrame.ImageHeight <= 0 || !activeFrame.DesktopBounds.IsValid)
            return null;

        if (activeFrame.IsZoomed &&
            activeFrame.ZoomRegionInFullImage is { IsValid: true } roi &&
            activeFrame.FullImageWidth > 0 &&
            activeFrame.FullImageHeight > 0 &&
            (roi.Left > 0 || roi.Top > 0 || roi.Width < activeFrame.FullImageWidth || roi.Height < activeFrame.FullImageHeight) &&
            activeFrame.MonitorHandle != nint.Zero &&
            TryGetMonitorBounds(activeFrame.MonitorHandle, out var monitorRect) &&
            activeFrame.DesktopBounds == monitorRect)
        {
            var fullMap = new ScreenshotMap(
                activeFrame.FullImageWidth,
                activeFrame.FullImageHeight,
                monitorRect.Left,
                monitorRect.Top,
                monitorRect.Width,
                monitorRect.Height);

            if (fullMap.TryMapRegion(roi, out var zoomedDesktop))
            {
                return new ScreenshotMap(
                    activeFrame.ImageWidth,
                    activeFrame.ImageHeight,
                    zoomedDesktop.Left,
                    zoomedDesktop.Top,
                    zoomedDesktop.Width,
                    zoomedDesktop.Height);
            }
        }

        return activeFrame.ToScreenshotMap();
    }

    private InkPoint[] NormalizeAbsoluteInkPoints(IReadOnlyList<InkPoint> raw, ScreenshotMap? map)
    {
        if (raw.Count == 0)
            return [];
        var normalized = new InkPoint[raw.Count];
        for (int i = 0; i < raw.Count; i++)
        {
            var rp = raw[i];
            if (rp.IsAbsolute)
            {
                var (nx, ny) = NormalizePictureCoordinates(rp.X, rp.Y, map);
                normalized[i] = new InkPoint(nx, ny);
            }
            else
            {
                normalized[i] = rp;
            }
        }
        return normalized;
    }

    private static (double X, double Y) MapPoint(double x, double y, ScreenshotMap? map, bool alreadyNormalized = false)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
            return (0, 0);

        if (map is { ImageWidth: > 0, ImageHeight: > 0, DesktopWidth: > 0, DesktopHeight: > 0 } m)
        {
            double ix = x;
            double iy = y;
            if (!alreadyNormalized && m.ImageWidth > 1 && m.ImageHeight > 1 &&
                ix >= 0 && ix <= 1 && iy >= 0 && iy <= 1 &&
                (ix is > 0 and < 1 || iy is > 0 and < 1))
            {
                ix *= m.ImageWidth;
                iy *= m.ImageHeight;
            }

            if (m.TryMap(ix, iy, out var exactPixel))
                return (exactPixel.X, exactPixel.Y);

            double physX = m.DesktopLeft + ix * m.DesktopWidth / m.ImageWidth;
            double physY = m.DesktopTop + iy * m.DesktopHeight / m.ImageHeight;
            return (Math.Round(physX), Math.Round(physY));
        }

        if (!alreadyNormalized && x >= 0 && x <= 1 && y >= 0 && y <= 1 && (x is > 0 and < 1 || y is > 0 and < 1))
        {
            int screenW = GetSystemMetrics(SM_CXSCREEN);
            int screenH = GetSystemMetrics(SM_CYSCREEN);
            if (screenW <= 0) screenW = 1920;
            if (screenH <= 0) screenH = 1080;
            return (Math.Round(x * screenW), Math.Round(y * screenH));
        }

        return (x, y);
    }

    private static (double X, double Y, double W, double H) UnmapPhysicalRect(
        double physX,
        double physY,
        double physW,
        double physH,
        ScreenshotMap? map)
    {
        if (map is { ImageWidth: > 0, ImageHeight: > 0, DesktopWidth: > 0, DesktopHeight: > 0 } m)
        {
            double sx = (double)m.ImageWidth / m.DesktopWidth;
            double sy = (double)m.ImageHeight / m.DesktopHeight;
            return (
                (physX - m.DesktopLeft) * sx,
                (physY - m.DesktopTop) * sy,
                physW * sx,
                physH * sy);
        }

        return (physX, physY, physW, physH);
    }

    private static (double Dx, double Dy) MapDelta(double dx, double dy, ScreenshotMap? map)
    {
        if (!double.IsFinite(dx)) dx = 0;
        if (!double.IsFinite(dy)) dy = 0;

        if (map is { ImageWidth: > 0, ImageHeight: > 0, DesktopWidth: > 0, DesktopHeight: > 0 } m)
        {
            double scaleX = (double)m.DesktopWidth / m.ImageWidth;
            double scaleY = (double)m.DesktopHeight / m.ImageHeight;
            return (dx * scaleX, dy * scaleY);
        }

        return (dx, dy);
    }

    private static double MapScalarLength(double length, ScreenshotMap? map)
    {
        if (!double.IsFinite(length) || length <= 0)
            return length;

        if (map is { ImageWidth: > 0, ImageHeight: > 0, DesktopWidth: > 0, DesktopHeight: > 0 } m)
        {
            double scaleX = (double)m.DesktopWidth / m.ImageWidth;
            double scaleY = (double)m.DesktopHeight / m.ImageHeight;
            return length * ((scaleX + scaleY) * 0.5);
        }

        return length;
    }

    private static bool TryGetMonitorBounds(nint monitorHandle, out PixelRect bounds)
    {
        bounds = default;
        var emptyRect = new NativeRect { Left = 0, Top = 0, Right = 0, Bottom = 0 };
        var info = new MONITORINFO
        {
            cbSize = (uint)Marshal.SizeOf<MONITORINFO>(),
            rcMonitor = emptyRect,
            rcWork = emptyRect,
            dwFlags = 0
        };

        if (!GetMonitorInfoW(monitorHandle, ref info))
            return false;

        return PixelRect.TryEnclose(
            info.rcMonitor.Left,
            info.rcMonitor.Top,
            info.rcMonitor.Right,
            info.rcMonitor.Bottom,
            out bounds);
    }

    private async Task<T> InvokeOnUiAsync<T>(Func<T> func, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_dispatcher.CheckAccess())
            return func();
        return await _dispatcher.InvokeAsync(func, DispatcherPriority.Normal, ct).Task.ConfigureAwait(false);
    }

    private async Task InvokeOnUiAsync(Action action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_dispatcher.CheckAccess())
        {
            action();
            return;
        }
        await _dispatcher.InvokeAsync(action, DispatcherPriority.Normal, ct).Task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        FaceAnchorTracker? trackerToDispose;
        WinRtScreenFaceDetector? detectorToDispose;
        ScreenCaptureService? captureToUnhook;
        lock (_faceTrackingGate)
        {
            trackerToDispose = _faceTracker;
            detectorToDispose = _winRtFaceDetector;
            captureToUnhook = _faceCaptureService;
            _faceTracker = null;
            _winRtFaceDetector = null;
            _faceCaptureService = null;
        }
        if (captureToUnhook is not null)
            captureToUnhook.FaceTrackingRevoked -= StopFaceTracking;
        if (trackerToDispose is not null)
        {
            trackerToDispose.OffsetsUpdated -= OnFaceOffsetsUpdated;
            trackerToDispose.Dispose();
        }
        detectorToDispose?.Dispose();

        if (_systemEventsSubscribed)
        {
            _systemEventsSubscribed = false;
            try { Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnSystemDisplaySettingsChanged; } catch { }
            try { Microsoft.Win32.SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged; } catch { }
        }

        void CloseWindows()
        {
            var canvas = _canvas;
            _canvas = null;
            if (canvas != null)
            {
                try { canvas.Close(); } catch { }
            }

            var cursor = _cursor;
            _cursor = null;
            if (cursor != null)
            {
                try { cursor.Close(); } catch { }
            }

            var anchor = _userCursorAnchor;
            _userCursorAnchor = null;
            if (anchor != null)
            {
                try { anchor.Close(); } catch { }
            }
        }

        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        if (_dispatcher.CheckAccess())
        {
            CloseWindows();
        }
        else
        {
            try { _dispatcher.Invoke(CloseWindows); } catch { }
        }
    }

    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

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
        public uint cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}
