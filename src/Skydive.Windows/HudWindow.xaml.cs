using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Skydive.Core;

namespace Skydive.Windows;

public partial class HudWindow : Window
{
    internal MainWindow Panel { get; }
    private AssistantPane Assistant => Panel.Assistant;
    private readonly DesktopAgentHost? _agentHost;
    private GlobalHotKeyManager? _hotKeys;
    private TrayController? _tray;
    private bool _agentBusy;
    private bool _agentVoiceActive;
    private double _center;
    private bool _panelClosed;
    private Point _orbDownPos;
    private bool _orbDragged;

    private static readonly SolidColorBrush IdleBorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xE8, 0xFF, 0xFF, 0xFF)));
    private static readonly SolidColorBrush FocusBorderBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)));

    public HudWindow() : this(null) { }

    internal HudWindow(AssistantPane? assistant)
    {
        var work = SystemParameters.WorkArea;
        _center = work.Left + work.Width / 2;
        InitializeComponent();
        Top = work.Top + 8;
        Panel = assistant == null ? new MainWindow() : new MainWindow(assistant);
        // Keep the existing display/suspend hooks active even before the tools are first shown.
        new WindowInteropHelper(Panel).EnsureHandle();
        Panel.ReturnButton.Visibility = Visibility.Visible;
        Panel.ReturnButton.Click += ReturnToHud;
        Panel.Closed += PanelClosed;
        Assistant.HudMessage += ShowMessage;
        Draft.DataContext = Assistant.Question;
        Draft.SetBinding(TextBox.TextProperty, new Binding("Text")
        {
            Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        Mic.DataContext = Assistant.VoiceButton;
        VoiceBar.DataContext = Assistant.VoiceStrip;
        VoiceBadge.DataContext = Assistant.VoiceState;
        WindowPermission.DataContext = Assistant.Permissions;
        StopButton.DataContext = Assistant.StopButton;
        Assistant.StopButton.IsEnabledChanged += (_, _) => SyncHudMode();
        DependencyPropertyDescriptor.FromProperty(VisibilityProperty, typeof(UIElement))
            ?.AddValueChanged(Assistant.VoiceStrip, (_, _) => SyncHudMode());
        Draft.TextChanged += (_, _) => UpdateActions();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                Assistant.StopVoice();
                if (_agentHost is { VoiceActive: true })
                    _ = _agentHost.StopVoiceAsync();
            }
        };

        // Mount full Desktop Agent Host, Global Hotkeys, and System Tray for normal production startup
        // (isolated test harnesses inject a custom AssistantPane).
        if (assistant == null)
        {
            _agentHost = new DesktopAgentHost(Dispatcher);
            _agentHost.SnapshotChanged += OnAgentSnapshotChanged;
            _agentHost.LiveMessageChanged += message => Dispatcher.InvokeAsync(() => ShowMessage(message));
            _agentHost.AnswerStyleChanged += style => Dispatcher.InvokeAsync(() => ApplyAnswerStyle(style));
            _agentHost.AudioLevelChanged += (rms, peak) => Dispatcher.InvokeAsync(() => UpdateAudioReactivity(rms, peak));
            SourceInitialized += OnHudSourceInitialized;
        }
        else
        {
            AgentModeMenuItem.IsChecked = false;
            AgentModeMenuItem.IsEnabled = false;
        }
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    private bool UseDesktopAgent => _agentHost != null && _agentHost.DesktopAgentMode;

    private void OnHudSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
            ScreenCaptureService.ExcludeWindowFromCapture(hwnd);

        if (_agentHost == null) return;

        _hotKeys = new GlobalHotKeyManager();
        _hotKeys.VoiceHotKeyPressed += () => Dispatcher.InvokeAsync(async () => await HandleSpeakAsync());
        _hotKeys.ComposeHotKeyPressed += () => Dispatcher.InvokeAsync(() =>
        {
            _agentHost.RememberExternalForeground();
            if (_agentHost.DesktopAgentMode) _agentHost.PreWarmOnUserIntent(includeScreen: false);
            if (!IsVisible) Show();
            Activate();
            SetEditor(true);
        });
        _hotKeys.EmergencyStopPressed += () => Dispatcher.InvokeAsync(async () => await HandleStopAsync());
        var report = _hotKeys.Register(this);

        _tray = new TrayController(this, desktopAgentModeEnabled: _agentHost.DesktopAgentMode);
        _tray.UpdateHotKeyLabels(report.VoiceToggle.ActiveCombo, report.TextCompose.ActiveCombo);
        _tray.ToggleHudRequested += () => Dispatcher.InvokeAsync(() =>
        {
            if (IsVisible) Hide();
            else { Show(); Activate(); }
        });
        _tray.VoiceToggleRequested += () => Dispatcher.InvokeAsync(async () => await HandleSpeakAsync());
        _tray.QuickComposeRequested += () => Dispatcher.InvokeAsync(() =>
        {
            _agentHost.RememberExternalForeground();
            if (_agentHost.DesktopAgentMode) _agentHost.PreWarmOnUserIntent(includeScreen: false);
            if (!IsVisible) Show();
            Activate();
            SetEditor(true);
        });
        _tray.DesktopAgentModeToggled += enabled => Dispatcher.InvokeAsync(() => SetAgentMode(enabled));
        _tray.CursorSpeedSelected += preset => Dispatcher.InvokeAsync(() => _agentHost.CursorSpeed = preset);
        _tray.EmergencyStopRequested += () => Dispatcher.InvokeAsync(async () => await HandleStopAsync());
        _tray.ClearOverlaysRequested += () => Dispatcher.InvokeAsync(() => _ = _agentHost.ClearOverlaysAsync());
        _tray.OpenLogsRequested += () => Dispatcher.InvokeAsync(() => _agentHost.OpenLogsAndReplayFolder());
        _tray.OpenFullPanelRequested += () => Dispatcher.InvokeAsync(() => OpenPanel());
        _tray.ExitRequested += () => Dispatcher.InvokeAsync(Close);
    }

    private void OnAgentSnapshotChanged(AgentHudSnapshot snapshot)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _agentBusy = snapshot.State is AgentSessionState.Thinking or AgentSessionState.Executing or AgentSessionState.Observing;
            _agentVoiceActive = snapshot.VoiceActive;

            string compactLabel = snapshot.State switch
            {
                AgentSessionState.Thinking => "Thinking…",
                AgentSessionState.Executing => "Working…",
                AgentSessionState.Observing => "Observing…",
                _ when snapshot.VoiceActive => "Listening",
                _ => snapshot.StatusText
            };

            AgentPillStatus.Text = compactLabel;
            AgentPillStatus.ToolTip = snapshot.StatusText;
            DraftPlaceholder.Text = snapshot.VoiceActive ? "Talk or type" : "Control computer";

            if (!_agentVoiceActive && !_agentBusy)
                UpdateAudioReactivity(0, 0);

            _tray?.UpdateTooltip($"Skydive · {snapshot.StatusText}");
            SyncHudMode();
        });
    }

    private void UpdateAudioReactivity(double rms, double peak)
    {
        if (ActiveOrbHost.Visibility != Visibility.Visible) return;
        double level = Math.Clamp(Math.Max(rms * 3.8, peak * 1.4), 0.0, 1.0);
        double haloScale = 1.0 + level * 0.12;
        double orbScale = 1.0 + level * 0.045;
        OrbHaloScale.ScaleX = OrbHaloScale.ScaleY = haloScale;
        OrbImageScale.ScaleX = OrbImageScale.ScaleY = orbScale;
        OrbHalo.Opacity = 0.55 + level * 0.45;
        Dot1Scale.ScaleY = 1.0 + level * 0.9;
        Dot2Scale.ScaleY = 1.0 + level * 1.5;
        Dot3Scale.ScaleY = 1.0 + level * 1.0;
    }

    /// <summary>
    /// Synchronizes the 4-state macOS Skydive HUD visual mode:
    /// State A: Idle Compact Capsule ("Control computer" + Mic)
    /// State B: Focused Composing Capsule (2pt Blue Focus Ring + Draft + Send)
    /// State C/D: 68px Translucent Cloud Orb + Overlapping Dark Frosted Status/Stop Micro-Pill
    /// </summary>
    private void SyncHudMode()
    {
        bool legacyVoice = Assistant.VoiceActive || Assistant.VoiceStrip.Visibility == Visibility.Visible;
        bool legacyBusy = Assistant.StopButton.IsEnabled;
        bool editing = Editor.Visibility == Visibility.Visible;
        bool activeOrb = !editing && (_agentVoiceActive || _agentBusy || legacyVoice || legacyBusy);

        ActiveOrbHost.Visibility = activeOrb ? Visibility.Visible : Visibility.Collapsed;
        Bar.Visibility = activeOrb ? Visibility.Collapsed : Visibility.Visible;

        if (activeOrb)
        {
            bool useAgentPill = (_agentVoiceActive || _agentBusy) && !legacyVoice;
            AgentPillStatus.Visibility = useAgentPill ? Visibility.Visible : Visibility.Collapsed;
            WindowPermission.Visibility = legacyVoice ? Visibility.Visible : Visibility.Collapsed;
            StopButton.Visibility = Visibility.Visible;
        }
        else
        {
            AgentPillStatus.Visibility = Visibility.Collapsed;
            Bar.BorderBrush = editing ? FocusBorderBrush : IdleBorderBrush;
            Bar.BorderThickness = editing ? new Thickness(2.0) : new Thickness(1.2);
            Bar.Effect = (Effect)FindResource(editing ? "FocusGlow" : "GlassShadow");
        }

        UpdateActions();
    }

    private void ApplyAnswerStyle(StyleAnswerAction style)
    {
        if (style.Reset)
        {
            Reply.Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A));
            Reply.FontSize = 13.5;
            Reply.FontWeight = FontWeights.Normal;
            return;
        }
        if (style.Size is > 8 and <= 48)
            Reply.FontSize = style.Size.Value;
        else if (style.Scale is > 0.5 and <= 3.0)
            Reply.FontSize = Math.Clamp(13.5 * style.Scale.Value, 10, 40);
        if (style.Bold is { } bold)
            Reply.FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal;
        if (!string.IsNullOrWhiteSpace(style.Color))
        {
            try
            {
                if (ColorConverter.ConvertFromString(style.Color) is Color parsed)
                    Reply.Foreground = new SolidColorBrush(parsed);
            }
            catch { }
        }
    }

    private void PlaceHud(object sender, SizeChangedEventArgs e)
    {
        var work = SystemParameters.WorkArea;
        Left = Math.Clamp(_center - e.NewSize.Width / 2, work.Left, Math.Max(work.Left, work.Right - e.NewSize.Width));
    }

    private void DragOrb(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        DragMove();
        _center = Left + ActualWidth / 2;
    }

    private void OrbMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        _orbDownPos = PointToScreen(e.GetPosition(this));
        _orbDragged = false;
        DragMove();
        var after = PointToScreen(Mouse.GetPosition(this));
        if (Math.Abs(after.X - _orbDownPos.X) > 4 || Math.Abs(after.Y - _orbDownPos.Y) > 4)
            _orbDragged = true;
        _center = Left + ActualWidth / 2;
        if (!_orbDragged)
            SetEditor(true);
    }

    private void OrbMouseUp(object sender, MouseButtonEventArgs e) => _orbDragged = false;

    private void SetEditor(bool open)
    {
        if (open) _agentHost?.RememberExternalForeground();
        Editor.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ComposeButton.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        SyncHudMode();
        if (!open) return;
        Draft.Focus();
        Draft.CaretIndex = Draft.Text.Length;
    }

    private void UpdateActions()
    {
        bool busy = Assistant.StopButton.IsEnabled || _agentBusy;
        bool hasDraft = !string.IsNullOrWhiteSpace(Draft.Text);
        More.IsEnabled = !busy;
        SendButton.Visibility = !busy && Editor.Visibility == Visibility.Visible && hasDraft
            ? Visibility.Visible : Visibility.Collapsed;
        Mic.Visibility = Editor.Visibility == Visibility.Visible && hasDraft
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowMessage(string text)
    {
        if (!IsVisible) return;
        Reply.Text = text;
        Card.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Reply.ScrollToEnd();
    }

    private void Compose(object sender, RoutedEventArgs e) => SetEditor(true);

    private async void Speak(object sender, RoutedEventArgs e) => await HandleSpeakAsync();

    private async Task HandleSpeakAsync()
    {
        if (UseDesktopAgent)
        {
            if (!_agentHost!.VoiceActive) SetEditor(false);
            try
            {
                await _agentHost.ToggleVoiceAsync();
            }
            catch (Exception error)
            {
                ShowMessage(error is AssistantException ? error.Message : $"无法启动语音：{error.Message}");
            }
            return;
        }

        if (!Assistant.VoiceActive) SetEditor(false);
        await Assistant.ToggleVoiceAsync();
    }

    private async void VoiceWindow(object sender, RoutedEventArgs e) =>
        await Assistant.ChooseVoiceWindowAsync(this);

    private async void Send(object sender, RoutedEventArgs e) => await SubmitAsync();

    internal async Task SubmitAsync()
    {
        if (Assistant.StopButton.IsEnabled || _agentBusy || string.IsNullOrWhiteSpace(Draft.Text)) return;

        if (UseDesktopAgent)
        {
            string prompt = Draft.Text.Trim();
            Draft.Clear();
            SetEditor(false);
            ShowMessage("正在观察屏幕并规划操作…");
            try
            {
                var report = await _agentHost!.SubmitTextAsync(prompt);
                if (!string.IsNullOrWhiteSpace(report.FinalSay))
                    ShowMessage(report.FinalSay);
                else if (report.StopReason is { } reason && reason.StartsWith("error:", StringComparison.Ordinal))
                    ShowMessage($"执行失败：{reason[6..]}");
                else if (report.Interrupted)
                    ShowMessage("已停止当前任务。");
            }
            catch (OperationCanceledException)
            {
                ShowMessage("已停止当前任务。");
            }
            catch (Exception error)
            {
                ShowMessage(error is AssistantException ? error.Message : $"执行失败：{error.Message}");
            }
            return;
        }

        await Assistant.SendAsync();
        if (IsVisible && Draft.IsEnabled && Editor.IsVisible) Draft.Focus();
    }

    private async void Stop(object sender, RoutedEventArgs e) => await HandleStopAsync();

    private async Task HandleStopAsync()
    {
        if (_agentHost != null && (_agentBusy || _agentHost.VoiceActive))
            await _agentHost.EmergencyStopAsync();
        if (Assistant.StopButton.IsEnabled || Assistant.VoiceActive)
            Assistant.StopCurrent();
        SyncHudMode();
    }

    private async void Collapse(object sender, RoutedEventArgs e)
    {
        if (Assistant.StopButton.IsEnabled || _agentBusy || _agentHost is { VoiceActive: true })
            await HandleStopAsync();
        ShowMessage("");
        SetEditor(false);
    }

    private async void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Collapse(sender, e);
        }
        else if (e.Key == Key.Enter && Draft.IsKeyboardFocused &&
                 Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Control)
        {
            e.Handled = true;
            await SubmitAsync();
        }
    }

    private void ShowMenu(object sender, RoutedEventArgs e)
    {
        More.ContextMenu.PlacementTarget = More;
        More.ContextMenu.IsOpen = true;
    }

    private void ToggleAgentMode(object sender, RoutedEventArgs e) =>
        SetAgentMode(AgentModeMenuItem.IsChecked);

    private void ToggleAgentModeFromContext(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item)
            SetAgentMode(item.IsChecked);
    }

    private void SetAgentMode(bool enabled)
    {
        if (_agentHost == null) return;
        _agentHost.DesktopAgentMode = enabled;
        AgentModeMenuItem.IsChecked = enabled;
        if (Resources["HudContextMenu"] is ContextMenu ctx && ctx.Items[0] is MenuItem ctxItem)
            ctxItem.IsChecked = enabled;
        if (_tray != null) _tray.DesktopAgentModeEnabled = enabled;
    }

    private void ClearOverlays(object sender, RoutedEventArgs e) => _ = _agentHost?.ClearOverlaysAsync();

    private void OpenLogs(object sender, RoutedEventArgs e) => _agentHost?.OpenLogsAndReplayFolder();

    private void ShowPanel(object sender, RoutedEventArgs e) => OpenPanel();
    private void Attach(object sender, RoutedEventArgs e) => OpenPanel(attach: true);
    private void Locate(object sender, RoutedEventArgs e) => OpenPanel(locate: true);

    private void Reset(object sender, RoutedEventArgs e)
    {
        _agentHost?.ResetConversation();
        Assistant.ResetConversation();
    }

    private void Exit(object sender, RoutedEventArgs e) => Close();

    internal void OpenPanel(bool locate = false, bool attach = false)
    {
        if (Assistant.StopButton.IsEnabled || _agentBusy) return;
        ShowMessage("");
        Hide();
        Panel.Pages.SelectedIndex = locate ? 1 : 0;
        Assistant.AttachmentPicker.IsExpanded = attach;
        Panel.Show();
        Panel.Activate();
    }

    private void ReturnToHud(object sender, RoutedEventArgs e)
    {
        Panel.HideTools();
        Show();
        SetEditor(Draft.Text.Length > 0);
    }

    private void PanelClosed(object? sender, EventArgs e)
    {
        _panelClosed = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        SourceInitialized -= OnHudSourceInitialized;
        _tray?.Dispose();
        _tray = null;
        _hotKeys?.Dispose();
        _hotKeys = null;
        _agentHost?.Dispose();
        Assistant.StopVoice();
        Panel.Closed -= PanelClosed;
        Assistant.HudMessage -= ShowMessage;
        if (!_panelClosed) Panel.Close();
        base.OnClosed(e);
    }
}
