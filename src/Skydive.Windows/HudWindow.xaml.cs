using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Skydive.Core;

namespace Skydive.Windows;

public enum SkydiveHudMode
{
    IdleCapsule,
    Composing,
    ListeningOrb,
    WorkingOrb
}

public partial class HudWindow : Window
{
    internal MainWindow Panel { get; }
    private AssistantPane Assistant => Panel.Assistant;
    private readonly DesktopAgentHost? _agentHost;
    private GlobalHotKeyManager? _hotKeys;
    private TrayController? _tray;
    private TranscriptFeedbackWindow? _transcriptFeedbackWindow;
    private ComposerFlightController? _flightController;
    private QAAudioFixtureBridge? _qaBridge;
    private bool _isAwaitingRevealFlight;
    private TranscriptHudSnapshot _latestTranscriptFeedback;
    private bool _isLayoutTransitioning;
    private readonly SkydiveAudioLevelEma _audioEma = new(alpha: 0.25);
    private readonly AudioMeterModel _audioMeter = new();
    private readonly BlossomStatusPillModel _statusPillModel = new();
    private bool _agentBusy;
    private bool _agentVoiceActive;
    private bool _agentVoiceMuted;
    private bool _agentVoiceDormant;
    private bool _signInInProgress;
    private bool _orbHovered;
    private bool _orbWorkingVisual;
    private bool _isImeComposing;
    private string _voiceHotkeyLabel = "Ctrl+Alt+Space";
    private SkydiveOrbRenderCadence _currentOrbCadence = SkydiveOrbRenderCadence.Paused;
    private readonly DoubleEscapeDetector _doubleEscapeDetector = new();
    private double _center;
    private double _anchorTop;
    private ulong _layoutTransitionGeneration;
    private bool _panelClosed;
    private Point _orbDownPos;
    private double _orbDragStartLeft;
    private double _orbDragStartTop;
    private double _orbDragStartPhysLeft;
    private double _orbDragStartPhysTop;
    private int _orbDragStartPhysWidth;
    private int _orbDragStartPhysHeight;
    private bool _orbHasPhysStartRect;
    private Point _orbLastScreenPos;
    private long _orbLastMoveTicks;
    private double _orbLastVelDipX;
    private double _orbLastVelDipY;
    private bool _isOrbPointerCaptured;
    private bool _orbDragged;
    private bool _isCapsulePointerCaptured;
    private bool _capsuleDragged;
    private Point _capsuleDownPos;
    private double _capsuleDragStartLeft;
    private double _capsuleDragStartTop;
    private double _capsuleDragStartPhysLeft;
    private double _capsuleDragStartPhysTop;
    private int _capsuleDragStartPhysWidth;
    private int _capsuleDragStartPhysHeight;
    private bool _capsuleHasPhysStartRect;
    private nint _hwnd;
    private PermissionGuideWindow? _permissionGuideWindow;
    private bool _pendingOnboardingRecovery;

