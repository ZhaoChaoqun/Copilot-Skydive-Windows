using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Skydive.Core;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using WpfBrush = System.Windows.Media.SolidColorBrush;
using WpfColor = System.Windows.Media.Color;
using WpfDrawingVisual = System.Windows.Media.DrawingVisual;
using WpfPen = System.Windows.Media.Pen;
using WpfPixelFormats = System.Windows.Media.PixelFormats;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;
using WpfBitmapCacheOption = System.Windows.Media.Imaging.BitmapCacheOption;
using WpfBitmapFrame = System.Windows.Media.Imaging.BitmapFrame;
using WpfBitmapImage = System.Windows.Media.Imaging.BitmapImage;
using WpfJpegBitmapEncoder = System.Windows.Media.Imaging.JpegBitmapEncoder;
using WpfRenderTargetBitmap = System.Windows.Media.Imaging.RenderTargetBitmap;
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
    public const int StandardMaxWidth = 1024;
    public const float StandardJpegQuality = 0.65f;
    public const int HighDetailMaxWidth = 1600;
    public const float HighDetailJpegQuality = 0.82f;
    public const int LumaWidth = 32;
    public const int LumaHeight = 20;
    public const double SettleChangeThreshold = 1.6;
    public const double SettleStableThreshold = 0.8;
    public const int SettlePollIntervalMs = 90;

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

    private byte[]? _cachedBgra;
    private int _cachedWidth;
    private int _cachedHeight;

    private long _nextFrameId;
    private int _disposed;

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

    private static double TryGetMonitorDpiScale(nint hMonitor)
    {
        try
        {
            if (GetDpiForMonitor(hMonitor, 0 /* MDT_EFFECTIVE_DPI */, out uint dpiX, out _) == 0 && dpiX >= 72)
                return dpiX / 96.0;
        }
        catch { }
        return 1.0;
    }

    public static bool ExcludeWindowFromCapture(nint hwnd)
    {
        if (hwnd == 0)
            return false;

        return SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
    }

    public async Task<CapturedFrame> CaptureScreenAsync(
        bool highDetail,
        PixelRect? roiOnFullImage,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        var raw = await CaptureRawFrameAsync(fastPoll: false, ct).ConfigureAwait(false);
        return await BuildCapturedFrameAsync(raw, highDetail, roiOnFullImage, ct).ConfigureAwait(false);
    }

    public async Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(
        CapturedFrame baseline,
        int maxWaitMs,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        byte[]? baseLuma = baseline.LumaThumbnail;
        if (baseLuma is null || baseLuma.Length != LumaWidth * LumaHeight || maxWaitMs <= 0)
        {
            var single = await CaptureScreenAsync(highDetail: false, roiOnFullImage: null, ct).ConfigureAwait(false);
            bool singleChanged = baseLuma is { Length: LumaWidth * LumaHeight } &&
                                 single.LumaThumbnail is { Length: LumaWidth * LumaHeight } &&
                                 ComputeMeanAbsDiff(baseLuma, single.LumaThumbnail) >= SettleChangeThreshold;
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

            double diffFromBaseline = ComputeMeanAbsDiff(baseLuma, currentLuma);
            double diffFromPrevious = ComputeMeanAbsDiff(previousLuma, currentLuma);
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

        latestRaw ??= await CaptureRawFrameAsync(fastPoll: false, ct).ConfigureAwait(false);
        var finalFrame = await BuildCapturedFrameAsync(latestRaw, highDetail: false, roiOnFullImage: null, ct)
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

        int clampedMs = Math.Clamp(waitMs, 0, 30_000);
        if (clampedMs < 500)
        {
            if (clampedMs > 0)
                await Task.Delay(clampedMs, ct).ConfigureAwait(false);
            var fresh = await CaptureScreenAsync(highDetail: false, roiOnFullImage: null, ct).ConfigureAwait(false);
            bool shortChanged = baseline.LumaThumbnail is { Length: LumaWidth * LumaHeight } bLuma &&
                                fresh.LumaThumbnail is { Length: LumaWidth * LumaHeight } fLuma &&
                                ComputeMeanAbsDiff(bLuma, fLuma) >= SettleChangeThreshold;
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

            nint currentFg = GetForegroundWindow();
            bool fgChanged = baselineFg != 0 && currentFg != 0 && currentFg != baselineFg;
            double diffFromBaseline = baseLuma is { Length: LumaWidth * LumaHeight }
                ? ComputeMeanAbsDiff(baseLuma, currentLuma)
                : 0.0;
            double diffFromPrevious = previousLuma is { Length: LumaWidth * LumaHeight }
                ? ComputeMeanAbsDiff(previousLuma, currentLuma)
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

        latestRaw ??= await CaptureRawFrameAsync(fastPoll: false, ct).ConfigureAwait(false);
        var finalFrame = await BuildCapturedFrameAsync(latestRaw, highDetail: false, roiOnFullImage: null, ct)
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

    public static byte[] DrawCrosshairOnJpeg(byte[] jpeg, int width, int height, double imgX, double imgY)
    {
        if (jpeg is null || jpeg.Length == 0)
            throw new ArgumentException("JPEG buffer cannot be empty.", nameof(jpeg));

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return RenderCrosshairCore(jpeg, width, height, imgX, imgY);

        byte[]? result = null;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = RenderCrosshairCore(jpeg, width, height, imgX, imgY);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
            Name = "Skydive.CrosshairRenderer"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw new InvalidOperationException("Failed to draw crosshair on JPEG.", failure);

        return result ?? jpeg;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _captureLock.Wait();
        try
        {
            DisposeSessionLocked();
            _d3dDevice?.Dispose();
            _d3dDevice = null;
            _cachedBgra = null;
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
        DateTimeOffset CapturedAtUtc);

    private async Task<RawCaptureResult> CaptureRawFrameAsync(bool fastPoll, CancellationToken ct)
    {
        await _captureLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            var target = ResolveCaptureTarget();
            (byte[] bgra, int width, int height)? pixels = null;

            if (GraphicsCaptureSession.IsSupported())
            {
                try
                {
                    pixels = await CaptureViaWgcPoolLockedAsync(target, fastPoll, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Tear down potentially unhealthy WGC pool and fall through to GDI fallback.
                    DisposeSessionLocked();
                    _d3dDevice?.Dispose();
                    _d3dDevice = null;
                }
            }

            pixels ??= CaptureViaGdiFallback(target);

            byte[] luma = ComputeLumaThumbnail(pixels.Value.bgra, pixels.Value.width, pixels.Value.height);
            return new RawCaptureResult(
                pixels.Value.bgra,
                pixels.Value.width,
                pixels.Value.height,
                luma,
                target,
                DateTimeOffset.UtcNow);
        }
        finally
        {
            _captureLock.Release();
        }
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

    private async Task<(byte[] Bgra, int Width, int Height)> CaptureViaWgcPoolLockedAsync(
        CaptureTargetInfo target,
        bool fastPoll,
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
        int drained = 0;

        try
        {
            long seqBeforeDrain = Volatile.Read(ref _arrivedSeq);
            // Drain any buffered frames from the 2-frame pool to get the most recent frame.
            while (pool.TryGetNextFrame() is { } candidate)
            {
                newestFrame?.Dispose();
                newestFrame = candidate;
                drained++;
            }

            if (needsReset && newestFrame is null)
            {
                // Cold start: wait for the initial frame delivered by WGC.
                await WaitForFrameSignalAsync(seqBeforeDrain, TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);
                while (pool.TryGetNextFrame() is { } candidate)
                {
                    newestFrame?.Dispose();
                    newestFrame = candidate;
                    drained++;
                }
            }
            else if (drained >= 2)
            {
                // Pool was saturated while idle; freeing both slots lets WGC push the live compositor surface.
                long seqAfterDrain = Volatile.Read(ref _arrivedSeq);
                if (await WaitForFrameSignalAsync(seqAfterDrain, TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false))
                {
                    while (pool.TryGetNextFrame() is { } candidate)
                    {
                        newestFrame?.Dispose();
                        newestFrame = candidate;
                    }
                }
            }
            else if (newestFrame is null)
            {
                // Hot pool with static screen: wait briefly for any in-flight frame, else reuse cached bitmap.
                int briefWaitMs = fastPoll ? 16 : 30;
                if (await WaitForFrameSignalAsync(seqBeforeDrain, TimeSpan.FromMilliseconds(briefWaitMs), ct).ConfigureAwait(false))
                {
                    while (pool.TryGetNextFrame() is { } candidate)
                    {
                        newestFrame?.Dispose();
                        newestFrame = candidate;
                    }
                }
            }

            if (newestFrame is null)
            {
                if (_cachedBgra is not null && _cachedWidth > 0 && _cachedHeight > 0 && !needsReset)
                    return (_cachedBgra, _cachedWidth, _cachedHeight);

                throw new InvalidOperationException("WGC capture pool did not produce an initial frame.");
            }

            var contentSize = newestFrame.ContentSize;
            if (contentSize.Width <= 0 || contentSize.Height <= 0)
                throw new InvalidOperationException("WGC produced an empty frame.");

            var copied = await CopySurfaceToBgraAsync(newestFrame.Surface, ct).ConfigureAwait(false);
            if (contentSize.Width != _poolSize.Width || contentSize.Height != _poolSize.Height)
            {
                _poolSize = contentSize;
                pool.Recreate(_d3dDevice!, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, contentSize);
            }

            _cachedBgra = copied.Bgra;
            _cachedWidth = copied.Width;
            _cachedHeight = copied.Height;
            return copied;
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

        var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _d3dDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            size);

        var session = pool.CreateCaptureSession(item);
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
        _framePool = pool;
        _session = session;
        _activeTargetHandle = target.TargetHandle;
        _activeTargetIsMonitor = target.IsMonitor;
        _poolSize = size;
        _cachedBgra = null;
        _cachedWidth = 0;
        _cachedHeight = 0;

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

        lock (_signalLock)
        {
            _frameReadyTcs?.TrySetCanceled();
            _frameReadyTcs = null;
        }
    }

    private void OnPoolFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        lock (_signalLock)
        {
            _arrivedSeq++;
            _frameReadyTcs?.TrySetResult();
            _frameReadyTcs = null;
        }
    }

    private void OnCaptureItemClosed(GraphicsCaptureItem sender, object args)
    {
        _sessionClosed = true;
        lock (_signalLock)
        {
            _frameReadyTcs?.TrySetCanceled();
            _frameReadyTcs = null;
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

    private static (byte[] Bgra, int Width, int Height) CaptureViaGdiFallback(CaptureTargetInfo target)
    {
        var bounds = target.DesktopBounds;
        int width = bounds.Width;
        int height = bounds.Height;
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException("Invalid bounds for GDI fallback capture.");

        nint screenDc = GetDC(0);
        if (screenDc == 0)
            throw new InvalidOperationException("Failed to acquire screen DC for GDI fallback.");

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

            bool captured = false;
            if (!target.IsMonitor && target.WindowHandle != 0)
            {
                captured = PrintWindow(target.WindowHandle, memDc, PW_RENDERFULLCONTENT);
            }

            if (!captured)
            {
                if (!BitBlt(memDc, 0, 0, width, height, screenDc, bounds.Left, bounds.Top, SRCCOPY))
                    throw new InvalidOperationException("BitBlt failed during GDI screen capture.");
            }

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
            if (scanLines == 0)
                throw new InvalidOperationException("GetDIBits failed during GDI screen capture.");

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

    private async Task<CapturedFrame> BuildCapturedFrameAsync(
        RawCaptureResult raw,
        bool highDetail,
        PixelRect? roiOnFullImage,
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

        int maxDimension = (highDetail || isZoomed) ? HighDetailMaxWidth : StandardMaxWidth;
        float quality = (highDetail || isZoomed) ? HighDetailJpegQuality : StandardJpegQuality;

        double scale = Math.Min(1.0, (double)maxDimension / Math.Max(srcWidth, srcHeight));
        int outWidth = Math.Max(1, (int)Math.Round(srcWidth * scale));
        int outHeight = Math.Max(1, (int)Math.Round(srcHeight * scale));

        byte[] jpeg = await EncodeBgraToJpegAsync(encodeBgra, srcWidth, srcHeight, outWidth, outHeight, quality, ct)
            .ConfigureAwait(false);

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
            LumaThumbnail: raw.LumaThumbnail);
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

    private static byte[] RenderCrosshairCore(byte[] jpeg, int width, int height, double imgX, double imgY)
    {
        var bmp = new WpfBitmapImage();
        using (var input = new MemoryStream(jpeg, writable: false))
        {
            bmp.BeginInit();
            bmp.CacheOption = WpfBitmapCacheOption.OnLoad;
            bmp.StreamSource = input;
            bmp.EndInit();
        }
        bmp.Freeze();

        int outW = width > 0 ? width : bmp.PixelWidth;
        int outH = height > 0 ? height : bmp.PixelHeight;
        double cx = Math.Clamp(imgX, 0, outW);
        double cy = Math.Clamp(imgY, 0, outH);

        var haloBrush = new WpfBrush(WpfColor.FromArgb(220, 255, 255, 255));
        haloBrush.Freeze();
        var redBrush = new WpfBrush(WpfColor.FromArgb(255, 255, 36, 36));
        redBrush.Freeze();

        var haloPen = new WpfPen(haloBrush, 4.0);
        haloPen.Freeze();
        var redPen = new WpfPen(redBrush, 2.2);
        redPen.Freeze();
        var dotOutlinePen = new WpfPen(haloBrush, 1.2);
        dotOutlinePen.Freeze();

        var center = new WpfPoint(cx, cy);
        const double radius = 18.0;
        const double innerGap = 6.0;
        const double outerArm = 26.0;

        var visual = new WpfDrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(bmp, new WpfRect(0, 0, outW, outH));

            // Luminous white halo backing for legibility over dark or busy UI regions.
            dc.DrawEllipse(null, haloPen, center, radius, radius);
            dc.DrawLine(haloPen, new WpfPoint(cx - outerArm, cy), new WpfPoint(cx - innerGap, cy));
            dc.DrawLine(haloPen, new WpfPoint(cx + innerGap, cy), new WpfPoint(cx + outerArm, cy));
            dc.DrawLine(haloPen, new WpfPoint(cx, cy - outerArm), new WpfPoint(cx, cy - innerGap));
            dc.DrawLine(haloPen, new WpfPoint(cx, cy + innerGap), new WpfPoint(cx, cy + outerArm));

            // Crisp luminous red crosshair + circle.
            dc.DrawEllipse(null, redPen, center, radius, radius);
            dc.DrawLine(redPen, new WpfPoint(cx - outerArm, cy), new WpfPoint(cx - innerGap, cy));
            dc.DrawLine(redPen, new WpfPoint(cx + innerGap, cy), new WpfPoint(cx + outerArm, cy));
            dc.DrawLine(redPen, new WpfPoint(cx, cy - outerArm), new WpfPoint(cx, cy - innerGap));
            dc.DrawLine(redPen, new WpfPoint(cx, cy + innerGap), new WpfPoint(cx, cy + outerArm));

            // Exact center point marker.
            dc.DrawEllipse(redBrush, dotOutlinePen, center, 2.6, 2.6);
        }

        var rtb = new WpfRenderTargetBitmap(outW, outH, 96, 96, WpfPixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();

        var encoder = new WpfJpegBitmapEncoder { QualityLevel = 85 };
        encoder.Frames.Add(WpfBitmapFrame.Create(rtb));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    private static PixelRect GetMonitorBounds(nint hMonitor)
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

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hwnd, nint hdc);

    [DllImport("user32.dll")]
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

    [DllImport("gdi32.dll")]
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

    [DllImport("gdi32.dll")]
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
