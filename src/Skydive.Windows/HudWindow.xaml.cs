using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Lightweight exponential moving average (EMA) smoother for real-time mic RMS (aligned with macOS 1fa7bdf).
/// </summary>
public sealed class SkydiveAudioLevelEma
{
    public double Smoothed { get; private set; }
    public double Alpha { get; }

    public SkydiveAudioLevelEma(double initial = 0.0, double alpha = 0.25)
    {
        Smoothed = Math.Clamp(initial, 0.0, 1.0);
        Alpha = Math.Clamp(alpha, 0.01, 1.0);
    }

    public double Step(double rawTarget)
    {
        double clamped = Math.Clamp(double.IsFinite(rawTarget) ? rawTarget : 0.0, 0.0, 1.0);
        Smoothed += (clamped - Smoothed) * Alpha;
        if (Math.Abs(clamped - Smoothed) < 0.001)
            Smoothed = clamped;
        return Smoothed;
    }

    public void Reset(double value = 0.0) => Smoothed = Math.Clamp(value, 0.0, 1.0);
}

public partial class HudWindow : Window
{
    internal MainWindow Panel { get; }
    private AssistantPane Assistant => Panel.Assistant;
    private readonly DesktopAgentHost? _agentHost;
    private GlobalHotKeyManager? _hotKeys;
    private TrayController? _tray;
    private readonly SkydiveAudioLevelEma _audioEma = new(alpha: 0.25);
    private bool _agentBusy;
    private bool _agentVoiceActive;
    private bool _agentVoiceMuted;
    private bool _orbWorkingVisual;
    private bool _orbRotating;
    private DateTimeOffset _lastEscUtc = DateTimeOffset.MinValue;
    private double _center;
    private bool _panelClosed;
    private Point _orbDownPos;
    private bool _orbDragged;
    private nint _hwnd;

