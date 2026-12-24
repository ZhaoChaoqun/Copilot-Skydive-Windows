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
    private readonly MenuItem _overlayCapturableMenuItem;
    private readonly MenuItem _voiceCueSoundsMenuItem;
    private readonly MenuItem _displaysMenuItem;
    private readonly MenuItem _speedFastItem;
    private readonly MenuItem _speedBalancedItem;
    private readonly MenuItem _speedDeliberateItem;
    private readonly Dictionary<Skydive.Core.ClickEffectStyle, MenuItem> _clickEffectItems = new();
    private readonly MenuItem _clickEffectMenuItem;
    private readonly MenuItem _previewClickEffectMenuItem;

    private Skydive.Core.ClickEffectStyle _clickEffectStyle = Skydive.Core.ClickEffectStyle.Aurora;
    private nint? _selectedMonitorHandle;
    private nint _hIcon;
    private bool _ownsIcon;
    private bool _iconAdded;
    private bool _disposed;
    private string _currentTooltip = "Skydive";

    public event Action? ToggleHudRequested;
    public event Action? VoiceToggleRequested;
    public event Action? QuickComposeRequested;
    public event Action<bool>? DesktopAgentModeToggled;
    public event Action<bool>? OverlayCapturableToggled;
    public event Action<bool>? VoiceCueSoundsToggled;
    public event Action<Skydive.Core.CursorSpeedPreset>? CursorSpeedSelected;
    public event Action<Skydive.Core.ClickEffectStyle>? ClickEffectStyleSelected;
    public event Action? PreviewClickEffectRequested;
    public event Action<nint?>? DisplaySelectionChanged;
    public event Action? EmergencyStopRequested;
    public event Action? ClearOverlaysRequested;
    public event Action? OpenMemoryNotesRequested;
    public event Action? OpenLogsRequested;
    public event Action? OpenFullPanelRequested;
    public event Action? ExitRequested;

    public TrayController(
        Window? ownerWindow = null,
        bool desktopAgentModeEnabled = false,
        bool? overlayCapturable = null,
        Skydive.Core.ClickEffectStyle? clickEffectStyle = null,
        bool? voiceCueSoundsEnabled = null)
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

        _overlayCapturableMenuItem = new MenuItem
        {
            Header = "录屏可见浮层（HUD/标注）",
            IsCheckable = true,
            IsChecked = overlayCapturable ?? ScreenCaptureService.DefaultOverlayCapturable
        };
        _overlayCapturableMenuItem.Click += (_, _) => OverlayCapturableToggled?.Invoke(_overlayCapturableMenuItem.IsChecked);

        _voiceCueSoundsMenuItem = new MenuItem
        {
            Header = "语音启停提示音",
            IsCheckable = true,
            IsChecked = voiceCueSoundsEnabled ?? Skydive.Core.SkydiveEnvConfig.ResolveVoiceCueSoundsEnabled()
        };
        _voiceCueSoundsMenuItem.Click += (_, _) => VoiceCueSoundsToggled?.Invoke(_voiceCueSoundsMenuItem.IsChecked);

        var emergencyStopItem = new MenuItem { Header = "中断当前任务 (双击 Esc)" };
        emergencyStopItem.Click += (_, _) => EmergencyStopRequested?.Invoke();

        _displaysMenuItem = new MenuItem { Header = "多屏显示" };
        _displaysMenuItem.SubmenuOpened += (_, _) => RefreshDisplayMenuOnUi();

        var speedMenu = new MenuItem { Header = "光标速度" };
        _speedFastItem = new MenuItem { Header = "极速 (Fast)", IsCheckable = true };
        _speedBalancedItem = new MenuItem { Header = "均衡 (Balanced)", IsCheckable = true, IsChecked = true };
        _speedDeliberateItem = new MenuItem { Header = "稳健 (Deliberate)", IsCheckable = true };
        _speedFastItem.Click += (_, _) => SelectSpeed(Skydive.Core.CursorSpeedPreset.Fast);
        _speedBalancedItem.Click += (_, _) => SelectSpeed(Skydive.Core.CursorSpeedPreset.Balanced);
        _speedDeliberateItem.Click += (_, _) => SelectSpeed(Skydive.Core.CursorSpeedPreset.Deliberate);
        speedMenu.Items.Add(_speedFastItem);
        speedMenu.Items.Add(_speedBalancedItem);
        speedMenu.Items.Add(_speedDeliberateItem);

        _clickEffectStyle = clickEffectStyle ?? Skydive.Core.ClickEffectStyle.Aurora;
        _clickEffectMenuItem = new MenuItem { Header = "点击动效" };
        foreach (var style in Skydive.Core.ClickEffectStyleExtensions.AllStyles)
        {
            var captured = style;
            var styleItem = new MenuItem
            {
                Header = Skydive.Core.ClickEffectStyleExtensions.GetMenuTitle(style),
                IsCheckable = true,
                IsChecked = _clickEffectStyle == style
            };
            styleItem.Click += (_, _) => SelectClickEffectStyle(captured);
            _clickEffectItems[style] = styleItem;
            _clickEffectMenuItem.Items.Add(styleItem);
        }
        _clickEffectMenuItem.Items.Add(new Separator());
        _previewClickEffectMenuItem = new MenuItem
        {
            Header = "预览点击动效",
            IsEnabled = _clickEffectStyle != Skydive.Core.ClickEffectStyle.Off
        };
        _previewClickEffectMenuItem.Click += (_, _) => PreviewClickEffectRequested?.Invoke();
        _clickEffectMenuItem.Items.Add(_previewClickEffectMenuItem);

        var clearOverlaysItem = new MenuItem { Header = "清除桌面标注" };
        clearOverlaysItem.Click += (_, _) => ClearOverlaysRequested?.Invoke();

        var openMemoryNotesItem = new MenuItem { Header = "历史记录与长期记忆" };
        openMemoryNotesItem.Click += (_, _) => OpenMemoryNotesRequested?.Invoke();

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
        _contextMenu.Items.Add(_overlayCapturableMenuItem);
        _contextMenu.Items.Add(_voiceCueSoundsMenuItem);
        _contextMenu.Items.Add(_displaysMenuItem);
        _contextMenu.Items.Add(speedMenu);
        _contextMenu.Items.Add(_clickEffectMenuItem);
        _contextMenu.Items.Add(emergencyStopItem);
        _contextMenu.Items.Add(clearOverlaysItem);
        _contextMenu.Items.Add(new Separator());
        _contextMenu.Items.Add(openMemoryNotesItem);
        _contextMenu.Items.Add(openLogsItem);
        _contextMenu.Items.Add(openPanelItem);
        _contextMenu.Items.Add(new Separator());
        _contextMenu.Items.Add(exitItem);

        _contextMenu.Opened += (_, _) => RefreshDisplayMenuOnUi();
        _contextMenu.Closed += (_, _) =>
        {
            if (!_disposed && _hwnd != nint.Zero)
                PostMessageW(_hwnd, WmNull, nint.Zero, nint.Zero);
        };

        RefreshDisplayMenuOnUi();
        (_hIcon, _ownsIcon) = CreateOrbIconOrFallback();
        AddTrayIconOnUi();
    }

    public nint? SelectedMonitorHandle
    {
        get => _selectedMonitorHandle;
        set
        {
            _selectedMonitorHandle = value == 0 ? null : value;
            RunOnUi(RefreshDisplayMenuOnUi);
        }
    }

    public int DisplayMenuItemCount => RunOnUi(() => _displaysMenuItem.Items.Count);

    public void RefreshDisplayMenu() => RunOnUi(RefreshDisplayMenuOnUi);

    private void RefreshDisplayMenuOnUi()
    {
        if (_disposed) return;
        _displaysMenuItem.Items.Clear();

        var followItem = new MenuItem
        {
            Header = "跟随活动屏幕",
            IsCheckable = true,
            IsChecked = _selectedMonitorHandle == null
        };
        followItem.Click += (_, _) => SelectDisplay(null);
        _displaysMenuItem.Items.Add(followItem);

        var displays = ScreenCaptureService.EnumerateDisplays();
        if (displays.Count > 0)
        {
            _displaysMenuItem.Items.Add(new Separator());
            foreach (var display in displays)
            {
                nint handle = display.Handle;
                var item = new MenuItem
                {
                    Header = display.Name,
                    IsCheckable = true,
                    IsChecked = _selectedMonitorHandle == handle
                };
                item.Click += (_, _) => SelectDisplay(handle);
                _displaysMenuItem.Items.Add(item);
            }
        }
    }

    private void SelectDisplay(nint? monitorHandle)
    {
        _selectedMonitorHandle = monitorHandle == 0 ? null : monitorHandle;
        RefreshDisplayMenuOnUi();
        DisplaySelectionChanged?.Invoke(_selectedMonitorHandle);
    }

    public bool DesktopAgentModeEnabled
    {
        get => RunOnUi(() => _agentModeMenuItem.IsChecked);
        set => RunOnUi(() => _agentModeMenuItem.IsChecked = value);
    }

    public bool OverlayCapturable
    {
        get => RunOnUi(() => _overlayCapturableMenuItem.IsChecked);
        set => RunOnUi(() => _overlayCapturableMenuItem.IsChecked = value);
    }

    public bool VoiceCueSoundsEnabled
    {
        get => RunOnUi(() => _voiceCueSoundsMenuItem.IsChecked);
        set => RunOnUi(() => _voiceCueSoundsMenuItem.IsChecked = value);
    }

    public void SetCursorSpeedPreset(Skydive.Core.CursorSpeedPreset preset)
    {
        RunOnUi(() =>
        {
            _speedFastItem.IsChecked = preset == Skydive.Core.CursorSpeedPreset.Fast;
            _speedBalancedItem.IsChecked = preset == Skydive.Core.CursorSpeedPreset.Balanced;
            _speedDeliberateItem.IsChecked = preset == Skydive.Core.CursorSpeedPreset.Deliberate;
        });
    }

    public Skydive.Core.ClickEffectStyle ClickEffectStyle
    {
        get => _clickEffectStyle;
        set => SetClickEffectStyle(value);
    }

    public void SetClickEffectStyle(Skydive.Core.ClickEffectStyle style)
    {
        _clickEffectStyle = style;
        RunOnUi(() =>
        {
            foreach (var (key, item) in _clickEffectItems)
                item.IsChecked = key == style;
            _previewClickEffectMenuItem.IsEnabled = style != Skydive.Core.ClickEffectStyle.Off;
        });
    }

    internal bool IsClickEffectItemCheckedForTesting(Skydive.Core.ClickEffectStyle style) =>
        RunOnUi(() => _clickEffectItems.TryGetValue(style, out var item) && item.IsChecked);

    internal bool IsPreviewClickEffectEnabledForTesting =>
        RunOnUi(() => _previewClickEffectMenuItem.IsEnabled);

    internal void SelectClickEffectStyleForTesting(Skydive.Core.ClickEffectStyle style) =>
        RunOnUi(() => SelectClickEffectStyle(style));

    internal void TriggerPreviewClickEffectForTesting() =>
        RunOnUi(() =>
        {
            if (_previewClickEffectMenuItem.IsEnabled)
                PreviewClickEffectRequested?.Invoke();
        });

    private void SelectClickEffectStyle(Skydive.Core.ClickEffectStyle style)
    {
        SetClickEffectStyle(style);
        ClickEffectStyleSelected?.Invoke(style);
    }

    private void SelectSpeed(Skydive.Core.CursorSpeedPreset preset)
    {
        SetCursorSpeedPreset(preset);
        CursorSpeedSelected?.Invoke(preset);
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

            byte[] pixels = TryRenderBrandIconPixels(size) ?? RenderProceduralOrbPixels(size);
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
            if (hMask != nint.Zero) DeleteObject(hMask);
            if (hColor != nint.Zero) DeleteObject(hColor);
        }
    }

    private static byte[]? TryRenderBrandIconPixels(int size)
    {
        try
        {
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri("pack://application:,,,/Skydive.Windows;component/Assets/brand_icon.png", UriKind.Absolute);
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();

            var dv = new System.Windows.Media.DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                System.Windows.Media.RenderOptions.SetBitmapScalingMode(dv, System.Windows.Media.BitmapScalingMode.HighQuality);
                dc.DrawImage(bmp, new Rect(0, 0, size, size));
            }
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                size, size, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(dv);
            byte[] pixels = new byte[size * size * 4];
            rtb.CopyPixels(pixels, size * 4, 0);
            return pixels;
        }
        catch
        {
            return null;
        }
    }

    private static byte[] RenderProceduralOrbPixels(int size)
    {
        byte[] pixels = new byte[size * size * 4];
        const double center = 15.5;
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
                if (alphaF <= 0.0) continue;
                double t = Math.Clamp((x + y) / (double)(2 * (size - 1)), 0.0, 1.0);
                double r = t < 0.5 ? Lerp(0x38, 0x3B, t * 2) : Lerp(0x3B, 0x8B, (t - 0.5) * 2);
                double g = t < 0.5 ? Lerp(0xBD, 0x82, t * 2) : Lerp(0x82, 0x5C, (t - 0.5) * 2);
                double b = t < 0.5 ? Lerp(0xF8, 0xF6, t * 2) : Lerp(0xF6, 0xF6, (t - 0.5) * 2);
                double ringDelta = Math.Abs(dist - ringRadius);
                double ringAlpha = Math.Clamp(1.3 - ringDelta, 0.0, 1.0) * 0.65;
                r = Math.Clamp(r + ringAlpha * 255, 0, 255);
                g = Math.Clamp(g + ringAlpha * 255, 0, 255);
                b = Math.Clamp(b + ringAlpha * 255, 0, 255);
                byte a = (byte)Math.Clamp(Math.Round(alphaF * 255.0), 0, 255);
                int idx = (y * size + x) * 4;
                pixels[idx + 0] = (byte)Math.Round(b * a / 255.0);
                pixels[idx + 1] = (byte)Math.Round(g * a / 255.0);
                pixels[idx + 2] = (byte)Math.Round(r * a / 255.0);
                pixels[idx + 3] = a;
            }
        }
        return pixels;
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
