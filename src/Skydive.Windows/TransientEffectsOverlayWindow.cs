using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Dedicated full-virtual-screen Contract-1 click-through WPF window hosting transient visual feedback
/// (highlights, Aurora/Spark/Classic click ripples, and 67ms exiting label wipe ghosts) isolated from
/// <see cref="DesktopCanvasWindow"/> so model screenshots can observe floating canvases, platters, and
/// committed desktop ink without ever capturing transient highlights or click effects (aligned with macOS PR #110).
/// Permanently uses <c>WDA_EXCLUDEFROMCAPTURE</c> unless <c>SKYDIVE_TRANSIENT_OVERLAY_CAPTURABLE=1</c> is set.
/// </summary>
internal sealed class TransientEffectsOverlayWindow : Window, IDisposable
{
    public const string TransientOverlayCapturableEnvVar = "SKYDIVE_TRANSIENT_OVERLAY_CAPTURABLE";

    private readonly Grid _rootGrid;
    private readonly Canvas _highlightLayer;
    private readonly AuroraClickEffectCanvas _clickEffectLayer;
    private readonly Canvas _exitingLabelLayer;

    private bool _hwndConfigured;
    private bool _isDisposed;
    private int _surfaceOriginPhysX;
    private int _surfaceOriginPhysY;

    public Canvas HighlightLayer => _highlightLayer;
    public AuroraClickEffectCanvas ClickEffectLayer => _clickEffectLayer;
    public Canvas ExitingLabelLayer => _exitingLabelLayer;

    public int SurfaceOriginPhysX => _surfaceOriginPhysX;
    public int SurfaceOriginPhysY => _surfaceOriginPhysY;

    public bool HasAnyTransientVisuals =>
        _highlightLayer.Children.Count > 0 ||
        _clickEffectLayer.HasActiveRipples ||
        _exitingLabelLayer.Children.Count > 0;

    public static bool ResolveTransientCapturable(Func<string, string?>? envReader = null)
    {
        string? raw = envReader is not null
            ? envReader(TransientOverlayCapturableEnvVar)
            : Environment.GetEnvironmentVariable(TransientOverlayCapturableEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        string trimmed = raw.Trim().ToLowerInvariant();
        return trimmed is "1" or "true" or "yes" or "on";
    }

    public TransientEffectsOverlayWindow(Func<PixelRect?> getActiveDisplayBoundsPhysical)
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

        _highlightLayer = new Canvas
        {
            IsHitTestVisible = false,
            Background = Brushes.Transparent,
            ClipToBounds = false
        };
        _exitingLabelLayer = new Canvas
        {
            IsHitTestVisible = false,
            Background = Brushes.Transparent,
            ClipToBounds = false
        };
        _clickEffectLayer = new AuroraClickEffectCanvas(
            physToCanvasDip: (px, py) =>
            {
                var (m11, m22) = GetDeviceToDipScale();
                return ((px - _surfaceOriginPhysX) * m11, (py - _surfaceOriginPhysY) * m22);
            },
            getDeviceToDipScale: GetDeviceToDipScale,
            getActiveDisplayBoundsPhysical: getActiveDisplayBoundsPhysical);
        _clickEffectLayer.AllRipplesFinished += SyncVisibilityOnUi;

        _rootGrid = new Grid
        {
            IsHitTestVisible = false,
            Background = Brushes.Transparent,
            ClipToBounds = true
        };
        _rootGrid.Children.Add(_highlightLayer);
        _rootGrid.Children.Add(_clickEffectLayer);
        _rootGrid.Children.Add(_exitingLabelLayer);

        Content = _rootGrid;
    }

    public void EnsureReadyAndSyncBoundsOnUi()
    {
        if (_isDisposed)
            return;

        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        bool capturable = ResolveTransientCapturable();
        if (!_hwndConfigured)
        {
            if (HwndSource.FromHwnd(hwnd) is { } source)
                source.AddHook(WndProc);

            int style = GetWindowLongW(hwnd, GWL_EXSTYLE);
            SetWindowLongW(hwnd, GWL_EXSTYLE, style | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW);
            ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, capturable);
            _hwndConfigured = true;
        }

        if (!IsVisible)
        {
            Show();
            ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, capturable);
        }

        SyncSurfaceBoundsOnUi(hwnd);
    }

    public void SyncVisibilityOnUi()
    {
        if (_isDisposed)
            return;
        if (HasAnyTransientVisuals)
            EnsureReadyAndSyncBoundsOnUi();
        else if (IsVisible)
            Hide();
    }

    public void BringAbovePersistentOnUi()
    {
        if (_isDisposed || !IsVisible)
            return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!_isDisposed && HasAnyTransientVisuals)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != nint.Zero)
                SyncSurfaceBoundsOnUi(hwnd);
        }
    }

    public (double M11, double M22) GetDeviceToDipScale()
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

    internal nint EnsureHandleForTesting()
    {
        EnsureReadyAndSyncBoundsOnUi();
        return new WindowInteropHelper(this).Handle;
    }

    private void SyncSurfaceBoundsOnUi(nint hwnd)
    {
        if (hwnd == nint.Zero)
            return;

        int vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vWidth = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vHeight = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (vWidth <= 0 || vHeight <= 0)
        {
            vLeft = 0;
            vTop = 0;
            vWidth = 1920;
            vHeight = 1080;
        }

        SetWindowPos(
            hwnd,
            HWND_TOPMOST,
            vLeft,
            vTop,
            vWidth,
            vHeight,
            SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_NOOWNERZORDER);

        if (GetWindowRect(hwnd, out var rect))
        {
            _surfaceOriginPhysX = rect.Left;
            _surfaceOriginPhysY = rect.Top;
        }
        else
        {
            _surfaceOriginPhysX = vLeft;
            _surfaceOriginPhysY = vTop;
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        _clickEffectLayer.Dispose();
        _highlightLayer.Children.Clear();
        _exitingLabelLayer.Children.Clear();
        try { Close(); } catch { /* ignore shutdown race */ }
    }

    private static nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_MOUSEACTIVATE)
        {
            handled = true;
            return (nint)MA_NOACTIVATE;
        }
        if (msg == WM_NCHITTEST)
        {
            handled = true;
            return (nint)HTTRANSPARENT;
        }
        return nint.Zero;
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_NCHITTEST = 0x0084;
    private const int MA_NOACTIVATE = 3;
    private const int HTTRANSPARENT = -1;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private static readonly nint HWND_TOPMOST = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLongW(nint hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hWnd, out NativeRect lpRect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
