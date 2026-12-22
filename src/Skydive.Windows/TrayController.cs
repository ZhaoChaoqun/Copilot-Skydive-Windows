using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Skydive.Windows;

/// <summary>
/// Native Win32 Shell_NotifyIconW system tray controller with a dynamically generated Skydive orb HICON
/// and a native WPF ContextMenu (zero System.Windows.Forms or System.Drawing dependencies).
/// </summary>
public sealed class TrayController : IDisposable
{
    private const uint TrayIconId = 0x534B0001;
    private const int WmNull = 0x0000;
    private const int WmContextMenu = 0x007B;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonUp = 0x0205;
    private const int WmApp = 0x8000;
    private const int TrayCallbackMessage = WmApp + 0x42;
    private const int MaxTooltipLength = 127;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const int WsExToolWindow = 0x00000080;

    private readonly Dispatcher _dispatcher;
    private readonly HwndSource _source;
    private readonly bool _ownsSource;
    private readonly nint _hwnd;
    private readonly uint _taskbarCreatedMessage;
    private readonly ContextMenu _contextMenu;
    private readonly MenuItem _voiceMenuItem;
    private readonly MenuItem _composeMenuItem;
    private readonly MenuItem _agentModeMenuItem;

    private nint _hIcon;
    private bool _ownsIcon;
    private bool _iconAdded;
    private bool _disposed;
    private string _currentTooltip = "Skydive";

    public event Action? ToggleHudRequested;
    public event Action? VoiceToggleRequested;
    public event Action? QuickComposeRequested;
    public event Action<bool>? DesktopAgentModeToggled;
    public event Action? EmergencyStopRequested;
    public event Action? ClearOverlaysRequested;
    public event Action? OpenLogsRequested;
    public event Action? OpenFullPanelRequested;
    public event Action? ExitRequested;

    public TrayController(Window? ownerWindow = null, bool desktopAgentModeEnabled = false)
    {
        if (ownerWindow != null)
        {
            _dispatcher = ownerWindow.Dispatcher;
            var hwnd = new WindowInteropHelper(ownerWindow).EnsureHandle();
            _source = HwndSource.FromHwnd(hwnd) ?? CreateHiddenMessageWindow();
            _ownsSource = _source.Handle != hwnd;
        }
        else
        {
            _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
            _source = CreateHiddenMessageWindow();
            _ownsSource = true;
        }

        _hwnd = _source.Handle;
        _taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");
        _source.AddHook(WndProc);

        _voiceMenuItem = new MenuItem { Header = "开启/关闭语音 (Ctrl+Alt+Space)" };
        _voiceMenuItem.Click += (_, _) => VoiceToggleRequested?.Invoke();

        _composeMenuItem = new MenuItem { Header = "快速提问 (Ctrl+Alt+K)" };
        _composeMenuItem.Click += (_, _) => QuickComposeRequested?.Invoke();

        _agentModeMenuItem = new MenuItem
        {
            Header = "桌面 Agent 模式（看屏+控制）",
            IsCheckable = true,
            IsChecked = desktopAgentModeEnabled
        };
        _agentModeMenuItem.Click += (_, _) => DesktopAgentModeToggled?.Invoke(_agentModeMenuItem.IsChecked);

        var emergencyStopItem = new MenuItem { Header = "紧急停止" };
        emergencyStopItem.Click += (_, _) => EmergencyStopRequested?.Invoke();

        var clearOverlaysItem = new MenuItem { Header = "清除桌面标注" };
        clearOverlaysItem.Click += (_, _) => ClearOverlaysRequested?.Invoke();

        var openLogsItem = new MenuItem { Header = "打开日志与回放目录" };
        openLogsItem.Click += (_, _) => OpenLogsRequested?.Invoke();

        var openPanelItem = new MenuItem { Header = "打开完整面板" };
        openPanelItem.Click += (_, _) => OpenFullPanelRequested?.Invoke();

        var exitItem = new MenuItem { Header = "退出 Skydive" };
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        _contextMenu = new ContextMenu
        {
            Placement = PlacementMode.MousePoint
        };
        _contextMenu.Items.Add(_voiceMenuItem);
        _contextMenu.Items.Add(_composeMenuItem);
        _contextMenu.Items.Add(new Separator());
        _contextMenu.Items.Add(_agentModeMenuItem);
        _contextMenu.Items.Add(emergencyStopItem);
        _contextMenu.Items.Add(clearOverlaysItem);
        _contextMenu.Items.Add(new Separator());
        _contextMenu.Items.Add(openLogsItem);
        _contextMenu.Items.Add(openPanelItem);
        _contextMenu.Items.Add(new Separator());
        _contextMenu.Items.Add(exitItem);

        _contextMenu.Closed += (_, _) =>
        {
            if (!_disposed && _hwnd != nint.Zero)
                PostMessageW(_hwnd, WmNull, nint.Zero, nint.Zero);
        };

        (_hIcon, _ownsIcon) = CreateOrbIconOrFallback();
        AddTrayIconOnUi();
    }

