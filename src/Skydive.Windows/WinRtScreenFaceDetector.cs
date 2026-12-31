using System.Buffers;
using System.Runtime.InteropServices;
using Skydive.Core;
using WinRT;
using WinRtBitmapBufferAccessMode = global::Windows.Graphics.Imaging.BitmapBufferAccessMode;
using WinRtBitmapPixelFormat = global::Windows.Graphics.Imaging.BitmapPixelFormat;
using WinRtBuffer = global::Windows.Storage.Streams.Buffer;
using WinRtDataReader = global::Windows.Storage.Streams.DataReader;
using WinRtDataWriter = global::Windows.Storage.Streams.DataWriter;
using WinRtFaceDetector = global::Windows.Media.FaceAnalysis.FaceDetector;
using WinRtSoftwareBitmap = global::Windows.Graphics.Imaging.SoftwareBitmap;

namespace Skydive.Windows;

/// <summary>
/// Windows-native screen-frame face detector backed by inbox WinRT <see cref="WinRtFaceDetector"/>
/// (<c>Windows.Media.FaceAnalysis.FaceDetector</c>). Operates exclusively on screen-capture bitmaps
/// (never opens a camera, requires zero external model downloads or NuGet packages).
/// </summary>
internal sealed class WinRtScreenFaceDetector : IDisposable
{
    public const int MaxDetectionWidth = 640;

    private static readonly Guid IidMemoryBufferByteAccess = new("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D");

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int MemoryBufferGetBufferDelegate(nint thisPtr, out nint value, out uint capacity);

    private readonly SemaphoreSlim _initGate = new(1, 1);
    private WinRtFaceDetector? _detector;
    private bool _initAttempted;
    private int _disposed;

    public static bool IsSupported
    {
        get
        {
            try
            {
                return WinRtFaceDetector.IsSupported;
            }
            catch
            {
                return false;
            }
        }
    }