    private static readonly SolidColorBrush IdleBorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xE8, 0xFF, 0xFF, 0xFF)));
    private static readonly SolidColorBrush FocusBorderBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)));

    public HudWindow() : this(null) { }

    internal HudWindow(AssistantPane? assistant)
    {
        var work = SystemParameters.WorkArea;
        _center = work.Left + work.Width / 2;
        InitializeComponent();
        _anchorTop = work.Top + 8;
        Top = _anchorTop;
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
        Draft.TextChanged += (_, _) =>
        {
            UpdateGrowingComposerLayout();
            UpdateActions();
            SyncTextComposingState();
        };
        // PR #57 CJK IME guard + PR #190 editor focus protection: track active IME composition & Draft focus.
        TextCompositionManager.AddPreviewTextInputStartHandler(Draft, (_, _) => { _isImeComposing = true; SyncTextComposingState(); });
        TextCompositionManager.AddPreviewTextInputUpdateHandler(Draft, (_, e) => { _isImeComposing = !string.IsNullOrEmpty(e.TextComposition?.CompositionText); SyncTextComposingState(); });
        TextCompositionManager.AddPreviewTextInputHandler(Draft, (_, _) => { _isImeComposing = false; SyncTextComposingState(); });
        Draft.GotKeyboardFocus += (_, _) => SyncTextComposingState();
        Draft.LostKeyboardFocus += (_, _) => { _isImeComposing = false; SyncTextComposingState(); TryFlushDeferredOnboardingRecovery(); };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                _agentHost?.CancelAccessCheck();
                Assistant.StopVoice();
                if (_agentHost is { VoiceActive: true })
                    _ = _agentHost.StopVoiceAsync(clearDesktopAnnotations: false);
            }
        };

        // Mount full Desktop Agent Host, Global Hotkeys, and System Tray for normal production startup
        // (isolated test harnesses inject a custom AssistantPane).
        if (assistant == null)
        {
            var qaConfig = QAAudioFixtureConfiguration.Resolve();
            _agentHost = new DesktopAgentHost(Dispatcher, qaConfig: qaConfig);
            Assistant.RequiresPushToTalk = _agentHost.PushToTalkEnabled;
            IsVisibleChanged += (_, _) =>
            {
                if (!IsVisible)
                    _agentHost.CancelAccessCheck();
            };
            _agentHost.ComposerBoundsProvider = GetPhysicalBounds;
            _agentHost.SnapshotChanged += OnAgentSnapshotChanged;
            _agentHost.TranscriptFeedbackChanged += feedback => Dispatcher.InvokeAsync(() => ApplyTranscriptFeedback(feedback));
            _agentHost.LiveMessageChanged += message => Dispatcher.InvokeAsync(() => ShowAgentMessage(message, isError: false));
            _agentHost.ErrorMessageChanged += message => Dispatcher.InvokeAsync(() => ShowAgentMessage(message, isError: true));
            _agentHost.AnswerStyleChanged += style => Dispatcher.InvokeAsync(() => ApplyAnswerStyle(style));
            _agentHost.AudioLevelChanged += (rms, peak) => Dispatcher.InvokeAsync(() => UpdateAudioReactivity(rms, peak));
            _agentHost.VoiceDormancyChanged += dormant => Dispatcher.InvokeAsync(() => SetVoiceDormant(dormant));
            SourceInitialized += OnHudSourceInitialized;

            if (qaConfig is not null)
            {
                _qaBridge = new QAAudioFixtureBridge(qaConfig, new HudQARpcHostAdapter(this, _agentHost, qaConfig));
                _qaBridge.Start();
            }
        }
        else
        {
            SyncContextMenuChecks(agentMode: false, voiceCues: SkydiveEnvConfig.ResolveVoiceCueSoundsEnabled());
        }
        if (assistant == null && _agentHost != null)
            SyncContextMenuChecks(agentMode: _agentHost.DesktopAgentMode, voiceCues: _agentHost.VoiceCueSoundsEnabled);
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
        // Hook Win32 WM_IME_STARTCOMPOSITION / WM_IME_ENDCOMPOSITION so CJK IME cancel (Esc/Backspace)
        // reliably resets _isImeComposing even when WPF never fires PreviewTextInput (Claude P1).
        if (HwndSource.FromHwnd(hwnd) is { } hwndSource)
            hwndSource.AddHook(HudWndProc);
        bool overlayCapturable = _agentHost?.OverlayCapturable ?? ScreenCaptureService.DefaultOverlayCapturable;
        if (hwnd != 0)
            ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, overlayCapturable);

        if (_agentHost == null) return;

        ComponentDispatcher.ThreadFilterMessage += ObserveOwnInput;
        _hotKeys = new GlobalHotKeyManager();
        _hotKeys.VoiceHotKeyPressed += () =>
        {
            bool pushToTalk = _agentHost.PushToTalkEnabled;
            if (pushToTalk)
            {
                bool injected = PhysicalMouseTakeoverTracker.IsSkydiveTaggedExtraInfo(unchecked((ulong)GetMessageExtraInfo())) ||
                    (GetCurrentInputMessageSource(out var source) && source.Origin == 2); // IMO_INJECTED
                if (!UseDesktopAgent || !_agentHost.ArmPushToTalk(injected))
                    return;
            }
            _ = Dispatcher.InvokeAsync(async () => await HandleSpeakAsync(startOnly: pushToTalk));
        };
        _hotKeys.ComposeHotKeyPressed += () => Dispatcher.InvokeAsync(() =>
        {
            _agentHost.RememberExternalForeground();
            if (_agentHost.DesktopAgentMode) _agentHost.PreWarmOnUserIntent(includeScreen: false);
            CancelFlightAndShowImmediate();
            Activate();
            SetEditor(true);
        });
        _hotKeys.EmergencyStopPressed += () => Dispatcher.InvokeAsync(async () => await HandleStopAsync());
        var report = _hotKeys.Register(this);
        _agentHost.SetRegisteredHotKeys(report);

        _tray = new TrayController(
            this,
            desktopAgentModeEnabled: _agentHost.DesktopAgentMode,
            overlayCapturable: _agentHost.OverlayCapturable,
            clickEffectStyle: _agentHost.ClickEffectStyle,
            voiceCueSoundsEnabled: _agentHost.VoiceCueSoundsEnabled,
            voiceInteractionMode: _agentHost.VoiceInteractionMode);
        _tray.ActiveCallSuggestionProvider = () => _agentHost.DetectActiveCallSuggestion();
        _voiceHotkeyLabel = string.IsNullOrWhiteSpace(report.VoiceToggle.ActiveCombo)
            ? "Ctrl+Alt+Space"
            : report.VoiceToggle.ActiveCombo;
        _tray.UpdateHotKeyLabels(report.VoiceToggle.ActiveCombo, report.TextCompose.ActiveCombo, _agentHost.PushToTalkEnabled);
        if (_agentHost.PushToTalkEnabled)
            Mic.ToolTip = "开启语音识别，按住 Ctrl+Alt+Space 开口发指令。松开不关闭麦克风，仍可喊停。";
        _agentHost.VoiceInteractionModeChanged += mode => Dispatcher.InvokeAsync(() =>
        {
            bool ptt = mode == VoiceInteractionMode.PushToTalk;
            bool admissionActive = _agentHost.SpeakerAdmissionMode == SpeakerAdmissionRuntimeMode.Active;
            Assistant.RequiresPushToTalk = ptt;
            _tray?.SetVoiceInteractionMode(mode);
            _tray?.UpdateHotKeyLabels(report.VoiceToggle.ActiveCombo, report.TextCompose.ActiveCombo, ptt);
            Mic.ToolTip = ptt
                ? $"开启语音识别，按住 {_voiceHotkeyLabel} 开口发指令。松开不关闭麦克风，仍可喊停。"
                : mode == VoiceInteractionMode.MeetingAssist
                    ? (admissionActive
                        ? "会议助手模式：仅响应唤醒词（Skydive/帮我）或明确桌面指令。"
                        : "会议助手（观察模式）：当前仅记录遥测，未启用准入拦截。")
                    : $"开启或关闭语音监听（{_voiceHotkeyLabel}）。";
        });
        _tray.ToggleHudRequested += () => Dispatcher.InvokeAsync(ToggleHudWithFlight);
        _tray.VoiceToggleRequested += () => Dispatcher.InvokeAsync(async () => await HandleSpeakAsync());
        _tray.VoiceMuteToggled += muted => Dispatcher.InvokeAsync(() => SetVoiceMuted(muted));
        _tray.VoiceInteractionModeSelected += mode => Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                bool switched = await _agentHost.SetVoiceInteractionModeAsync(mode);
                if (!switched)
                    _tray?.SetVoiceInteractionMode(_agentHost.VoiceInteractionMode);
            }
            catch (Exception ex)
            {
                _agentHost.ReportUiError($"切换语音模式失败：{ex.Message}");
                _tray?.SetVoiceInteractionMode(_agentHost.VoiceInteractionMode);
            }
        });
        _tray.ClearSpeakerProfilesRequested += () => Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                await _agentHost.ClearSpeakerProfilesAsync();
            }
            catch (Exception ex)
            {
                _agentHost.ReportUiError($"清除本机声纹失败：{ex.Message}");
            }
        });
        _tray.QuickComposeRequested += () => Dispatcher.InvokeAsync(() =>
        {
            _agentHost.RememberExternalForeground();
            if (_agentHost.DesktopAgentMode) _agentHost.PreWarmOnUserIntent(includeScreen: false);
            CancelFlightAndShowImmediate();
            Activate();
            SetEditor(true);
        });
        _tray.DesktopAgentModeToggled += enabled => Dispatcher.InvokeAsync(() => SetAgentMode(enabled));
        _tray.OverlayCapturableToggled += enabled => Dispatcher.InvokeAsync(() => ApplyCaptureAffinity(enabled));
        _tray.VoiceCueSoundsToggled += enabled => Dispatcher.InvokeAsync(() =>
        {
            _agentHost.VoiceCueSoundsEnabled = enabled;
            SyncContextMenuChecks(agentMode: _agentHost.DesktopAgentMode, voiceCues: enabled);
        });
        _tray.CursorSpeedSelected += preset => Dispatcher.InvokeAsync(() => _agentHost.CursorSpeed = preset);
        _tray.ClickEffectStyleSelected += style => Dispatcher.InvokeAsync(() => _agentHost.SetClickEffectStyle(style, persist: true));
        _tray.PreviewClickEffectRequested += () => Dispatcher.InvokeAsync(() => _agentHost.PreviewClickEffect());
        _tray.DisplaySelectionChanged += hMonitor => Dispatcher.InvokeAsync(() => _agentHost.TargetMonitorHandle = hMonitor);
        _tray.EmergencyStopRequested += () => Dispatcher.InvokeAsync(async () => await HandleStopAsync());
        _tray.ClearOverlaysRequested += () => Dispatcher.InvokeAsync(() => _ = _agentHost.ClearOverlaysAsync());
        _tray.OpenPermissionGuideRequested += () => Dispatcher.InvokeAsync(() => ShowPermissionGuideWindow(activate: true));
        _tray.ResetPermissionOnboardingRequested += () => Dispatcher.InvokeAsync(ResetPermissionOnboardingOnUi);
        _tray.OpenMemoryNotesRequested += () => Dispatcher.InvokeAsync(() => _agentHost.OpenMemoryNotesWindow());
        _tray.OpenLogsRequested += () => Dispatcher.InvokeAsync(() => _agentHost.OpenLogsAndReplayFolder());
        _tray.SignInRequested += () => Dispatcher.InvokeAsync(async () => await HandleTraySignInAsync());
        _tray.OpenFullPanelRequested += () => Dispatcher.InvokeAsync(() => OpenPanel());
        _tray.ExitRequested += () => Dispatcher.InvokeAsync(Close);

        _agentHost.Onboarding.RecoveryRequested += OnOnboardingRecoveryRequested;
        _agentHost.IdleRecoveryCheckRequested += OnHostIdleRecoveryCheckRequested;
        if (_agentHost.Onboarding.Snapshot.ShouldPresentOnStartup && !_agentHost.IsAccessCheckOrRecoveryBlocked)
        {
            // P1 #7: Automatic startup presentation re-verifies idle + non-editing state and NEVER steals focus!
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (_agentHost is { IsAccessCheckOrRecoveryBlocked: false } &&
                    !_isImeComposing &&
                    !Draft.IsKeyboardFocusWithin &&
                    _agentHost.Onboarding.Snapshot.ShouldPresentOnStartup)
                {
                    ShowPermissionGuideWindow(activate: false);
                }
            }, DispatcherPriority.Background);
        }
    }

    private void OnHostIdleRecoveryCheckRequested()
    {
        if (Dispatcher.HasShutdownStarted)
            return;
        _ = Dispatcher.InvokeAsync(TryFlushDeferredOnboardingRecovery);
    }

    private void TryFlushDeferredOnboardingRecovery()
    {
        if (!_pendingOnboardingRecovery ||
            _agentHost is not { IsAccessCheckOrRecoveryBlocked: false } ||
            _isImeComposing ||
            Draft.IsKeyboardFocusWithin)
        {
            return;
        }
        if (_agentHost.Onboarding.Snapshot.Step == OnboardingStep.Recovery)
        {
            _pendingOnboardingRecovery = false;
            ShowPermissionGuideWindow(activate: false);
        }
        else
        {
            _pendingOnboardingRecovery = false;
        }
    }

    private void SyncTextComposingState()
    {
        bool composing = _isImeComposing ||
                         Draft.IsKeyboardFocusWithin ||
                         (Editor.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(Draft.Text));
        _agentHost?.SetTextComposing(composing);
    }

    private void OnOnboardingRecoveryRequested(OnboardingSnapshot snapshot)
    {
        if (Dispatcher.HasShutdownStarted)
            return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_agentHost is null || snapshot.Step != OnboardingStep.Recovery)
                return;
            // Codex P1 #5/#7: NEVER steal foreground focus while a turn, voice lifecycle, or HUD editor composing is active; defer until idle!
            if (_agentHost.IsAccessCheckOrRecoveryBlocked || _isImeComposing || Draft.IsKeyboardFocusWithin)
            {
                _pendingOnboardingRecovery = true;
                return;
            }
            _pendingOnboardingRecovery = false;
            ShowPermissionGuideWindow(activate: false);
        });
    }

    private void ShowPermissionGuideWindow(bool activate)
    {
        if (_agentHost is null || Dispatcher.HasShutdownStarted)
            return;
        if (_permissionGuideWindow is null)
        {
            _permissionGuideWindow = new PermissionGuideWindow(_agentHost, OpenPrivacySettingsAsync);
            _permissionGuideWindow.Closed += (_, _) => _permissionGuideWindow = null;
        }
        _permissionGuideWindow.Present(activate);
    }

    private void ResetPermissionOnboardingOnUi()
    {
        if (_agentHost is null)
            return;
        _pendingOnboardingRecovery = false;
        _ = _agentHost.Onboarding.ResetOnboarding();
        ShowPermissionGuideWindow(activate: true);
    }

    private void OpenPermissionGuideFromContext(object sender, RoutedEventArgs e) =>
        ShowPermissionGuideWindow(activate: true);

    private void ResetPermissionOnboardingFromContext(object sender, RoutedEventArgs e) =>
        ResetPermissionOnboardingOnUi();

    private void ObserveOwnInput(ref MSG message, ref bool handled) =>
        _agentHost?.OwnInput?.ObserveMessage(message, message.hwnd == _hwnd && Draft.IsKeyboardFocusWithin);

    private void SignInFromContext(object sender, RoutedEventArgs e) =>
        _ = HandleTraySignInAsync();

    private void ToggleVoiceMuteFromContext(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item)
            SetVoiceMuted(item.IsChecked);
    }

    private void SetVoiceMuted(bool muted)
    {
        if (_agentHost == null || !_agentHost.VoiceActive)
            return;
        _agentHost.VoiceMuted = muted;
        _agentVoiceMuted = muted;
        SyncHudMode();
    }

    private async Task HandleTraySignInAsync()
    {
        if (_signInInProgress)
            return;
        _signInInProgress = true;
        try
        {
            _agentHost?.CancelPrewarmForSignIn();
            ShowAgentMessage("请在弹出的浏览器中登录微软工作账号…", isError: true);
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await AzureCliSignIn.LoginAsync(cts.Token);
            if (_agentHost is { VoiceActive: true })
            {
                try
                {
                    await _agentHost.RefreshVoiceAfterSignInAsync();
                }
                catch (Exception ex)
                {
                    ShowAgentMessage($"微软账号已登录，但重连语音失败：{ex.Message}", isError: true);
                    return;
                }
            }
            ShowAgentMessage("微软账号已登录，可以开始语音或文本对话。", isError: true);
        }
        catch (OperationCanceledException)
        {
            ShowAgentMessage("登录已超时或取消。", isError: true);
        }
        catch (Exception ex)
        {
            ShowAgentMessage($"登录失败：{ex.Message}", isError: true);
        }
        finally
        {
            _signInInProgress = false;
        }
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
            _transcriptFeedbackWindow?.ApplyCaptureAffinity(capturable);
            _flightController?.ApplyCaptureAffinity(capturable);
            if (_tray != null)
                _tray.OverlayCapturable = capturable;
        }

        if (Dispatcher.CheckAccess())
            ApplyOnUi();
        else if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            Dispatcher.Invoke(ApplyOnUi);
    }

    private long _lastAppliedSnapshotSequence;

    private void OnAgentSnapshotChanged(AgentHudSnapshot snapshot) =>
        Dispatcher.InvokeAsync(() => ApplyAgentSnapshot(snapshot));

    internal void ApplyAgentSnapshot(AgentHudSnapshot snapshot)
    {
        // PR #129 R6 P1 #6: Reject stale out-of-order snapshots so an older Interrupted notification can never
        // overwrite a newer Thinking/Executing HUD state or hide the Stop button!
        if (snapshot.SnapshotSequence > 0)
        {
            if (snapshot.SnapshotSequence < _lastAppliedSnapshotSequence)
                return;
            _lastAppliedSnapshotSequence = snapshot.SnapshotSequence;
        }

        bool wasBusy = _agentBusy;
        _agentBusy = snapshot.State is AgentSessionState.Thinking or AgentSessionState.Executing or AgentSessionState.Observing;
        _agentVoiceActive = snapshot.VoiceActive;

        TryFlushDeferredOnboardingRecovery();

        // PR #59 + #65 + #127: Status Pill shows ONLY concise command labels while executing,
        // and clears stale command titles immediately when entering Thinking/Observing (continuation or recheck)
        // so BlossomStatusPillPresentation resolves cleanly to canonical "Working" with TaskTitle == "".
        if (_agentBusy)
        {
            if (snapshot.State == AgentSessionState.Executing)
            {
                if (!wasBusy)
                    _statusPillModel.BeginResponseTurn();
                _statusPillModel.SetTaskTitle(FormatConciseWorkingLabel(snapshot.StatusText));
            }
            else if (snapshot.State == AgentSessionState.Thinking &&
                     snapshot.StatusText.StartsWith("模型限流", StringComparison.Ordinal))
            {
                if (!wasBusy)
                    _statusPillModel.BeginResponseTurn();
                _statusPillModel.SetTaskTitle(snapshot.StatusText);
            }
            else
            {
                _statusPillModel.BeginResponseTurn();
            }
        }
        else
        {
            _statusPillModel.ClearTaskTitle();
        }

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
    }

    private static string FormatConciseWorkingLabel(string? statusText)
    {
        if (string.IsNullOrWhiteSpace(statusText))
            return "Working";
        string trimmed = statusText.Trim();
        if (trimmed == "Paused · Waiting for you")
            return "You're in control";
        if (trimmed.StartsWith("Running ", StringComparison.OrdinalIgnoreCase))
        {
            string tool = trimmed["Running ".Length..].TrimEnd('.', '…', ' ');
            return tool.ToLowerInvariant() switch
            {
                "move" => "Moving pointer",
                "click" => "Clicking",
                "scroll" => "Scrolling",
                "text" => "Typing",
                "press" => "Pressing key",
                "hotkey" => "Pressing hotkey",
                "hold" => "Holding input",
                "release" => "Releasing input",
                "see_screen" or "zoom" or "recall_screen" or "inspect" => "Inspecting screen",
                "draw_shape" or "label" or "platter" or "canvas" or "highlight" or "show_card" or "eraser" => "Annotating",
                "clear" or "clear_annotations" or "clear_shapes" => "Clearing annotations",
                _ => "Working"
            };
        }
        return BlossomStatusPillModel.FormatTaskTitle(trimmed);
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

    internal SkydiveOrbRenderCadence CurrentOrbCadence => _currentOrbCadence;
    internal bool IsOrbAnimationTimerRunning => BlossomSurface.IsRenderingHookedForTesting;
    internal double CurrentOrbSmoothedAudioForTesting => _audioEma.Smoothed;
    internal BlossomSurfaceControl BlossomSurfaceForTesting => BlossomSurface;
    internal SubmittedInkOverlay SubmittedInkOverlayForTesting => SubmittedInkLayer;
    internal BlossomStatusPillModel StatusPillModelForTesting => _statusPillModel;
    internal ComposerFlightController EnsureFlightControllerForTesting() => EnsureFlightControllerOnUi();
    internal bool IsAwaitingRevealFlightForTesting => _isAwaitingRevealFlight;
    internal void ToggleHudWithFlightForTesting() => ToggleHudWithFlight();
    internal bool IsImeComposingForTesting { get => _isImeComposing; set => _isImeComposing = value; }
    internal Rect CurrentHudBoundsForTesting => new(Left, Top, ActualWidth, ActualHeight);
    internal double AnchorCenterXForTesting => _center;
    internal double AnchorTopYForTesting => _anchorTop;
    internal SkydiveHudMode CurrentHudModeForTesting
    {
        get
        {
            if (Editor.Visibility == Visibility.Visible)
                return SkydiveHudMode.Composing;
            if (ActiveOrbHost.Visibility == Visibility.Visible)
                return _orbWorkingVisual ? SkydiveHudMode.WorkingOrb : SkydiveHudMode.ListeningOrb;
            return SkydiveHudMode.IdleCapsule;
        }
    }
    internal TranscriptFeedbackWindow EnsureTranscriptFeedbackWindowForTesting() =>
        EnsureTranscriptFeedbackWindowOnUi();
    internal bool IsTranscriptFeedbackVisibleForTesting =>
        _transcriptFeedbackWindow?.IsVisible ?? false;
    internal void ApplyTranscriptFeedbackForTesting(TranscriptHudSnapshot snapshot) =>
        ApplyTranscriptFeedback(snapshot);
    internal void SetEditorForTesting(bool open) => SetEditor(open);

    internal void ApplyAudioLevelForTesting(float rms, float peak) => UpdateAudioReactivity(rms, peak);
    internal void SetVoiceDormantForTesting(bool dormant) => SetVoiceDormant(dormant);
    internal void SetVoiceMutedForTesting(bool muted)
    {
        _agentVoiceMuted = muted;
        SyncHudMode();
    }
    internal void SetOrbHoveredForTesting(bool hovered)
    {
        _orbHovered = hovered;
        RefreshOrbCadenceAndFrame();
    }

    private void SetVoiceDormant(bool dormant)
    {
        bool effective = dormant && _agentVoiceActive;
        if (_agentVoiceDormant == effective)
            return;
        _agentVoiceDormant = effective;
        RefreshOrbCadenceAndFrame();
    }

    private void UpdateAudioReactivity(double rms, double peak)
    {
        if (ActiveOrbHost.Visibility != Visibility.Visible)
        {
            _audioMeter.Reset();
            _audioEma.Reset();
            _currentOrbCadence = SkydiveOrbRenderCadence.Paused;
            BlossomSurface.ResetToRest();
            return;
        }

        // Deadband & peak-only suppression via AudioMeterModel (PR #26 + #58):
        // unchanged RMS or sub-0.005 room silence emits zero redundant visual invalidations.
        if (!_audioMeter.Update((float)rms, (float)peak))
            return;

        RefreshOrbCadenceAndFrame();
    }

    private void RefreshOrbCadenceAndFrame()
    {
        if (ActiveOrbHost.Visibility != Visibility.Visible)
        {
            _currentOrbCadence = SkydiveOrbRenderCadence.Paused;
            _audioEma.Reset(0.0);
            BlossomSurface.ResetToRest();
            return;
        }

        bool isMuted = !_orbWorkingVisual && _agentVoiceMuted;
        bool isDormant = !_orbWorkingVisual && _agentVoiceDormant;
        BlossomSurface.SetHovered(_orbHovered);
        BlossomSurface.UpdateMode(
            isVoiceActive: !_orbWorkingVisual,
            isWorking: _orbWorkingVisual,
            isMuted: isMuted,
            isDormant: isDormant,
            snapMood: isMuted || isDormant);
        BlossomSurface.UpdateAudioLevel(_audioMeter.AudioRms);

        BlossomFrameCadence blossomCadence = BlossomSurface.CurrentCadence;
        _currentOrbCadence = blossomCadence switch
        {
            BlossomFrameCadence.Paused => SkydiveOrbRenderCadence.Paused,
            BlossomFrameCadence.Tail => SkydiveOrbRenderCadence.FromFps(SkydiveOrbRenderCadence.QuietBreathingFps),
            _ => SkydiveOrbRenderCadence.FromFps(SkydiveOrbRenderCadence.ActiveFps)
        };

        double level = SkydiveOrbRenderCadence.ResolveSmoothedAudioLevel(
            _audioEma,
            _audioMeter.AudioRms,
            reactsToAudioLevel: !_orbWorkingVisual && !isMuted && !isDormant,
            cadence: _currentOrbCadence);

        if (_currentOrbCadence.IsPaused || _orbWorkingVisual)
        {
            Dot1Scale.ScaleY = Dot2Scale.ScaleY = Dot3Scale.ScaleY = 1.0;
        }
        else
        {
            Dot1Scale.ScaleY = 1.0 + level * 0.9;
            Dot2Scale.ScaleY = 1.0 + level * 1.5;
            Dot3Scale.ScaleY = 1.0 + level * 1.0;
        }
    }

    /// <summary>
    /// Synchronizes the Hybrid Liquid Glass Capsule + Native WPF 6-Petal Blossom HUD (PR #58/#59/#65):
    /// - Idle / Composing: Liquid Glass growing capsule at 0fps (no animation timers).
    /// - Listening / Muted: 6-petal Blossom surface in luminous cyan / calm slate + minimalist Status/Stop pill.
    /// - Working: 6-petal Blossom surface in iridescent violet-blue + concise command label + Stop pill.
    /// </summary>
    private void SyncHudMode()
    {
        bool legacyVoice = Assistant.VoiceActive || Assistant.VoiceStrip.Visibility == Visibility.Visible;
        bool legacyBusy = Assistant.StopButton.IsEnabled;
        bool editing = Editor.Visibility == Visibility.Visible;
        bool activeOrb = !editing && (_agentVoiceActive || _agentBusy || legacyVoice || legacyBusy);
        bool isWorking = _agentBusy || legacyBusy;
        if (_agentHost is { VoiceActive: true })
            _agentVoiceMuted = _agentHost.VoiceMuted;
        else if (!_agentVoiceActive)
            _agentVoiceMuted = false;
        if (!_agentVoiceActive)
            _agentVoiceDormant = false;

        // PR #115 Round-1 P1 fix: derive tray active/muted strictly from authoritative _agentVoiceMuted & isWorking.
        bool trayMuted = _agentVoiceActive && _agentVoiceMuted && !isWorking;
        bool trayActive = isWorking || ((_agentVoiceActive || legacyVoice) && !trayMuted);
        _tray?.UpdateActivityState(isActive: trayActive, isMuted: trayMuted);
        _tray?.UpdateVoiceMuteMenuState(_agentVoiceActive && _agentHost != null, _agentVoiceMuted);
        SyncVoiceMuteContextMenu(_agentVoiceActive && _agentHost != null, _agentVoiceMuted);

        ActiveOrbHost.Visibility = activeOrb ? Visibility.Visible : Visibility.Collapsed;
        Bar.Visibility = activeOrb ? Visibility.Collapsed : Visibility.Visible;

        if (activeOrb)
        {
            bool pureDesktopAgentOrb = UseDesktopAgent && !legacyVoice && !legacyBusy;
            MicroPill.Visibility = pureDesktopAgentOrb ? Visibility.Collapsed : Visibility.Visible;
            bool useAgentPill = !pureDesktopAgentOrb && (_agentVoiceActive || _agentBusy) && !legacyVoice;
            AgentPillStatus.Visibility = useAgentPill ? Visibility.Visible : Visibility.Collapsed;
            WindowPermission.Visibility = legacyVoice ? Visibility.Visible : Visibility.Collapsed;
            StopButton.Visibility = Visibility.Visible;
            SyncBlossomOrbAndStatusPill(isWorking, isMuted: !isWorking && _agentVoiceMuted, pureDesktopAgentOrb);
            RefreshOrbCadenceAndFrame();
        }
        else
        {
            BlossomStatusPill.Visibility = Visibility.Collapsed;
            BlossomSurface.ResetToRest();
            _currentOrbCadence = SkydiveOrbRenderCadence.Paused;
            _audioMeter.Reset();
            _audioEma.Reset();
            _orbHovered = false;
            OrbHoverOverlay.BeginAnimation(OpacityProperty, null);
            OrbHoverOverlay.Opacity = 0.0;
            OrbStageScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            OrbStageScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            OrbStageScale.ScaleX = OrbStageScale.ScaleY = 1.0;
            MicroPill.Visibility = Visibility.Collapsed;
            AgentPillStatus.Visibility = Visibility.Collapsed;
            Bar.BorderBrush = editing ? FocusBorderBrush : IdleBorderBrush;
            Bar.BorderThickness = editing ? new Thickness(2.0) : new Thickness(1.2);
            Bar.Effect = (Effect)FindResource(editing ? "FocusGlow" : "GlassShadow");
        }

        UpdateActions();
        ReconcileHudLayoutSynchronously();
    }

    private void SyncBlossomOrbAndStatusPill(bool isWorking, bool isMuted, bool pureDesktopAgentOrb)
    {
        _orbWorkingVisual = isWorking;
        MutedBadge.Visibility = (!isWorking && isMuted) ? Visibility.Visible : Visibility.Collapsed;
        OrbStage.ToolTip = isWorking
            ? "点击中断当前任务 (双击 Esc) · 拖拽移动"
            : (isMuted ? "语音已静音 · 点击停止语音 · 拖拽移动" : "点击停止语音 · 拖拽移动 · 右键菜单");

        bool hasError = Card.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(Reply.Text);
        var hudMode = isWorking ? BlossomHudSurfaceMode.WorkingBlossom : BlossomHudSurfaceMode.ListeningBlossom;
        var presentation = BlossomStatusPillPresentation.Resolve(
            hudMode: hudMode,
            isMuted: isMuted,
            taskTitle: _statusPillModel.TaskTitle,
            hasError: hasError,
            hotkeyLabel: _voiceHotkeyLabel);

        bool showBlossomPill = pureDesktopAgentOrb && presentation.IsVisible;
        BlossomStatusPill.Visibility = showBlossomPill ? Visibility.Visible : Visibility.Collapsed;
        if (showBlossomPill)
        {
            bool ptt = _agentHost?.PushToTalkEnabled == true;
            BlossomPillLabel.Text = ptt && !isWorking && !isMuted ? "识别中 · 按住说话" : presentation.Label;
            if (ptt && !isWorking && !isMuted)
                OrbStage.ToolTip = $"按住 {_voiceHotkeyLabel} 开口发指令。松开后仍在识别，点击关闭麦克风。";
            BlossomUnmuteButton.Visibility = presentation.ShowsUnmuteButton ? Visibility.Visible : Visibility.Collapsed;
            if (!string.IsNullOrEmpty(presentation.UnmuteHelpText))
                BlossomUnmuteButton.ToolTip = presentation.UnmuteHelpText;
            BlossomStopButton.Visibility = presentation.ShowsStopButton ? Visibility.Visible : Visibility.Collapsed;
            BlossomStopButton.ToolTip = ptt && !isWorking ? "停止语音识别" : presentation.StopHelpText;
        }
    }

    private void UnmuteFromBlossomPill(object sender, RoutedEventArgs e)
    {
        if (_agentHost != null)
            _agentHost.VoiceMuted = false;
        _agentVoiceMuted = false;
        SyncHudMode();
    }

    private void UpdateGrowingComposerLayout()
    {
        string text = Draft.Text ?? string.Empty;
        bool isEmpty = text.Length == 0;
        double dpiScale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (!double.IsFinite(dpiScale) || dpiScale <= 0)
            dpiScale = 1.0;

        var typeface = new Typeface(Draft.FontFamily, Draft.FontStyle, Draft.FontWeight, Draft.FontStretch);
        double fontSize = Draft.FontSize > 0 ? Draft.FontSize : 13.5;

        double longestUnwrappedWidth = 0.0;
        double lineHeight = Math.Ceiling(fontSize * 1.38);
        int lineCount = 1;

        if (!isEmpty)
        {
            string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            foreach (string rawLine in normalized.Split('\n'))
            {
                var lineFt = new FormattedText(
                    rawLine.Length == 0 ? " " : rawLine,
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    fontSize,
                    Brushes.Black,
                    dpiScale);
                if (lineFt.WidthIncludingTrailingWhitespace > longestUnwrappedWidth)
                    longestUnwrappedWidth = lineFt.WidthIncludingTrailingWhitespace;
                if (lineFt.Height > lineHeight)
                    lineHeight = lineFt.Height;
            }

            double probeEditorWidth = Math.Clamp(
                longestUnwrappedWidth + GrowingComposerPolicy.DefaultCaretBreathingMarginDip,
                240.0,
                316.0);
            var wrappedFt = new FormattedText(
                normalized.EndsWith('\n') ? normalized + " " : normalized,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                fontSize,
                Brushes.Black,
                dpiScale)
            {
                MaxTextWidth = probeEditorWidth
            };
            lineCount = Math.Max(1, (int)Math.Ceiling(wrappedFt.Height / Math.Max(12.0, lineHeight)));
        }

        // Exact 1:1 macOS GrowingComposerMetrics chrome budget (68 DIP = 18 left + 8 gap + 30 right button + 8 right + 4 border).
        const double chromeInsetDip = GrowingComposerPolicy.DefaultChromeHorizontalInsetDip;
        var layout = GrowingComposerPolicy.ComputeLayoutFromMeasurements(
            isEmpty: isEmpty,
            longestUnwrappedLineWidthDip: longestUnwrappedWidth,
            measuredLineCount: lineCount,
            lineHeightDip: lineHeight,
            chromeHorizontalInsetDip: chromeInsetDip);

        // Map outer capsule width (308..384 DIP) cleanly to inner Editor width (240..316 DIP).
        double innerEditorWidth = Math.Clamp(layout.WidthDip - chromeInsetDip, 240.0, 316.0);
        if (Math.Abs(Editor.Width - innerEditorWidth) > 0.5)
            Editor.Width = innerEditorWidth;
        Draft.MaxHeight = Math.Max(40.0, layout.VisibleLineCount * layout.LineHeightDip + 12.0);
        Draft.VerticalScrollBarVisibility = layout.IsScrollable ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
        Bar.CornerRadius = new CornerRadius(layout.IsMultiline ? 18.0 : 22.0);
    }

    /// <summary>
    /// Synchronously resolves WPF layout &amp; top-center bounds whenever HUD mode changes
    /// (aligned with macOS PR #44 ComposerPanelController synchronous expansion on `.workingOrb -> .idleCapsule`),
    /// eliminating transient narrow orb clipping while keeping top-center anchor invariant.
    /// </summary>
    private void ReconcileHudLayoutSynchronously()
    {
        unchecked { _layoutTransitionGeneration++; }
        ulong generation = _layoutTransitionGeneration;
        _isLayoutTransitioning = true;

        if (IsVisible)
        {
            InvalidateMeasure();
            UpdateLayout();
            AlignHudAroundAnchor();
        }

        _isLayoutTransitioning = false;
        SyncTranscriptFeedbackWindow();

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_layoutTransitionGeneration != generation || !IsVisible)
                return;
            AlignHudAroundAnchor();
            SyncTranscriptFeedbackWindow();
        });
    }

    private TranscriptFeedbackWindow EnsureTranscriptFeedbackWindowOnUi()
    {
        if (_transcriptFeedbackWindow is null)
        {
            _transcriptFeedbackWindow = new TranscriptFeedbackWindow
            {
                Capturable = _agentHost?.OverlayCapturable ?? ScreenCaptureService.DefaultOverlayCapturable
            };
        }
        return _transcriptFeedbackWindow;
    }

    private void ApplyTranscriptFeedback(TranscriptHudSnapshot snapshot)
    {
        _latestTranscriptFeedback = snapshot;
        if (!_isLayoutTransitioning)
            SyncTranscriptFeedbackWindow();
    }

    private void SyncTranscriptFeedbackWindow()
    {
        if (_isLayoutTransitioning)
            return;

        SkydiveHudMode mode = CurrentHudModeForTesting;
        bool hasErrorCard = Card.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(Reply.Text);
        if (!TranscriptFeedbackWindow.ShouldShow(IsVisible, mode, _latestTranscriptFeedback, hasErrorCard))
        {
            _transcriptFeedbackWindow?.SyncState(
                IsVisible,
                mode,
                _latestTranscriptFeedback,
                hasErrorCard,
                new Rect(Left, Top, Math.Max(0, ActualWidth), Math.Max(0, ActualHeight)),
                SystemParameters.WorkArea);
            return;
        }

        double width = ActualWidth > 0 ? ActualWidth : DesiredSize.Width;
        double height = ActualHeight > 0 ? ActualHeight : DesiredSize.Height;
        EnsureTranscriptFeedbackWindowOnUi().SyncState(
            IsVisible,
            mode,
            _latestTranscriptFeedback,
            hasErrorCard,
            new Rect(Left, Top, Math.Max(0, width), Math.Max(0, height)),
            SystemParameters.WorkArea);
    }

    private void AlignHudAroundAnchor()
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (!double.IsFinite(width) || width <= 0)
            return;

        var (_, work) = ResolveCurrentMonitorBoundsInDip();
        double clampedLeft = Math.Clamp(_center - width / 2.0, work.Left, Math.Max(work.Left, work.Right - width));
        if (Math.Abs(Left - clampedLeft) > 0.25)
            Left = clampedLeft;
        if (double.IsFinite(_anchorTop))
        {
            double clampedTop = double.IsFinite(height) && height > 0
                ? Math.Clamp(_anchorTop, work.Top, Math.Max(work.Top, work.Bottom - height))
                : _anchorTop;
            if (Math.Abs(Top - clampedTop) > 0.25)
                Top = clampedTop;
        }
    }

    private void OrbMouseEnter(object sender, MouseEventArgs e)
    {
        _orbHovered = true;
        var dur = new Duration(TimeSpan.FromMilliseconds(180));
        OrbStageScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.05, dur));
        OrbStageScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.05, dur));
        OrbHoverOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, dur));
        RefreshOrbCadenceAndFrame();
    }

    private void OrbMouseLeave(object sender, MouseEventArgs e)
    {
        _orbHovered = false;
        var dur = new Duration(TimeSpan.FromMilliseconds(180));
        OrbStageScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur));
        OrbStageScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur));
        OrbHoverOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, dur));
        RefreshOrbCadenceAndFrame();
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
            // PR #93: Reject zero-alpha transparent colors for answer foreground text while honoring all 148 CSS3 names.
            if (SkydiveNamedColors.Resolve(style.Color, allowTransparent: false) is { } resolved)
                Reply.Foreground = new SolidColorBrush(Color.FromArgb(resolved.Alpha, resolved.Red, resolved.Green, resolved.Blue));
        }
    }

    private void PlaceHud(object sender, SizeChangedEventArgs e)
    {
        var (_, work) = ResolveCurrentMonitorBoundsInDip();
        Left = Math.Clamp(_center - e.NewSize.Width / 2, work.Left, Math.Max(work.Left, work.Right - e.NewSize.Width));
        if (double.IsFinite(_anchorTop))
        {
            double clampedTop = double.IsFinite(e.NewSize.Height) && e.NewSize.Height > 0
                ? Math.Clamp(_anchorTop, work.Top, Math.Max(work.Top, work.Bottom - e.NewSize.Height))
                : _anchorTop;
            if (Math.Abs(Top - clampedTop) > 0.25)
                Top = clampedTop;
        }
    }

    private void CapsuleAreaMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        _capsuleDragStartLeft = Left;
        _capsuleDragStartTop = Top;
        nint hwnd = Volatile.Read(ref _hwnd);
        if (hwnd == nint.Zero)
            hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero && GetWindowRect(hwnd, out var startRect))
        {
            _capsuleHasPhysStartRect = true;
            _capsuleDragStartPhysLeft = startRect.Left;
            _capsuleDragStartPhysTop = startRect.Top;
            _capsuleDragStartPhysWidth = Math.Max(1, startRect.Right - startRect.Left);
            _capsuleDragStartPhysHeight = Math.Max(1, startRect.Bottom - startRect.Top);
        }
        else
        {
            _capsuleHasPhysStartRect = false;
        }
        _capsuleDownPos = PointToScreen(e.GetPosition(this));
        _capsuleDragged = false;
        _isCapsulePointerCaptured = ComposeButton.CaptureMouse();
        e.Handled = true;
    }

    private void CapsuleAreaMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isCapsulePointerCaptured)
            return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _isCapsulePointerCaptured = false;
            _capsuleDragged = false;
            ComposeButton.ReleaseMouseCapture();
            return;
        }

        Point curScreen = PointToScreen(e.GetPosition(this));
        nint targetMon = MonitorFromPoint(new NativePoint { X = (int)Math.Round(curScreen.X), Y = (int)Math.Round(curScreen.Y) }, MonitorDefaultToNearest);
        var (scaleX, scaleY) = ResolveMonitorDpiScale(targetMon);
        double totalDxPhys = curScreen.X - _capsuleDownPos.X;
        double totalDyPhys = curScreen.Y - _capsuleDownPos.Y;
        double totalDxDip = totalDxPhys / scaleX;
        double totalDyDip = totalDyPhys / scaleY;

        if (!_capsuleDragged && (Math.Abs(totalDxDip) > 4.0 || Math.Abs(totalDyDip) > 4.0))
            _capsuleDragged = true;

        if (_capsuleDragged)
        {
            nint hwnd = Volatile.Read(ref _hwnd);
            if (hwnd == nint.Zero)
                hwnd = new WindowInteropHelper(this).Handle;
            var monInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (_capsuleHasPhysStartRect && hwnd != nint.Zero && targetMon != nint.Zero && GetMonitorInfoW(targetMon, ref monInfo))
            {
                int physW = GetWindowRect(hwnd, out var curRect) ? Math.Max(1, curRect.Right - curRect.Left) : _capsuleDragStartPhysWidth;
                int physH = curRect.Bottom > curRect.Top ? Math.Max(1, curRect.Bottom - curRect.Top) : _capsuleDragStartPhysHeight;
                int maxLeft = Math.Max(monInfo.Work.Left, monInfo.Work.Right - physW);
                int maxTop = Math.Max(monInfo.Work.Top, monInfo.Work.Bottom - physH);
                int clampedPhysX = (int)Math.Clamp(Math.Round(_capsuleDragStartPhysLeft + totalDxPhys), monInfo.Work.Left, maxLeft);
                int clampedPhysY = (int)Math.Clamp(Math.Round(_capsuleDragStartPhysTop + totalDyPhys), monInfo.Work.Top, maxTop);
                _ = SetWindowPos(hwnd, nint.Zero, clampedPhysX, clampedPhysY, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
            }
            else
            {
                var (_, targetWork) = ResolveCurrentMonitorBoundsInDip(curScreen);
                Left = Math.Clamp(_capsuleDragStartLeft + totalDxDip, targetWork.Left, Math.Max(targetWork.Left, targetWork.Right - ActualWidth));
                Top = Math.Clamp(_capsuleDragStartTop + totalDyDip, targetWork.Top, Math.Max(targetWork.Top, targetWork.Bottom - ActualHeight));
            }
            _center = Left + ActualWidth / 2.0;
            _anchorTop = Top;
            SyncTranscriptFeedbackWindow();
        }
    }

    private void CapsuleAreaMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isCapsulePointerCaptured)
            return;

        Point releaseScreen = PointToScreen(e.GetPosition(this));
        nint targetMon = MonitorFromPoint(new NativePoint { X = (int)Math.Round(releaseScreen.X), Y = (int)Math.Round(releaseScreen.Y) }, MonitorDefaultToNearest);
        var (scaleX, scaleY) = ResolveMonitorDpiScale(targetMon);
        bool movedPastThreshold = Math.Abs((releaseScreen.X - _capsuleDownPos.X) / scaleX) > 4.0 ||
                                  Math.Abs((releaseScreen.Y - _capsuleDownPos.Y) / scaleY) > 4.0;
        bool wasDragged = _capsuleDragged || movedPastThreshold;

        _isCapsulePointerCaptured = false;
        _capsuleDragged = false;
        ComposeButton.ReleaseMouseCapture();
        e.Handled = true;

        if (!wasDragged)
            SetEditor(true);
    }

    private void CapsuleAreaLostMouseCapture(object sender, MouseEventArgs e)
    {
        _isCapsulePointerCaptured = false;
        _capsuleDragged = false;
    }

    private ComposerFlightController EnsureFlightControllerOnUi()
    {
        if (_flightController is null)
        {
            bool capturable = _agentHost?.OverlayCapturable ?? ScreenCaptureService.DefaultOverlayCapturable;
            _flightController = new ComposerFlightController(Dispatcher, capturable);
        }
        return _flightController;
    }

    private void CancelFlightAndShowImmediate()
    {
        _isAwaitingRevealFlight = false;
        _flightController?.CancelActiveFlight(invokeCompletion: false);
        if (!IsVisible)
            Show();
    }

    private (double ScaleX, double ScaleY) ResolveMonitorDpiScale(nint hMonitor)
    {
        if (hMonitor != nint.Zero)
        {
            try
            {
                if (GetDpiForMonitor(hMonitor, MdtEffectiveDpi, out uint dpiX, out uint dpiY) == 0 && dpiX >= 48 && dpiY >= 48)
                    return (dpiX / 96.0, dpiY / 96.0);
            }
            catch
            {
                // Fall back to window DPI on environments without shcore per-monitor DPI.
            }
        }
        var dpi = VisualTreeHelper.GetDpi(this);
        return (dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0, dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0);
    }

    private (OverlayRect MonitorRect, OverlayRect WorkRect) ResolveCurrentMonitorBoundsInDip(Point? physicalPoint = null)
    {
        nint hMonitor = nint.Zero;
        if (physicalPoint is { } pt)
        {
            hMonitor = MonitorFromPoint(new NativePoint { X = (int)Math.Round(pt.X), Y = (int)Math.Round(pt.Y) }, MonitorDefaultToNearest);
        }
        else
        {
            nint hwnd = Volatile.Read(ref _hwnd);
            if (hwnd == nint.Zero)
                hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != nint.Zero)
                hMonitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        }

        if (hMonitor != nint.Zero)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfoW(hMonitor, ref info))
            {
                var (scaleX, scaleY) = ResolveMonitorDpiScale(hMonitor);
                var mon = new OverlayRect(
                    info.Monitor.Left / scaleX,
                    info.Monitor.Top / scaleY,
                    (info.Monitor.Right - info.Monitor.Left) / scaleX,
                    (info.Monitor.Bottom - info.Monitor.Top) / scaleY);
                var wrk = new OverlayRect(
                    info.Work.Left / scaleX,
                    info.Work.Top / scaleY,
                    (info.Work.Right - info.Work.Left) / scaleX,
                    (info.Work.Bottom - info.Work.Top) / scaleY);
                if (mon.IsValid && wrk.IsValid)
                    return (mon, wrk);
            }
        }

        var fallbackWork = SystemParameters.WorkArea;
        return (
            new OverlayRect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight),
            new OverlayRect(fallbackWork.Left, fallbackWork.Top, fallbackWork.Width, fallbackWork.Height));
    }

    /// <summary>
    /// Toggles HUD visibility via Top-Bar &lt;-&gt; Taskbar directional motion-blur flight (PR #61),
    /// supporting mid-flight reversal, multi-monitor Taskbar anchor resolution, and dormant reveal safety.
    /// </summary>
    private void ToggleHudWithFlight()
    {
        var (monitorRect, workRect) = ResolveCurrentMonitorBoundsInDip();

        double w = ActualWidth > 0 ? ActualWidth : (DesiredSize.Width > 0 ? DesiredSize.Width : 308.0);
        double h = ActualHeight > 0 ? ActualHeight : (DesiredSize.Height > 0 ? DesiredSize.Height : 66.0);
        double centerX = double.IsFinite(_center) ? _center : workRect.Left + workRect.Width * 0.5;
        double centerY = (double.IsFinite(_anchorTop) ? _anchorTop : workRect.Top + 8.0) + h * 0.5;
        var composerCenter = new OverlayPoint(centerX, centerY);

        bool isActiveBlossom = ActiveOrbHost.Visibility == Visibility.Visible;
        var controller = EnsureFlightControllerOnUi();

        if (IsVisible || _isAwaitingRevealFlight)
        {
            // Hide -> fly cleanly toward Taskbar edge.
            _isAwaitingRevealFlight = false;
            if (IsVisible)
                Hide();
            SyncTranscriptFeedbackWindow();
            controller.StartFlight(
                direction: ComposerFlightDirection.ToTaskbar,
                composerCenter: composerCenter,
                monitorRect: monitorRect,
                workArea: workRect,
                capsuleWidth: Math.Clamp(Bar.ActualWidth > 0 ? Bar.ActualWidth : 308.0, 220.0, 384.0),
                capsuleHeight: Math.Clamp(Bar.ActualHeight > 0 ? Bar.ActualHeight : 44.0, 40.0, 112.0),
                blossomDiameter: 68.0,
                startBlossomProgress: isActiveBlossom ? 1.0 : 0.0,
                endBlossomProgress: 1.0);
        }
        else
        {
            // Reveal -> keep main HUD hidden until landing (PR #61: zero dual rendering or invisible click interception).
            _isAwaitingRevealFlight = true;
            controller.StartFlight(
                direction: ComposerFlightDirection.FromTaskbar,
                composerCenter: composerCenter,
                monitorRect: monitorRect,
                workArea: workRect,
                capsuleWidth: Math.Clamp(Bar.ActualWidth > 0 ? Bar.ActualWidth : 308.0, 220.0, 384.0),
                capsuleHeight: Math.Clamp(Bar.ActualHeight > 0 ? Bar.ActualHeight : 44.0, 40.0, 112.0),
                blossomDiameter: 68.0,
                startBlossomProgress: 1.0,
                endBlossomProgress: isActiveBlossom ? 1.0 : 0.0,
                onComplete: () =>
                {
                    if (!_isAwaitingRevealFlight)
                        return;
                    _isAwaitingRevealFlight = false;
                    Show();
                    AlignHudAroundAnchor();
                    Activate();
                    SyncTranscriptFeedbackWindow();
                });
        }
    }

    private void OrbMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        _orbDragStartLeft = Left;
        _orbDragStartTop = Top;
        nint hwnd = Volatile.Read(ref _hwnd);
        if (hwnd == nint.Zero)
            hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero && GetWindowRect(hwnd, out var startRect))
        {
            _orbHasPhysStartRect = true;
            _orbDragStartPhysLeft = startRect.Left;
            _orbDragStartPhysTop = startRect.Top;
            _orbDragStartPhysWidth = Math.Max(1, startRect.Right - startRect.Left);
            _orbDragStartPhysHeight = Math.Max(1, startRect.Bottom - startRect.Top);
        }
        else
        {
            _orbHasPhysStartRect = false;
        }
        _orbDownPos = PointToScreen(e.GetPosition(this));
        _orbLastScreenPos = _orbDownPos;
        _orbLastMoveTicks = Stopwatch.GetTimestamp();
        _orbLastVelDipX = 0.0;
        _orbLastVelDipY = 0.0;
        _orbDragged = false;
        _isOrbPointerCaptured = OrbStage.CaptureMouse();
        e.Handled = true;
    }

    private void OrbMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isOrbPointerCaptured)
            return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            // Release capture & elastic flex cleanly if left button was released outside window (Claude P1).
            _isOrbPointerCaptured = false;
            _orbDragged = false;
            OrbStage.ReleaseMouseCapture();
            BlossomSurface.SetDragFlex(BlossomFlexState.Zero);
            return;
        }

        Point curScreen = PointToScreen(e.GetPosition(this));
        nint targetMon = MonitorFromPoint(new NativePoint { X = (int)Math.Round(curScreen.X), Y = (int)Math.Round(curScreen.Y) }, MonitorDefaultToNearest);
        var (scaleX, scaleY) = ResolveMonitorDpiScale(targetMon);

        double totalDxPhys = curScreen.X - _orbDownPos.X;
        double totalDyPhys = curScreen.Y - _orbDownPos.Y;
        double totalDxDip = totalDxPhys / scaleX;
        double totalDyDip = totalDyPhys / scaleY;
        if (!_orbDragged && (Math.Abs(totalDxDip) > 4.0 || Math.Abs(totalDyDip) > 4.0))
            _orbDragged = true;

        long nowTicks = Stopwatch.GetTimestamp();
        double dt = Math.Max(0.004, (nowTicks - _orbLastMoveTicks) / (double)Stopwatch.Frequency);
        double stepDxDip = (curScreen.X - _orbLastScreenPos.X) / scaleX;
        double stepDyDip = (curScreen.Y - _orbLastScreenPos.Y) / scaleY;
        _orbLastScreenPos = curScreen;
        _orbLastMoveTicks = nowTicks;

        double velX = stepDxDip / dt;
        double velY = stepDyDip / dt;
        _orbLastVelDipX = _orbLastVelDipX * 0.45 + velX * 0.55;
        _orbLastVelDipY = _orbLastVelDipY * 0.45 + velY * 0.55;

        if (_orbDragged)
        {
            // Codex R2 mixed-DPI fix: move strictly in physical pixels and clamp directly to the destination
            // monitor's rcWork so mixed-DPI jumps never occur and uneven/staggered screens never push Stop off-screen.
            nint hwnd = Volatile.Read(ref _hwnd);
            if (hwnd == nint.Zero)
                hwnd = new WindowInteropHelper(this).Handle;

            var monInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (_orbHasPhysStartRect && hwnd != nint.Zero && targetMon != nint.Zero && GetMonitorInfoW(targetMon, ref monInfo))
            {
                int physW = GetWindowRect(hwnd, out var curRect) ? Math.Max(1, curRect.Right - curRect.Left) : _orbDragStartPhysWidth;
                int physH = curRect.Bottom > curRect.Top ? Math.Max(1, curRect.Bottom - curRect.Top) : _orbDragStartPhysHeight;
                int maxLeft = Math.Max(monInfo.Work.Left, monInfo.Work.Right - physW);
                int maxTop = Math.Max(monInfo.Work.Top, monInfo.Work.Bottom - physH);
                int clampedPhysX = (int)Math.Clamp(Math.Round(_orbDragStartPhysLeft + totalDxPhys), monInfo.Work.Left, maxLeft);
                int clampedPhysY = (int)Math.Clamp(Math.Round(_orbDragStartPhysTop + totalDyPhys), monInfo.Work.Top, maxTop);
                _ = SetWindowPos(hwnd, nint.Zero, clampedPhysX, clampedPhysY, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
            }
            else
            {
                var (_, targetWork) = ResolveCurrentMonitorBoundsInDip(curScreen);
                double newLeft = Math.Clamp(_orbDragStartLeft + totalDxDip, targetWork.Left, Math.Max(targetWork.Left, targetWork.Right - ActualWidth));
                double newTop = Math.Clamp(_orbDragStartTop + totalDyDip, targetWork.Top, Math.Max(targetWork.Top, targetWork.Bottom - ActualHeight));
                Left = newLeft;
                Top = newTop;
            }

            _center = Left + ActualWidth / 2.0;
            _anchorTop = Top;
            SyncTranscriptFeedbackWindow();

            Point localInStage = e.GetPosition(OrbStage);
            var flex = BlossomDragFlexMapper.FromDragStep(
                localInStage.X,
                localInStage.Y,
                OrbStage.ActualWidth > 0 ? OrbStage.ActualWidth : 96.0,
                OrbStage.ActualHeight > 0 ? OrbStage.ActualHeight : 96.0,
                _orbLastVelDipX,
                _orbLastVelDipY,
                reduceMotion: BlossomSurface.EffectiveReduceMotion);
            BlossomSurface.SetDragFlex(flex);
        }
    }

    private async void OrbMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isOrbPointerCaptured)
            return;

        // Re-verify final pointer displacement on release so a fast flick skipping MouseMove never mis-triggers Stop (Codex P1).
        Point releaseScreen = PointToScreen(e.GetPosition(this));
        var dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        bool movedPastThreshold = Math.Abs((releaseScreen.X - _orbDownPos.X) / scaleX) > 4.0 ||
                                  Math.Abs((releaseScreen.Y - _orbDownPos.Y) / scaleY) > 4.0;

        bool wasDragged = _orbDragged || movedPastThreshold;
        double releaseVx = _orbLastVelDipX;
        double releaseVy = _orbLastVelDipY;
        _isOrbPointerCaptured = false;
        _orbDragged = false;
        OrbStage.ReleaseMouseCapture();

        BlossomSurface.SetDragFlex(BlossomFlexState.Zero);
        if (wasDragged)
        {
            var (impVx, impVy) = BlossomDragFlexMapper.ComputeReleaseImpulse(
                releaseVx, releaseVy, reduceMotion: BlossomSurface.EffectiveReduceMotion);
            if (Math.Abs(impVx) > 0.05 || Math.Abs(impVy) > 0.05)
                BlossomSurface.ApplyPillBounceImpulse(impVx, impVy);
        }
        else
        {
            await HandleStopAsync();
        }
    }

    private void OrbLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_isOrbPointerCaptured)
            return;
        _isOrbPointerCaptured = false;
        _orbDragged = false;
        BlossomSurface.SetDragFlex(BlossomFlexState.Zero);
    }

    private void SetEditor(bool open)
    {
        if (open) _agentHost?.RememberExternalForeground();
        Editor.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ComposeButton.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        SyncHudMode();
        SyncTextComposingState();
        if (!open) return;
        if (IsVisible && !IsActive && !TelemetryLogger.IsRunningUnderTestHarness)
            Activate();
        Draft.Focus();
        Draft.CaretIndex = Draft.Text.Length;
        SyncTextComposingState();
    }

    private void UpdateActions()
    {
        bool busy = Assistant.StopButton.IsEnabled || _agentBusy;
        bool hasDraft = !string.IsNullOrWhiteSpace(Draft.Text);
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

    internal void ShowAgentMessage(string text, bool isError = false)
    {
        if (!IsVisible) return;
        bool legacyVoice = Assistant.VoiceActive || Assistant.VoiceStrip.Visibility == Visibility.Visible;
        bool legacyBusy = Assistant.StopButton.IsEnabled;
        bool showCard = text.Length > 0 &&
            (!UseDesktopAgent || legacyVoice || legacyBusy || isError || IsAgentErrorMessage(text));
        // Strictly enforce zero voice transcripts or non-error text leaking into top HUD Card/Reply in Desktop Agent mode.
        Reply.Text = showCard ? text : string.Empty;
        Card.Visibility = showCard ? Visibility.Visible : Visibility.Collapsed;
        if (showCard)
            Reply.ScrollToEnd();
        // PR #65: keep BlossomStatusPill Stop/Unmute accessible even when an error card appears!
        if (ActiveOrbHost.Visibility == Visibility.Visible)
            SyncBlossomOrbAndStatusPill(_orbWorkingVisual, isMuted: !_orbWorkingVisual && _agentVoiceMuted, pureDesktopAgentOrb: UseDesktopAgent && !legacyVoice && !legacyBusy);
        SyncTranscriptFeedbackWindow();
    }

    internal static bool IsAgentErrorMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        return text.StartsWith("执行失败", StringComparison.Ordinal) ||
               text.StartsWith("无法启动语音", StringComparison.Ordinal) ||
               text.StartsWith("语音连接异常", StringComparison.Ordinal) ||
               text.StartsWith("检测到", StringComparison.Ordinal) ||
               text.StartsWith("麦克风设备", StringComparison.Ordinal) ||
               text.StartsWith("Error:", StringComparison.OrdinalIgnoreCase);
    }

    private void Compose(object sender, RoutedEventArgs e) => SetEditor(true);

    private async void Speak(object sender, RoutedEventArgs e) => await HandleSpeakAsync();

    private async Task HandleSpeakAsync(bool startOnly = false)
    {
        if (UseDesktopAgent)
        {
            if (!_agentHost!.VoiceActive)
            {
                CancelFlightAndShowImmediate();
                SetEditor(false);
            }
            try
            {
                if (startOnly)
                    await _agentHost.StartVoiceAsync();
                else
                    await _agentHost.ToggleVoiceAsync();
            }
            catch (Exception error)
            {
                ShowAgentMessage(error is AssistantException ? error.Message : $"无法启动语音：{error.Message}", isError: true);
            }
            return;
        }

        if (startOnly)
            return;
        if (!Assistant.VoiceActive)
        {
            CancelFlightAndShowImmediate();
            SetEditor(false);
        }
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
            if (_agentHost!.ScreenAccessDenied)
            {
                ShowMessage(LocalAccessCheck.ScreenDeniedMessage);
                return;
            }
            string prompt = Draft.Text.Trim();
            double sourceWidth = Editor.ActualWidth > 0 ? Editor.ActualWidth : Editor.Width;
            Draft.Clear();
            SetEditor(false);
            // PR #57/#59: trigger 280ms upward ink-flow dissolve (or 120ms Reduce Motion fade) on submit.
            SubmittedInkLayer.Play(SubmittedInkSnapshot.Create(prompt, sourceWidth));
            ShowAgentMessage("", isError: false);
            try
            {
                var report = await _agentHost!.SubmitTextAsync(prompt);
                if (report.StopReason is { } reason && reason.StartsWith("error:", StringComparison.Ordinal))
                    ShowAgentMessage($"执行失败：{reason[6..]}", isError: true);
                else if (!string.IsNullOrWhiteSpace(report.FinalSay))
                    ShowAgentMessage(report.FinalSay, isError: false);
                else if (report.Interrupted)
                    ShowStoppedTask();
            }
            catch (OperationCanceledException)
            {
                ShowStoppedTask();
            }
            catch (Exception error)
            {
                ShowAgentMessage(error is AssistantException ? error.Message : $"执行失败：{error.Message}", isError: true);
            }
            return;
        }

        await Assistant.SendAsync();
        if (IsVisible && Draft.IsEnabled && Editor.IsVisible) Draft.Focus();
    }

    private async void Stop(object sender, RoutedEventArgs e) => await HandleStopAsync();

    private async Task HandleStopAsync()
    {
        _agentHost?.CancelAccessCheck();
        if (_agentHost != null && (_agentBusy || _agentHost.HasActiveWorkForStop || _agentHost.VoiceActive))
            await _agentHost.EmergencyStopAsync();
        if (Assistant.StopButton.IsEnabled || Assistant.VoiceActive)
            Assistant.StopCurrent();
        SyncHudMode();
    }

    private async void Collapse(object sender, RoutedEventArgs e)
    {
        _agentHost?.CancelAccessCheck();
        if (Assistant.StopButton.IsEnabled || _agentBusy || _agentHost is { VoiceActive: true })
            await HandleStopAsync();
        ShowMessage("");
        SetEditor(false);
    }

    private async void OnKey(object sender, KeyEventArgs e)
    {
        // PR #57 CJK IME guard (Claude P1 + Codex R2): normalize Key.System via e.SystemKey so Alt+Enter works cleanly,
        // let active IME composition or Key.ImeProcessed pass through, and insert newline for Alt/Ctrl+Enter.
        Key effectiveKey = e.Key == Key.System ? e.SystemKey : e.Key;
        // PR #129 R2 P2 #5: Filter Skydive-injected synthetic Esc BEFORE the composer/editor branch so synthetic
        // Escape can never dismiss the editor or trigger Double-Escape!
        if (effectiveKey == Key.Escape &&
            unchecked((nuint)GetMessageExtraInfo()) == unchecked((nuint)PhysicalMouseTakeoverTracker.SkydiveInjectedExtraInfoTag))
        {
            _ = _doubleEscapeDetector.RecordEscapeDown(isRepeat: e.IsRepeat, isSynthetic: true, isComposing: _isImeComposing);
            return;
        }
        if (Editor.Visibility == Visibility.Visible && Draft.IsKeyboardFocused)
        {
            if (effectiveKey == Key.ImeProcessed)
                return;
            bool isReturn = effectiveKey is Key.Return or Key.Enter;
            bool isEscape = effectiveKey == Key.Escape;
            if (isReturn || isEscape)
            {
                ModifierKeys mods = Keyboard.Modifiers;
                bool hasMod = (mods & (ModifierKeys.Shift | ModifierKeys.Alt | ModifierKeys.Control)) != ModifierKeys.None;
                var action = GrowingComposerPolicy.ResolveKeyAction(isReturn, isEscape, hasMod, _isImeComposing);
                switch (action)
                {
                    case GrowingComposerKeyAction.PassThroughToIme:
                        return;
                    case GrowingComposerKeyAction.Submit:
                        e.Handled = true;
                        await SubmitAsync();
                        return;
                    case GrowingComposerKeyAction.InsertNewline:
                        if ((mods & (ModifierKeys.Alt | ModifierKeys.Control)) != ModifierKeys.None)
                        {
                            e.Handled = true;
                            int caret = Draft.CaretIndex;
                            string current = Draft.Text ?? string.Empty;
                            Draft.Text = current.Insert(caret, Environment.NewLine);
                            Draft.CaretIndex = caret + Environment.NewLine.Length;
                        }
                        return;
                    case GrowingComposerKeyAction.DismissPreservingDraft:
                        e.Handled = true;
                        _doubleEscapeDetector.SuppressEchoAndReset();
                        SetEditor(false);
                        return;
                }
            }
        }

        if (e.Key != Key.Escape)
        {
            _doubleEscapeDetector.RecordNonEscapeKeyDown();
            return;
        }

        e.Handled = true;
        if (Editor.Visibility == Visibility.Visible)
        {
            _doubleEscapeDetector.SuppressEchoAndReset();
            SetEditor(false);
            return;
        }

        bool hasEscMod = (Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Alt | ModifierKeys.Control | ModifierKeys.Windows)) != ModifierKeys.None;
        bool isSynthetic = unchecked((nuint)GetMessageExtraInfo()) == unchecked((nuint)PhysicalMouseTakeoverTracker.SkydiveInjectedExtraInfoTag);

        // PR #129 R1 P1 #3/#4 + P2 #6: Ignore synthetic injected Esc, key-repeat, and modified Esc without ever
        // falling through to Collapse()/HandleStopAsync(); on bare empty-desktop idle/listening Esc stay NoOp.
        if (isSynthetic || e.IsRepeat || hasEscMod)
        {
            _ = _doubleEscapeDetector.RecordEscapeDown(
                isRepeat: e.IsRepeat,
                hasModifiers: hasEscMod,
                isSynthetic: isSynthetic,
                isComposing: _isImeComposing);
            return;
        }

        bool hostBusy = _agentBusy || (_agentHost?.HasActiveWorkForStop ?? false);
        bool legacyAssistantBusy = Assistant.StopButton.IsEnabled;
        bool isBusyForEsc = hostBusy || legacyAssistantBusy;
        bool hasDesktopAnnotations = _agentHost?.HasDesktopAnnotations ?? false;

        if (_doubleEscapeDetector.RecordEscapeDown(
            isRepeat: false,
            hasModifiers: false,
            isSynthetic: false,
            isComposing: _isImeComposing))
        {
            // PR #129 R1 P1 #4: Route busy legacy Assistant directly without letting an idle _agentHost hijack Double-Escape!
            if (legacyAssistantBusy && !hostBusy)
            {
                Assistant.StopCurrent();
                SyncHudMode();
                return;
            }
            if (_agentHost != null)
            {
                var outcome = await _agentHost.HandleDoubleEscapeAsync(isTextComposing: false);
                if (outcome == DoubleEscapeOutcome.InterruptedActiveTurn && Assistant.StopButton.IsEnabled)
                    Assistant.StopCurrent();
                SyncHudMode();
            }
            return;
        }

        if (isBusyForEsc)
        {
            AgentPillStatus.Text = "再按一次 Esc 中断";
            BlossomPillLabel.Text = "再按一次 Esc 中断";
            return;
        }

        if (hasDesktopAnnotations)
        {
            AgentPillStatus.Text = "再按一次 Esc 清除桌面标注";
            BlossomPillLabel.Text = "再按一次 Esc 清除桌面标注";
        }
    }

    private void ToggleAgentModeFromContext(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item)
            SetAgentMode(item.IsChecked);
    }

    private void ShowStoppedTask()
    {
        bool denied = _agentHost?.ScreenAccessDenied == true;
        ShowAgentMessage(denied ? LocalAccessCheck.ScreenDeniedMessage : "已停止当前任务。", isError: denied);
    }

    private async void CheckLocalAccess(object sender, RoutedEventArgs e)
    {
        if (_agentHost is null)
            return;
        try
        {
            string? result = await _agentHost.CheckLocalAccessAsync();
            if (result is not null && IsVisible)
                ShowMessage(result);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or COMException or Win32Exception or
            UnauthorizedAccessException or NotSupportedException or OperationCanceledException)
        {
            ShowMessage($"本机检查未完成（0x{ex.HResult:X8}）。请检查显示器和输入设备后重试。");
        }
    }

    private async void OpenScreenSettings(object sender, RoutedEventArgs e) =>
        await OpenPrivacySettingsAsync("ms-settings:privacy-graphicscaptureprogrammatic");

    private async void OpenMicrophoneSettings(object sender, RoutedEventArgs e) =>
        await OpenPrivacySettingsAsync("ms-settings:privacy-microphone");

    private async Task OpenPrivacySettingsAsync(string uri)
    {
        if (_agentHost is { IsAccessCheckOrRecoveryBlocked: true })
        {
            ShowMessage("请先结束当前任务和语音，再打开 Windows 隐私设置。");
            return;
        }
        _agentHost?.CancelAccessCheck();
        try
        {
            if (await global::Windows.System.Launcher.LaunchUriAsync(new Uri(uri)))
                return;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowMessage($"无法打开 Windows 隐私设置（0x{ex.HResult:X8}）。请在“设置 → 隐私和安全性”中查看。");
            return;
        }
        ShowMessage("无法打开 Windows 隐私设置，请在“设置 → 隐私和安全性”中查看。");
    }

    private void ToggleVoiceCuesFromContext(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && _agentHost != null)
        {
            _agentHost.VoiceCueSoundsEnabled = item.IsChecked;
            if (_tray != null)
                _tray.VoiceCueSoundsEnabled = item.IsChecked;
        }
    }

    private void SyncContextMenuChecks(bool agentMode, bool voiceCues)
    {
        if (Resources["HudContextMenu"] is not ContextMenu ctx)
            return;
        foreach (var ctxItem in ctx.Items.OfType<MenuItem>())
        {
            if (ctxItem.Name == "CtxAgentMode")
            {
                ctxItem.IsChecked = agentMode;
                ctxItem.IsEnabled = _agentHost != null;
            }
            else if (ctxItem.Name == "CtxVoiceCues")
            {
                ctxItem.IsChecked = voiceCues;
                ctxItem.IsEnabled = _agentHost != null;
            }
            else if (ctxItem.Name == "CtxAccess")
                ctxItem.IsEnabled = _agentHost is { QaAudioSource: null };
        }
    }

    private void SyncVoiceMuteContextMenu(bool voiceActive, bool isMuted)
    {
        if (Resources["HudContextMenu"] is not ContextMenu ctx)
            return;
        foreach (var ctxItem in ctx.Items.OfType<MenuItem>())
        {
            if (ctxItem.Name == "CtxMuteVoice")
            {
                ctxItem.IsEnabled = voiceActive;
                ctxItem.IsChecked = voiceActive && isMuted;
                break;
            }
        }
    }

    private void SetAgentMode(bool enabled)
    {
        if (_agentHost == null) return;
        _agentHost.DesktopAgentMode = enabled;
        SyncContextMenuChecks(agentMode: enabled, voiceCues: _agentHost.VoiceCueSoundsEnabled);
        if (_tray != null) _tray.DesktopAgentModeEnabled = enabled;
        SyncHudMode();
    }

    private void ClearOverlays(object sender, RoutedEventArgs e) => _ = _agentHost?.ClearOverlaysAsync();

    private void OpenMemoryNotes(object sender, RoutedEventArgs e) => _agentHost?.OpenMemoryNotesWindow();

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
        _isAwaitingRevealFlight = false;
        _flightController?.CancelActiveFlight(invokeCompletion: false);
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
        CancelFlightAndShowImmediate();
        SetEditor(Draft.Text.Length > 0);
    }

    private void PanelClosed(object? sender, EventArgs e)
    {
        _panelClosed = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        ComponentDispatcher.ThreadFilterMessage -= ObserveOwnInput;
        nint existingHwnd = Volatile.Read(ref _hwnd);
        if (existingHwnd != nint.Zero && HwndSource.FromHwnd(existingHwnd) is { } hwndSource)
            hwndSource.RemoveHook(HudWndProc);
        BlossomSurface.ResetToRest();
        SubmittedInkLayer.Stop();
        Volatile.Write(ref _hwnd, nint.Zero);
        SourceInitialized -= OnHudSourceInitialized;
        _transcriptFeedbackWindow?.Dispose();
        _transcriptFeedbackWindow = null;
        _flightController?.Dispose();
        _flightController = null;
        _qaBridge?.Dispose();
        _qaBridge = null;
        _tray?.Dispose();
        _tray = null;
        _hotKeys?.Dispose();
        _hotKeys = null;
        if (_agentHost is not null)
        {
            _agentHost.Onboarding.RecoveryRequested -= OnOnboardingRecoveryRequested;
            _agentHost.IdleRecoveryCheckRequested -= OnHostIdleRecoveryCheckRequested;
        }
        if (_permissionGuideWindow is not null)
        {
            try { _permissionGuideWindow.Close(); } catch { }
            _permissionGuideWindow = null;
        }
        _agentHost?.Dispose();
        Assistant.StopVoice();
        Panel.Closed -= PanelClosed;
        Assistant.HudMessage -= ShowMessage;
        if (!_panelClosed) Panel.Close();
        base.OnClosed(e);
    }

    internal QAUISnapshot CaptureQAUISnapshotOnUi(bool sandboxMode) => new(
        HudMode: CurrentHudModeForTesting.ToString(),
        VoiceActive: _agentHost?.VoiceActive ?? _agentVoiceActive,
        VoiceMuted: _agentHost?.VoiceMuted ?? _agentVoiceMuted,
        AgentState: (_agentHost?.CurrentAgentState ?? AgentSessionState.Idle).ToString(),
        StatusPillVisible: IsVisible && BlossomStatusPill.IsVisible,
        StatusPillLabel: BlossomPillLabel.Text ?? string.Empty,
        StopButtonVisible: IsVisible && BlossomStopButton.IsVisible,
        UnmuteButtonVisible: IsVisible && BlossomUnmuteButton.IsVisible,
        ErrorCardVisible: IsVisible && Card.IsVisible,
        ErrorText: (IsVisible && Card.IsVisible) ? (Reply.Text ?? string.Empty) : string.Empty,
        TranscriptFeedbackVisible: IsTranscriptFeedbackVisibleForTesting,
        TranscriptFeedbackText: _latestTranscriptFeedback.Text ?? string.Empty,
        EditorVisible: IsVisible && Editor.IsVisible,
        VisibleOverlaySummary: _agentHost?.VisibleOverlaySummary ?? string.Empty,
        SandboxMode: sandboxMode,
        MonoNs: QAAudioFixtureSource.MonotonicNowNs());

    private sealed class HudQARpcHostAdapter(
        HudWindow hud,
        DesktopAgentHost host,
        QAAudioFixtureConfiguration config) : IQARpcHostActions
    {
        private const long MaxFixtureWavBytes = 32L * 1024 * 1024; // 32 MB safety cap (Claude P0)

        public bool SandboxMode => config.SandboxMode;
        public string? TelemetryEventsPath => host.TelemetryEventsPath;
        public string? IsolatedVfsDirectory => host.IsolatedVfsDirectory;

        public Task StartVoiceAsync(CancellationToken ct) =>
            hud.Dispatcher.InvokeAsync(async () =>
            {
                hud.CancelFlightAndShowImmediate();
                hud.SetEditor(false);
                await host.StartVoiceAsync();
            }).Task.Unwrap();

        public Task StopVoiceAsync(CancellationToken ct) => host.StopVoiceAsync();

        public async Task<bool> ToggleMuteAsync(CancellationToken ct)
        {
            bool next = !host.VoiceMuted;
            host.VoiceMuted = next;
            await hud.Dispatcher.InvokeAsync(hud.SyncHudMode);
            return next;
        }

        // Claude P1: `interrupt` cancels ONLY active turn and preserves voice capture; `stop_all` stops both.
        public Task InterruptAsync(CancellationToken ct) => host.InterruptActiveTurnOnlyAsync("qa_interrupt");

        public Task StopAllAsync(CancellationToken ct) => host.EmergencyStopAsync("qa_stop_all");

        public Task ResetSessionAsync(CancellationToken ct)
        {
            host.ResetConversation();
            return Task.CompletedTask;
        }

        public async Task<QAUISnapshot> CaptureUISnapshotAsync(CancellationToken ct) =>
            await hud.Dispatcher.InvokeAsync(() => hud.CaptureQAUISnapshotOnUi(config.SandboxMode));

        public async Task<QAPlaybackOutcome> PlayWavAsync(string wavPath, string playbackId, CancellationToken ct)
        {
            if (host.QaAudioSource is not { } source)
                throw new InvalidOperationException("QA audio fixture source is not active.");
            if (!source.TryGetActiveCaptureGeneration(out ulong expectedCaptureGen))
                throw new InvalidOperationException("Voice capture is not active; call start_voice before play_wav.");

            string fullPath = System.IO.Path.GetFullPath(wavPath);
            if (!fullPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                throw new AssistantException("play_wav only accepts .wav fixture files.");
            var fi = new System.IO.FileInfo(fullPath);
            if (!fi.Exists || (fi.Attributes & System.IO.FileAttributes.Directory) != 0)
                throw new AssistantException($"WAV fixture file not found: {fullPath}");
            if (fi.Length <= 0 || fi.Length > MaxFixtureWavBytes)
                throw new AssistantException($"WAV fixture size ({fi.Length} bytes) exceeds 32 MB limit.");

            long reqStartNs = QAAudioFixtureSource.MonotonicNowNs();
            byte[] raw = await System.IO.File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
            var chunks = QAWavFixtureDecoder.DecodeTo24kMono40msChunks(raw);
            double timeoutSec = Math.Max(15.0, chunks.Count * 0.040 + 10.0);

            var playbackTask = source.EnqueueWavChunks(playbackId, chunks, expectedCaptureGeneration: expectedCaptureGen);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
            try
            {
                return await playbackTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Codex R2: never re-await an unbounded task on timeout; cancel & return bounded deterministic outcome!
                source.CancelPlayback(playbackId);
                if (playbackTask.IsCompletedSuccessfully)
                    return playbackTask.Result;
                long endNs = QAAudioFixtureSource.MonotonicNowNs();
                return new QAPlaybackOutcome(
                    PlaybackId: playbackId,
                    Ok: false,
                    Cancelled: true,
                    TotalFrames: chunks.Count,
                    DeliveredFrames: 0,
                    LateFrames: 0,
                    DroppedFrames: chunks.Count,
                    MediaDurationMs: chunks.Count * (double)QAWavFixtureDecoder.ChunkMs,
                    WallDurationMs: Math.Round(Math.Max(0.0, (endNs - reqStartNs) / 1_000_000.0), 2),
                    StartMonoNs: reqStartNs,
                    EndMonoNs: endNs,
                    Error: ct.IsCancellationRequested ? "cancelled" : "timeout");
            }
        }

        public bool CancelPlayback(string playbackId) =>
            host.QaAudioSource?.CancelPlayback(playbackId) ?? false;
    }

    private const int WmImeStartComposition = 0x010D;
    private const int WmImeEndComposition = 0x010E;

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetMessageExtraInfo();

    [StructLayout(LayoutKind.Sequential)]
    private struct InputMessageSource
    {
        public uint Device;
        public uint Origin;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetCurrentInputMessageSource(out InputMessageSource source);

    private nint HudWndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmImeStartComposition)
            _isImeComposing = true;
        else if (msg == WmImeEndComposition)
            _isImeComposing = false;
        return nint.Zero;
    }

    private const uint MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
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
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetWindowPos(nint hwnd, nint hwndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("shcore.dll", ExactSpelling = true)]
    private static extern int GetDpiForMonitor(nint hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect lpRect);
}
