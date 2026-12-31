using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Skydive.Core;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using WinRtAlphaMode = global::Windows.Graphics.Imaging.BitmapAlphaMode;
using WinRtBitmapEncoder = global::Windows.Graphics.Imaging.BitmapEncoder;
using WinRtBitmapInterpolationMode = global::Windows.Graphics.Imaging.BitmapInterpolationMode;
using WinRtBitmapPixelFormat = global::Windows.Graphics.Imaging.BitmapPixelFormat;
using WinRtBitmapPropertySet = global::Windows.Graphics.Imaging.BitmapPropertySet;
using WinRtBitmapTypedValue = global::Windows.Graphics.Imaging.BitmapTypedValue;
using WinRtSoftwareBitmap = global::Windows.Graphics.Imaging.SoftwareBitmap;
using WinRtBuffer = global::Windows.Storage.Streams.Buffer;
using WinRtDataReader = global::Windows.Storage.Streams.DataReader;
using WinRtDataWriter = global::Windows.Storage.Streams.DataWriter;
using WinRtInMemoryStream = global::Windows.Storage.Streams.InMemoryRandomAccessStream;
using WinRtPropertyType = global::Windows.Foundation.PropertyType;

namespace Skydive.Windows;

public sealed class ScreenCaptureService : IDisposable
{
    /// <summary>Phase 0 benchmark sweet spot (`1056px`, aligned with macOS PR #33 `EnvConfig.defaultCaptureMaxWidth`).</summary>
    public const int StandardMaxWidth = SkydiveEnvConfig.DefaultCaptureMaxWidth;
    public const float StandardJpegQuality = 0.65f;
    public const int HighDetailMaxWidth = SkydiveEnvConfig.MaxCaptureMaxWidth;
    public const float HighDetailJpegQuality = 0.82f;
    public const int LumaWidth = 32;
    public const int LumaHeight = 20;
    public const double SettleChangeThreshold = 1.6;
    public const double SettleStableThreshold = 0.8;
    public const int SettlePollIntervalMs = 90;

    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const uint MONITOR_DEFAULTTOPRIMARY = 1;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint MONITORINFOF_PRIMARY = 0x00000001;
    private const uint SRCCOPY = 0x00CC0020;
    private const uint DIB_RGB_COLORS = 0;
    private const uint PW_RENDERFULLCONTENT = 2;

    private readonly ActionGate _actionGate;
    private readonly ExternalAppTracker _appTracker;
    private readonly SemaphoreSlim _captureLock = new(1, 1);
    private readonly object _signalLock = new();

    private IDirect3DDevice? _d3dDevice;
    private GraphicsCaptureItem? _activeItem;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;
    private nint _activeTargetHandle;
    private bool _activeTargetIsMonitor;
    private SizeInt32 _poolSize;
    private bool _sessionClosed;
    private long _arrivedSeq;
    private TaskCompletionSource? _frameReadyTcs;

    internal readonly record struct TimedPixels(byte[] Bgra, int Width, int Height, double CapturedAt);
    private TimedPixels? _cachedPixels;
    private readonly StreamThumbnailBuffer _thumbnailBuffer = new(capacity: 8);
    private long _desktopRevision;
    private long _sessionStartRevision;
    private long _poolRevision;
    private long _jpegEncodeCount;

    private long _nextFrameId;
    private int _disposed;
    private int _pendingBlockedTeardown;

    private readonly object _faceTrackingLock = new();
    private int _faceTrackingEnabledFlag;
    private nint _faceTrackingTargetHandle;
    private Action<FaceTrackingFrameInput>? _faceTrackingCallback;
    private double _lastFaceFrameSystemTime = double.NegativeInfinity;
    private int _faceTrackingDispatchScheduled;
    private int _faceTrackingFramePending;

    public long JpegEncodeCount => Interlocked.Read(ref _jpegEncodeCount);

    internal event Action? AccessDenied;
    internal event Action? FaceTrackingRevoked;
    internal Func<bool>? IsCaptureBlocked { get; set; }
    internal long DesktopRevision => Volatile.Read(ref _desktopRevision);
    internal bool IsFaceTrackingTapActive => Volatile.Read(ref _faceTrackingEnabledFlag) != 0;
    internal string LastFaceSampleStatusForTesting { get; private set; } = "never_run";

    internal static bool IsAccessDenied(Exception error) =>
        error is UnauthorizedAccessException or System.Security.SecurityException or
            Win32Exception { NativeErrorCode: 5 or 1260 } ||
        IsDeniedHResult(error.HResult);

    private static bool IsDeniedHResult(int hr) =>
        unchecked((uint)hr) is 0x80070005 or 0x800704EC or 0x887A002B;

    public StreamThumbnailSample? GetLatestStreamThumbnailSample(nint? targetMonitorHandle = null, double maxAgeSeconds = 2.0) =>
        _thumbnailBuffer.GetLatestSample(targetMonitorHandle, maxAgeSeconds: maxAgeSeconds);

    public IReadOnlyList<StreamThumbnailSample> GetRecentStreamThumbnailSamples(nint? targetMonitorHandle = null, double maxAgeSeconds = 0.6) =>
        _thumbnailBuffer.GetRecentSamples(targetMonitorHandle, maxAgeSeconds: maxAgeSeconds);

    // A frame-arrival callback only signals the pool. Drain it on demand while a rapid-key
    // settle or static-frame check is active; never start a capture session, wait for a frame or encode a JPEG here.
    internal async ValueTask<StreamThumbnailSample?> SampleMotionThumbnailAsync(CancellationToken ct)
    {
        if (!_captureLock.Wait(0, ct))
            return null;
        Direct3D11CaptureFrame? frame = null;
        long revision = DesktopRevision;
        Exception denial;
        try
        {
            if (_framePool is not { } pool || _sessionClosed || _poolRevision != revision ||
                IsCaptureBlocked?.Invoke() == true || HasPendingOverlayPublish?.Invoke() == true ||
                !ActionGate.HasInteractiveDesktop())
                return null;
            var target = ResolveCaptureTarget();
            if (target.IsMonitor != _activeTargetIsMonitor || target.TargetHandle != _activeTargetHandle ||
                target.MonitorHandle != _thumbnailBuffer.DisplayHandle)
                return null;

            DrainAvailableFrames(pool, ref frame);
            lock (_signalLock)
            {
                if (_cachedPixels is not { } last)
                    return null;
                if (frame is null || frame.SystemRelativeTime.TotalSeconds <= last.CapturedAt)
                {
                    VerifyDesktopRevision(revision, ct);
                    _thumbnailBuffer.RecordIdleHeartbeat();
                    return _thumbnailBuffer.GetLatestSample(target.MonitorHandle);
                }
                // The probe just consumed newer damage. If copying it times out, a
                // subsequent normal capture must not return the pre-action bitmap.
                _cachedPixels = null;
                VerifyDesktopRevision(revision, ct);
            }

            var pixels = await CopyWgcFrameLockedAsync(pool, frame, ct).ConfigureAwait(false);
            if (!ActionGate.HasInteractiveDesktop())
                return null;
            byte[] luma = ComputeLumaThumbnail(pixels.Bgra, pixels.Width, pixels.Height);
            lock (_signalLock)
            {
                VerifyDesktopRevision(revision, ct);
                _cachedPixels = pixels;
                return _thumbnailBuffer.RecordFrame(luma, pixels.CapturedAt);
            }
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            RejectCaptureLocked();
            denial = ex;
        }
        catch (COMException)
        {
            DisposeSessionLocked();
            return null; // The normal capture path can rebuild WGC or fall back to GDI.
        }
        finally
        {
            frame?.Dispose();
            ReleaseCaptureLock();
        }
        throw ReportDenial(denial, revision, ct);
    }

    internal void InvalidateDesktopFrames(bool sessionChanged = true)
    {
        // Do not block a session switch on WGC or the UI thread. The next capture reopens the pool.
        lock (_signalLock)
        {
            InvalidateDesktopFramesLocked();
            if (sessionChanged)
                Volatile.Write(ref _sessionStartRevision, _desktopRevision);
        }
        // An isolated check or manual screen-off can block capture while the live pool is idle or
        // right after a reader passed ReleaseCaptureLock's check before calling Release().
        if (IsCaptureBlocked?.Invoke() == true && Volatile.Read(ref _disposed) == 0)
        {
            ClearFaceTrackingTap(notifyRevoked: true);
            if (_captureLock.Wait(0))
            {
                ReleaseCaptureLock();
            }
            else if (Interlocked.Exchange(ref _pendingBlockedTeardown, 1) == 0)
            {
                _ = Task.Run(async () =>
                {
                    bool flagOwned = true;
                    try
                    {
                        if (Volatile.Read(ref _disposed) != 0)
                            return;
                        await _captureLock.WaitAsync().ConfigureAwait(false);
                        Volatile.Write(ref _pendingBlockedTeardown, 0);
                        flagOwned = false;
                        // ReleaseCaptureLock unconditionally releases _captureLock in its own finally.
                        ReleaseCaptureLock();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Disposed concurrently while waiting.
                    }
                    finally
                    {
                        if (flagOwned)
                            Volatile.Write(ref _pendingBlockedTeardown, 0);
                    }
                });
            }
        }
    }

    private void ReleaseCaptureLock()
    {
        try
        {
            if (_framePool is not null && IsCaptureBlocked?.Invoke() == true)
                DisposeSessionLocked();
        }
        finally
        {
            _captureLock.Release();
        }

        if (Volatile.Read(ref _faceTrackingEnabledFlag) != 0 &&
            Volatile.Read(ref _faceTrackingFramePending) != 0 &&
            Volatile.Read(ref _disposed) == 0 &&
            IsCaptureBlocked?.Invoke() != true)
        {
            ScheduleFaceTrackingDispatch();
        }
    }

    private void InvalidateDesktopFramesLocked()
    {
        Interlocked.Increment(ref _desktopRevision);
        _cachedPixels = null;
        _thumbnailBuffer.Reset();
        _frameReadyTcs?.TrySetCanceled();
        _frameReadyTcs = null;
    }

