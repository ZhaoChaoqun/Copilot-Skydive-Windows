using System.IO;
using System.Runtime.InteropServices;
using Skydive.Core;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using WinRT;

namespace Skydive.Windows;

internal static class WindowOcr
{
    public static bool HasPackageIdentity
    {
        get
        {
            uint length = 0;
            return GetCurrentPackageFullName(ref length, 0) == 122 /* ERROR_INSUFFICIENT_BUFFER */;
        }
    }

    public static async Task<List<NamedRegion>> ReadAsync(WindowFrame window, CancellationToken cancellation)
    {
        if (!HasPackageIdentity)
            throw new LocatorException("本地 OCR 需要 Windows 包身份，本次未截屏。");

        var engine = OcrEngine.TryCreateFromUserProfileLanguages()
            ?? throw new LocatorException("没有可用的 Windows OCR 语言包，本次未截屏。");
        var bounds = window.Bounds;
        if (Math.Max(bounds.Width, bounds.Height) > OcrEngine.MaxImageDimension)
            throw new LocatorException("窗口超过系统 OCR 的尺寸限制，请缩小窗口后重试。");

        using var bitmap = await CaptureAsync(window, cancellation);
        window.RequireCurrent(cancellation);
        var result = await engine.RecognizeAsync(bitmap).AsTask(cancellation);
        var map = new ScreenshotMap(bitmap.PixelWidth, bitmap.PixelHeight,
            bounds.Left, bounds.Top, bounds.Width, bounds.Height);
        var regions = new List<NamedRegion>();
        foreach (var line in result.Lines)
        {
            cancellation.ThrowIfCancellationRequested();
            if (line.Words.Count == 0) continue;
            var lineBox = line.Words[0].BoundingRect;
            foreach (var word in line.Words)
            {
                lineBox.Union(word.BoundingRect);
                Add(word.Text, word.BoundingRect);
            }
            if (line.Words.Count > 1) Add(line.Text, lineBox);
        }
        return regions;

        void Add(string text, global::Windows.Foundation.Rect rect)
        {
            if (PixelRect.TryEnclose(rect.Left, rect.Top, rect.Right, rect.Bottom, out var image) &&
                map.TryMapRegion(image, out var desktop))
                regions.Add(new NamedRegion(text, desktop));
        }
    }

    internal static async Task<SoftwareBitmap> CaptureAsync(WindowFrame window, CancellationToken cancellation)
    {
        if (!GraphicsCaptureSession.IsSupported())
            throw new LocatorException("当前系统不支持单窗口捕获。");

        window.RequireCurrent(cancellation);
        var item = CreateItem(window.Target.Handle);
        var size = item.Size;
        if (size.Width != window.Bounds.Width || size.Height != window.Bounds.Height)
            throw new LocatorException("捕获边界与目标窗口不一致，已停止定位。");

        using var device = CreateDevice();
        using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, size);
        using var session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = false;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFrame(Direct3D11CaptureFramePool sender, object args) => ready.TrySetResult();
        void OnClosed(GraphicsCaptureItem sender, object args) =>
            ready.TrySetException(new LocatorException("捕获期间目标窗口已关闭。"));
        pool.FrameArrived += OnFrame;
        item.Closed += OnClosed;
        try
        {
            window.RequireCurrent(cancellation);
            session.StartCapture();
            await ready.Task.WaitAsync(cancellation);
            window.RequireCurrent(cancellation);
            using var frame = pool.TryGetNextFrame();
            if (frame is null || frame.ContentSize.Width != size.Width || frame.ContentSize.Height != size.Height)
                throw new LocatorException("未取得稳定的窗口画面，请重试。");

            // The capture pool owns the surface. Copy it before returning the frame.
            return await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface).AsTask(cancellation);
        }
        finally
        {
            item.Closed -= OnClosed;
            pool.FrameArrived -= OnFrame;
        }
    }

    internal static async Task<WindowImage> EncodePreviewAsync(SoftwareBitmap bitmap, CancellationToken cancellation)
    {
        double scale = Math.Min(1, 1280d / Math.Max(bitmap.PixelWidth, bitmap.PixelHeight));
        int width = Math.Max(1, (int)Math.Round(bitmap.PixelWidth * scale));
        int height = Math.Max(1, (int)Math.Round(bitmap.PixelHeight * scale));

        using var buffer = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, buffer).AsTask(cancellation);
        encoder.SetSoftwareBitmap(bitmap);
        encoder.BitmapTransform.ScaledWidth = (uint)width;
        encoder.BitmapTransform.ScaledHeight = (uint)height;
        await encoder.FlushAsync().AsTask(cancellation);
        if (buffer.Size is 0 or > 4_194_304)
            throw new LocatorException("窗口图片为空或过大，未生成预览。");
        buffer.Seek(0);
        using var input = buffer.AsStreamForRead();
        var jpeg = new byte[(int)buffer.Size];
        await input.ReadExactlyAsync(jpeg, cancellation);
        return new WindowImage(jpeg, width, height);
    }

    private static GraphicsCaptureItem CreateItem(nint handle)
    {
        var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        nint item = interop.CreateForWindow(handle, ref iid);
        try { return GraphicsCaptureItem.FromAbi(item); }
        finally { Marshal.Release(item); }
    }

    private static IDirect3DDevice CreateDevice()
    {
        const uint hardware = 1, bgraSupport = 0x20, sdkVersion = 7;
        var dxgiId = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
        Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, hardware, 0, bgraSupport, 0, 0, sdkVersion,
            out nint device, 0, 0));
        nint dxgi = 0, projected = 0;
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

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint handle, [In] ref Guid iid);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref uint length, nint buffer);
    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(nint adapter, uint driver, nint software, uint flags,
        nint levels, uint levelCount, uint version, out nint device, nint selectedLevel, nint context);
    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint device);
}