    public bool DesktopAgentModeEnabled
    {
        get => RunOnUi(() => _agentModeMenuItem.IsChecked);
        set => RunOnUi(() => _agentModeMenuItem.IsChecked = value);
    }

    /// <summary>
    /// Updates hotkey combo text displayed in tray menu items after GlobalHotKeyManager registration.
    /// </summary>
    public void UpdateHotKeyLabels(string? voiceCombo, string? composeCombo)
    {
        RunOnUi(() =>
        {
            if (!string.IsNullOrWhiteSpace(voiceCombo))
                _voiceMenuItem.Header = $"开启/关闭语音 ({voiceCombo})";
            if (!string.IsNullOrWhiteSpace(composeCombo))
                _composeMenuItem.Header = $"快速提问 ({composeCombo})";
        });
    }

    /// <summary>
    /// Updates tray icon hover tooltip text (safely truncated to 127 chars per NOTIFYICONDATAW).
    /// </summary>
    public void UpdateTooltip(string status)
    {
        string normalized = string.IsNullOrWhiteSpace(status) ? "Skydive" : status.Trim();
        if (normalized.Length > MaxTooltipLength)
            normalized = normalized[..MaxTooltipLength];

        RunOnUi(() =>
        {
            if (_disposed)
                return;

            _currentTooltip = normalized;
            if (!_iconAdded)
            {
                AddTrayIconOnUi();
                return;
            }

            var data = CreateNotifyIconData(NifTip, _currentTooltip);
            Shell_NotifyIconW(NimModify, ref data);
        });
    }

    private void AddTrayIconOnUi()
    {
        if (_disposed || _hwnd == nint.Zero)
            return;

        var data = CreateNotifyIconData(NifMessage | NifIcon | NifTip, _currentTooltip);
        _iconAdded = Shell_NotifyIconW(NimAdd, ref data);
    }

    private void RemoveTrayIconOnUi()
    {
        if (!_iconAdded || _hwnd == nint.Zero)
            return;

        var data = CreateNotifyIconData(0, string.Empty);
        Shell_NotifyIconW(NimDelete, ref data);
        _iconAdded = false;
    }