    private void RejectCaptureLocked()
    {
        InvalidateDesktopFrames(sessionChanged: false);
        DisposeSessionLocked();
    }

    internal Exception ReportDenial(Exception denial, long revision, CancellationToken ct)
    {
        // A concurrent Closed event retires pixels, not an explicit denial. Only a new
        // Windows session may supersede the old session's error.
        if (revision < Volatile.Read(ref _sessionStartRevision))
            return new InvalidOperationException("The Windows session changed during capture.", denial);
        // Stopping a turn can itself cancel a capture. Never enter the host under the capture lock.
        AccessDenied?.Invoke();
        ct.ThrowIfCancellationRequested();
        return new UnauthorizedAccessException(LocalAccessCheck.ScreenDeniedMessage, denial);
    }

    public static double ComputeMaxBlockMad(byte[] a, byte[] b) =>
        LumaThumbnailMetrics.ComputeMaxBlockMad(a, b, LumaWidth, LumaHeight, LumaThumbnailMetrics.DefaultBlockSize);

    public ScreenCaptureService(ActionGate? actionGate = null, ExternalAppTracker? appTracker = null)
    {
        _actionGate = actionGate ?? new ActionGate();
        _appTracker = appTracker ?? new ExternalAppTracker();
    }

    /// <summary>
    /// Optional single-window capture restriction. When null or 0, captures the full active monitor.
    /// </summary>
    public nint? TargetWindowHandle { get; set; }

    /// <summary>
    /// Optional pinned display monitor handle (HMONITOR). When null or 0, follows the active foreground display
    /// (aligned with macOS MultiDisplayCoordinator / MenuBarController display selector).
    /// </summary>
    public nint? TargetMonitorHandle { get; set; }

    /// <summary>
    /// Optional provider returning the physical desktop rect of a capturable animated HUD window (e.g., spinning
    /// Scheme B1 orb) to exclude from luma MAD settle/early-exit diffs so HUD motion never causes false changes.
    /// </summary>
    public Func<PixelRect?>? ExcludeFromSettleDiffProvider { get; set; }

    /// <summary>
    /// Optional secondary exclusion provider (e.g., bottom narration capsule) masked alongside
    /// <see cref="ExcludeFromSettleDiffProvider"/> during settle/early-exit MAD checks.
    /// </summary>
    public Func<PixelRect?>? SecondaryExcludeFromSettleDiffProvider { get; set; }

    /// <summary>
    /// Default screen-recording visibility for Skydive HUD &amp; overlay windows (aligned with macOS
    /// <c>EnvConfig.shared.overlayCapturable</c>): defaults to <c>true</c> unless env var
    /// <c>SKYDIVE_OVERLAY_CAPTURABLE</c> is explicitly <c>0</c>, <c>false</c>, <c>no</c>, or <c>off</c>.
    /// </summary>
    public static bool DefaultOverlayCapturable => SkydiveEnvConfig.ResolveOverlayCapturable();

