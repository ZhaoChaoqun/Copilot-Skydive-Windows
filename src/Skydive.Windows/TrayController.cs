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
    private const int WmSettingChange = 0x001A;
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
    private readonly MenuItem _muteVoiceMenuItem;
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
    private readonly Dictionary<Skydive.Core.VoiceInteractionMode, MenuItem> _voiceModeItems = new();
    private readonly MenuItem _voiceModeMenuItem;
    private readonly MenuItem _activeCallHintMenuItem;
    private readonly MenuItem _clearSpeakerProfilesMenuItem;
    private readonly MenuItem _endpointDiagnosticMenuItem;

    private Skydive.Core.ClickEffectStyle _clickEffectStyle = Skydive.Core.ClickEffectStyle.Aurora;
    private Skydive.Core.VoiceInteractionMode _voiceInteractionMode = Skydive.Core.VoiceInteractionMode.Personal;
    private nint? _selectedMonitorHandle;
    private nint _hIcon;
    private bool _ownsIcon;
    private bool _iconAdded;
    private bool _isActive;
    private bool _isMuted;
    private bool _isLightTaskbar;
    private bool _disposed;
    private string _currentTooltip = "Skydive";

    public event Action? ToggleHudRequested;
    public event Action? VoiceToggleRequested;
    public event Action<bool>? VoiceMuteToggled;
    public event Action<Skydive.Core.VoiceInteractionMode>? VoiceInteractionModeSelected;
    public event Action? ClearSpeakerProfilesRequested;
    public Func<Skydive.Core.ActiveCallHint?>? ActiveCallSuggestionProvider { get; set; }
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
    public event Action? OpenPermissionGuideRequested;
    public event Action? ResetPermissionOnboardingRequested;
    public event Action? OpenMemoryNotesRequested;
    public event Action? OpenLogsRequested;
    public event Action? SignInRequested;
    public event Action? OpenFullPanelRequested;
    public event Action? ExitRequested;

    public TrayController(
        Window? ownerWindow = null,
        bool desktopAgentModeEnabled = false,
        bool? overlayCapturable = null,
        Skydive.Core.ClickEffectStyle? clickEffectStyle = null,
        bool? voiceCueSoundsEnabled = null,
        Skydive.Core.VoiceInteractionMode? voiceInteractionMode = null,
        string? endpointHostOverride = null)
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

        _muteVoiceMenuItem = new MenuItem
        {
            Header = "暂停语音监听（静音）",
            IsCheckable = true,
            IsChecked = false,
            IsEnabled = false
        };
        _muteVoiceMenuItem.Click += (_, _) => VoiceMuteToggled?.Invoke(_muteVoiceMenuItem.IsChecked);

        _voiceInteractionMode = voiceInteractionMode ?? Skydive.Core.SkydiveEnvConfig.ResolveVoiceInteractionMode();
        _voiceModeMenuItem = new MenuItem { Header = "语音模式" };
        foreach (var mode in Skydive.Core.VoiceInteractionModeExtensions.AllModes)
        {
            var captured = mode;
            var modeItem = new MenuItem
            {
                Header = Skydive.Core.VoiceInteractionModeExtensions.GetMenuTitle(mode),
                IsCheckable = true,
                IsChecked = _voiceInteractionMode == mode
            };
            modeItem.Click += (_, _) => SelectVoiceInteractionMode(captured);
            _voiceModeItems[mode] = modeItem;
            _voiceModeMenuItem.Items.Add(modeItem);
        }
        _voiceModeMenuItem.Items.Add(new Separator());
        _activeCallHintMenuItem = new MenuItem
        {
            Header = string.Empty,
            IsEnabled = false,
            Visibility = Visibility.Collapsed
        };
        _voiceModeMenuItem.Items.Add(_activeCallHintMenuItem);
        _clearSpeakerProfilesMenuItem = new MenuItem { Header = "清除本机声纹" };
        _clearSpeakerProfilesMenuItem.Click += (_, _) => ClearSpeakerProfilesRequested?.Invoke();
        _voiceModeMenuItem.Items.Add(_clearSpeakerProfilesMenuItem);
        _voiceModeMenuItem.SubmenuOpened += (_, _) => RefreshActiveCallSuggestionOnUi();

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

        var permissionsMenu = new MenuItem { Header = "权限与设备" };
        var openGuideItem = new MenuItem { Header = "权限引导与状态…" };
        openGuideItem.Click += (_, _) => OpenPermissionGuideRequested?.Invoke();
        var resetOnboardingItem = new MenuItem { Header = "重置权限引导" };
        resetOnboardingItem.Click += (_, _) => ResetPermissionOnboardingRequested?.Invoke();
        permissionsMenu.Items.Add(openGuideItem);
        permissionsMenu.Items.Add(resetOnboardingItem);

        var openMemoryNotesItem = new MenuItem { Header = "历史记录与长期记忆" };
        openMemoryNotesItem.Click += (_, _) => OpenMemoryNotesRequested?.Invoke();

        var openLogsItem = new MenuItem { Header = "打开日志与回放目录" };
        openLogsItem.Click += (_, _) => OpenLogsRequested?.Invoke();

        string? resolvedHost = endpointHostOverride is not null
            ? Skydive.Core.SkydiveEnvConfig.TryExtractRedactedEndpointHost(endpointHostOverride)
            : Skydive.Core.SkydiveEnvConfig.LoadCurrentSnapshot().ResolvedEndpointHost;
        _endpointDiagnosticMenuItem = new MenuItem
        {
            Header = $"服务端点：{resolvedHost ?? "未配置"}",
            IsEnabled = false
        };

        var signInItem = new MenuItem { Header = "登录 / 切换微软账号" };
        signInItem.Click += (_, _) => SignInRequested?.Invoke();

        var openPanelItem = new MenuItem { Header = "打开完整面板" };
        openPanelItem.Click += (_, _) => OpenFullPanelRequested?.Invoke();

        var exitItem = new MenuItem { Header = "退出 Skydive" };
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        _contextMenu = new ContextMenu
        {
            Placement = PlacementMode.MousePoint
        };
        _contextMenu.Items.Add(_voiceMenuItem);
        _contextMenu.Items.Add(_muteVoiceMenuItem);
        _contextMenu.Items.Add(_voiceModeMenuItem);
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
        _contextMenu.Items.Add(permissionsMenu);
        _contextMenu.Items.Add(new Separator());
        _contextMenu.Items.Add(openMemoryNotesItem);
        _contextMenu.Items.Add(openLogsItem);
        _contextMenu.Items.Add(_endpointDiagnosticMenuItem);
        _contextMenu.Items.Add(signInItem);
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
        _isLightTaskbar = IsWindowsTaskbarLightTheme();
        (_hIcon, _ownsIcon) = CreateTrayIconOrFallback(_isLightTaskbar, _isActive, _isMuted);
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
    internal string? EndpointDiagnosticMenuTitleForTesting => RunOnUi(() => _endpointDiagnosticMenuItem.Header as string);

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

    public void SetVoiceInteractionMode(Skydive.Core.VoiceInteractionMode mode)
    {
        _voiceInteractionMode = mode;
        RunOnUi(() =>
        {
            foreach (var (key, item) in _voiceModeItems)
                item.IsChecked = key == mode;
            if (mode != Skydive.Core.VoiceInteractionMode.Personal)
            {
                _activeCallHintMenuItem.Visibility = Visibility.Collapsed;
                _activeCallHintMenuItem.Header = string.Empty;
            }
        });
    }

    internal bool IsVoiceInteractionModeCheckedForTesting(Skydive.Core.VoiceInteractionMode mode) =>
        RunOnUi(() => _voiceModeItems.TryGetValue(mode, out var item) && item.IsChecked);

    internal void SelectVoiceInteractionModeForTesting(Skydive.Core.VoiceInteractionMode mode) =>
        RunOnUi(() => SelectVoiceInteractionMode(mode));

    internal void TriggerClearSpeakerProfilesForTesting() =>
        RunOnUi(() => ClearSpeakerProfilesRequested?.Invoke());

    internal string? RefreshAndGetActiveCallHintHeaderForTesting() =>
        RunOnUi(() =>
        {
            RefreshActiveCallSuggestionOnUi();
            return _activeCallHintMenuItem.Visibility == Visibility.Visible
                ? _activeCallHintMenuItem.Header as string
                : null;
        });

    private void SelectVoiceInteractionMode(Skydive.Core.VoiceInteractionMode mode)
    {
        SetVoiceInteractionMode(mode);
        VoiceInteractionModeSelected?.Invoke(mode);
    }

    private void RefreshActiveCallSuggestionOnUi()
    {
        if (_disposed)
            return;
        Skydive.Core.ActiveCallHint? hint = null;
        try { hint = ActiveCallSuggestionProvider?.Invoke(); }
        catch { hint = null; }

        if (hint is not null && !hint.AutoSwitch)
        {
            _activeCallHintMenuItem.Header = $"检测到 {hint.AppName} 通话 · 建议手动切至会议助手";
            _activeCallHintMenuItem.Visibility = Visibility.Visible;
        }
        else
        {
            _activeCallHintMenuItem.Header = string.Empty;
            _activeCallHintMenuItem.Visibility = Visibility.Collapsed;
        }
    }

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
    public void UpdateHotKeyLabels(string? voiceCombo, string? composeCombo, bool pushToTalk = false)
    {
        RunOnUi(() =>
        {
            if (pushToTalk)
                _voiceMenuItem.Header = string.IsNullOrWhiteSpace(voiceCombo) ? "按住说话（快捷键不可用）" :
                    $"开启/关闭语音识别（按住 {voiceCombo} 说话）";
            else if (!string.IsNullOrWhiteSpace(voiceCombo))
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

    internal bool IsActiveForTesting => _isActive;
    internal bool IsMutedForTesting => _isMuted;
    internal bool IsMuteMenuEnabledForTesting => RunOnUi(() => _muteVoiceMenuItem.IsEnabled);
    internal bool IsMuteMenuCheckedForTesting => RunOnUi(() => _muteVoiceMenuItem.IsChecked);

    public void UpdateVoiceMuteMenuState(bool voiceActive, bool isMuted)
    {
        RunOnUi(() =>
        {
            if (_disposed)
                return;
            _muteVoiceMenuItem.IsEnabled = voiceActive;
            _muteVoiceMenuItem.IsChecked = voiceActive && isMuted;
        });
    }

    /// <summary>
    /// Updates the monochrome system tray mark's activity and mute presentation (PR #115),
    /// recreating the owned Win32 HICON only when visual state or Windows taskbar theme actually changes.
    /// </summary>
    public void UpdateActivityState(bool isActive, bool isMuted)
    {
        RunOnUi(() =>
        {
            if (_disposed)
                return;

            bool light = IsWindowsTaskbarLightTheme();
            if (_isActive == isActive && _isMuted == isMuted && _isLightTaskbar == light && _iconAdded)
                return;

            RefreshTrayIconOnUi(light, isActive, isMuted);
        });
    }

    private void RefreshTrayIconOnUi(bool lightTaskbar, bool isActive, bool isMuted)
    {
        if (_disposed)
            return;

        double pulse = isActive ? Math.PI / 2.0 : 0.0;
        var (nextIcon, nextOwns) = CreateTrayIconOrFallback(lightTaskbar, isActive, isMuted, pulse);
        nint oldIcon = _hIcon;
        bool oldOwns = _ownsIcon;
        _hIcon = nextIcon;
        _ownsIcon = nextOwns;

        bool applied;
        if (_iconAdded)
        {
            var data = CreateNotifyIconData(NifIcon, _currentTooltip);
            applied = Shell_NotifyIconW(NimModify, ref data);
        }
        else
        {
            AddTrayIconOnUi();
            applied = _iconAdded;
        }

        if (applied)
        {
            _isLightTaskbar = lightTaskbar;
            _isActive = isActive;
            _isMuted = isMuted;
            if (oldOwns && oldIcon != nint.Zero && oldIcon != _hIcon)
                DestroyIcon(oldIcon);
        }
        else
        {
            // Keep prior HICON & cached state consistent so next update or TaskbarCreated retries cleanly!
            _hIcon = oldIcon;
            _ownsIcon = oldOwns;
            if (nextOwns && nextIcon != nint.Zero && nextIcon != oldIcon)
                DestroyIcon(nextIcon);
        }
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

        if (msg == WmSettingChange)
        {
            bool light = IsWindowsTaskbarLightTheme();
            if (light != _isLightTaskbar)
                RefreshTrayIconOnUi(light, _isActive, _isMuted);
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
    /// Reads Windows 10/11 taskbar appearance (<c>SystemUsesLightTheme</c>) so the monochrome Skydive tray mark
    /// tints dark ink on light taskbars and white ink on dark taskbars (Windows equivalent of macOS <c>isTemplate</c>, PR #115).
    /// </summary>
    private static bool IsWindowsTaskbarLightTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                writable: false);
            object? val = key?.GetValue("SystemUsesLightTheme");
            return val is int i && i != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Renders a crisp 32x32 monochrome Skydive tray HICON from <c>Assets/brand_mark.png</c> tinted for the
    /// active Windows taskbar theme (with active scale and muted clear-gutter slash, PR #115), falling back cleanly.
    /// </summary>
    private static (nint Icon, bool OwnsIcon) CreateTrayIconOrFallback(
        bool lightTaskbar,
        bool isActive,
        bool isMuted,
        double pulsePhase = 0.0)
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

            byte[] pixels = TryRenderTrayMarkPixels(size, lightTaskbar, isActive, isMuted, pulsePhase)
                ?? RenderProceduralOrbPixels(size);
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

    internal static byte[]? RenderTrayMarkPixelsForTesting(
        int size,
        bool lightTaskbar,
        bool isActive,
        bool isMuted,
        double pulsePhase = 0.0) =>
        TryRenderTrayMarkPixels(size, lightTaskbar, isActive, isMuted, pulsePhase);

    private static byte[]? TryRenderTrayMarkPixels(
        int size,
        bool lightTaskbar,
        bool isActive,
        bool isMuted,
        double pulsePhase)
    {
        try
        {
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri("pack://application:,,,/Skydive.Windows;component/Assets/brand_mark.png", UriKind.Absolute);
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();

            bool mutedOnly = isMuted && !isActive;
            double pulse = isActive ? 0.5 + 0.5 * Math.Sin(pulsePhase) : 0.0;
            double scale = size / 18.0;
            double inset = (1.0 - pulse * 0.75) * scale;
            double drawSpan = Math.Max(1.0, size - inset * 2.0);

            var dv = new System.Windows.Media.DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                System.Windows.Media.RenderOptions.SetBitmapScalingMode(dv, System.Windows.Media.BitmapScalingMode.HighQuality);
                dc.DrawImage(bmp, new Rect(inset, inset, drawSpan, drawSpan));
            }
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                size, size, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(dv);
            byte[] pixels = new byte[size * size * 4];
            rtb.CopyPixels(pixels, size * 4, 0);

            // Tint template alpha mask cleanly for light/dark Windows taskbar (#18181B vs #FFFFFF).
            byte inkR = lightTaskbar ? (byte)0x18 : (byte)0xFF;
            byte inkG = lightTaskbar ? (byte)0x18 : (byte)0xFF;
            byte inkB = lightTaskbar ? (byte)0x1B : (byte)0xFF;
            double opacity = mutedOnly ? 0.5 : 1.0;

            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte srcA = pixels[i + 3];
                if (srcA == 0)
                {
                    pixels[i] = pixels[i + 1] = pixels[i + 2] = 0;
                    continue;
                }
                double aNorm = (srcA / 255.0) * opacity;
                byte outA = (byte)Math.Clamp(Math.Round(aNorm * 255.0), 0, 255);
                pixels[i + 0] = (byte)Math.Round(inkB * aNorm);
                pixels[i + 1] = (byte)Math.Round(inkG * aNorm);
                pixels[i + 2] = (byte)Math.Round(inkR * aNorm);
                pixels[i + 3] = outA;
            }

            if (mutedOnly)
            {
                // Cut a crisp transparent gutter around the diagonal mute slash so it remains legible on any taskbar.
                double x0 = 2.0 * scale;
                double y0 = 16.0 * scale;
                double x1 = 16.0 * scale;
                double y1 = 2.0 * scale;
                double dx = x1 - x0;
                double dy = y1 - y0;
                double lenSq = dx * dx + dy * dy;
                double gutterHalf = (3.5 * scale) * 0.5;
                double strokeHalf = (1.5 * scale) * 0.5;

                for (int y = 0; y < size; y++)
                {
                    double py = y + 0.5;
                    for (int x = 0; x < size; x++)
                    {
                        double px = x + 0.5;
                        double t = Math.Clamp(((px - x0) * dx + (py - y0) * dy) / lenSq, 0.0, 1.0);
                        double cx = x0 + t * dx;
                        double cy = y0 + t * dy;
                        double dist = Math.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy));
                        int idx = (y * size + x) * 4;

                        if (dist <= gutterHalf + 0.75)
                        {
                            double clearCoverage = Math.Clamp(gutterHalf + 0.5 - dist, 0.0, 1.0);
                            double keep = 1.0 - clearCoverage;
                            pixels[idx + 0] = (byte)Math.Round(pixels[idx + 0] * keep);
                            pixels[idx + 1] = (byte)Math.Round(pixels[idx + 1] * keep);
                            pixels[idx + 2] = (byte)Math.Round(pixels[idx + 2] * keep);
                            pixels[idx + 3] = (byte)Math.Round(pixels[idx + 3] * keep);
                        }

                        if (dist <= strokeHalf + 0.75)
                        {
                            double slashA = Math.Clamp(strokeHalf + 0.5 - dist, 0.0, 1.0);
                            double dstA = pixels[idx + 3] / 255.0;
                            double outA = slashA + dstA * (1.0 - slashA);
                            pixels[idx + 0] = (byte)Math.Clamp(Math.Round(inkB * slashA + pixels[idx + 0] * (1.0 - slashA)), 0, 255);
                            pixels[idx + 1] = (byte)Math.Clamp(Math.Round(inkG * slashA + pixels[idx + 1] * (1.0 - slashA)), 0, 255);
                            pixels[idx + 2] = (byte)Math.Clamp(Math.Round(inkR * slashA + pixels[idx + 2] * (1.0 - slashA)), 0, 255);
                            pixels[idx + 3] = (byte)Math.Clamp(Math.Round(outA * 255.0), 0, 255);
                        }
                    }
                }
            }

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
