using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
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
    private double _center;
    private bool _panelClosed;

    public HudWindow() : this(null) { }

    internal HudWindow(AssistantPane? assistant)
    {
        var work = SystemParameters.WorkArea;
        _center = work.Left + work.Width / 2;
        InitializeComponent();
        Top = work.Top + 6;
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
        Assistant.StopButton.IsEnabledChanged += (_, _) => UpdateActions();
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

        // Only mount full Desktop Agent Host, Global Hotkeys, and System Tray for normal production startup
        // (isolated test harnesses inject a custom AssistantPane).
        if (assistant == null)
        {
            _agentHost = new DesktopAgentHost(Dispatcher);
            _agentHost.SnapshotChanged += OnAgentSnapshotChanged;
            _agentHost.LiveMessageChanged += message => Dispatcher.InvokeAsync(() => ShowMessage(message));
            _agentHost.AnswerStyleChanged += style => Dispatcher.InvokeAsync(() => ApplyAnswerStyle(style));
            SourceInitialized += OnHudSourceInitialized;
        }
        else
        {
            AgentModeMenuItem.IsChecked = false;
            AgentModeMenuItem.IsEnabled = false;
        }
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
            if (!IsVisible) Show();
            Activate();
            SetEditor(true);
        });
        _tray.DesktopAgentModeToggled += enabled => Dispatcher.InvokeAsync(() => SetAgentMode(enabled));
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
            bool voiceOrBusy = _agentBusy || snapshot.VoiceActive;
            StopButton.Visibility = voiceOrBusy || Assistant.StopButton.IsEnabled
                ? Visibility.Visible : Visibility.Collapsed;
            if (snapshot.VoiceActive)
            {
                VoiceBar.Visibility = Visibility.Visible;
                VoiceBadge.Text = snapshot.StatusText;
                WindowPermission.Visibility = Visibility.Collapsed;
            }
            else if (!Assistant.VoiceActive)
            {
                VoiceBar.Visibility = Visibility.Collapsed;
                WindowPermission.Visibility = Visibility.Visible;
            }

            if (_agentBusy && !string.IsNullOrWhiteSpace(snapshot.StatusText) && string.IsNullOrWhiteSpace(snapshot.LiveSayText))
                ShowMessage(snapshot.StatusText);

            _tray?.UpdateTooltip($"Skydive · {snapshot.StatusText}");
            UpdateActions();
        });
    }

    private void ApplyAnswerStyle(StyleAnswerAction style)
    {
        if (style.Reset)
        {
            Reply.Foreground = new SolidColorBrush(Color.FromRgb(0x1D, 0x36, 0x56));
            Reply.FontSize = 14;
            Reply.FontWeight = FontWeights.Normal;
            return;
        }
        if (style.Size is > 8 and <= 48)
            Reply.FontSize = style.Size.Value;
        else if (style.Scale is > 0.5 and <= 3.0)
            Reply.FontSize = Math.Clamp(14 * style.Scale.Value, 10, 40);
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

    private void SetEditor(bool open)
    {
        if (open) _agentHost?.RememberExternalForeground();
        Editor.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ComposeButton.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        UpdateActions();
        if (!open) return;
        Draft.Focus();
        Draft.CaretIndex = Draft.Text.Length;
    }

    private void UpdateActions()
    {
        bool busy = Assistant.StopButton.IsEnabled || _agentBusy;
        More.IsEnabled = !busy;
        SendButton.Visibility = !busy && Editor.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(Draft.Text)
            ? Visibility.Visible : Visibility.Collapsed;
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

    private void SetAgentMode(bool enabled)
    {
        if (_agentHost == null) return;
        _agentHost.DesktopAgentMode = enabled;
        AgentModeMenuItem.IsChecked = enabled;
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