    private NOTIFYICONDATAW CreateNotifyIconData(uint flags, string tooltip) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = TrayIconId,
        uFlags = flags,
        uCallbackMessage = TrayCallbackMessage,
        hIcon = _hIcon,
        szTip = tooltip,
        dwState = 0,
        dwStateMask = 0,
        szInfo = string.Empty,
        uTimeoutOrVersion = 0,
        szInfoTitle = string.Empty,
        dwInfoFlags = 0,
        guidItem = Guid.Empty,
        hBalloonIcon = nint.Zero
    };

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (_disposed)
            return nint.Zero;

        if (_taskbarCreatedMessage != 0 && msg == (int)_taskbarCreatedMessage)
        {
            AddTrayIconOnUi();
            return nint.Zero;
        }

        if (msg == TrayCallbackMessage)
        {
            int mouseMsg = (int)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg == WmLButtonUp)
            {
                handled = true;
                ToggleHudRequested?.Invoke();
            }
            else if (mouseMsg is WmRButtonUp or WmContextMenu)
            {
                handled = true;
                ShowContextMenuOnUi();
            }
        }

        return nint.Zero;
    }

    private void ShowContextMenuOnUi()
    {
        if (_disposed)
            return;

        if (_hwnd != nint.Zero)
            SetForegroundWindow(_hwnd);

        _contextMenu.Placement = PlacementMode.MousePoint;
        _contextMenu.IsOpen = true;
    }

    private static HwndSource CreateHiddenMessageWindow()
    {
        var parameters = new HwndSourceParameters("SkydiveTrayMessageSink")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = WsExToolWindow
        };
        return new HwndSource(parameters);
    }

    /// <summary>
    /// Dynamically renders a crisp 32x32 anti-aliased blue/violet Skydive orb HICON using CreateIconIndirect,
    /// falling back to the standard application icon if GDI allocation fails.
    /// </summary>
    private static (nint Icon, bool OwnsIcon) CreateOrbIconOrFallback()
    {
        const int size = 32;
        nint hColor = nint.Zero;
        nint hMask = nint.Zero;

        try
        {
            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = size,
                biHeight = -size, // top-down BGRA DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0, // BI_RGB
                biSizeImage = 0,
                biXPelsPerMeter = 0,
                biYPelsPerMeter = 0,
                biClrUsed = 0,
                biClrImportant = 0
            };

            hColor = CreateDIBSection(nint.Zero, ref bmi, 0, out nint bitsPtr, nint.Zero, 0);
            if (hColor == nint.Zero || bitsPtr == nint.Zero)
                return FallbackIcon();

            byte[] pixels = new byte[size * size * 4];
            const double center = (size - 1) * 0.5;
            const double outerRadius = 14.0;
            const double ringRadius = 7.4;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    double dx = x - center;
                    double dy = y - center;
                    double dist = Math.Sqrt(dx * dx + dy * dy);

                    double alphaF = Math.Clamp(outerRadius + 0.8 - dist, 0.0, 1.0);
                    if (alphaF <= 0.0)
                        continue;

                    // Diagonal gradient: sky cyan (#38BDF8) -> vibrant blue (#3B82F6) -> violet (#8B5CF6)
                    double t = Math.Clamp((x + y) / (double)(2 * (size - 1)), 0.0, 1.0);
                    double r, g, b;
                    if (t < 0.5)
                    {
                        double k = t * 2.0;
                        r = Lerp(0x38, 0x3B, k);
                        g = Lerp(0xBD, 0x82, k);
                        b = Lerp(0xF8, 0xF6, k);
                    }
                    else
                    {
                        double k = (t - 0.5) * 2.0;
                        r = Lerp(0x3B, 0x8B, k);
                        g = Lerp(0x82, 0x5C, k);
                        b = Lerp(0xF6, 0xF6, k);
                    }

                    // Soft top-left specular glow
                    double specDx = x - 11.0;
                    double specDy = y - 10.0;
                    double specDist = Math.Sqrt(specDx * specDx + specDy * specDy);
                    double spec = Math.Clamp(1.0 - specDist / 9.5, 0.0, 1.0);
                    spec = spec * spec * 0.42;
                    r = Lerp(r, 255.0, spec);
                    g = Lerp(g, 255.0, spec);
                    b = Lerp(b, 255.0, spec);

                    // Crisp luminous inner halo ring + bright center core
                    double ringDelta = Math.Abs(dist - ringRadius);
                    double ringMix = Math.Clamp(1.25 - ringDelta, 0.0, 1.0) * 0.78;
                    double coreMix = Math.Clamp(3.1 - dist, 0.0, 1.0) * 0.85;
                    double whiteMix = Math.Max(ringMix, coreMix);
                    r = Lerp(r, 255.0, whiteMix);
                    g = Lerp(g, 255.0, whiteMix);
                    b = Lerp(b, 255.0, whiteMix);

                    // Subtle dark rim for crisp contrast against light taskbars
                    double rim = Math.Clamp((dist - (outerRadius - 1.5)) / 1.5, 0.0, 1.0) * 0.25;
                    r *= 1.0 - rim;
                    g *= 1.0 - rim;
                    b *= 1.0 - rim;

                    byte a = (byte)Math.Clamp(Math.Round(alphaF * 255.0), 0, 255);
                    byte pb = (byte)Math.Clamp(Math.Round(b * a / 255.0), 0, 255);
                    byte pg = (byte)Math.Clamp(Math.Round(g * a / 255.0), 0, 255);
                    byte pr = (byte)Math.Clamp(Math.Round(r * a / 255.0), 0, 255);

                    int offset = (y * size + x) * 4;
                    pixels[offset] = pb;
                    pixels[offset + 1] = pg;
                    pixels[offset + 2] = pr;
                    pixels[offset + 3] = a;
                }
            }

            Marshal.Copy(pixels, 0, bitsPtr, pixels.Length);

            byte[] maskBytes = new byte[size * (size / 8)];
            hMask = CreateBitmap(size, size, 1, 1, maskBytes);
            if (hMask == nint.Zero)
                return FallbackIcon();

            var iconInfo = new ICONINFO
            {
                fIcon = true,
                xHotspot = 0,
                yHotspot = 0,
                hbmMask = hMask,
                hbmColor = hColor
            };

            nint hIcon = CreateIconIndirect(ref iconInfo);
            return hIcon != nint.Zero ? (hIcon, true) : FallbackIcon();
        }
        catch
        {
            return FallbackIcon();
        }
        finally
        {
            if (hColor != nint.Zero) DeleteObject(hColor);
            if (hMask != nint.Zero) DeleteObject(hMask);
        }
    }

    private static (nint Icon, bool OwnsIcon) FallbackIcon() =>
        (LoadIconW(nint.Zero, new nint(32512) /* IDI_APPLICATION */), false);

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    private T RunOnUi<T>(Func<T> func)
    {
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished || _disposed)
            return default!;
        return _dispatcher.CheckAccess() ? func() : _dispatcher.Invoke(func);
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished || _disposed)
            return;
        if (_dispatcher.CheckAccess())
            action();
        else
            _dispatcher.Invoke(action);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        void Cleanup()
        {
            _contextMenu.IsOpen = false;
            RemoveTrayIconOnUi();

            if (!_source.IsDisposed)
            {
                _source.RemoveHook(WndProc);
                if (_ownsSource)
                    _source.Dispose();
            }

            if (_ownsIcon && _hIcon != nint.Zero)
            {
                DestroyIcon(_hIcon);
                _hIcon = nint.Zero;
            }
        }

        if (!_dispatcher.CheckAccess() && !_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
        {
            try
            {
                _dispatcher.Invoke(Cleanup);
                return;
            }
            catch
            {
                // Fall through to direct cleanup if dispatcher cannot service invoke.
            }
        }

        Cleanup();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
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
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint LoadIconW(nint hInstance, nint lpIconName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateIconIndirect(ref ICONINFO piconinfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateDIBSection(
        nint hdc,
        ref BITMAPINFOHEADER pbmi,
        uint usage,
        out nint ppvBits,
        nint hSection,
        uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, byte[] lpBits);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);
}