    public static IReadOnlyList<DisplayInfo> EnumerateDisplays()
    {
        var displays = new List<DisplayInfo>();
        int index = 0;
        EnumDisplayMonitors(nint.Zero, nint.Zero, (hMonitor, _, _, _) =>
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(hMonitor, ref info) &&
                PixelRect.TryEnclose(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom, out var bounds))
            {
                index++;
                bool isPrimary = (info.dwFlags & MONITORINFOF_PRIMARY) != 0;
                double dpiScale = TryGetMonitorDpiScale(hMonitor);
                string name = isPrimary
                    ? $"显示器 {index} (主屏 · {bounds.Width}×{bounds.Height})"
                    : $"显示器 {index} ({bounds.Width}×{bounds.Height})";
                displays.Add(new DisplayInfo(hMonitor, name, bounds, isPrimary, dpiScale));
            }
            return true;
        }, nint.Zero);
        return displays;
    }

    public static string? DescribeMultiDisplayTopology(nint? pinnedMonitor = null)
    {
        var displays = EnumerateDisplays();
        if (displays.Count <= 1)
            return null;

        var parts = new List<string>(displays.Count);
        for (int i = 0; i < displays.Count; i++)
        {
            var d = displays[i];
            string marker = pinnedMonitor == d.Handle ? " [pinned]" : (d.IsPrimary ? " [primary]" : string.Empty);
            parts.Add($"#{i + 1} ({d.Bounds.Left},{d.Bounds.Top},{d.Bounds.Width}x{d.Bounds.Height}){marker}");
        }
        return string.Join("; ", parts);
    }

    internal static double? TryGetMonitorDpiScaleExact(nint hMonitor)
    {
        if (hMonitor == nint.Zero)
            return null;
        try
        {
            if (GetDpiForMonitor(hMonitor, 0 /* MDT_EFFECTIVE_DPI */, out uint dpiX, out _) == 0 && dpiX >= 72)
                return dpiX / 96.0;
        }
        catch { }
        return null;
    }

    private static double TryGetMonitorDpiScale(nint hMonitor) =>
        TryGetMonitorDpiScaleExact(hMonitor) ?? 1.0;

    public static bool ApplyOverlayCaptureAffinity(nint hwnd, bool capturable)
    {
        if (hwnd == 0)
            return false;

        return SetWindowDisplayAffinity(hwnd, capturable ? WDA_NONE : WDA_EXCLUDEFROMCAPTURE);
    }

    public static bool ApplyOverlayCaptureAffinity(nint hwnd, Func<string, string?>? envReader) =>
        ApplyOverlayCaptureAffinity(hwnd, SkydiveEnvConfig.ResolveOverlayCapturable(envReader));

    internal static bool TryGetWindowDisplayAffinityForTesting(nint hwnd, out uint affinity)
    {
        affinity = 0;
        return hwnd != 0 && GetWindowDisplayAffinity(hwnd, out affinity);
    }

    internal static bool IsAffinityExcludedFromCapture(uint affinity) => affinity == WDA_EXCLUDEFROMCAPTURE;
    internal static bool IsAffinityCapturable(uint affinity) => affinity == WDA_NONE;

    public static bool TryGetMonitorBounds(nint hMonitor, out PixelRect bounds)
    {
        bounds = GetMonitorBounds(hMonitor);
        return bounds.IsValid;
    }

    public static PixelRect GetMonitorBoundsForPoint(DesktopPixel point)
    {
        nint hMon = MonitorFromPoint(new NativePoint(point.X, point.Y), MONITOR_DEFAULTTONEAREST);
        var bounds = GetMonitorBounds(hMon);
        if (bounds.IsValid)
            return bounds;

        hMon = MonitorFromPoint(new NativePoint(0, 0), MONITOR_DEFAULTTOPRIMARY);
        bounds = GetMonitorBounds(hMon);
        return bounds.IsValid ? bounds : new PixelRect(0, 0, 1920, 1080);
    }

    /// <summary>
    /// Resolves the live active HMONITOR handle (preferring explicit pinned monitor, then live foreground
    /// external window monitor, then cursor monitor, then primary monitor) for TTFT-4 display-switch verification (PR #53).
    /// </summary>
    public static nint GetActiveMonitorHandle(nint? targetMonitorHandle = null, nint foregroundHwnd = 0)
    {
        if (targetMonitorHandle is { } pinned && pinned != 0 && GetMonitorBounds(pinned).IsValid)
            return pinned;
        if (foregroundHwnd != 0)
        {
            nint winMon = MonitorFromWindow(foregroundHwnd, MONITOR_DEFAULTTONEAREST);
            if (winMon != 0)
                return winMon;
        }
        if (GetCursorPos(out var cursorPt))
        {
            nint cursorMon = MonitorFromPoint(cursorPt, MONITOR_DEFAULTTONEAREST);
            if (cursorMon != 0)
                return cursorMon;
        }
        return MonitorFromPoint(new NativePoint(0, 0), MONITOR_DEFAULTTOPRIMARY);
    }

    /// <summary>
    /// Resolves the physical center pixel of the active display (preferring cursor/active display over pinned/primary,
    /// aligned with macOS PR #43 review fix `MenuBarController.activeDisplayCenterCG()`).
    /// </summary>
    public static DesktopPixel GetActiveDisplayCenterPhysical(nint? targetMonitorHandle = null)
    {
        if (GetCursorPos(out var cursorPt))
        {
            nint cursorMon = MonitorFromPoint(cursorPt, MONITOR_DEFAULTTONEAREST);
            var cursorBounds = GetMonitorBounds(cursorMon);
            if (cursorBounds.IsValid)
                return new DesktopPixel(cursorBounds.Left + cursorBounds.Width / 2, cursorBounds.Top + cursorBounds.Height / 2);
        }

        if (targetMonitorHandle is { } pinned && pinned != 0)
        {
            var pinnedBounds = GetMonitorBounds(pinned);
            if (pinnedBounds.IsValid)
                return new DesktopPixel(pinnedBounds.Left + pinnedBounds.Width / 2, pinnedBounds.Top + pinnedBounds.Height / 2);
        }

        nint primary = MonitorFromPoint(new NativePoint(0, 0), MONITOR_DEFAULTTOPRIMARY);
        var primaryBounds = GetMonitorBounds(primary);
        if (primaryBounds.IsValid)
            return new DesktopPixel(primaryBounds.Left + primaryBounds.Width / 2, primaryBounds.Top + primaryBounds.Height / 2);

        return new DesktopPixel(960, 540);
    }

    /// <summary>
    /// Predicts live display picture geometry <c>(Width, Height, DisplayPointsPerPixel)</c> before the first screenshot
    /// so cold-start Tier-1 KV Cache warmup matches Turn 1's instructions byte-for-byte (aligned with macOS PR #49
    /// <c>predictLiveMainDisplayPictureGeometry</c>). Prefers the display under the current cursor, falling back to
    /// <paramref name="targetMonitorHandle"/> then primary display. Returns <c>null</c> under test harnesses.
    /// </summary>
    public static (int Width, int Height, double DisplayPointsPerPixel)? PredictLiveActiveDisplayPictureGeometry(
        nint? targetMonitorHandle = null,
        int? captureMaxWidth = null,
        nint foregroundHwnd = 0)
    {
        if (TelemetryLogger.IsRunningUnderTestHarness)
            return null;

        // Codex R5 P2: Prefer caller's self-filtered external foreground HWND (or filter out own process HWND)
        // so Skydive's own HUD on a secondary monitor never hijacks cold-start display prediction!
        nint effectiveForeground = foregroundHwnd;
        if (effectiveForeground == 0)
        {
            nint rawFg = GetForegroundWindow();
            if (rawFg != 0 &&
                GetWindowThreadProcessId(rawFg, out int fgPid) != 0 &&
                fgPid != Environment.ProcessId)
            {
                effectiveForeground = rawFg;
            }
        }

        nint resolvedMon = GetActiveMonitorHandle(targetMonitorHandle, effectiveForeground);
        PixelRect bounds = resolvedMon != 0 ? GetMonitorBounds(resolvedMon) : default;
        if (!bounds.IsValid)
            return null;

        int maxW = captureMaxWidth ?? SkydiveEnvConfig.ResolveCaptureMaxWidth();
        double dpiScale = resolvedMon != 0 ? TryGetMonitorDpiScale(resolvedMon) : 1.0;
        return TerraResponsesClient.PredictPictureGeometry(bounds.Width, bounds.Height, maxW, dpiScale);
    }

    public static bool ExcludeWindowFromCapture(nint hwnd) =>
        ApplyOverlayCaptureAffinity(hwnd, capturable: false);

    /// <summary>
    /// Optional dirty-revision hook invoked before non-fastPoll captures to flush pending persistent WPF overlays
    /// (floating canvases, platters, desktop ink) through DWM and signal WGC to grab a fresh post-flush frame (PR #110).
    /// Receives a callback invoked strictly AFTER WPF's Render/Loaded pass and BEFORE DwmFlush() to snapshot arrival seq.
    /// </summary>
    public Func<CancellationToken, Action?, Task<bool>>? EnsureOverlayPublishedForCaptureAsync { get; set; }

    /// <summary>Returns true when persistent overlays have unpublished mutations requiring a non-fastPoll final frame.</summary>
    public Func<bool>? HasPendingOverlayPublish { get; set; }

    public async Task<CapturedFrame> CaptureScreenAsync(
        bool highDetail,
        PixelRect? roiOnFullImage,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        var raw = await CaptureRawFrameAsync(fastPoll: false, ct).ConfigureAwait(false);
        return await BuildCapturedFrameAsync(raw, highDetail, roiOnFullImage, encodeJpeg: true, ct).ConfigureAwait(false);
    }

    internal async Task<CapturedFrame> CaptureAfterInputAsync(CancellationToken ct)
    {
        var raw = await CaptureRawFrameAsync(fastPoll: false, ct, forceFresh: true).ConfigureAwait(false);
        return await BuildCapturedFrameAsync(raw, highDetail: false, null, encodeJpeg: true, ct).ConfigureAwait(false);
    }

    internal static async Task VerifyLiveAccessAsync(nint? monitor, CancellationToken ct)
    {
        using var tracker = new ExternalAppTracker();
        using var capture = new ScreenCaptureService(appTracker: tracker) { TargetMonitorHandle = monitor };
        var raw = await capture.CaptureRawFrameAsync(false, ct, forceFresh: true, probeOnly: true).ConfigureAwait(false);
        Array.Clear(raw.Bgra);
        capture.VerifyDesktopRevision(raw.DesktopRevision, ct);
    }

    internal async Task<CapturedFrame> BuildFrameFromRawBgraAsync(
        byte[] bgra,
        int width,
        int height,
        PixelRect desktopBounds,
        nint monitorHandle,
        bool highDetail,
        PixelRect? roiOnFullImage,
        bool encodeJpeg,
        CancellationToken ct)
    {
        byte[] luma = ComputeLumaThumbnail(bgra, width, height);
        var target = new CaptureTargetInfo(true, monitorHandle, monitorHandle, 0, desktopBounds, "Synthetic", "Frame");
        var raw = new RawCaptureResult(bgra, width, height, luma, target, DateTimeOffset.UtcNow, StreamThumbnailBuffer.MonotonicNowSeconds(),
            DesktopRevision);
        return await BuildCapturedFrameAsync(raw, highDetail, roiOnFullImage, encodeJpeg, ct).ConfigureAwait(false);
    }

    public async Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(
        CapturedFrame baseline,
        int maxWaitMs,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        var initialExclusions = CollectSettleExclusions();
        byte[]? baseLuma = baseline.LumaThumbnail;
        if (baseLuma is null || baseLuma.Length != LumaWidth * LumaHeight || maxWaitMs <= 0)
        {
            var single = await CaptureScreenAsync(highDetail: false, roiOnFullImage: null, ct).ConfigureAwait(false);
            var singleExclusions = CombineExclusions(initialExclusions, CollectSettleExclusions());
            bool singleChanged = baseLuma is { Length: LumaWidth * LumaHeight } &&
                                 single.LumaThumbnail is { Length: LumaWidth * LumaHeight } &&
                                 ComputeMeanAbsDiff(baseLuma, single.LumaThumbnail, single.DesktopBounds, singleExclusions) >= SettleChangeThreshold;
            return (single, singleChanged, false);
        }

        long start = Stopwatch.GetTimestamp();
        var deadline = TimeSpan.FromMilliseconds(maxWaitMs);
        byte[] previousLuma = baseLuma;
        RawCaptureResult? latestRaw = null;

        bool changed = false;
        bool settled = false;
        int consecutiveStable = 0;

        while (true)
        {
            var elapsed = Stopwatch.GetElapsedTime(start);
            var remaining = deadline - elapsed;
            if (remaining <= TimeSpan.Zero)
                break;

            int delayMs = (int)Math.Min(SettlePollIntervalMs, Math.Ceiling(remaining.TotalMilliseconds));
            if (delayMs > 0)
                await Task.Delay(delayMs, ct).ConfigureAwait(false);

            latestRaw = await CaptureRawFrameAsync(fastPoll: true, ct).ConfigureAwait(false);
            byte[] currentLuma = latestRaw.LumaThumbnail;
            var exclusions = CombineExclusions(initialExclusions, CollectSettleExclusions());

            double diffFromBaseline = ComputeMeanAbsDiff(baseLuma, currentLuma, latestRaw.Target.DesktopBounds, exclusions);
            double diffFromPrevious = ComputeMeanAbsDiff(previousLuma, currentLuma, latestRaw.Target.DesktopBounds, exclusions);
            previousLuma = currentLuma;

            if (!changed && diffFromBaseline >= SettleChangeThreshold)
                changed = true;

            if (changed)
            {
                if (diffFromPrevious < SettleStableThreshold)
                {
                    consecutiveStable++;
                    if (consecutiveStable >= 2)
                    {
                        settled = true;
                        break;
                    }
                }
                else
                {
                    consecutiveStable = 0;
                }
            }
        }

        if (latestRaw is null || HasPendingOverlayPublish?.Invoke() == true)
            latestRaw = await CaptureRawFrameAsync(fastPoll: false, ct).ConfigureAwait(false);
        var finalFrame = await BuildCapturedFrameAsync(latestRaw, highDetail: false, roiOnFullImage: null, encodeJpeg: true, ct)
            .ConfigureAwait(false);
        return (finalFrame, changed, settled);
    }

    /// <summary>
    /// App-agnostic EarlyExitWaitDetector aligned with macOS 58397de:
    /// For sleeps >= 500ms, monitors both foreground HWND/PID switch and 32x20 luma MAD after a 350ms grace
    /// period, exiting early once the UI changes and settles for 2 consecutive ticks, always returning a fresh frame.
    /// </summary>
    public async Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForEarlyExitAsync(
        CapturedFrame baseline,
        int waitMs,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        var initialExclusions = CollectSettleExclusions();
        int clampedMs = Math.Clamp(waitMs, 0, 30_000);
        if (clampedMs < 500)
        {
            if (clampedMs > 0)
                await Task.Delay(clampedMs, ct).ConfigureAwait(false);
            var fresh = await CaptureScreenAsync(highDetail: false, roiOnFullImage: null, ct).ConfigureAwait(false);
            var shortExclusions = CombineExclusions(initialExclusions, CollectSettleExclusions());
            bool shortChanged = baseline.LumaThumbnail is { Length: LumaWidth * LumaHeight } bLuma &&
                                fresh.LumaThumbnail is { Length: LumaWidth * LumaHeight } fLuma &&
                                ComputeMeanAbsDiff(bLuma, fLuma, fresh.DesktopBounds, shortExclusions) >= SettleChangeThreshold;
            return (fresh, shortChanged, true);
        }

        byte[]? baseLuma = baseline.LumaThumbnail;
        nint baselineFg = GetForegroundWindow();
        long start = Stopwatch.GetTimestamp();
        var deadline = TimeSpan.FromMilliseconds(clampedMs);
        var minGrace = TimeSpan.FromMilliseconds(Math.Min(400, clampedMs / 2));

        byte[]? previousLuma = baseLuma;
        RawCaptureResult? latestRaw = null;
        bool changed = false;
        bool settled = false;
        int consecutiveStable = 0;

        while (true)
        {
            var elapsed = Stopwatch.GetElapsedTime(start);
            var remaining = deadline - elapsed;
            if (remaining <= TimeSpan.Zero)
                break;

            int delayMs = (int)Math.Min(100, Math.Ceiling(remaining.TotalMilliseconds));
            if (delayMs > 0)
                await Task.Delay(delayMs, ct).ConfigureAwait(false);

            latestRaw = await CaptureRawFrameAsync(fastPoll: true, ct).ConfigureAwait(false);
            byte[] currentLuma = latestRaw.LumaThumbnail;
            var exclusions = CombineExclusions(initialExclusions, CollectSettleExclusions());

            nint currentFg = GetForegroundWindow();
            bool fgChanged = baselineFg != 0 && currentFg != 0 && currentFg != baselineFg;
            double diffFromBaseline = baseLuma is { Length: LumaWidth * LumaHeight }
                ? ComputeMeanAbsDiff(baseLuma, currentLuma, latestRaw.Target.DesktopBounds, exclusions)
                : 0.0;
            double diffFromPrevious = previousLuma is { Length: LumaWidth * LumaHeight }
                ? ComputeMeanAbsDiff(previousLuma, currentLuma, latestRaw.Target.DesktopBounds, exclusions)
                : 0.0;
            previousLuma = currentLuma;

            if (!changed && (fgChanged || diffFromBaseline >= SettleChangeThreshold))
                changed = true;

            if (changed && Stopwatch.GetElapsedTime(start) >= minGrace)
            {
                if (diffFromPrevious < SettleStableThreshold)
                {
                    if (++consecutiveStable >= 2)
                    {
                        settled = true;
                        break;
                    }
                }
                else
                {
                    consecutiveStable = 0;
                }
            }
        }

        if (latestRaw is null || HasPendingOverlayPublish?.Invoke() == true)
            latestRaw = await CaptureRawFrameAsync(fastPoll: false, ct).ConfigureAwait(false);
        var finalFrame = await BuildCapturedFrameAsync(latestRaw, highDetail: false, roiOnFullImage: null, encodeJpeg: true, ct)
            .ConfigureAwait(false);
        return (finalFrame, changed, settled);
    }

    public static byte[] ComputeLumaThumbnail(byte[] bgra, int width, int height)
    {
        var thumb = new byte[LumaWidth * LumaHeight];
        if (bgra is null || width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            return thumb;

        for (int cy = 0; cy < LumaHeight; cy++)
        {
            int y0 = cy * height / LumaHeight;
            int y1 = Math.Max(y0 + 1, (cy + 1) * height / LumaHeight);
            int yStep = Math.Max(1, (y1 - y0) / 8);

            for (int cx = 0; cx < LumaWidth; cx++)
            {
                int x0 = cx * width / LumaWidth;
                int x1 = Math.Max(x0 + 1, (cx + 1) * width / LumaWidth);
                int xStep = Math.Max(1, (x1 - x0) / 8);

                double sum = 0;
                int count = 0;
                for (int y = y0; y < y1; y += yStep)
                {
                    int rowOffset = y * width * 4;
                    for (int x = x0; x < x1; x += xStep)
                    {
                        int idx = rowOffset + x * 4;
                        byte b = bgra[idx];
                        byte g = bgra[idx + 1];
                        byte r = bgra[idx + 2];
                        sum += 0.299 * r + 0.587 * g + 0.114 * b;
                        count++;
                    }
                }

                thumb[cy * LumaWidth + cx] = count > 0
                    ? (byte)Math.Clamp((int)Math.Round(sum / count), 0, 255)
                    : (byte)0;
            }
        }

        return thumb;
    }

    public static double ComputeMeanAbsDiff(byte[] a, byte[] b)
    {
        if (a is null || b is null)
            return 255.0;
        if (a.Length == 0 && b.Length == 0)
            return 0.0;
        if (a.Length != b.Length)
            return 255.0;

        long total = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = a[i] - b[i];
            total += d >= 0 ? d : -d;
        }

        return total / (double)a.Length;
    }

    /// <summary>
    /// Computes mean absolute luma difference between two 32x20 thumbnails while masking out cells
    /// overlapping <paramref name="excludedDesktopRect"/> within <paramref name="captureDesktopBounds"/>.
    /// </summary>
    public static double ComputeMeanAbsDiff(
        byte[] a,
        byte[] b,
        PixelRect captureDesktopBounds,
        PixelRect? excludedDesktopRect)
    {
        if (excludedDesktopRect is not { IsValid: true } exRect)
            return ComputeMeanAbsDiff(a, b);

        return ComputeMeanAbsDiff(a, b, captureDesktopBounds, [exRect]);
    }

    /// <summary>
    /// Computes mean absolute luma difference between two 32x20 thumbnails while masking out all cells
    /// overlapping any rect in <paramref name="excludedDesktopRects"/> within <paramref name="captureDesktopBounds"/>.
    /// </summary>
    public static double ComputeMeanAbsDiff(
        byte[] a,
        byte[] b,
        PixelRect captureDesktopBounds,
        IReadOnlyList<PixelRect>? excludedDesktopRects)
    {
        if (a is null || b is null)
            return 255.0;
        if (a.Length == 0 && b.Length == 0)
            return 0.0;
        if (a.Length != b.Length)
            return 255.0;
        if (excludedDesktopRects is null || excludedDesktopRects.Count == 0 ||
            !captureDesktopBounds.IsValid || a.Length != LumaWidth * LumaHeight)
        {
            return ComputeMeanAbsDiff(a, b);
        }

        Span<(int X0, int X1, int Y0, int Y1)> maskedRanges = stackalloc (int, int, int, int)[Math.Min(excludedDesktopRects.Count, 8)];
        int rangeCount = 0;
        for (int i = 0; i < excludedDesktopRects.Count && rangeCount < maskedRanges.Length; i++)
        {
            var exRect = excludedDesktopRects[i];
            if (!exRect.IsValid)
                continue;

            long interLeft = Math.Max(captureDesktopBounds.Left, exRect.Left);
            long interTop = Math.Max(captureDesktopBounds.Top, exRect.Top);
            long interRight = Math.Min(captureDesktopBounds.Right, exRect.Right);
            long interBottom = Math.Min(captureDesktopBounds.Bottom, exRect.Bottom);
            if (interRight <= interLeft || interBottom <= interTop)
                continue;

            long relLeft = interLeft - captureDesktopBounds.Left;
            long relTop = interTop - captureDesktopBounds.Top;
            long relRight = interRight - captureDesktopBounds.Left;
            long relBottom = interBottom - captureDesktopBounds.Top;

            int x0 = (int)Math.Clamp(relLeft * LumaWidth / captureDesktopBounds.Width, 0, LumaWidth);
            int x1 = (int)Math.Clamp((relRight * LumaWidth + captureDesktopBounds.Width - 1) / captureDesktopBounds.Width, x0, LumaWidth);
            int y0 = (int)Math.Clamp(relTop * LumaHeight / captureDesktopBounds.Height, 0, LumaHeight);
            int y1 = (int)Math.Clamp((relBottom * LumaHeight + captureDesktopBounds.Height - 1) / captureDesktopBounds.Height, y0, LumaHeight);

            if (x1 > x0 && y1 > y0)
                maskedRanges[rangeCount++] = (x0, x1, y0, y1);
        }

        if (rangeCount == 0)
            return ComputeMeanAbsDiff(a, b);

        long total = 0;
        int included = 0;
        for (int cy = 0; cy < LumaHeight; cy++)
        {
            int rowOffset = cy * LumaWidth;
            for (int cx = 0; cx < LumaWidth; cx++)
            {
                bool excluded = false;
                for (int r = 0; r < rangeCount; r++)
                {
                    var range = maskedRanges[r];
                    if (cx >= range.X0 && cx < range.X1 && cy >= range.Y0 && cy < range.Y1)
                    {
                        excluded = true;
                        break;
                    }
                }
                if (excluded)
                    continue;

                int idx = rowOffset + cx;
                int d = a[idx] - b[idx];
                total += d >= 0 ? d : -d;
                included++;
            }
        }

        return included > 0 ? total / (double)included : 0.0;
    }

    private List<PixelRect>? CollectSettleExclusions()
    {
        List<PixelRect>? rects = null;
        TryAddExclusion(ExcludeFromSettleDiffProvider, ref rects);
        TryAddExclusion(SecondaryExcludeFromSettleDiffProvider, ref rects);
        return rects;
    }

    private static void TryAddExclusion(Func<PixelRect?>? provider, ref List<PixelRect>? rects)
    {
        if (provider is null)
            return;

        try
        {
            if (provider() is { IsValid: true } rect)
            {
                rects ??= new List<PixelRect>(2);
                if (!rects.Contains(rect))
                    rects.Add(rect);
            }
        }
        catch
        {
            // Exclusion lookup is best-effort; never disrupt screen settle polling.
        }
    }

    private static IReadOnlyList<PixelRect>? CombineExclusions(List<PixelRect>? first, List<PixelRect>? second)
    {
        if (first is null or { Count: 0 })
            return second;
        if (second is null or { Count: 0 })
            return first;

        var combined = new List<PixelRect>(first.Count + second.Count);
        combined.AddRange(first);
        foreach (var rect in second)
        {
            if (!combined.Contains(rect))
                combined.Add(rect);
        }
        return combined;
    }

    internal bool SetFaceTrackingTap(bool enabled, nint targetDisplayHandle, Action<FaceTrackingFrameInput>? onFrame)
    {
        if (!enabled || targetDisplayHandle == 0 || onFrame is null ||
            Volatile.Read(ref _disposed) != 0 || IsCaptureBlocked?.Invoke() == true)
        {
            ClearFaceTrackingTap(notifyRevoked: false);
            return !enabled;
        }

        lock (_faceTrackingLock)
        {
            _faceTrackingTargetHandle = targetDisplayHandle;
            _faceTrackingCallback = onFrame;
            _lastFaceFrameSystemTime = double.NegativeInfinity;
            Volatile.Write(ref _faceTrackingEnabledFlag, 1);
        }

        ScheduleFaceTrackingDispatch();
        return true;
    }

    private void ClearFaceTrackingTap(bool notifyRevoked)
    {
        bool wasEnabled;
        lock (_faceTrackingLock)
        {
            wasEnabled = Volatile.Read(ref _faceTrackingEnabledFlag) != 0;
            Volatile.Write(ref _faceTrackingEnabledFlag, 0);
            Volatile.Write(ref _faceTrackingFramePending, 0);
            _faceTrackingTargetHandle = 0;
            _faceTrackingCallback = null;
            _lastFaceFrameSystemTime = double.NegativeInfinity;
        }

        if (notifyRevoked && wasEnabled)
            FaceTrackingRevoked?.Invoke();
    }

    private void ScheduleFaceTrackingDispatch()
    {
        if (Volatile.Read(ref _faceTrackingEnabledFlag) == 0 || Volatile.Read(ref _disposed) != 0)
            return;
        if (Interlocked.Exchange(ref _faceTrackingDispatchScheduled, 1) != 0)
            return;

        _ = Task.Run(SampleFaceTrackingFrameAsync);
    }

    private async Task SampleFaceTrackingFrameAsync()
    {
        Volatile.Write(ref _faceTrackingDispatchScheduled, 0);

        nint targetDisplay;
        Action<FaceTrackingFrameInput>? callback;
        double lastFrameTime;
        lock (_faceTrackingLock)
        {
            if (Volatile.Read(ref _faceTrackingEnabledFlag) == 0 || _faceTrackingTargetHandle == 0 || _faceTrackingCallback is null)
                return;
            targetDisplay = _faceTrackingTargetHandle;
            callback = _faceTrackingCallback;
            lastFrameTime = _lastFaceFrameSystemTime;
        }

        if (Volatile.Read(ref _disposed) != 0 ||
            IsCaptureBlocked?.Invoke() == true ||
            !ActionGate.HasInteractiveDesktop())
        {
            if (IsCaptureBlocked?.Invoke() == true)
                ClearFaceTrackingTap(notifyRevoked: true);
            return;
        }

        // Foreground screenshot captures always win `_captureLock` (and keep their own publish barrier).
        if (!_captureLock.Wait(0))
            return;

        Direct3D11CaptureFrame? frame = null;
        WinRtSoftwareBitmap? grayBitmap = null;
        FaceTrackingFrameInput? packet = null;
        Exception? denial = null;
        long revision = DesktopRevision;

        try
        {
            // Atomically consume any pending arrival signal upon acquiring `_captureLock`, BEFORE any
            // early return or DrainAvailableFrames so: (1) early returns never spin-reschedule on unlock,
            // and (2) any frame arriving while `_captureLock` is held sets the flag again for one clean follow-up.
            Interlocked.Exchange(ref _faceTrackingFramePending, 0);

            if (Volatile.Read(ref _disposed) != 0 ||
                Volatile.Read(ref _faceTrackingEnabledFlag) == 0 ||
                IsCaptureBlocked?.Invoke() == true ||
                !ActionGate.HasInteractiveDesktop())
            {
                return;
            }

            CaptureTargetInfo target;
            try
            {
                target = ResolveCaptureTarget();
            }
            catch (InvalidOperationException ex)
            {
                LastFaceSampleStatusForTesting = $"resolve_blocked:{ex.Message}";
                // Security screen, password manager, or invalid monitor — never fall back to GDI.
                return;
            }

            if (!target.IsMonitor || target.MonitorHandle != targetDisplay)
            {
                LastFaceSampleStatusForTesting = $"wrong_target:mon={target.IsMonitor},got={target.MonitorHandle},want={targetDisplay}";
                return;
            }

            if (_framePool is null || _sessionClosed || !_activeTargetIsMonitor ||
                _activeTargetHandle != targetDisplay || _poolRevision != revision)
            {
                StartWgcSessionLocked(target);
                _poolRevision = revision;
                LastFaceSampleStatusForTesting = "wgc_started";
                return;
            }

            DrainAvailableFrames(_framePool, ref frame);
            if (frame is null)
            {
                LastFaceSampleStatusForTesting = "pool_empty";
                return;
            }

            // Consuming a newer frame from the pool MUST invalidate cached pixels immediately, even if
            // the frame is later dropped due to size change or duplicate timestamp!
            lock (_signalLock)
            {
                _cachedPixels = null;
                VerifyDesktopRevision(revision, CancellationToken.None);
            }

            var contentSize = frame.ContentSize;
            if (contentSize.Width <= 0 || contentSize.Height <= 0)
                return;

            if (contentSize.Width != _poolSize.Width || contentSize.Height != _poolSize.Height)
            {
                _poolSize = contentSize;
                _thumbnailBuffer.Reset();
                _framePool.Recreate(_d3dDevice!, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, contentSize);
                return;
            }

            double frameTime = frame.SystemRelativeTime.TotalSeconds;
            if (frameTime <= lastFrameTime)
                return;

            using var copied = await WinRtSoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface)
                .AsTask()
                .ConfigureAwait(false);
            grayBitmap = WinRtScreenFaceDetector.DownscaleToGray8SoftwareBitmap(
                copied,
                WinRtScreenFaceDetector.MaxDetectionWidth);

            // Return D3D11 frame back to WGC pool immediately after copy+downscale.
            frame.Dispose();
            frame = null;

            if (grayBitmap is null ||
                revision != DesktopRevision ||
                IsCaptureBlocked?.Invoke() == true ||
                !ActionGate.HasInteractiveDesktop())
            {
                grayBitmap?.Dispose();
                grayBitmap = null;
                return;
            }

            lock (_faceTrackingLock)
            {
                if (Volatile.Read(ref _faceTrackingEnabledFlag) == 0 || _faceTrackingTargetHandle != targetDisplay)
                {
                    grayBitmap.Dispose();
                    grayBitmap = null;
                    return;
                }
                _lastFaceFrameSystemTime = frameTime;
            }

            packet = new FaceTrackingFrameInput(
                displayHandle: targetDisplay,
                width: grayBitmap.PixelWidth,
                height: grayBitmap.PixelHeight,
                timestampSeconds: StreamThumbnailBuffer.MonotonicNowSeconds(),
                payload: grayBitmap,
                captureRevision: revision);
            grayBitmap = null; // Ownership transferred to packet.
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            RejectCaptureLocked();
            denial = ex;
        }
        catch (COMException ex)
        {
            LastFaceSampleStatusForTesting = $"com_err:0x{ex.HResult:X8}:{ex.Message}";
            DisposeSessionLocked();
        }
        catch (InvalidOperationException ex)
        {
            LastFaceSampleStatusForTesting = $"inv_op:{ex.Message}";
            // Session/desktop revision changed concurrently — drop stale frame cleanly.
        }
        catch (Exception ex)
        {
            LastFaceSampleStatusForTesting = $"err:{ex.GetType().Name}:{ex.Message}";
        }
        finally
        {
            frame?.Dispose();
            grayBitmap?.Dispose();
            ReleaseCaptureLock();
        }

        if (denial is not null)
        {
            packet?.Dispose();
            ClearFaceTrackingTap(notifyRevoked: true);
            if (revision >= Volatile.Read(ref _sessionStartRevision))
                AccessDenied?.Invoke();
            return;
        }

        if (packet is not null)
        {
            if (Volatile.Read(ref _faceTrackingEnabledFlag) == 0 ||
                DesktopRevision != packet.CaptureRevision ||
                IsCaptureBlocked?.Invoke() == true)
            {
                packet.Dispose();
                return;
            }

            LastFaceSampleStatusForTesting = "delivered";
            callback(packet);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        ClearFaceTrackingTap(notifyRevoked: false);

        _captureLock.Wait();
        try
        {
            DisposeSessionLocked();
            _d3dDevice?.Dispose();
            _d3dDevice = null;
            _cachedPixels = null;
        }
        finally
        {
            _captureLock.Release();
            _captureLock.Dispose();
        }
    }

    private sealed record CaptureTargetInfo(
        bool IsMonitor,
        nint TargetHandle,
        nint MonitorHandle,
        nint WindowHandle,
        PixelRect DesktopBounds,
        string ActiveApp,
        string ActiveWindowTitle);

    private sealed record RawCaptureResult(
        byte[] Bgra,
        int Width,
        int Height,
        byte[] LumaThumbnail,
        CaptureTargetInfo Target,
        DateTimeOffset CapturedAtUtc,
        double CapturedAtMonotonic,
        long DesktopRevision);

    private void VerifyDesktopRevision(long revision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (revision != DesktopRevision)
            throw new InvalidOperationException("The Windows session changed during capture.");
        if (IsCaptureBlocked?.Invoke() == true)
            throw new InvalidOperationException(LocalAccessCheck.ScreenDeniedMessage);
    }

    private async Task<RawCaptureResult> CaptureRawFrameAsync(bool fastPoll, CancellationToken ct,
        bool forceFresh = false, bool probeOnly = false)
    {
        long revision = DesktopRevision;
        double started = StreamThumbnailBuffer.MonotonicNowSeconds();
        long seqAfterRender = Volatile.Read(ref _arrivedSeq);
        bool requireFreshFrame = forceFresh;
        if (!fastPoll && EnsureOverlayPublishedForCaptureAsync is { } publishHook)
        {
            try
            {
                requireFreshFrame |= await publishHook(
                    ct,
                    () => Volatile.Write(ref seqAfterRender, Volatile.Read(ref _arrivedSeq))).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* Best-effort overlay flush */ }
        }

        Exception denial;
        await _captureLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            VerifyDesktopRevision(revision, ct);
            if (!ActionGate.HasInteractiveDesktop())
                throw new InvalidOperationException("Screen capture requires an unlocked Windows desktop.");
            if (_poolRevision != revision)
            {
                DisposeSessionLocked();
                _poolRevision = revision;
            }

            var target = ResolveCaptureTarget();
            if (probeOnly && TargetMonitorHandle is { } pinned && pinned != target.MonitorHandle)
                throw new InvalidOperationException("The selected display is no longer available.");

            void CheckTarget()
            {
                VerifyDesktopRevision(revision, ct);
                if (!ActionGate.HasInteractiveDesktop())
                    throw new InvalidOperationException("The Windows desktop became unavailable during capture.");
                var liveTarget = ResolveCaptureTarget();
                if (liveTarget.TargetHandle != target.TargetHandle || liveTarget.IsMonitor != target.IsMonitor ||
                    liveTarget.DesktopBounds != target.DesktopBounds)
                    throw new HandoffCaptureUnavailableException("The capture target changed during capture.");
                target = liveTarget;
            }

            TimedPixels ReadFallback()
            {
                CheckTarget();
                var live = CaptureViaGdiFallback(target, forceFresh);
                return new TimedPixels(live.Bgra, live.Width, live.Height, started);
            }

            var pixels = await ReadPixelsLockedAsync(
                GraphicsCaptureSession.IsSupported()
                    ? () => CaptureViaWgcPoolLockedAsync(target, fastPoll, requireFreshFrame, Volatile.Read(ref seqAfterRender), ct)
                    : null,
                probeOnly ? null : ReadFallback, forceFresh ? started : null, ct).ConfigureAwait(false);
            if (forceFresh)
                CheckTarget();
            else if (!ActionGate.HasInteractiveDesktop())
                throw new InvalidOperationException("The Windows desktop became unavailable during capture.");

            byte[] luma = probeOnly ? [] : ComputeLumaThumbnail(pixels.Bgra, pixels.Width, pixels.Height);
            lock (_signalLock)
            {
                VerifyDesktopRevision(revision, ct);
                if (!probeOnly)
                {
                    bool reused = _cachedPixels is { } last && ReferenceEquals(last.Bgra, pixels.Bgra);
                    if (_session is not null)
                        _cachedPixels = pixels;
                    if (!_thumbnailBuffer.IsRunning || _thumbnailBuffer.DisplayHandle != target.MonitorHandle)
                        _thumbnailBuffer.Start(target.MonitorHandle, excludedSelf: true);
                    if (!reused)
                        _thumbnailBuffer.RecordFrame(luma, pixels.CapturedAt);
                }
            }

            return new RawCaptureResult(
                pixels.Bgra,
                pixels.Width,
                pixels.Height,
                luma,
                target,
                DateTimeOffset.UtcNow,
                Math.Min(started, pixels.CapturedAt),
                revision);
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            RejectCaptureLocked();
            denial = ex;
        }
        finally
        {
            ReleaseCaptureLock();
        }
        throw ReportDenial(denial, revision, ct);
    }

    internal async Task<TimedPixels> ReadPixelsLockedAsync(Func<Task<TimedPixels?>>? readWgc,
        Func<TimedPixels>? fallback, double? freshAfter, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (readWgc is not null)
        {
            try
            {
                var pixels = await readWgc().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                // WGC SystemRelativeTime and the input fence both use QPC. Never re-stamp a stale bitmap.
                if (pixels is { Width: > 0, Height: > 0 } frame &&
                    frame.Bgra.LongLength == (long)frame.Width * frame.Height * 4 &&
                    (freshAfter is null || frame.CapturedAt >= freshAfter.Value))
                    return frame;
            }
            catch (Exception ex) when (!IsAccessDenied(ex) &&
                ex is COMException or InvalidOperationException or NotSupportedException or Win32Exception or TimeoutException)
            {
                DisposeSessionLocked();
                _d3dDevice?.Dispose();
                _d3dDevice = null;
            }
        }
        ct.ThrowIfCancellationRequested();
        // A permission check needs positive WGC evidence, not a compatibility screenshot.
        return fallback?.Invoke() ?? throw new InvalidOperationException("No fresh Windows Graphics Capture frame.");
    }

    private CaptureTargetInfo ResolveCaptureTarget()
    {
        var fgInfo = _appTracker.GetCurrentForegroundInfo();

        if (TargetWindowHandle is { } scopedHwnd && scopedHwnd != 0)
        {
            if (!_actionGate.IsWindowCaptureAllowed(scopedHwnd))
                throw new InvalidOperationException("Capture of the selected window is blocked for security.");

            if (!ExternalAppTracker.TryDescribeWindow(scopedHwnd, out var winInfo) || !winInfo.Bounds.IsValid)
                throw new InvalidOperationException("The restricted target window is no longer visible or valid.");

            nint winMonitor = MonitorFromWindow(scopedHwnd, MONITOR_DEFAULTTONEAREST);
            return new CaptureTargetInfo(
                IsMonitor: false,
                TargetHandle: scopedHwnd,
                MonitorHandle: winMonitor,
                WindowHandle: scopedHwnd,
                DesktopBounds: winInfo.Bounds,
                ActiveApp: winInfo.App,
                ActiveWindowTitle: winInfo.Title);
        }

        // Full Monitor Mode: block capture while a forbidden password manager or lock screen is foreground.
        nint liveFg = GetForegroundWindow();
        if (liveFg != 0 && GetWindowThreadProcessId(liveFg, out int liveFgPid) != 0 && liveFgPid != Environment.ProcessId)
        {
            if (!_actionGate.IsWindowCaptureAllowed(liveFg))
            {
                throw new InvalidOperationException(
                    "Screen capture is paused while a password manager or security screen is active.");
            }
        }

        nint hMonitor = 0;
        if (TargetMonitorHandle is { } pinnedMonitor && pinnedMonitor != 0 && GetMonitorBounds(pinnedMonitor).IsValid)
            hMonitor = pinnedMonitor;

        if (hMonitor == 0 && fgInfo.Hwnd != 0)
            hMonitor = MonitorFromWindow(fgInfo.Hwnd, MONITOR_DEFAULTTONEAREST);

        if (hMonitor == 0 && GetCursorPos(out var cursorPt))
            hMonitor = MonitorFromPoint(cursorPt, MONITOR_DEFAULTTONEAREST);

        if (hMonitor == 0)
            hMonitor = MonitorFromPoint(new NativePoint(0, 0), MONITOR_DEFAULTTOPRIMARY);

        var monitorBounds = GetMonitorBounds(hMonitor);
        if (!monitorBounds.IsValid)
            throw new InvalidOperationException("Could not determine active monitor bounds.");

        return new CaptureTargetInfo(
            IsMonitor: true,
            TargetHandle: hMonitor,
            MonitorHandle: hMonitor,
            WindowHandle: fgInfo.Hwnd,
            DesktopBounds: monitorBounds,
            ActiveApp: fgInfo.App,
            ActiveWindowTitle: fgInfo.Title);
    }

    internal static TimedPixels? OnWgcTimeout(TimedPixels? cached, bool requireFreshFrame)
    {
        // A static compositor need not generate dirty frames. Request live fallback without
        // treating a healthy idle pool as a broken device or giving old pixels a new timestamp.
        if (requireFreshFrame)
            return null;
        return cached ?? throw new InvalidOperationException("WGC capture pool did not produce an initial frame.");
    }

    private static int DrainAvailableFrames(Direct3D11CaptureFramePool pool, ref Direct3D11CaptureFrame? latest)
    {
        int count = 0;
        while (pool.TryGetNextFrame() is { } frame)
        {
            latest?.Dispose();
            latest = frame;
            count++;
        }
        return count;
    }

    private async Task<TimedPixels> CopyWgcFrameLockedAsync(
        Direct3D11CaptureFramePool pool, Direct3D11CaptureFrame frame, CancellationToken ct)
    {
        var contentSize = frame.ContentSize;
        if (contentSize.Width <= 0 || contentSize.Height <= 0)
            throw new InvalidOperationException("WGC produced an empty frame.");

        var copied = await CopySurfaceToBgraAsync(frame.Surface, ct).ConfigureAwait(false);
        if (contentSize.Width != _poolSize.Width || contentSize.Height != _poolSize.Height)
        {
            _poolSize = contentSize;
            pool.Recreate(_d3dDevice!, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, contentSize);
        }
        return new TimedPixels(copied.Bgra, copied.Width, copied.Height, frame.SystemRelativeTime.TotalSeconds);
    }

    private async Task<TimedPixels?> CaptureViaWgcPoolLockedAsync(
        CaptureTargetInfo target,
        bool fastPoll,
        bool requireFreshFrame,
        long seqBeforeFlush,
        CancellationToken ct)
    {
        bool needsReset =
            _session is null ||
            _framePool is null ||
            _activeItem is null ||
            _sessionClosed ||
            _activeTargetHandle != target.TargetHandle ||
            _activeTargetIsMonitor != target.IsMonitor;

        if (needsReset)
        {
            StartWgcSessionLocked(target);
        }

        var pool = _framePool!;
        Direct3D11CaptureFrame? newestFrame = null;

        // PR #168 R1 P1 #2: EVERY drain path that consumes newer WGC damage MUST invalidate _cachedPixels
        // immediately before any subsequent wait/copy so cancellation can NEVER leave a stale sequence heartbeat!
        int DrainAndInvalidateCache()
        {
            int count = DrainAvailableFrames(pool, ref newestFrame);
            if (count > 0)
            {
                lock (_signalLock)
                    _cachedPixels = null;
            }
            return count;
        }

        try
        {
            long seqBeforeDrain = Volatile.Read(ref _arrivedSeq);
            int drained = DrainAndInvalidateCache();

            if (needsReset && newestFrame is null)
            {
                // Cold start: wait for the initial frame delivered by WGC.
                await WaitForFrameSignalAsync(seqBeforeDrain, TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);
                _ = DrainAndInvalidateCache();
            }
            else if (requireFreshFrame)
            {
                // PR #110 R1 fix (Claude #5 + Codex #6):
                // If WGC already delivered a post-flush frame into an unsaturated pool during DwmFlush(), accept it
                // immediately with 0ms wait! Otherwise discard pre-flush frames and wait up to 80ms for a post-flush
                // frame; NEVER return a stale pre-flush frame or stale cache (fall through to live GDI instead!).
                bool alreadyPostFlush = drained > 0 && drained < 2 && Volatile.Read(ref _arrivedSeq) > seqBeforeFlush;
                if (!alreadyPostFlush)
                {
                    newestFrame?.Dispose();
                    newestFrame = null;
                    long seqAfterDrain = Volatile.Read(ref _arrivedSeq);
                    if (await WaitForFrameSignalAsync(seqAfterDrain, TimeSpan.FromMilliseconds(80), ct).ConfigureAwait(false))
                        _ = DrainAndInvalidateCache();
                }
            }
            else if (drained >= 2)
            {
                // Pool was saturated while idle; freeing both slots lets WGC push the live compositor surface.
                long seqAfterDrain = Volatile.Read(ref _arrivedSeq);
                if (await WaitForFrameSignalAsync(seqAfterDrain, TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false))
                    _ = DrainAndInvalidateCache();
            }
            else if (newestFrame is null)
            {
                // Hot pool with static screen: wait briefly for any in-flight frame, else reuse cached bitmap.
                int briefWaitMs = fastPoll ? 16 : 30;
                if (await WaitForFrameSignalAsync(seqBeforeDrain, TimeSpan.FromMilliseconds(briefWaitMs), ct).ConfigureAwait(false))
                    _ = DrainAndInvalidateCache();
            }

            if (newestFrame is null)
            {
                lock (_signalLock)
                {
                    var cached = OnWgcTimeout(_cachedPixels, requireFreshFrame && !needsReset);
                    if (cached is not null)
                        _thumbnailBuffer.RecordIdleHeartbeat();
                    return cached;
                }
            }

            return await CopyWgcFrameLockedAsync(pool, newestFrame, ct).ConfigureAwait(false);
        }
        finally
        {
            newestFrame?.Dispose();
        }
    }

    private void StartWgcSessionLocked(CaptureTargetInfo target)
    {
        DisposeSessionLocked();

        _d3dDevice ??= CreateDirect3DDevice();
        var item = CreateCaptureItem(target.TargetHandle, target.IsMonitor);
        var size = item.Size;
        if (size.Width <= 0 || size.Height <= 0)
            throw new InvalidOperationException("WGC capture item reported invalid dimensions.");

        var pool = _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _d3dDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            size);

        var session = _session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = false;
        try
        {
            session.IsBorderRequired = false;
        }
        catch
        {
            // Borderless capture is best-effort and may require OS/capability support.
        }

        _sessionClosed = false;
        _activeItem = item;
        _activeTargetHandle = target.TargetHandle;
        _activeTargetIsMonitor = target.IsMonitor;
        _poolSize = size;
        _cachedPixels = null;

        pool.FrameArrived += OnPoolFrameArrived;
        item.Closed += OnCaptureItemClosed;

        session.StartCapture();
    }

    private void DisposeSessionLocked()
    {
        if (_activeItem is not null)
        {
            _activeItem.Closed -= OnCaptureItemClosed;
            _activeItem = null;
        }

        if (_framePool is not null)
        {
            _framePool.FrameArrived -= OnPoolFrameArrived;
        }

        _session?.Dispose();
        _session = null;

        _framePool?.Dispose();
        _framePool = null;

        _activeTargetHandle = 0;
        _poolSize = default;
        _sessionClosed = false;
        _thumbnailBuffer.Reset();

        lock (_signalLock)
        {
            _cachedPixels = null;
            _frameReadyTcs?.TrySetCanceled();
            _frameReadyTcs = null;
        }
    }

    private void OnPoolFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        bool wakeFaceTracker;
        lock (_signalLock)
        {
            if (sender != _framePool || _sessionClosed)
                return;
            _arrivedSeq++;
            _frameReadyTcs?.TrySetResult();
            _frameReadyTcs = null;
            wakeFaceTracker = Volatile.Read(ref _faceTrackingEnabledFlag) != 0 && _activeTargetIsMonitor;
        }

        if (wakeFaceTracker)
        {
            Volatile.Write(ref _faceTrackingFramePending, 1);
            ScheduleFaceTrackingDispatch();
        }
    }

    private void OnCaptureItemClosed(GraphicsCaptureItem sender, object args)
    {
        lock (_signalLock)
        {
            if (sender != _activeItem)
                return;
            _sessionClosed = true;
            InvalidateDesktopFramesLocked();
        }
    }

    private async Task<bool> WaitForFrameSignalAsync(long observedSeq, TimeSpan timeout, CancellationToken ct)
    {
        Task waitTask;
        lock (_signalLock)
        {
            if (_arrivedSeq != observedSeq)
                return true;

            _frameReadyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waitTask = _frameReadyTcs.Task;
        }

        try
        {
            await waitTask.WaitAsync(timeout, ct).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task<(byte[] Bgra, int Width, int Height)> CopySurfaceToBgraAsync(
        IDirect3DSurface surface,
        CancellationToken ct)
    {
        using var copied = await WinRtSoftwareBitmap.CreateCopyFromSurfaceAsync(surface)
            .AsTask(ct)
            .ConfigureAwait(false);

        WinRtSoftwareBitmap? converted = null;
        try
        {
            var source = copied;
            if (copied.BitmapPixelFormat != WinRtBitmapPixelFormat.Bgra8)
            {
                converted = WinRtSoftwareBitmap.Convert(copied, WinRtBitmapPixelFormat.Bgra8, WinRtAlphaMode.Ignore);
                source = converted;
            }

            int width = source.PixelWidth;
            int height = source.PixelHeight;
            uint byteCount = (uint)(width * height * 4);
            var ibuffer = new WinRtBuffer(byteCount);
            source.CopyToBuffer(ibuffer);

            var bgra = new byte[byteCount];
            using var reader = WinRtDataReader.FromBuffer(ibuffer);
            reader.ReadBytes(bgra);
            return (bgra, width, height);
        }
        finally
        {
            converted?.Dispose();
        }
    }

    private static (byte[] Bgra, int Width, int Height) CaptureViaGdiFallback(CaptureTargetInfo target, bool forceFresh)
    {
        var bounds = target.DesktopBounds;
        int width = bounds.Width;
        int height = bounds.Height;
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException("Invalid bounds for GDI fallback capture.");

        nint screenDc = GetDC(0);
        if (screenDc == 0)
            throw GdiCaptureError("Failed to acquire screen DC for GDI fallback.");

        nint memDc = 0;
        nint bitmap = 0;
        nint oldObj = 0;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == 0)
                throw new InvalidOperationException("CreateCompatibleDC failed.");

            bitmap = CreateCompatibleBitmap(screenDc, width, height);
            if (bitmap == 0)
                throw new InvalidOperationException("CreateCompatibleBitmap failed.");

            oldObj = SelectObject(memDc, bitmap);

            CopyFallbackPixels(target.IsMonitor, forceFresh,
                () => target.WindowHandle != 0 && PrintWindow(target.WindowHandle, memDc, PW_RENDERFULLCONTENT),
                () => BitBlt(memDc, 0, 0, width, height, screenDc, bounds.Left, bounds.Top, SRCCOPY));

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // Top-down BGRA bitmap matching WGC layout.
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            var bgra = new byte[width * height * 4];
            int scanLines = GetDIBits(memDc, bitmap, 0, (uint)height, bgra, ref bmi, DIB_RGB_COLORS);
            if (scanLines != height)
                throw GdiCaptureError("GDI did not return a complete frame.");

            return (bgra, width, height);
        }
        finally
        {
            if (oldObj != 0 && memDc != 0) _ = SelectObject(memDc, oldObj);
            if (bitmap != 0) _ = DeleteObject(bitmap);
            if (memDc != 0) _ = DeleteDC(memDc);
            _ = ReleaseDC(0, screenDc);
        }
    }

    internal static void CopyFallbackPixels(bool isMonitor, bool forceFresh, Func<bool> printWindow, Func<bool> copyScreen)
    {
        if (isMonitor ? copyScreen() : printWindow())
            return;
        throw GdiCaptureError(isMonitor ? "BitBlt failed during GDI screen capture." :
            "The restricted capture window did not supply a frame.", !isMonitor && forceFresh);
    }

    private static Exception GdiCaptureError(string message, bool handoff = false)
    {
        int error = Marshal.GetLastPInvokeError();
        if (error is 5 or 1260)
            return new Win32Exception(error);
        return handoff ? new HandoffCaptureUnavailableException(message) : new InvalidOperationException(message);
    }

    private async Task<CapturedFrame> BuildCapturedFrameAsync(
        RawCaptureResult raw,
        bool highDetail,
        PixelRect? roiOnFullImage,
        bool encodeJpeg,
        CancellationToken ct)
    {
        byte[] encodeBgra = raw.Bgra;
        int srcWidth = raw.Width;
        int srcHeight = raw.Height;
        bool isZoomed = false;
        PixelRect? clampedRoi = null;

        if (roiOnFullImage is { } roi)
        {
            int left = Math.Clamp(roi.Left, 0, Math.Max(0, raw.Width - 1));
            int top = Math.Clamp(roi.Top, 0, Math.Max(0, raw.Height - 1));
            int right = Math.Clamp((int)Math.Min(int.MaxValue, roi.Right), left + 1, raw.Width);
            int bottom = Math.Clamp((int)Math.Min(int.MaxValue, roi.Bottom), top + 1, raw.Height);
            int cropW = right - left;
            int cropH = bottom - top;

            clampedRoi = new PixelRect(left, top, cropW, cropH);
            encodeBgra = CropBgra(raw.Bgra, raw.Width, clampedRoi.Value);
            srcWidth = cropW;
            srcHeight = cropH;
            isZoomed = true;
        }

        int standardMaxWidth = SkydiveEnvConfig.ResolveCaptureMaxWidth();
        int maxDimension = (highDetail || isZoomed) ? HighDetailMaxWidth : standardMaxWidth;
        float quality = (highDetail || isZoomed) ? HighDetailJpegQuality : StandardJpegQuality;

        double scale = Math.Min(1.0, (double)maxDimension / Math.Max(srcWidth, srcHeight));
        int outWidth = Math.Max(1, (int)Math.Round(srcWidth * scale));
        int outHeight = Math.Max(1, (int)Math.Round(srcHeight * scale));

        // PR #33 Issue #31: Single-encode vision slimming — skip intermediate JPEG encoding when caller requests
        // raw/deferred encoding (e.g. multi-display composition), and otherwise encode once at target resolution.
        byte[] jpeg = encodeJpeg
            ? await EncodeBgraToJpegTrackedAsync(encodeBgra, srcWidth, srcHeight, outWidth, outHeight, quality, ct)
                .ConfigureAwait(false)
            : Array.Empty<byte>();
        string? pixelHash = encodeJpeg
            ? ComputeBgraPixelHashHex(encodeBgra, srcWidth, srcHeight)
            : null;

        PixelRect? windowBounds = null;
        if (raw.Target.WindowHandle != 0)
        {
            var wb = ExternalAppTracker.GetWindowBounds(raw.Target.WindowHandle);
            if (wb.IsValid)
                windowBounds = wb;
        }

        VerifyDesktopRevision(raw.DesktopRevision, ct);
        long frameId = Interlocked.Increment(ref _nextFrameId);
        return new CapturedFrame(
            FrameId: frameId,
            CapturedAtUtc: raw.CapturedAtUtc,
            Jpeg: jpeg,
            ImageWidth: outWidth,
            ImageHeight: outHeight,
            DesktopBounds: raw.Target.DesktopBounds,
            MonitorHandle: raw.Target.MonitorHandle,
            WindowHandle: raw.Target.WindowHandle,
            ActiveApp: raw.Target.ActiveApp,
            ActiveWindowTitle: raw.Target.ActiveWindowTitle,
            IsZoomed: isZoomed,
            ZoomRegionInFullImage: clampedRoi,
            FullImageWidth: raw.Width,
            FullImageHeight: raw.Height,
            LumaThumbnail: raw.LumaThumbnail,
            BackdropJpeg: jpeg.Length > 0 ? jpeg : null,
            WindowBounds: windowBounds,
            CapturedAtMonotonic: raw.CapturedAtMonotonic,
            PixelHash: pixelHash,
            DpiScale: TryGetMonitorDpiScale(raw.Target.MonitorHandle));
    }

    internal static string? ComputeBgraPixelHashHex(byte[] bgra, int width, int height)
    {
        if (bgra is null || width <= 0 || height <= 0)
            return null;
        long expectedLong = (long)width * height * 4L;
        if (expectedLong <= 0 || expectedLong > bgra.Length)
            return null;
        int expectedBytes = (int)expectedLong;
        using var hasher = System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header[..4], width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header[4..8], height);
        hasher.AppendData(header);
        hasher.AppendData(bgra, 0, expectedBytes);
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private async Task<byte[]> EncodeBgraToJpegTrackedAsync(
        byte[] bgra,
        int srcWidth,
        int srcHeight,
        int outWidth,
        int outHeight,
        float quality,
        CancellationToken ct)
    {
        Interlocked.Increment(ref _jpegEncodeCount);
        return await EncodeBgraToJpegAsync(bgra, srcWidth, srcHeight, outWidth, outHeight, quality, ct)
            .ConfigureAwait(false);
    }

    private static byte[] CropBgra(byte[] fullBgra, int fullWidth, PixelRect roi)
    {
        int srcStride = fullWidth * 4;
        int dstStride = roi.Width * 4;
        var cropped = new byte[roi.Height * dstStride];

        for (int row = 0; row < roi.Height; row++)
        {
            int srcOffset = (roi.Top + row) * srcStride + roi.Left * 4;
            int dstOffset = row * dstStride;
            System.Buffer.BlockCopy(fullBgra, srcOffset, cropped, dstOffset, dstStride);
        }

        return cropped;
    }

    private static async Task<byte[]> EncodeBgraToJpegAsync(
        byte[] bgra,
        int srcWidth,
        int srcHeight,
        int outWidth,
        int outHeight,
        float quality,
        CancellationToken ct)
    {
        using var writer = new WinRtDataWriter();
        writer.WriteBytes(bgra);
        var buffer = writer.DetachBuffer();

        using var bitmap = WinRtSoftwareBitmap.CreateCopyFromBuffer(
            buffer,
            WinRtBitmapPixelFormat.Bgra8,
            srcWidth,
            srcHeight,
            WinRtAlphaMode.Ignore);

        using var stream = new WinRtInMemoryStream();
        var options = new WinRtBitmapPropertySet
        {
            { "ImageQuality", new WinRtBitmapTypedValue(quality, WinRtPropertyType.Single) }
        };

        var encoder = await WinRtBitmapEncoder.CreateAsync(WinRtBitmapEncoder.JpegEncoderId, stream, options)
            .AsTask(ct)
            .ConfigureAwait(false);

        encoder.SetSoftwareBitmap(bitmap);
        if (outWidth != srcWidth || outHeight != srcHeight)
        {
            encoder.BitmapTransform.ScaledWidth = (uint)outWidth;
            encoder.BitmapTransform.ScaledHeight = (uint)outHeight;
            encoder.BitmapTransform.InterpolationMode = WinRtBitmapInterpolationMode.Fant;
        }

        await encoder.FlushAsync().AsTask(ct).ConfigureAwait(false);
        stream.Seek(0);
        using var readStream = stream.AsStreamForRead();
        var jpeg = new byte[(int)stream.Size];
        await readStream.ReadExactlyAsync(jpeg, ct).ConfigureAwait(false);
        return jpeg;
    }

    internal static PixelRect GetMonitorBounds(nint hMonitor)
    {
        if (hMonitor == 0)
            return default;

        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(hMonitor, ref info))
            return default;

        return PixelRect.TryEnclose(
            info.rcMonitor.Left,
            info.rcMonitor.Top,
            info.rcMonitor.Right,
            info.rcMonitor.Bottom,
            out var bounds)
            ? bounds
            : default;
    }

    /// <summary>
    /// Queries the taskbar-safe work area (<c>MONITORINFO.rcWork</c>, physical desktop pixels) for
    /// <paramref name="hMonitor"/> (aligned with macOS PR #109 <c>NSScreen.visibleFrame</c>).
    /// </summary>
    public static bool TryGetMonitorWorkArea(nint hMonitor, out PixelRect workArea)
    {
        workArea = default;
        if (hMonitor == 0)
            return false;

        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(hMonitor, ref info))
            return false;

        return PixelRect.TryEnclose(
            info.rcWork.Left,
            info.rcWork.Top,
            info.rcWork.Right,
            info.rcWork.Bottom,
            out workArea);
    }

    internal static double GetMonitorDpiScaleForPoint(DesktopPixel point) =>
        TryGetMonitorDpiScale(MonitorFromPoint(new NativePoint(point.X, point.Y), MONITOR_DEFAULTTONEAREST));

    /// <summary>Queries the taskbar-safe work area (<c>MONITORINFO.rcWork</c>) for the monitor containing <paramref name="point"/>.</summary>
    public static PixelRect GetMonitorWorkAreaForPoint(DesktopPixel point)
    {
        nint monitor = MonitorFromPoint(new NativePoint(point.X, point.Y), MONITOR_DEFAULTTONEAREST);
        if (TryGetMonitorWorkArea(monitor, out var work))
            return work;
        return GetMonitorBoundsForPoint(point);
    }

    private static GraphicsCaptureItem CreateCaptureItem(nint handle, bool isMonitor)
    {
        var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        nint itemPtr = isMonitor
            ? interop.CreateForMonitor(handle, ref iid)
            : interop.CreateForWindow(handle, ref iid);
        try
        {
            return GraphicsCaptureItem.FromAbi(itemPtr);
        }
        finally
        {
            if (itemPtr != 0) Marshal.Release(itemPtr);
        }
    }

    private static IDirect3DDevice CreateDirect3DDevice()
    {
        const uint D3D_DRIVER_TYPE_HARDWARE = 1;
        const uint D3D_DRIVER_TYPE_WARP = 5;
        const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
        const uint D3D11_SDK_VERSION = 7;
        var dxgiId = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C");

        int hr = D3D11CreateDevice(
            0,
            D3D_DRIVER_TYPE_HARDWARE,
            0,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            0,
            0,
            D3D11_SDK_VERSION,
            out nint device,
            0,
            0);

        if (hr < 0)
        {
            if (IsDeniedHResult(hr))
                Marshal.ThrowExceptionForHR(hr);
            hr = D3D11CreateDevice(
                0,
                D3D_DRIVER_TYPE_WARP,
                0,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                0,
                0,
                D3D11_SDK_VERSION,
                out device,
                0,
                0);
        }

        Marshal.ThrowExceptionForHR(hr);

        nint dxgi = 0;
        nint projected = 0;
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(device, in dxgiId, out dxgi));
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out projected));
            return MarshalInterface<IDirect3DDevice>.FromAbi(projected);
        }
        finally
        {
            if (projected != 0) Marshal.Release(projected);
            if (dxgi != 0) Marshal.Release(dxgi);
            Marshal.Release(device);
        }
    }

    // Exact COM vtable order from windows.graphics.capture.interop.h:
    // 1. CreateForWindow, 2. CreateForMonitor.
    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint window, [In] ref Guid iid);
        nint CreateForMonitor(nint monitor, [In] ref Guid iid);
    }

    private delegate bool MonitorEnumProc(nint hMonitor, nint hdcMonitor, nint lprcMonitor, nint dwData);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool EnumDisplayMonitors(nint hdc, nint lprcClip, MonitorEnumProc lpfnEnum, nint dwData);

    [DllImport("shcore.dll", ExactSpelling = true)]
    private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;

        public NativePoint(int x, int y)
        {
            X = x;
            Y = y;
        }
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

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(nint hwnd, uint dwAffinity);

    [DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(nint hwnd, out uint pdwAffinity);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetDC(nint hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hwnd, nint hdc);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleBitmap(nint hdc, int cx, int cy);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint ho);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(
        nint hdcDest,
        int x,
        int y,
        int cx,
        int cy,
        nint hdcSrc,
        int x1,
        int y1,
        uint rop);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetDIBits(
        nint hdc,
        nint hbm,
        uint start,
        uint cLines,
        [Out] byte[] lpvBits,
        ref BITMAPINFO lpbmi,
        uint usage);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(
        nint adapter,
        uint driver,
        nint software,
        uint flags,
        nint levels,
        uint levelCount,
        uint version,
        out nint device,
        nint selectedLevel,
        nint context);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint device);
}