    private static readonly SolidColorBrush IdleBorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xE8, 0xFF, 0xFF, 0xFF)));
    private static readonly SolidColorBrush FocusBorderBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)));
    private static readonly Color ListeningHaloColor = Color.FromRgb(0x29, 0xC7, 0xFF);
    private static readonly Color WorkingHaloColor = Color.FromRgb(0x6B, 0x80, 0xFF);
    private static readonly Color MutedHaloColor = Color.FromRgb(0x8F, 0x99, 0xAD);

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
            _agentHost.ComposerBoundsProvider = GetPhysicalBounds;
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
        Volatile.Write(ref _hwnd, hwnd);
        bool overlayCapturable = _agentHost?.OverlayCapturable ?? ScreenCaptureService.DefaultOverlayCapturable;
        if (hwnd != 0)
            ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, overlayCapturable);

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

        _tray = new TrayController(
            this,
            desktopAgentModeEnabled: _agentHost.DesktopAgentMode,
            overlayCapturable: _agentHost.OverlayCapturable);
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
        _tray.OverlayCapturableToggled += enabled => Dispatcher.InvokeAsync(() => ApplyCaptureAffinity(enabled));
        _tray.CursorSpeedSelected += preset => Dispatcher.InvokeAsync(() => _agentHost.CursorSpeed = preset);
        _tray.DisplaySelectionChanged += hMonitor => Dispatcher.InvokeAsync(() => _agentHost.TargetMonitorHandle = hMonitor);
        _tray.EmergencyStopRequested += () => Dispatcher.InvokeAsync(async () => await HandleStopAsync());
        _tray.ClearOverlaysRequested += () => Dispatcher.InvokeAsync(() => _ = _agentHost.ClearOverlaysAsync());
        _tray.OpenLogsRequested += () => Dispatcher.InvokeAsync(() => _agentHost.OpenLogsAndReplayFolder());
        _tray.OpenFullPanelRequested += () => Dispatcher.InvokeAsync(() => OpenPanel());
        _tray.ExitRequested += () => Dispatcher.InvokeAsync(Close);
    }

    public void ApplyCaptureAffinity(bool capturable)
    {
        void ApplyOnUi()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0)
                ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, capturable);
            if (_agentHost != null)
                _agentHost.OverlayCapturable = capturable;
            if (_tray != null)
                _tray.OverlayCapturable = capturable;
        }

        if (Dispatcher.CheckAccess())
            ApplyOnUi();
        else if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            Dispatcher.Invoke(ApplyOnUi);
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

    /// <summary>
    /// Returns the live HUD window exclusion rect in physical desktop pixels (thread-safe via Win32 GetWindowRect),
    /// injected into Tier-2 TurnHeaders so drawings/labels avoid overlapping the HUD (macOS 097d991).
    /// </summary>
    public PixelRect? GetPhysicalBounds()
    {
        try
        {
            nint hwnd = Volatile.Read(ref _hwnd);
            if (hwnd != 0)
            {
                if (!IsWindowVisible(hwnd) || !GetWindowRect(hwnd, out var cachedRc))
                    return null;
                return PixelRect.TryEnclose(cachedRc.Left, cachedRc.Top, cachedRc.Right, cachedRc.Bottom, out var cachedBounds) && cachedBounds.IsValid
                    ? cachedBounds
                    : null;
            }

            hwnd = Dispatcher.CheckAccess()
                ? (IsVisible ? new WindowInteropHelper(this).Handle : 0)
                : Dispatcher.Invoke(() => IsVisible ? new WindowInteropHelper(this).Handle : 0);
            if (hwnd == 0 || !GetWindowRect(hwnd, out var rc))
                return null;
            return PixelRect.TryEnclose(rc.Left, rc.Top, rc.Right, rc.Bottom, out var bounds) && bounds.IsValid
                ? bounds
                : null;
        }
        catch
        {
            return null;
        }
    }

    private void UpdateAudioReactivity(double rms, double peak)
    {
        if (ActiveOrbHost.Visibility != Visibility.Visible)
        {
            _audioEma.Reset();
            return;
        }

        if (_orbWorkingVisual || _agentVoiceMuted)
        {
            _audioEma.Reset();
            ListeningOrbScale.ScaleX = ListeningOrbScale.ScaleY = 1.0;
            OrbRippleScale.ScaleX = OrbRippleScale.ScaleY = 1.0;
            OrbRippleRing.Opacity = 0.0;
            Dot1Scale.ScaleY = Dot2Scale.ScaleY = Dot3Scale.ScaleY = 1.0;
            return;
        }

        double raw = Math.Clamp(Math.Max(rms * 3.8, peak * 1.4), 0.0, 1.0);
        double level = _audioEma.Step(raw);
        double motionScale = 1.0 + level * 0.085;
        ListeningOrbScale.ScaleX = ListeningOrbScale.ScaleY = 1.0 + level * 0.05;
        OrbImageScale.ScaleX = OrbImageScale.ScaleY = motionScale;
        OrbHaloScale.ScaleX = OrbHaloScale.ScaleY = motionScale;
        OrbHalo.Opacity = 0.22 + level * 0.20;
        OrbRippleScale.ScaleX = OrbRippleScale.ScaleY = 1.0 + level * 0.16;
        OrbRippleRing.Opacity = 0.25 + level * 0.55;
        Dot1Scale.ScaleY = 1.0 + level * 0.9;
        Dot2Scale.ScaleY = 1.0 + level * 1.5;
        Dot3Scale.ScaleY = 1.0 + level * 1.0;
    }

    /// <summary>
    /// Synchronizes the Hybrid Liquid Glass Capsule + 2-State Scheme B1 Crystal Orb HUD (macOS 1fa7bdf):
    /// - Idle / Composing: Liquid Glass capsule at 0fps (no animation timers).
    /// - Listening / Muted: `skydive_listening.png` crystal orb + EMA RMS ripple (or muted dimmed + corner badge).
    /// - Working: `skydive_responding.png` ribbon orb crossfaded in-place (`0.30s`) with smooth `9.5s/rev` rotation.
    /// </summary>
    private void SyncHudMode()
    {
        bool legacyVoice = Assistant.VoiceActive || Assistant.VoiceStrip.Visibility == Visibility.Visible;
        bool legacyBusy = Assistant.StopButton.IsEnabled;
        bool editing = Editor.Visibility == Visibility.Visible;
        bool activeOrb = !editing && (_agentVoiceActive || _agentBusy || legacyVoice || legacyBusy);
        bool isWorking = _agentBusy || legacyBusy;
        _agentVoiceMuted = _agentHost?.VoiceMuted ?? false;

        ActiveOrbHost.Visibility = activeOrb ? Visibility.Visible : Visibility.Collapsed;
        Bar.Visibility = activeOrb ? Visibility.Collapsed : Visibility.Visible;

        if (activeOrb)
        {
            bool useAgentPill = (_agentVoiceActive || _agentBusy) && !legacyVoice;
            AgentPillStatus.Visibility = useAgentPill ? Visibility.Visible : Visibility.Collapsed;
            WindowPermission.Visibility = legacyVoice ? Visibility.Visible : Visibility.Collapsed;
            StopButton.Visibility = Visibility.Visible;
            SyncSchemeB1OrbVisual(isWorking, isMuted: !isWorking && _agentVoiceMuted);
        }
        else
        {
            StopWorkingOrbRotation();
            _audioEma.Reset();
            AgentPillStatus.Visibility = Visibility.Collapsed;
            Bar.BorderBrush = editing ? FocusBorderBrush : IdleBorderBrush;
            Bar.BorderThickness = editing ? new Thickness(2.0) : new Thickness(1.2);
            Bar.Effect = (Effect)FindResource(editing ? "FocusGlow" : "GlassShadow");
        }

        UpdateActions();
    }

    private void SyncSchemeB1OrbVisual(bool isWorking, bool isMuted)
    {
        bool stateChanged = _orbWorkingVisual != isWorking;
        _orbWorkingVisual = isWorking;

        double targetListeningOpacity = isWorking ? 0.0 : (isMuted ? 0.66 : 1.0);
        double targetWorkingOpacity = isWorking ? 1.0 : 0.0;
        var fadeDuration = new Duration(TimeSpan.FromSeconds(stateChanged ? 0.30 : 0.20));

        ListeningOrbImage.BeginAnimation(OpacityProperty, new DoubleAnimation(targetListeningOpacity, fadeDuration));
        WorkingOrbImage.BeginAnimation(OpacityProperty, new DoubleAnimation(targetWorkingOpacity, fadeDuration));

        OrbHaloInner.Color = isWorking
            ? WorkingHaloColor
            : (isMuted ? MutedHaloColor : ListeningHaloColor);
        OrbHalo.Opacity = isWorking ? 0.30 : (isMuted ? 0.12 : 0.24);
        OrbRippleRing.Opacity = (!isWorking && !isMuted) ? 0.32 : 0.0;
        MutedBadge.Visibility = (!isWorking && isMuted) ? Visibility.Visible : Visibility.Collapsed;

        OrbStage.ToolTip = isWorking
            ? "点击中断当前任务 (双击 Esc) · 拖拽移动"
            : (isMuted ? "语音已静音 · 点击停止语音 · 拖拽移动" : "点击停止语音 · 拖拽移动 · 右键菜单");

        if (isWorking)
            StartWorkingOrbRotation();
        else
            StopWorkingOrbRotation();
    }

    private void StartWorkingOrbRotation()
    {
        if (_orbRotating) return;
        _orbRotating = true;
        double startAngle = WorkingOrbRotate.Angle % 360.0;
        var spin = new DoubleAnimation(startAngle, startAngle + 360.0, new Duration(TimeSpan.FromSeconds(9.5)))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        WorkingOrbRotate.BeginAnimation(RotateTransform.AngleProperty, spin);
    }

    private void StopWorkingOrbRotation()
    {
        if (!_orbRotating) return;
        _orbRotating = false;
        double currentAngle = WorkingOrbRotate.Angle % 360.0;
        WorkingOrbRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        WorkingOrbRotate.Angle = currentAngle;
    }

    private void OrbMouseEnter(object sender, MouseEventArgs e)
    {
        var dur = new Duration(TimeSpan.FromMilliseconds(180));
        OrbStageScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.05, dur));
        OrbStageScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.05, dur));
        OrbHoverOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, dur));
    }

    private void OrbMouseLeave(object sender, MouseEventArgs e)
    {
        var dur = new Duration(TimeSpan.FromMilliseconds(180));
        OrbStageScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur));
        OrbStageScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur));
        OrbHoverOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, dur));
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

    private async void OrbMouseDown(object sender, MouseButtonEventArgs e)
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
            await HandleStopAsync();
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
            // Guard composing Esc so single Esc cleanly exits editor; require double-Esc (<=600ms) while Working (macOS 1fa7bdf).
            if (Editor.Visibility == Visibility.Visible)
            {
                SetEditor(false);
                return;
            }
            if (_agentBusy || Assistant.StopButton.IsEnabled)
            {
                var now = DateTimeOffset.UtcNow;
                if ((now - _lastEscUtc).TotalMilliseconds <= 600)
                {
                    _lastEscUtc = DateTimeOffset.MinValue;
                    await HandleStopAsync();
                }
                else
                {
                    _lastEscUtc = now;
                    AgentPillStatus.Text = "再按一次 Esc 中断";
                }
                return;
            }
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
        Volatile.Write(ref _hwnd, nint.Zero);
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

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect lpRect);
}