    public async Task<IReadOnlyList<DetectedFaceObservation>> DetectFacesAsync(
        FaceTrackingFrameInput frame,
        CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0 || frame.Payload is not WinRtSoftwareBitmap bitmap || bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
            return [];

        return await DetectFacesFromBitmapAsync(bitmap, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DetectedFaceObservation>> DetectFacesFromGray8Async(
        byte[] grayPixels,
        int width,
        int height,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || grayPixels is null || width <= 0 || height <= 0 || grayPixels.Length < width * height)
            return [];

        using var bitmap = CreateGray8SoftwareBitmap(grayPixels, width, height);
        return await DetectFacesFromBitmapAsync(bitmap, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<DetectedFaceObservation>> DetectFacesFromBitmapAsync(
        WinRtSoftwareBitmap bitmap,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var detector = await EnsureDetectorAsync(ct).ConfigureAwait(false);
        if (detector is null || Volatile.Read(ref _disposed) != 0)
            return [];

        WinRtSoftwareBitmap? converted = null;
        try
        {
            var input = bitmap;
            if (input.BitmapPixelFormat != WinRtBitmapPixelFormat.Gray8)
            {
                converted = WinRtSoftwareBitmap.Convert(input, WinRtBitmapPixelFormat.Gray8);
                input = converted;
            }

            int frameW = input.PixelWidth;
            int frameH = input.PixelHeight;
            if (frameW <= 0 || frameH <= 0)
                return [];

            var detected = await detector.DetectFacesAsync(input).AsTask(ct).ConfigureAwait(false);
            if (detected is null || detected.Count == 0)
                return [];

            var results = new List<DetectedFaceObservation>(detected.Count);
            foreach (var face in detected)
            {
                var box = face.FaceBox;
                if (DetectedFaceObservation.FromPixelBox(box.X, box.Y, box.Width, box.Height, frameW, frameH) is { } obs)
                    results.Add(obs);
            }
            return results;
        }
        catch (OperationCanceledException)
        {
            return [];
        }
        catch
        {
            return [];
        }
        finally
        {
            converted?.Dispose();
        }
    }

    private async Task<WinRtFaceDetector?> EnsureDetectorAsync(CancellationToken ct)
    {
        if (_detector is { } existing)
            return existing;
        if (_initAttempted || Volatile.Read(ref _disposed) != 0 || !IsSupported)
            return null;

        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_detector is { } already)
                return already;
            if (_initAttempted || Volatile.Read(ref _disposed) != 0)
                return null;

            _initAttempted = true;
            _detector = await WinRtFaceDetector.CreateAsync().AsTask(ct).ConfigureAwait(false);
            return _detector;
        }
        catch
        {
            return null;
        }
        finally
        {
            _initGate.Release();
        }
    }

    /// <summary>
    /// Converts a WGC <see cref="WinRtSoftwareBitmap"/> into a compact (&lt;= <see cref="MaxDetectionWidth"/>px wide)
    /// <c>Gray8</c> <see cref="WinRtSoftwareBitmap"/> without allocating a full-resolution managed BGRA array.
    /// Reads only sampled scanlines through native <c>IMemoryBufferByteAccess</c> using a single pooled row buffer.
    /// </summary>
    internal static WinRtSoftwareBitmap? DownscaleToGray8SoftwareBitmap(
        WinRtSoftwareBitmap source,
        int maxWidth = MaxDetectionWidth)
    {
        int srcW = source.PixelWidth;
        int srcH = source.PixelHeight;
        if (srcW <= 0 || srcH <= 0)
            return null;

        int cappedMaxWidth = Math.Clamp(maxWidth, 64, 1920);
        int dstW = Math.Min(srcW, cappedMaxWidth);
        int dstH = Math.Max(1, (int)Math.Round(srcH * (dstW / (double)srcW)));

        if (source.BitmapPixelFormat == WinRtBitmapPixelFormat.Gray8 && dstW == srcW && dstH == srcH)
            return WinRtSoftwareBitmap.Copy(source);

        WinRtSoftwareBitmap? formatConverted = null;
        try
        {
            var bgraOrGray = source;
            bool isGray = bgraOrGray.BitmapPixelFormat == WinRtBitmapPixelFormat.Gray8;
            if (!isGray && bgraOrGray.BitmapPixelFormat != WinRtBitmapPixelFormat.Bgra8)
            {
                formatConverted = WinRtSoftwareBitmap.Convert(bgraOrGray, WinRtBitmapPixelFormat.Gray8);
                bgraOrGray = formatConverted;
                isGray = true;
            }

            if (TryDownscaleViaNativeBuffer(bgraOrGray, isGray, dstW, dstH, out var fastGray))
                return CreateGray8SoftwareBitmap(fastGray, dstW, dstH);

            // Safe fallback if IMemoryBufferByteAccess is unavailable on a given WinRT runtime:
            // convert natively to Gray8 first (1 byte/px instead of 4 bytes/px BGRA) and downsample.
            WinRtSoftwareBitmap? fallbackGray = isGray
                ? null
                : WinRtSoftwareBitmap.Convert(bgraOrGray, WinRtBitmapPixelFormat.Gray8);
            try
            {
                var graySource = fallbackGray ?? bgraOrGray;
                if (dstW == srcW && dstH == srcH)
                    return WinRtSoftwareBitmap.Copy(graySource);

                uint fullGrayBytes = (uint)(srcW * srcH);
                var ibuf = new WinRtBuffer(fullGrayBytes);
                graySource.CopyToBuffer(ibuf);
                byte[] srcGray = new byte[fullGrayBytes];
                using var reader = WinRtDataReader.FromBuffer(ibuf);
                reader.ReadBytes(srcGray);

                byte[] dstGray = new byte[dstW * dstH];
                for (int dy = 0; dy < dstH; dy++)
                {
                    int sy = (int)((long)dy * srcH / dstH);
                    int srcRow = sy * srcW;
                    int dstRow = dy * dstW;
                    for (int dx = 0; dx < dstW; dx++)
                    {
                        int sx = (int)((long)dx * srcW / dstW);
                        dstGray[dstRow + dx] = srcGray[srcRow + sx];
                    }
                }
                return CreateGray8SoftwareBitmap(dstGray, dstW, dstH);
            }
            finally
            {
                fallbackGray?.Dispose();
            }
        }
        finally
        {
            formatConverted?.Dispose();
        }
    }

    private static bool TryDownscaleViaNativeBuffer(
        WinRtSoftwareBitmap source,
        bool isGray,
        int dstW,
        int dstH,
        out byte[] grayOut)
    {
        grayOut = [];
        try
        {
            using var buffer = source.LockBuffer(WinRtBitmapBufferAccessMode.Read);
            using var reference = buffer.CreateReference();
            if (reference is not IWinRTObject winRtObj)
                return false;

            int qiHr = winRtObj.NativeObject.TryAs(IidMemoryBufferByteAccess, out nint ifacePtr);
            if (qiHr < 0 || ifacePtr == 0)
                return false;

            try
            {
                nint vtable = Marshal.ReadIntPtr(ifacePtr);
                if (vtable == 0)
                    return false;

                // IMemoryBufferByteAccess inherits IUnknown (slots 0..2); GetBuffer is slot 3.
                nint getBufferFnPtr = Marshal.ReadIntPtr(vtable, 3 * nint.Size);
                if (getBufferFnPtr == 0)
                    return false;

                var getBuffer = Marshal.GetDelegateForFunctionPointer<MemoryBufferGetBufferDelegate>(getBufferFnPtr);
                int hr = getBuffer(ifacePtr, out nint basePtr, out uint capacity);
                if (hr < 0 || basePtr == 0 || capacity == 0)
                    return false;

                var plane = buffer.GetPlaneDescription(0);
                int srcW = plane.Width;
                int srcH = plane.Height;
                int stride = plane.Stride;
                int startIndex = plane.StartIndex;
                int bytesPerPixel = isGray ? 1 : 4;
                int rowByteCount = srcW * bytesPerPixel;
                if (srcW <= 0 || srcH <= 0 || stride < rowByteCount || startIndex < 0)
                    return false;

                byte[] rowScratch = ArrayPool<byte>.Shared.Rent(rowByteCount);
                try
                {
                    byte[] dst = new byte[dstW * dstH];
                    int[] xMap = new int[dstW];
                    for (int dx = 0; dx < dstW; dx++)
                        xMap[dx] = (int)((long)dx * srcW / dstW) * bytesPerPixel;

                    for (int dy = 0; dy < dstH; dy++)
                    {
                        int sy = (int)((long)dy * srcH / dstH);
                        long rowOffset = startIndex + (long)sy * stride;
                        if (rowOffset < 0 || rowOffset + rowByteCount > capacity)
                            return false;

                        Marshal.Copy(basePtr + (nint)rowOffset, rowScratch, 0, rowByteCount);
                        int dstRow = dy * dstW;
                        if (isGray)
                        {
                            for (int dx = 0; dx < dstW; dx++)
                                dst[dstRow + dx] = rowScratch[xMap[dx]];
                        }
                        else
                        {
                            for (int dx = 0; dx < dstW; dx++)
                            {
                                int i = xMap[dx];
                                // BT.601 luma from BGRA8.
                                dst[dstRow + dx] = (byte)((rowScratch[i + 2] * 77 + rowScratch[i + 1] * 150 + rowScratch[i] * 29) >> 8);
                            }
                        }
                    }

                    grayOut = dst;
                    return true;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rowScratch);
                }
            }
            finally
            {
                Marshal.Release(ifacePtr);
            }
        }
        catch
        {
            return false;
        }
    }

    internal static WinRtSoftwareBitmap CreateGray8SoftwareBitmap(byte[] grayPixels, int width, int height)
    {
        using var writer = new WinRtDataWriter();
        writer.WriteBytes(grayPixels);
        var ibuffer = writer.DetachBuffer();
        return WinRtSoftwareBitmap.CreateCopyFromBuffer(ibuffer, WinRtBitmapPixelFormat.Gray8, width, height);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _detector = null;
    }
}
