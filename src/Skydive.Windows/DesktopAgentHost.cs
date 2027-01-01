using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Full macOS-parity Windows Desktop Agent runtime host.
/// Orchestrates multi-step AgentSession (TerraResponsesClient + SkydiveWire v1 + DesktopEnvironmentAdapter +
/// OverlayPresenter + TelemetryLogger/HTML Replay + ScreenHistoryArchive + VFSMemoryStore) together with
/// full-duplex barge-in cascaded voice (AudioCaptureEngine + AcousticTurnDetector + PersistentVoiceClient).
/// Lazy on construction: never touches microphone, screen, or Azure until user initiates an action.
/// </summary>
public sealed class DesktopAgentHost : IDisposable
{
    private const string SessionUnavailable = "windows_session_unavailable";
    private readonly Dispatcher _dispatcher;
    private readonly object _sync = new();
    private readonly bool _telemetryEnabled;
    private readonly AudioMeterDispatchGate _audioMeterDispatchGate = new();
    private readonly VoiceForwardingGate _voiceForwardingGate = new();
    private readonly PushToTalkShortcut _voiceShortcut = new(PhysicalMouseHookMonitor.VoiceShortcutDown);
    private readonly VoicePartialTranscriptTracker _partialTranscriptTracker = new();
    private readonly VoiceCueSoundPlayer _voiceCuePlayer = new();
    private readonly LocalAccessCheck _accessCheck = new(ScreenCaptureService.VerifyLiveAccessAsync, AudioCaptureEngine.RequireInputDevice);
    private readonly PermissionOnboardingCoordinator _onboarding;
    private readonly QAAudioFixtureConfiguration? _qaConfig;
    private readonly QAAudioFixtureSource? _qaAudioSource;
    private readonly QASandboxPolicy? _qaSandboxPolicy;
    private readonly string? _qaIsolatedVfsDir;
    private readonly string? _qaIsolatedTelemetryDir;
    private long _voiceCueGeneration;
    private int _voiceStartingCount;
    private volatile bool _isTextComposing;
    private Task? _activeEmergencyStopTask;
    private Task _stopVoiceTask = Task.CompletedTask;

    private AzureConnection? _connection;
    private TerraResponsesClient? _model;
    private ModelPrewarmCoordinator? _prewarmCoordinator;
    private DesktopEnvironmentAdapter? _desktop;
    private OverlayPresenter? _overlay;
    private TelemetryLogger? _telemetry;
    private ScreenHistoryArchive? _archive;
    private VFSMemoryStore? _memory;
    private MemoryConsolidator? _memoryConsolidator;
    private MemoryNotesWindowController? _memoryNotesController;
    private OnnxSpeakerEmbeddingBackend? _onnxSpeakerBackend;
    private AgentSession? _session;

    private volatile AudioCaptureEngine? _audioEngine;
    private PersistentVoiceClient? _voiceClient;
    private CancellationTokenSource? _voiceCts;
    private volatile NarrationCapsuleWindow? _narrationCapsule;
    private volatile bool _narrationIsStreaming;
    private string? _lastStreamingProseText;
    private string? _lastShownNarrationText;
    private byte[]? _lastNarrationBackdropRef;
    private bool _lastNarrationUsesLightPill;

    private bool _desktopAgentMode = true;
    private volatile bool _screenAccessEnabled = true;
    private bool _desktopControlEnabled = true;
    private volatile bool _overlayCapturable = ScreenCaptureService.DefaultOverlayCapturable;
    private CursorSpeedPreset _cursorSpeed = CursorSpeedPreset.Balanced;
    private ClickEffectStyle _clickEffectStyle = ClickEffectPreferencesStore.LoadSaved();
    private nint? _targetMonitorHandle;
    private Func<PixelRect?>? _composerBoundsProvider;
    private bool _voiceActive;
    private bool _voiceMuted;
    private readonly object _voiceMuteApplyGate = new();
    private readonly object _voiceModeCommitGate = new();
    private bool _disposed;

    public event Action<AgentHudSnapshot>? SnapshotChanged;
    public event Action<TranscriptHudSnapshot>? TranscriptFeedbackChanged;
    public event Action<string>? LiveMessageChanged;
    public event Action<string>? ErrorMessageChanged;
    public event Action<double, double>? AudioLevelChanged;
    public event Action<bool>? VoiceDormancyChanged;
    public event Action<StyleAnswerAction>? AnswerStyleChanged;
    /// <summary>
    /// P1 #2: Raised strictly AFTER async voice start/stop/emergency-stop barriers finish so any deferred
    /// runtime permission recovery presentation is reliably retried once truly idle!
    /// </summary>
    public event Action? IdleRecoveryCheckRequested;

    public TranscriptHudSnapshot CurrentTranscriptFeedback =>
        _session?.TranscriptFeedback.Snapshot ?? default;

    public DesktopAgentHost(
        Dispatcher? dispatcher = null,
        bool telemetryEnabled = true,
        QAAudioFixtureConfiguration? qaConfig = null,
        IOnboardingStateStore? onboardingStore = null,
        Func<bool>? hasExistingUserArtifacts = null)
    {
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _telemetryEnabled = telemetryEnabled;
        _qaConfig = qaConfig;
        bool bypassOnboarding = qaConfig is not null ||
                                HasStandaloneQaCliFlag() ||
                                SkydiveEnvConfig.ResolveSkipOnboarding() ||
                                TelemetryLogger.IsRunningUnderTestHarness;
        _onboarding = new PermissionOnboardingCoordinator(
            store: onboardingStore ?? new FileOnboardingStateStore(),
            probe: RunOnboardingAccessProbeAsync,
            cancelActiveProbe: () => _accessCheck.Invalidate(),
            bypassRequested: bypassOnboarding,
            hasExistingUserArtifacts: hasExistingUserArtifacts ?? (() => FileOnboardingStateStore.HasExistingUserArtifacts()));
        if (qaConfig is not null)
        {
            _qaAudioSource = new QAAudioFixtureSource();
            _qaSandboxPolicy = new QASandboxPolicy(qaConfig.SandboxMode);
            _qaIsolatedVfsDir = QAAudioFixtureConfiguration.MakeIsolatedVfsDirectory();
            _qaIsolatedTelemetryDir = QAAudioFixtureConfiguration.MakeIsolatedTelemetryDirectory();
            // Codex P1: eagerly initialize isolated QA VFS so even OpenMemoryNotesWindow() prior to
            // EnsureSession() can NEVER read from or mutate production user memory!
            _memory = new VFSMemoryStore(_qaIsolatedVfsDir);
        }
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    private static bool HasStandaloneQaCliFlag()
    {
        try
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 1; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--qa", StringComparison.OrdinalIgnoreCase) ||
                    args[i].StartsWith("--qa-", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    public PermissionOnboardingCoordinator Onboarding => _onboarding;

    public void SetTextComposing(bool composing) => _isTextComposing = composing;

    internal bool IsVoiceStartingOrStopping
    {
        get
        {
            Task stopTask;
            lock (_sync)
                stopTask = _stopVoiceTask;
            return Volatile.Read(ref _voiceStartingCount) > 0 || !stopTask.IsCompleted;
        }
    }

    /// <summary>
    /// True whenever an agent turn, voice session, voice start/stop transition, or pending stop work is active.
    /// Guards both local access probes and automatic recovery window presentation (zero focus-stealing).
    /// </summary>
    public bool IsAccessCheckOrRecoveryBlocked =>
        IsBusy || HasActiveWorkForStop || IsVoiceStartingOrStopping;

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (_disposed)
            return;
        if (e.Mode == PowerModes.Suspend)
        {
            _overlay?.StopFaceTracking();
            return;
        }
        if (e.Mode != PowerModes.Resume)
            return;
        if (!ActionGate.HasInteractiveDesktop())
            return;

        PersistentVoiceClient? voice = null;
        long generation = 0;
        ModelPrewarmCoordinator? prewarm;
        lock (_sync)
        {
            if (_disposed)
                return;
            prewarm = _prewarmCoordinator;
            if (_voiceActive && _voiceClient is not null)
            {
                voice = _voiceClient;
                generation = _voiceForwardingGate.CurrentGeneration;
            }
        }

        // PR #188: On system wake when desktop is unlocked, re-warm idle Responses KV/HTTP connections
        // AND wake an ALREADY-ACTIVE dormant voice socket in parallel.
        // Windows intentional privacy policy: NEVER auto-open cold ASR WebSockets or the microphone before
        // the user explicitly starts voice (zero unprompted auth popups / zero background sockets in text-only mode).
        if (prewarm is null && voice is null)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                Task httpWarm = prewarm is not null && !_disposed
                    ? prewarm.PrewarmResponsesConnectionAsync()
                    : Task.CompletedTask;
                Task voiceWake = voice is not null && !_disposed && _voiceForwardingGate.IsEnabled(generation)
                    ? voice.WakeIfDormantAsync("proactive_wake")
                    : Task.CompletedTask;
                await Task.WhenAll(httpWarm, voiceWake).ConfigureAwait(false);
            }
            catch { /* best-effort post-wake prewarm */ }
        }, CancellationToken.None);
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (_disposed)
            return;
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff
            or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
        {
            _overlay?.StopFaceTracking();
            _ = StopForUnavailableSessionAsync();
        }
        else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
            InvalidateDesktopFrames();
    }

    private void InvalidateDesktopFrames()
    {
        _accessCheck.Invalidate();
        // P1 #4: Desktop session lock/unlock/RDP reconnect invalidates prior positive WGC evidence!
        _onboarding.InvalidateScreenVerification();
        ClearDesktopFrames();
    }

    private void ClearDesktopFrames()
    {
        _desktop?.CaptureService.InvalidateDesktopFrames();
        _session?.CaptureCoordinator.Reset();
        _lastNarrationBackdropRef = null;
    }

    internal bool ScreenAccessDenied => _accessCheck.ScreenDenied;
    internal bool MicrophoneAccessDenied => _accessCheck.MicrophoneDenied;

    internal void CancelAccessCheck()
    {
        _accessCheck.Invalidate();
        _onboarding.InvalidatePendingVerification();
    }

    /// <summary>
    /// P1 #3: Unified single source of truth — both the HUD menu "本机检查" and PermissionGuideWindow route
    /// through <see cref="PermissionOnboardingCoordinator.VerifyPermissionsAsync"/> so permission state never splits!
    /// </summary>
    internal async Task<string?> CheckLocalAccessAsync()
    {
        if (_disposed || _qaConfig is not null)
            return null;
        if (IsAccessCheckOrRecoveryBlocked)
            return "请在当前任务和语音结束后再做本机检查。";
        (OnboardingSnapshot snap, bool applied) = await _onboarding
            .VerifyPermissionsDetailedAsync(_screenAccessEnabled)
            .ConfigureAwait(false);
        if (_disposed || !applied)
            return null;
        return string.IsNullOrWhiteSpace(snap.StatusMessage) ? null : snap.StatusMessage;
    }

    public Task<OnboardingSnapshot> VerifyOnboardingPermissionsAsync(CancellationToken ct = default)
    {
        if (_disposed)
            return Task.FromResult(_onboarding.Snapshot);
        return _onboarding.VerifyPermissionsAsync(_screenAccessEnabled, ct);
    }

    /// <summary>
    /// P1 #1: Safely switches to text-only mode by stopping any active/starting voice session and awaiting
    /// teardown completion BEFORE marking <c>VoiceSkippedForTextOnly = true</c>!
    /// </summary>
    public async Task<OnboardingSnapshot> SkipVoiceForTextOnlyAsync()
    {
        if (_disposed)
            return _onboarding.Snapshot;
        if (_voiceActive || IsVoiceStartingOrStopping)
        {
            await StopVoiceAsync(clearDesktopAnnotations: false, stopReason: "text_only_skip").ConfigureAwait(false);
            if (_disposed || _voiceActive || IsVoiceStartingOrStopping)
                return _onboarding.Snapshot;
        }
        return _onboarding.SkipVoiceForTextOnly();
    }

    private async Task<LocalAccessProbeResult> RunOnboardingAccessProbeAsync(bool includeScreen, CancellationToken ct)
    {
        if (_disposed || _qaConfig is not null)
        {
            return new LocalAccessProbeResult(
                LocalScreenProbeState.Unknown,
                LocalMicrophoneProbeState.Unknown,
                string.Empty,
                Superseded: true);
        }
        // P1 #5: Busy rejection returns SkippedBusy=true without touching existing Screen/Microphone denial facts!
        if (IsAccessCheckOrRecoveryBlocked)
        {
            return new LocalAccessProbeResult(
                LocalScreenProbeState.Unknown,
                LocalMicrophoneProbeState.Unknown,
                "请在当前任务和语音结束后再做本机检查。",
                SkippedBusy: true);
        }
        LocalAccessProbeResult result = await _accessCheck
            .RunStructuredAsync(includeScreen, _targetMonitorHandle, ct)
            .ConfigureAwait(false);
        if (!_disposed && ScreenAccessDenied)
            ClearDesktopFrames();
        return result;
    }

    private void OnCaptureAccessDenied()
    {
        if (_disposed)
            return;
        // Codex P0 #2: Synchronous revocation, active-work stop, and frame invalidation stay strictly PRIMARY;
        // onboarding recovery notification runs ONLY AFTER synchronous teardown is initiated!
        _accessCheck.Invalidate(denied: true);
        _ = StopForUnavailableSessionAsync();
        DispatchError(LocalAccessCheck.ScreenDeniedMessage);
        _onboarding.ReportRuntimeRevocation(OnboardingPermissionKind.Screen, LocalAccessCheck.ScreenDeniedMessage);
    }

    private void RequireDesktopAccess()
    {
        CancelAccessCheck();
        if (_screenAccessEnabled && ScreenAccessDenied)
            throw new AssistantException(LocalAccessCheck.ScreenDeniedMessage);
    }

    private async Task StopForUnavailableSessionAsync()
    {
        try
        {
            // EmergencyStop revokes forwarding and the active turn synchronously, before teardown awaits.
            Task stop = EmergencyStopAsync(SessionUnavailable);
            InvalidateDesktopFrames();
            await stop.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or OperationCanceledException)
        {
            _telemetry?.RecordEvent("voice.session_stop_failed", 0, new Dictionary<string, object?> { ["error"] = ex.GetType().Name });
        }
    }

    public QAAudioFixtureSource? QaAudioSource => _qaAudioSource;
    public QASandboxPolicy? QaSandboxPolicy => _qaSandboxPolicy;
    public string? IsolatedVfsDirectory => _qaIsolatedVfsDir;
    public string? TelemetryEventsPath => _telemetry?.EventsFilePath;
    public string VisibleOverlaySummary => _overlay?.DescribeVisibleOverlays() ?? string.Empty;
    public AgentSessionState CurrentAgentState => _session?.Snapshot.State ?? AgentSessionState.Idle;
    internal OwnWindowInput? OwnInput => _desktop?.OwnInput;
    private HotKeyRegistrationReport? _registeredHotKeys;
    private VoiceInteractionMode _voiceInteractionMode = SkydiveEnvConfig.ResolveVoiceInteractionMode();
    private VoiceInteractionMode _desiredVoiceInteractionMode = SkydiveEnvConfig.ResolveVoiceInteractionMode();
    private SpeakerProfileStore? _speakerProfileStore;
    private VoiceSpeakerAudioTap? _speakerAudioTap;
    private DualRailDiarizationClient? _dualRailClient;
    private ActiveCallHintDetector? _activeCallHintDetector;
    private long _voiceTransitionToken;
    private Task<bool>? _inFlightClearProfilesTask;

    public VoiceInteractionMode VoiceInteractionMode
    {
        get { lock (_sync) return _voiceInteractionMode; }
    }

    public SpeakerAdmissionRuntimeMode SpeakerAdmissionMode
    {
        get { lock (_sync) return _session?.SpeakerAdmissionMode ?? SkydiveEnvConfig.ResolveSpeakerAdmissionMode(); }
    }

    internal bool PushToTalkEnabled => VoiceInteractionMode == VoiceInteractionMode.PushToTalk;

    public event Action<VoiceInteractionMode>? VoiceInteractionModeChanged;

    internal void ReportUiError(string message) => DispatchError(message);

    public ActiveCallHint? DetectActiveCallSuggestion()
    {
        ActiveCallHintDetector detector = _activeCallHintDetector ??=
            new ActiveCallHintDetector(WindowsActiveCallHintSnapshotCollector.CollectLiveSnapshot);
        return detector.DetectSuggestion(VoiceInteractionMode);
    }

    /// <summary>
    /// Dynamically switches runtime <see cref="VoiceInteractionMode"/> (<c>Personal</c> / <c>MeetingAssist</c> / <c>PushToTalk</c>)
    /// with operation-token ownership fencing, hotkey/desktop validation for PTT, live mute preservation,
    /// and controlled voice restart when listening (macOS PR #139).
    /// </summary>
    public async Task<bool> SetVoiceInteractionModeAsync(VoiceInteractionMode mode)
    {
        bool needsRestart;
        long myToken;
        lock (_sync)
        {
            if (_disposed)
                return false;
            if (mode == VoiceInteractionMode.PushToTalk &&
                (!_desktopAgentMode || _registeredHotKeys?.VoiceToggle.Registered != true))
            {
                DispatchError("按住说话需要桌面 Agent 模式和 Ctrl+Alt+Space。请解除快捷键冲突并重启，或改用文字。");
                return false;
            }
            // Only no-op when BOTH committed mode and pending desired mode already match and no transition is in flight!
            // If PTT -> Personal is tearing down and user re-selects PTT, _desiredVoiceInteractionMode is Personal != PTT,
            // so this advances _voiceTransitionToken, cancels Personal, and preserves the user's final PTT choice!
            if (_voiceInteractionMode == mode && _desiredVoiceInteractionMode == mode && !_voiceRefreshPending)
                return true;

            _desiredVoiceInteractionMode = mode;
            myToken = ++_voiceTransitionToken;
            needsRestart = _voiceActive || _voiceRefreshPending;
            _voiceRefreshPending = needsRestart;
        }

        if (!needsRestart)
        {
            if (!TryCommitVoiceInteractionModeState(mode, myToken))
                return false;
            RaiseSnapshot($"语音模式已切换为：{mode.GetMenuTitle()}");
            return true;
        }

        try
        {
            long expectedStopGen = StopVoiceCore(playCue: false, clearDesktopAnnotations: false, keepRefreshPending: true);
            Task pendingStop;
            lock (_sync)
                pendingStop = _stopVoiceTask;
            try { await pendingStop.ConfigureAwait(false); } catch { }

            lock (_sync)
            {
                // If user stopped, hit emergency stop, or started a newer mode transition while tearing down,
                // abort WITHOUT overwriting the newer mode or stale mute state!
                if (_disposed || _voiceTransitionToken != myToken || _desiredVoiceInteractionMode != mode)
                    return false;
                if (mode == VoiceInteractionMode.PushToTalk &&
                    (!_desktopAgentMode || _registeredHotKeys?.VoiceToggle.Registered != true))
                {
                    _desiredVoiceInteractionMode = _voiceInteractionMode;
                    DispatchError("按住说话需要桌面 Agent 模式和 Ctrl+Alt+Space。请解除快捷键冲突并重启，或改用文字。");
                    return false;
                }
            }

            if (!TryCommitVoiceInteractionModeState(mode, myToken))
                return false;

            bool shouldRestart;
            lock (_sync)
                shouldRestart = !_disposed && !_voiceActive && _voiceRefreshPending && _voiceTransitionToken == myToken;
            if (shouldRestart)
                await StartVoiceAsync(requiredGeneration: expectedStopGen).ConfigureAwait(false);
            return true;
        }
        finally
        {
            lock (_sync)
            {
                if (_voiceTransitionToken == myToken)
                    _voiceRefreshPending = false;
            }
        }
    }

    private bool TryCommitVoiceInteractionModeState(VoiceInteractionMode mode, long expectedToken)
    {
        // Strictly serialize commit + Core/UI publication under _voiceModeCommitGate (outermost, never acquired
        // inside _sync) so an older mode-switch token can NEVER publish out-of-order after a newer token!
        lock (_voiceModeCommitGate)
        {
            AgentSession? session;
            lock (_sync)
            {
                if (_disposed || _voiceTransitionToken != expectedToken || _desiredVoiceInteractionMode != mode)
                    return false;
                _voiceInteractionMode = mode;
                if (_desktop is not null)
                    _desktop.OwnInput.TrackVoiceShortcut = mode == VoiceInteractionMode.PushToTalk;
                session = _session;
            }
            _voiceShortcut.Reset();
            session?.SetVoiceInteractionMode(mode);
            VoiceInteractionModeChanged?.Invoke(mode);
            return true;
        }
    }

    /// <summary>
    /// Unified single-flight off-UI-thread wipe of persisted local Owner voiceprints (macOS PR #139):
    /// concurrent calls await the same in-flight task (never falsely reporting busy as permission failure),
    /// launch strictly off-lock to prevent lock-order inversions with audio tap workers,
    /// and report honest status on both success and NTFS/lock failure.
    /// </summary>
    public Task<bool> ClearSpeakerProfilesAsync()
    {
        Task<bool> sharedTask;
        TaskCompletionSource<bool>? ownerTcs = null;
        lock (_sync)
        {
            if (_disposed)
                return Task.FromResult(false);
            if (_inFlightClearProfilesTask is { IsCompleted: false } existing)
            {
                sharedTask = existing;
            }
            else
            {
                ownerTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                sharedTask = ownerTcs.Task;
                _inFlightClearProfilesTask = sharedTask;
            }
        }

        if (ownerTcs is not null)
            _ = Task.Run(() => RunClearSpeakerProfilesCoreAsync(ownerTcs));

        return sharedTask;
    }

    private async Task RunClearSpeakerProfilesCoreAsync(TaskCompletionSource<bool> ownerTcs)
    {
        bool cleared = false;
        try
        {
            AgentSession? session;
            SpeakerProfileStore? store;
            lock (_sync)
            {
                session = _session;
                store = _speakerProfileStore;
            }

            if (session is not null)
            {
                cleared = await session.ClearSpeakerProfilesAsync().ConfigureAwait(false);
            }
            else
            {
                store ??= WindowsPrivateSpeakerProfileStorage.CreateStore(
                    storagePath: _qaConfig is not null
                        ? Path.Combine(Path.GetTempPath(), $"skydive-qa-speaker-{Guid.NewGuid():N}.json")
                        : null,
                    configuration: SpeakerProfileStore.Configuration.FromEnv(),
                    loadFromDisk: false);
                cleared = await store.ClearAllProfilesAsync().ConfigureAwait(false);
            }

            if (cleared)
                RaiseSnapshot("已清除本机声纹");
            else
                DispatchError("清除本机声纹失败，请检查文件权限，旧声纹仍保留。");
        }
        catch
        {
            cleared = false;
            DispatchError("清除本机声纹失败，请检查文件权限，旧声纹仍保留。");
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_inFlightClearProfilesTask, ownerTcs.Task))
                    _inFlightClearProfilesTask = null;
            }
            ownerTcs.TrySetResult(cleared);
        }
    }

    private bool InjectedVoiceKeyDown => _desktop?.PhysicalInput is not null && _desktop.OwnInput.InjectedVoiceKeyDown;

    internal bool ArmPushToTalk(bool injected) => _voiceShortcut.Press(
        _registeredHotKeys?.VoiceToggle.Registered == true, injected || InjectedVoiceKeyDown, VoiceActive);

    internal void SetRegisteredHotKeys(HotKeyRegistrationReport report)
    {
        _registeredHotKeys = report;
        if (OwnInput is { } input)
            input.HotKeys = report;
    }

    public bool DesktopAgentMode
    {
        get => _desktopAgentMode;
        set
        {
            CancelAccessCheck();
            _voiceShortcut.Reset();
            if (PushToTalkEnabled && !value && _desktopAgentMode)
                _ = StopVoiceAsync(clearDesktopAnnotations: false);
            _desktopAgentMode = value;
            _screenAccessEnabled = value;
            _desktopControlEnabled = value;
            if (!value)
            {
                _overlay?.StopFaceTracking();
                _desktop?.CaptureService.InvalidateDesktopFrames(sessionChanged: false);
            }
            if (_session != null)
            {
                _session.ScreenAccessEnabled = value;
                _session.DesktopControlEnabled = value;
            }
            if (value)
                _overlay?.ForceReconcileFaceAnchors();
            _onboarding.ReportScreenAccessModeChanged(value);
            RaiseSnapshot(value ? "桌面 Agent 模式已开启（看屏+控制）" : "已切换为仅对话模式");
        }
    }

    public CursorSpeedPreset CursorSpeed
    {
        get => _cursorSpeed;
        set
        {
            _cursorSpeed = value;
            if (_desktop != null)
                _desktop.CursorSpeed = value;
        }
    }

    public ClickEffectStyle ClickEffectStyle
    {
        get => _clickEffectStyle;
        set => SetClickEffectStyle(value, persist: true);
    }

    public void SetClickEffectStyle(ClickEffectStyle style, bool persist = true)
    {
        _clickEffectStyle = style;
        if (_overlay != null)
            _overlay.ClickEffectStyle = style;
        if (persist)
            ClickEffectPreferencesStore.Save(style);
    }

    /// <summary>
    /// Plays a one-click preview of the current click effect style centered on the active display
    /// without starting an Azure or voice session (aligned with macOS PR #43 `MenuBarController.handlePreviewClickEffect`).
    /// </summary>
    public void PreviewClickEffect()
    {
        if (_disposed || _clickEffectStyle == ClickEffectStyle.Off)
            return;

        OverlayPresenter overlay;
        lock (_sync)
        {
            _overlay ??= new OverlayPresenter(_dispatcher)
            {
                OverlayCapturable = _overlayCapturable,
                ClickEffectStyle = _clickEffectStyle
            };
            _overlay.OverlayCapturable = _overlayCapturable;
            _overlay.ClickEffectStyle = _clickEffectStyle;
            overlay = _overlay;
        }

        DesktopPixel center = ScreenCaptureService.GetActiveDisplayCenterPhysical(_targetMonitorHandle);
        bool isDark = BackdropContrastResolver.IsWindowsDarkThemeEnabled();
        overlay.TriggerClickRipple(center, targetWindowRect: null, isDarkBackdrop: isDark);
    }

    public nint? TargetMonitorHandle
    {
        get => _targetMonitorHandle;
        set
        {
            nint? normalized = value == 0 ? null : value;
            bool monitorChanged = _targetMonitorHandle != normalized;
            _accessCheck.Invalidate();
            // P1 #4: Switching target display revokes prior display's positive WGC Verified evidence!
            if (monitorChanged)
            {
                _onboarding.InvalidateScreenVerification();
                _overlay?.StopFaceTracking();
            }
            else
                _onboarding.InvalidatePendingVerification();
            _targetMonitorHandle = normalized;
            if (_desktop != null)
            {
                _desktop.TargetMonitorHandle = _targetMonitorHandle;
                _desktop.CaptureService.InvalidateDesktopFrames(sessionChanged: false);
            }
            _session?.ClearWarmedSpeechStartFrame();
            _narrationCapsule?.SetTargetMonitor(_targetMonitorHandle);
            if (_prewarmCoordinator is not null &&
                ScreenCaptureService.PredictLiveActiveDisplayPictureGeometry(
                    _targetMonitorHandle,
                    foregroundHwnd: _desktop?.AppTracker.GetCurrentForegroundInfo().Hwnd ?? 0) is { } predicted)
            {
                _ = _prewarmCoordinator.SyncPictureGeometryAndRewarmIfNeeded(
                    predicted.Width,
                    predicted.Height,
                    predicted.DisplayPointsPerPixel,
                    _cursorSpeed);
            }
        }
    }

    public Func<PixelRect?>? ComposerBoundsProvider
    {
        get => _composerBoundsProvider;
        set
        {
            _composerBoundsProvider = value;
            if (_desktop != null)
                _desktop.ComposerBoundsProvider = value;
        }
    }

    public bool OverlayCapturable
    {
        get => _overlayCapturable;
        set
        {
            _overlayCapturable = value;
            if (_overlay != null)
                _overlay.OverlayCapturable = value;
            _narrationCapsule?.ApplyCaptureAffinity(value);
        }
    }

    public bool VoiceMuted
    {
        get { lock (_sync) return _voiceMuted; }
        set
        {
            lock (_sync)
            {
                _voiceMuted = value;
                // Lock-free mute epoch stamp directly on AudioCaptureEngine under _sync so no race can
                // leak a pre-mute frame or overwrite a newer mute toggle during StartVoiceAsync publish!
                _audioEngine?.NotifyMuteStateChanged(value);
            }
            if (value)
                _voiceShortcut.Reset();
            SyncPublishedVoiceMuteOffLock();
            RaiseSnapshot(value ? "语音已静音" : (_voiceActive ? "Listening" : "Ready"));
        }
    }

    private void SyncPublishedVoiceMuteOffLock()
    {
        lock (_voiceMuteApplyGate)
        {
            bool latestMuted;
            PersistentVoiceClient? voice;
            AgentSession? session;
            lock (_sync)
            {
                latestMuted = _voiceMuted;
                voice = _voiceClient;
                session = _session;
            }
            if (voice is not null)
                voice.Muted = latestMuted;
            session?.OnVoiceMutedChanged(latestMuted);
        }
    }

    public bool VoiceCueSoundsEnabled
    {
        get => _voiceCuePlayer.IsEnabled;
        set => _voiceCuePlayer.IsEnabled = value;
    }

    internal bool IsWithinVisualMeterGuardWindowForTesting => _voiceCuePlayer.IsWithinVisualMeterGuardWindow;

    public bool VoiceActive => _voiceActive;

    public bool IsBusy
    {
        get
        {
            var state = _session?.Snapshot.State ?? AgentSessionState.Idle;
            return _voiceActive || state is AgentSessionState.Thinking or AgentSessionState.Executing or AgentSessionState.Observing;
        }
    }

    public bool HasDesktopAnnotations => _session?.HasDesktopAnnotations ?? _overlay?.HasDesktopAnnotations ?? false;

    public bool HasActiveWorkForStop
    {
        get
        {
            bool refreshPending;
            lock (_sync)
                refreshPending = _voiceRefreshPending;
            return refreshPending || (_session?.HasActiveWorkForStop ?? false);
        }
    }

    private bool _voiceRefreshPending;

    private bool IsAgentTurnActive =>
        _session is { HasActiveWorkForStop: true } ||
        _session?.Snapshot.State is AgentSessionState.Thinking or AgentSessionState.Executing or AgentSessionState.Observing;

    public string TelemetryDirectory =>
        _telemetry?.TelemetryDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CopilotSkydive", "telemetry");

    public void RememberExternalForeground() => _desktop?.AppTracker.RememberCurrentForeground();

    /// <summary>
    /// Deduplicated best-effort warm-up triggered on explicit user intent (voice start or hotkey compose):
    /// warms Entra ID token, Tier-1 KV Prompt Cache (1-token isolated probe) + outcome-gated HTTP/2 socket pool,
    /// and optionally the local D3D11/WGC frame pool (aligned with macOS PR #49).
    /// Zero user content is mutated or persisted.
    /// </summary>
    public void PreWarmOnUserIntent(bool includeScreen = false)
    {
        if (_disposed) return;
        _ = Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                if (_disposed || !ActionGate.HasInteractiveDesktop() || (_screenAccessEnabled && ScreenAccessDenied))
                    return;
                EnsureSession();
                PersistentVoiceClient? activeVoice = null;
                long activeVoiceGen = 0;
                lock (_sync)
                {
                    if (!_disposed && _voiceActive && _voiceClient is not null)
                    {
                        activeVoice = _voiceClient;
                        activeVoiceGen = _voiceForwardingGate.CurrentGeneration;
                    }
                }
                var httpWarm = _prewarmCoordinator!.PrewarmResponsesConnectionAsync();
                Task voiceWake = activeVoice is not null && _voiceForwardingGate.IsEnabled(activeVoiceGen)
                    ? activeVoice.WakeIfDormantAsync("proactive_wake")
                    : Task.CompletedTask;
                Task screenWarm = includeScreen && _screenAccessEnabled && _desktop != null
                    ? _desktop.CaptureScreenAsync(highDetail: false, roiOnFullImage: null, CancellationToken.None)
                    : Task.CompletedTask;
                await Task.WhenAll(httpWarm, voiceWake, screenWarm).ConfigureAwait(false);
                sw.Stop();
                _telemetry?.RecordEvent("session.prewarm", 0, new Dictionary<string, object?>
                {
                    ["http_warmed"] = httpWarm.Result,
                    ["screen_warmed"] = includeScreen && _screenAccessEnabled,
                    ["prewarm_ms"] = sw.ElapsedMilliseconds
                });
            }
            catch
            {
                // Best-effort warm-up only; never disrupt user interaction.
            }
        });
    }

    internal StreamingPartialTranscriptBuffer CurrentPartialTranscriptBufferForTesting =>
        _partialTranscriptTracker.CurrentBuffer;

    public async Task<AgentTurnReport> SubmitTextAsync(string prompt, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireDesktopAccess();
        if (!ActionGate.HasInteractiveDesktop())
            throw new AssistantException("请解锁 Windows 桌面后再提交任务。");
        var session = EnsureSession();
        _prewarmCoordinator?.CancelAllPrewarmTasks();
        session.ScreenAccessEnabled = _screenAccessEnabled;
        session.DesktopControlEnabled = _desktopControlEnabled;
        InterruptNarration(NarrationInterruptReason.NewTask);

        var report = await session.SubmitTurnAsync(prompt, fromVoice: false, ct).ConfigureAwait(false);
        TryFlushHtmlReplay();
        if (!string.IsNullOrWhiteSpace(report.FinalSay) &&
            !(report.StopReason?.StartsWith("error:", StringComparison.Ordinal) ?? false))
        {
            _memoryNotesController?.AppendHistory(prompt, report.FinalSay);
            if (!string.Equals(report.FinalSay.Trim(), _lastShownNarrationText, StringComparison.Ordinal))
            {
                bool hasVisualOverlay = !string.IsNullOrWhiteSpace(_overlay?.DescribeVisibleOverlays());
                byte[]? backdrop = session.LatestBackdropJpeg ?? session.LatestCapturedFrame?.EffectiveBackdropJpeg;
                bool usesLightPill = BackdropContrastResolver.ResolveNarrationUsesLightPill(backdrop);
                ShowNarration(report.FinalSay, hasVisualAnswer: hasVisualOverlay, isMidTask: false, usesLightPill: usesLightPill, isStreaming: false);
            }
        }
        return report;
    }

    public Task ToggleVoiceAsync()
    {
        if (_voiceActive)
            return StopVoiceAsync();
        return StartVoiceAsync();
    }

    public void CancelPrewarmForSignIn() => _prewarmCoordinator?.CancelAllPrewarmTasks();

    /// <summary>
    /// Refreshes an active voice session after explicit Entra sign-in without playing stop/start cues
    /// or clearing user desktop annotations, preserving mute state and respecting user Stop (Issue #2).
    /// </summary>
    public async Task RefreshVoiceAfterSignInAsync()
    {
        long myToken;
        lock (_sync)
        {
            if (_disposed || !_voiceActive || _voiceRefreshPending)
                return;
            myToken = ++_voiceTransitionToken;
            _voiceRefreshPending = true;
        }
        try
        {
            long expectedStopGen = StopVoiceCore(playCue: false, clearDesktopAnnotations: false, keepRefreshPending: true);
            Task pendingStop;
            lock (_sync)
                pendingStop = _stopVoiceTask;
            try { await pendingStop.ConfigureAwait(false); } catch { }
            lock (_sync)
            {
                if (_disposed || _voiceActive || !_voiceRefreshPending || _voiceTransitionToken != myToken)
                    return;
            }
            await StartVoiceAsync(requiredGeneration: expectedStopGen).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (_voiceTransitionToken == myToken)
                    _voiceRefreshPending = false;
            }
        }
    }

    public Task StartVoiceAsync() => StartVoiceAsync(requiredGeneration: null);

    private async Task StartVoiceAsync(long? requiredGeneration)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_voiceActive) return;
        Interlocked.Increment(ref _voiceStartingCount);
        try
        {
            await StartVoiceCoreAsync(requiredGeneration).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _voiceStartingCount);
            if (!_disposed)
                IdleRecoveryCheckRequested?.Invoke();
        }
    }

    private async Task StartVoiceCoreAsync(long? requiredGeneration)
    {
        RequireDesktopAccess();
        if (PushToTalkEnabled && (!_desktopAgentMode || _registeredHotKeys?.VoiceToggle.Registered != true))
            throw new AssistantException("按住说话需要桌面 Agent 模式和 Ctrl+Alt+Space。请解除快捷键冲突并重启，或改用文字。");

        // PR #33 Issue #28 + PR #195 R1 P1#1: Atomically check active state, claim monotonic generation,
        // and snapshot the pending stop barrier under the SAME _sync lock so concurrent StartVoiceAsync
        // callers can NEVER overwrite an active client or orphan a capturing audio loop.
        long generation;
        Task pendingStop;
        lock (_sync)
        {
            if (_disposed || _voiceActive || _voiceClient != null)
                return;
            if (requiredGeneration is { } expectedGen)
            {
                if (!_voiceForwardingGate.TryBeginStartIfMatching(expectedGen, out generation))
                    return;
            }
            else
            {
                generation = _voiceForwardingGate.BeginStart();
            }
            pendingStop = _stopVoiceTask;
        }
        try { await pendingStop.ConfigureAwait(false); } catch { }
        if (_disposed || !_voiceForwardingGate.IsCurrent(generation))
            return;

        RequireDesktopAccess();
        if (!ActionGate.HasInteractiveDesktop())
            throw new AssistantException("请解锁 Windows 桌面后再开启语音。");
        if (_qaAudioSource is null)
        {
            try
            {
                AudioCaptureEngine.RequireInputDevice();
            }
            catch (Exception ex) when (AudioCaptureEngine.IsMicrophoneAccessDenied(ex))
            {
                if (!_voiceForwardingGate.IsCurrent(generation))
                    return;
                _accessCheck.MarkMicrophoneDenied();
                _onboarding.ReportRuntimeRevocation(OnboardingPermissionKind.Microphone, LocalAccessCheck.MicrophoneDeniedMessage);
                throw new AssistantException(LocalAccessCheck.MicrophoneDeniedMessage);
            }
        }
        var session = EnsureSession();
        if (_disposed || !_voiceForwardingGate.IsCurrent(generation))
            return;
        session.ScreenAccessEnabled = _screenAccessEnabled;
        session.DesktopControlEnabled = _desktopControlEnabled;

        _telemetry?.RecordEvent("voice_session_started", session.Snapshot.TurnId, new Dictionary<string, object?>
        {
            ["screen_access"] = _screenAccessEnabled,
            ["desktop_control"] = _desktopControlEnabled,
            ["reply_action_order"] = session.ReplyActionOrder.ToWireValue()
        });

        _audioMeterDispatchGate.Reset();
        VoiceDormancyChanged?.Invoke(false);

        var audio = _qaAudioSource is not null
            ? new AudioCaptureEngine(_qaAudioSource.Capture40msChunksAsync)
            : new AudioCaptureEngine();
        audio.LevelChanged += (rms, peak) =>
        {
            if (!_voiceForwardingGate.IsEnabled(generation))
                return;
            // PR #59: During the short tactile cue chime window, suppress ONLY visual audio meters (0, 0)
            // without ever dropping raw PCM16 uplink audio frames sent to ASR/VAD!
            if (_voiceCuePlayer.IsWithinVisualMeterGuardWindow)
            {
                if (_audioMeterDispatchGate.TryFilter(0f, 0f, out float zeroRms, out float zeroPeak))
                    AudioLevelChanged?.Invoke(zeroRms, zeroPeak);
                return;
            }
            if (_audioMeterDispatchGate.TryFilter((float)rms, (float)peak, out float qRms, out float qPeak))
                AudioLevelChanged?.Invoke(qRms, qPeak);
        };
        audio.DiagnosticMessage += msg => DispatchError(msg);
        audio.CaptureStarted += () =>
        {
            if (_voiceForwardingGate.IsEnabled(generation))
            {
                _accessCheck.ClearMicrophoneDenied();
                _onboarding.ReportLiveMicrophoneCaptureStarted();
            }
        };

        // Pre-warm Entra token, Tier-1 KV Cache + HTTP/2 pool, and local WGC D3D11 pool in parallel while connecting STT.
        _prewarmCoordinator?.OnVoiceConnect();
        PreWarmOnUserIntent(includeScreen: _screenAccessEnabled && !PushToTalkEnabled);

        double vadMinPeakRms = SkydiveEnvConfig.ResolveVadMinUtterancePeakRms();

        // Balanced single-word VAD (minSpeechMs=140, 7/11 voiced onset=140ms) + near-field peak RMS floor (PR #39)
        // + Partial ASR shadow telemetry (PR #48) + Voice Live v1 two-buffer partial parsing (PR #51) + 60s dormancy.
        var voice = new PersistentVoiceClient(
            _connection!,
            turnOptions: new AcousticTurnOptions
            {
                OnsetWindowFrames = 11,
                OnsetRequiredVoicedFrames = 7,
                MinSpeechMs = 140,
                MinUtterancePeakRms = vadMinPeakRms
            },
            connectOnStart: true,
            telemetry: _telemetry)
        {
            IdleDormancyTimeout = SkydiveEnvConfig.ResolveTranscriptionIdleDormancyTimeout(),
            Muted = _voiceMuted
        };

        // PR #139: Parallel non-blocking 40ms 24kHz PCM tap for speaker proximity/embedding evaluation
        // (strictly dropped when muted, off, or stale voice generation).
        audio.NotifyMuteStateChanged(_voiceMuted);
        audio.PcmChunkTap = (chunk, routeEpoch, bucket) =>
        {
            if (!_voiceForwardingGate.IsEnabled(generation) || voice.Muted)
                return;
            if (session.SpeakerAdmissionMode != SpeakerAdmissionRuntimeMode.Off)
                session.SpeakerAudioTap.AppendPcm24kChunk(chunk.Span, routeEpoch, bucket);
        };

        // Freeze utterance PCM at the exact local VAD end BEFORE WebSocket commit lag to prevent cross-utterance bleed.
        voice.LocalSpeechEnded += (utteranceId, voicedMs) =>
        {
            if (!_voiceForwardingGate.IsCurrent(generation) || voice.Muted)
                return;
            if (session.SpeakerAdmissionMode != SpeakerAdmissionRuntimeMode.Off)
                session.SpeakerAudioTap.MarkSpeechStopped(utteranceId, voicedMs);
        };

        voice.ConnectionStateChanged += state =>
        {
            if (!_voiceForwardingGate.IsCurrent(generation))
                return;
            if (state == VoiceConnectionState.Disconnected)
            {
                session.InvalidateVoiceSessionGeneration(markSessionInactive: true);
                _partialTranscriptTracker.Reset(clearSpeechActive: true);
                session.OnVoiceDisconnected("voice_disconnected");
            }
        };

        // PR #195: PersistentVoiceClient emits unified stage-breakdown `transcription.connected` telemetry directly
        // on handshake completion (no duplicate Host RecordEvent here).
        voice.DormancyChanged += dormant =>
        {
            if (!_voiceForwardingGate.IsCurrent(generation))
                return;
            VoiceDormancyChanged?.Invoke(dormant && _voiceActive);
        };

        voice.ShortBurstDiscarded += (discardedMs, thresholdMs) =>
        {
            if (!CanForwardSpeech())
                return;
            _telemetry?.RecordEvent("vad.short_burst_discarded", _session?.Snapshot.TurnId ?? 0, new Dictionary<string, object?>
            {
                ["discarded_speech_ms"] = discardedMs,
                ["min_speech_threshold_ms"] = thresholdMs
            });
            _partialTranscriptTracker.Reset(clearSpeechActive: true);
            if (!PushToTalkEnabled)
                session.OnVoiceUtteranceRejected("short_burst");
        };

        voice.FarFieldRejected += metrics =>
        {
            if (!CanForwardSpeech())
                return;
            _telemetry?.RecordEvent("vad.far_field_rejected", _session?.Snapshot.TurnId ?? 0, new Dictionary<string, object?>
            {
                ["min_peak_rms"] = Math.Round(vadMinPeakRms, 4),
                ["peak_rms"] = Math.Round(metrics.PeakRms, 4),
                ["mean_rms"] = Math.Round(metrics.MeanRms, 4),
                ["duration_ms"] = Math.Round(metrics.SpeechDurationMs, 1),
                ["frame_count"] = metrics.FrameCount
            });
            _partialTranscriptTracker.Reset(clearSpeechActive: true);
            if (!PushToTalkEnabled)
                session.OnVoiceUtteranceRejected("far_field");
        };

        bool CanForwardSpeech()
        {
            if (!_voiceForwardingGate.IsCurrent(generation))
                return false;
            if (ActionGate.HasInteractiveDesktop())
                return _voiceForwardingGate.IsCurrent(generation);
            _ = StopForUnavailableSessionAsync();
            return false;
        }

        voice.SpeechStoppedWithContext += (stoppedItemId, authoritativePartial, _, metrics, _) =>
        {
            if (!CanForwardSpeech())
                return;
            _partialTranscriptTracker.OnSpeechStopped();
            session.OnVoiceSpeechStopped(metrics, stoppedItemId, authoritativePartial);
        };

        voice.SpeechDiscarded += (utteranceId, reason) =>
        {
            if (!CanForwardSpeech())
                return;
            _partialTranscriptTracker.Reset(clearSpeechActive: false);
            session.OnVoiceSpeechDiscarded(utteranceId, reason);
            if (reason == SpeechDiscardReason.Disconnected && !voice.Muted && CanForwardSpeech())
                DispatchError("语音连接中断或等待过久，本句未完成识别。请稍后完整重说。");
        };

        void ForwardPartial(string text, string? itemId, SpeechUtteranceMetrics? metrics, VoiceTranscriptEventKind kind)
        {
            bool bound = voice.TryResolveBoundUtteranceId(itemId, out var resolvedId);
            if (PushToTalkEnabled && !bound)
                return;
            string combined = kind switch
            {
                VoiceTranscriptEventKind.IntermediateHypothesis => _partialTranscriptTracker.OnIntermediate(text, itemId),
                VoiceTranscriptEventKind.Delta => _partialTranscriptTracker.OnDelta(text, itemId),
                _ => text
            };
            if (!bound)
                resolvedId = voice.PeekUtteranceIdForItem(itemId ?? _partialTranscriptTracker.ActivePartialItemId, allowFallbackToActive: true);
            if (kind == VoiceTranscriptEventKind.StablePartial)
                session.OnVoiceStablePartialTranscript(combined, metrics, resolvedId, identityVerified: bound);
            else
                session.OnVoicePartialTranscript(combined, resolvedId, metrics, identityVerified: bound);
        }

        voice.IntermediateHypothesisWithMetricsReceived += (text, itemId, metrics) =>
        {
            if (!CanForwardSpeech())
                return;
            ForwardPartial(text, itemId, metrics, VoiceTranscriptEventKind.IntermediateHypothesis);
        };

        voice.DeltaWithMetricsReceived += (text, itemId, metrics) =>
        {
            if (!CanForwardSpeech())
                return;
            ForwardPartial(text, itemId, metrics, VoiceTranscriptEventKind.Delta);
        };

        voice.StablePartialReceived += (text, itemId, metrics) =>
        {
            if (!CanForwardSpeech())
                return;
            ForwardPartial(text, itemId, metrics, VoiceTranscriptEventKind.StablePartial);
        };

        voice.TranscriptionErrorReceived += (code, message, itemId) =>
        {
            if (!CanForwardSpeech())
                return;
            _partialTranscriptTracker.OnError(itemId);
            // PR #111 Round-1 P1: Error resolution is strictly read-only without fallback to speaking Utterance B!
            session.OnVoiceTranscriptionError(message, voice.PeekUtteranceIdForItem(itemId, allowFallbackToActive: false));
            if (string.Equals(code, "voice_auth_failed", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(message))
                DispatchError(message);
        };

        voice.AsrCommitTimedOut += (utteranceId, itemId, connectionGen, _) =>
        {
            if (!CanForwardSpeech())
                return;
            string? activePartial = _partialTranscriptTracker.ActivePartialItemId;
            if (activePartial is not null &&
                (string.Equals(activePartial, itemId, StringComparison.Ordinal) ||
                 string.Equals(activePartial, utteranceId, StringComparison.Ordinal)))
            {
                _partialTranscriptTracker.Reset(clearSpeechActive: false);
            }
            session.OnVoiceAsrCommitTimedOut(utteranceId, itemId, connectionGen);
        };

        var cts = new CancellationTokenSource();
        CancellationToken voiceToken = cts.Token;
        voice.SpeechStarted += utteranceId =>
        {
            if (!CanForwardSpeech())
                return;

            _partialTranscriptTracker.OnSpeechStarted();
            bool held = PushToTalkEnabled && _voiceShortcut.HeldAtOnset(InjectedVoiceKeyDown);
            long? onset = session.OnVoiceSpeechStarted(utteranceId, held);

            // PR #39 review fix: skip prewarm screenshot capture & HUD phase transition while an active turn is running!
            if (onset is null || IsAgentTurnActive)
                return;

            // PR #49: re-warm KV Cache (if idle > 240s before Turn 1) and pooled HTTP/2 socket silently while speaking.
            _prewarmCoordinator?.OnSpeechStarted();

            InterruptNarration(NarrationInterruptReason.NewVoiceTurn);

            if (_screenAccessEnabled)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (CanForwardSpeech() && !voiceToken.IsCancellationRequested)
                            await session.PreFetchVoiceFrameAsync(voiceToken, onset).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (voiceToken.IsCancellationRequested) { }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Runtime.InteropServices.COMException)
                    {
                        _telemetry?.RecordEvent("voice.prefetch_failed", session.Snapshot.TurnId,
                            new Dictionary<string, object?> { ["error"] = ex.GetType().Name });
                    }
                });
            }

            RaiseSnapshot("正在聆听…（支持随时打断）");
        };

        voice.CompletedTranscriptReceived += (itemId, transcript, metrics) =>
        {
            if (!CanForwardSpeech() || voiceToken.IsCancellationRequested)
                return;

            _ = _partialTranscriptTracker.OnCompleted(itemId);
            string? resolvedUtteranceId = voice.ResolveUtteranceIdForCompletedItem(itemId, requireBound: PushToTalkEnabled);

            if (session.IsVoiceCommandAdmitted(resolvedUtteranceId) && !string.IsNullOrWhiteSpace(transcript))
            {
                // PR #168 Playbook A P2 #5: Cancel competing text/HEAD prewarms without aborting an in-flight
                // visual KV warmup before HandleVoiceFinalTranscriptAsync decides whether this Final admits a turn.
                _prewarmCoordinator?.CancelTextAndConnectionPrewarms();
                InterruptNarration(NarrationInterruptReason.NewVoiceTurn);
            }

            string finalTranscript = (transcript ?? string.Empty).Trim();
            long preflightExpectedEpoch = session.TurnEpoch;
            // PR #190 P0: Synchronously hard-revoke ExecutionPermit on BrakeOnly / BrakeAndSteer Finals
            // BEFORE Task.Run scheduling so queued Enter/Send can NEVER fire during thread-pool dispatch!
            _ = session.TryPreflightSyncBrakeRevoke(
                finalTranscript,
                metrics,
                resolvedUtteranceId,
                itemId,
                entryStillValid: () => _voiceForwardingGate.IsCurrent(generation) && ActionGate.HasInteractiveDesktop(),
                expectedTurnEpoch: preflightExpectedEpoch,
                isPartial: false);

            _ = Task.Run(async () =>
            {
                try
                {
                    // PR #129 R2 P1 #1/#3: Gate Final admission strictly by voice generation inside _turnControlGate
                    // via entryStillValid, WITHOUT binding voiceToken to the adopted turn's execution CTS so stopping
                    // voice / minimizing HUD never cancels an already-adopted running turn!
                    if (!CanForwardSpeech() || voiceToken.IsCancellationRequested)
                        return;
                    // Unified UI narration / memory history / HTML replay / error handling flows ONCE per TurnId
                    // via session.VoiceTurnCompleted (covering both Final-triggered and Active-mode Partial turns!).
                    _ = await session.HandleVoiceFinalTranscriptAsync(
                        transcript ?? string.Empty,
                        metrics,
                        resolvedUtteranceId,
                        CancellationToken.None,
                        entryStillValid: () => _voiceForwardingGate.IsCurrent(generation) && ActionGate.HasInteractiveDesktop(),
                        preflightTurnEpoch: preflightExpectedEpoch).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    DispatchError($"执行失败：{ex.Message}");
                }
            });
        };

        voice.Faulted += ex => HandleVoiceFault(generation, ex, session);

        if (!_voiceForwardingGate.EnableIfMatching(generation))
        {
            cts.Dispose();
            voice.Dispose();
            return;
        }

        lock (_sync)
        {
            if (!_voiceForwardingGate.IsCurrent(generation) || _disposed || _voiceActive || _voiceClient != null)
            {
                cts.Dispose();
                voice.Dispose();
                return;
            }
            _audioEngine = audio;
            _voiceClient = voice;
            _voiceCts = cts;
            _voiceActive = true;
            // PR #195 R2 P1#1: Activate Core session strictly inside the same _sync publication lock
            // serialized with StopVoiceCore / EmergencyStop so a superseded Start can NEVER clear a newer session.
            session.OnVoiceSessionStarted();
            // Synchronize latest live mute state atomically on publish so a mute toggle racing
            // between construction and publication is NEVER missed!
            audio.NotifyMuteStateChanged(_voiceMuted);
            _voiceCueGeneration++;
            // VoiceCueSoundPlayer.Play is O(1) non-blocking channel write; invoke inside _sync so
            // Start/Stop/EmergencyStop cues are strictly serialized in generation order (Codex R2).
            _voiceCuePlayer.Play(VoiceCueKind.StartListening);
        }
        SyncPublishedVoiceMuteOffLock();

        if (!voiceToken.IsCancellationRequested && _voiceForwardingGate.IsCurrent(generation))
        {
            try
            {
                voice.Start(audio.Capture40msChunksAsync(voiceToken), voiceToken);
            }
            catch (ObjectDisposedException)
            {
                // Stopped concurrently between publication and Start().
                return;
            }
        }
        else
        {
            return;
        }
        RaiseSnapshot(VoiceInteractionMode switch
        {
            VoiceInteractionMode.PushToTalk => "语音识别中 · 按住 Ctrl+Alt+Space 说话 · 可随时喊停",
            VoiceInteractionMode.MeetingAssist => session.SpeakerAdmissionMode == SpeakerAdmissionRuntimeMode.Active
                ? "会议助手监听中 · 仅响应唤醒词（Skydive/帮我）或明确桌面指令 · 可随时喊停"
                : "会议助手（观察模式 · 当前仅记录遥测不拦截） · 可随时喊停",
            _ => "全双工语音监听中 · 可随时开口或打断"
        });
    }

    public Task StopVoiceAsync(bool playCue = true, bool clearDesktopAnnotations = true, string stopReason = "user_stopped")
    {
        _ = StopVoiceCore(playCue, clearDesktopAnnotations, keepRefreshPending: false, stopReason: stopReason);
        lock (_sync)
            return _stopVoiceTask;
    }

    internal long BeginVoiceStartForTesting() => _voiceForwardingGate.BeginStart();
    internal long CurrentVoiceGenerationForTesting => _voiceForwardingGate.CurrentGeneration;
    internal Task CurrentStopVoiceTaskForTesting { get { lock (_sync) return _stopVoiceTask; } }

    internal void HandleVoiceFault(long generation, Exception ex, AgentSession? session)
    {
        // Codex R1 P1 #2: Atomically claim & advance ONLY the faulted generation BEFORE tearing down
        // and BEFORE invoking synchronous DispatchError so reentrant Stop->Start inside DispatchError
        // can NEVER be cancelled by this stale fault callback!
        if (!_voiceForwardingGate.TryDisableAndAdvanceIfCurrent(generation, out long disabledGen))
            return;

        // Codex R1 P2 #4: Only classify device-originated 0x80070005 AudioDevice errors as mic revocation
        // on the aggregated Faulted channel (never unrelated file/telemetry UnauthorizedAccessException).
        bool micDenied = AudioCaptureEngine.IsMicrophoneDeviceAccessDenied(ex);
        if (micDenied)
            _accessCheck.MarkMicrophoneDenied();

        // PR #120 Round-2 P1 + PR #138 + PR #150: Synchronously retire voice holds while preserving any
        // active text turn that has no real voice commit hold; never wipe desktop annotations on mic/transport fault.
        session?.OnVoiceFaulted(micDenied ? "microphone_revoked" : ex.Message);
        _ = StopVoiceCore(
            playCue: false,
            clearDesktopAnnotations: false,
            keepRefreshPending: false,
            stopReason: micDenied ? "microphone_revoked" : "voice_faulted",
            expectedPostDisableGen: disabledGen);
        DispatchError(micDenied
            ? LocalAccessCheck.MicrophoneDeniedMessage
            : (ex is AssistantException ? ex.Message : $"语音连接异常：{ex.Message}"));
        // Codex P0 #2: Notify onboarding recovery strictly AFTER synchronous teardown + error dispatch!
        if (micDenied)
            _onboarding.ReportRuntimeRevocation(OnboardingPermissionKind.Microphone, LocalAccessCheck.MicrophoneDeniedMessage);
    }

    internal static AgentHudSnapshot ResolveSnapshotAfterVoiceStop(
        AgentHudSnapshot? current,
        bool hasActiveTurn,
        bool desktopControlEnabled,
        bool screenAccessEnabled)
    {
        // Codex R1 P2 #5: Derive post-stop HUD snapshot from ONE single AgentHudSnapshot instance so
        // an active text turn transitioning state can never have stale StatusText written onto a newer snapshot!
        if (current is not null)
        {
            bool preserveActiveStatus = hasActiveTurn ||
                current.State is AgentSessionState.Thinking or AgentSessionState.Executing or AgentSessionState.Observing;
            string statusText = preserveActiveStatus
                ? (string.IsNullOrWhiteSpace(current.StatusText) ? "处理中…" : current.StatusText)
                : "语音已关闭";
            return current with
            {
                StatusText = statusText,
                VoiceActive = false,
                DesktopControlEnabled = desktopControlEnabled,
                ScreenAccessEnabled = screenAccessEnabled
            };
        }

        return new AgentHudSnapshot(
            AgentSessionState.Idle,
            "语音已关闭",
            string.Empty,
            string.Empty,
            0,
            0,
            Array.Empty<string>(),
            false,
            desktopControlEnabled,
            screenAccessEnabled);
    }

    private long StopVoiceCore(
        bool playCue,
        bool clearDesktopAnnotations,
        bool keepRefreshPending,
        string stopReason = "user_stopped",
        long? expectedPostDisableGen = null)
    {
        _voiceShortcut.Reset();
        if (expectedPostDisableGen is { } preCheckGen && _voiceForwardingGate.CurrentGeneration != preCheckGen)
            return preCheckGen;

        long disabledGen;
        PersistentVoiceClient? voice;
        AudioCaptureEngine? audioToDetach;
        CancellationTokenSource? cts;
        Task previousStop;
        bool wasVoiceActive;
        var syncTeardownBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            // PR #33 Issue #28 + PR #195 R3 P1#1: Atomically advance/validate the voice generation,
            // invalidate Core voice session admission, detach the active client, and publish the
            // _stopVoiceTask teardown barrier inside the SAME _sync lock so a concurrent StartVoiceCoreAsync
            // can NEVER observe the post-disable generation with a stale completed stop barrier.
            if (expectedPostDisableGen is { } lockGen)
            {
                if (_voiceForwardingGate.CurrentGeneration != lockGen)
                    return lockGen;
                disabledGen = lockGen;
            }
            else
            {
                disabledGen = _voiceForwardingGate.DisableAndAdvance();
            }
            if (!keepRefreshPending)
            {
                _voiceTransitionToken++;
                _voiceRefreshPending = false;
                _desiredVoiceInteractionMode = _voiceInteractionMode;
            }
            wasVoiceActive = _voiceActive || _voiceClient != null;
            voice = _voiceClient;
            audioToDetach = _audioEngine;
            cts = _voiceCts;
            _voiceClient = null;
            _voiceCts = null;
            _audioEngine = null;
            _voiceActive = false;
            _session?.InvalidateVoiceSessionGeneration(markSessionInactive: true);
            previousStop = _stopVoiceTask;
            if (wasVoiceActive)
            {
                _voiceCueGeneration++;
                if (playCue && !_disposed)
                    _voiceCuePlayer.Play(VoiceCueKind.StopListening);
            }

            // Codex R2 P1: Publish the stop barrier ATOMICALLY inside the SAME lock that detaches the
            // client and clears _voiceActive, holding _stopVoiceTask open until ALL synchronous stop
            // teardown (including OnVoiceSessionStopped and SnapshotChanged) completes!
            _stopVoiceTask = Task.Run(async () =>
            {
                await syncTeardownBarrier.Task.ConfigureAwait(false);
                try { await previousStop.ConfigureAwait(false); } catch { }
                if (voice != null)
                {
                    _telemetry?.RecordEvent("voice_session_stopped", _session?.Snapshot.TurnId ?? 0, new Dictionary<string, object?>
                    {
                        ["reason"] = stopReason
                    });
                    try { await voice.StopVoiceTranscriptionAsync().ConfigureAwait(false); } catch { }
                    voice.Dispose();
                }
                cts?.Dispose();
            });
            Task publishedStopTask = _stopVoiceTask;
            // P1 #2: Fire IdleRecoveryCheckRequested strictly AFTER _stopVoiceTask completes (IsCompleted == true)!
            _ = publishedStopTask.ContinueWith(
                _ => { if (!_disposed) IdleRecoveryCheckRequested?.Invoke(); },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        try
        {
            if (audioToDetach is not null)
                audioToDetach.PcmChunkTap = null;

            try { cts?.Cancel(); } catch { }

            _audioMeterDispatchGate.Reset();
            _partialTranscriptTracker.Reset(clearSpeechActive: true);
            AudioLevelChanged?.Invoke(0.0, 0.0);
            VoiceDormancyChanged?.Invoke(false);

            // PR #129: User-initiated idle voice stop clears all desktop annotations (preserving floating Canvases)
            // via canonical ClearDesktopAnnotationsByUser(); error disconnects, minimize, dispose, and busy interrupts
            // pass clearDesktopAnnotations=false so user annotations stay readable and no bogus notice is injected.
            if (clearDesktopAnnotations && wasVoiceActive && !_disposed && !(_session?.HasActiveWorkForStop ?? false))
            {
                try
                {
                    bool cleared = _session is not null
                        ? _session.ClearDesktopAnnotationsByUser()
                        : (_overlay?.ClearDesktopAnnotationsPreservingCanvases().Changed ?? false);
                    if (cleared)
                        InterruptNarration(NarrationInterruptReason.ClearCommand);
                }
                catch { }
            }

            // PR #45 + #47: clear un-acted voice fragments and allow substantive wrap-up memory consolidation.
            try { _session?.OnVoiceSessionStopped(triggerConsolidation: !_disposed && !keepRefreshPending); } catch { }

            // PR #138 + Codex R1 P2 #5: Derive post-stop HUD snapshot from ONE single AgentHudSnapshot so
            // standalone voice stop/revocation flips VoiceActive=false without clobbering an active text turn!
            SnapshotChanged?.Invoke(ResolveSnapshotAfterVoiceStop(
                _session?.Snapshot,
                _session?.HasActiveTurn == true,
                _desktopControlEnabled,
                _screenAccessEnabled));
        }
        finally
        {
            syncTeardownBarrier.TrySetResult();
        }
        return disabledGen;
    }

    /// <summary>
    /// Interrupts only the active agent turn, narration, and held inputs while keeping live voice capture running
    /// (used by QA <c>interrupt</c> RPC so subsequent <c>play_wav</c> barge-in utterances stay connected; Claude P1).
    /// </summary>
    public async Task InterruptActiveTurnOnlyAsync(string reason = "qa_interrupt")
    {
        bool hadActiveTask = _session?.HasActiveWorkForStop ?? false;
        InterruptNarration(NarrationInterruptReason.EscapeInterrupt);
        _prewarmCoordinator?.CancelAllPrewarmTasks();
        if (_session != null)
            await _session.InterruptAsync(reason).ConfigureAwait(false);
        if (_desktop != null)
            await _desktop.ReleaseAllHeldInputsAsync().ConfigureAwait(false);
        if (hadActiveTask && !_disposed)
        {
            lock (_sync)
            {
                if (!_disposed)
                    _voiceCuePlayer.Play(VoiceCueKind.Interrupt);
            }
        }
        RaiseSnapshot(VoiceActive ? "正在聆听…" : "已中断当前任务");
    }

    /// <summary>
    /// 3-tier Double-Escape handler (macOS PR #129):
    /// composing → ignored; busy → interrupt active turn only (preserving desktop annotations &amp; voice session);
    /// idle with desktop annotations → canonical clear-all (preserving open floating Canvases &amp; voice session);
    /// idle empty → no-op.
    /// </summary>
    public async Task<DoubleEscapeOutcome> HandleDoubleEscapeAsync(bool isTextComposing)
    {
        if (isTextComposing || _disposed)
            return DoubleEscapeOutcome.IgnoredComposing;

        if (_session is { HasActiveWorkForStop: true })
        {
            await InterruptActiveTurnOnlyAsync("double_escape").ConfigureAwait(false);
            return DoubleEscapeOutcome.InterruptedActiveTurn;
        }

        bool cleared = _session is not null
            ? _session.ClearDesktopAnnotationsByUser()
            : (_overlay?.ClearDesktopAnnotationsPreservingCanvases().Changed ?? false);
        if (cleared)
        {
            InterruptNarration(NarrationInterruptReason.ClearCommand);
            RaiseSnapshot(VoiceActive ? "正在聆听… · 已清除桌面标注" : "已清除全部桌面标注");
            return DoubleEscapeOutcome.ClearedDesktopAnnotations;
        }

        return DoubleEscapeOutcome.NoOp;
    }

    public Task EmergencyStopAsync(string reason = "user_emergency_stop")
    {
        _voiceShortcut.Reset();
        CancelAccessCheck();
        // PR #129 R5 P1 #4/#5:
        // 1) Synchronously freeze voice forwarding AND invalidate Core voice session generation immediately;
        // 2) Atomically claim BOTH the live voice client AND the active session turn inside _sync (BeginEmergencyInterruptSynchronously
        //    is strictly pure lock / zero Dispatcher.Invoke, keeping lock order _sync -> _turnControlGate deadlock-free!) so
        //    concurrent EmergencyStop calls NEVER split voice vs turn ownership or trigger a spurious idle desktop clear!
        // 3) Async teardown closes ONLY the detached voice instance and gates clear/input-release/session-stop strictly
        //    on TurnEpoch == interruptToken.RevokedEpoch!
        PersistentVoiceClient? detachedVoice = null;
        CancellationTokenSource? detachedVoiceCts = null;
        Task previousStop = Task.CompletedTask;
        Task? existingTask = null;
        bool hadVoice = false;
        long stopCueGen = 0;
        AgentSession.EmergencyInterruptToken? interruptToken = null;
        var stopTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_sync)
        {
            // PR #195 R3 P1#1: Disable forwarding generation inside _sync atomically with _stopVoiceTask
            // publication so no concurrent StartVoiceCoreAsync can slip between DisableAndAdvance and barrier publish.
            _voiceForwardingGate.DisableAndAdvance();
            bool hadRefreshPending = _voiceRefreshPending;
            _voiceTransitionToken++;
            _voiceRefreshPending = false;
            _desiredVoiceInteractionMode = _voiceInteractionMode;
            bool hasLiveVoice = _voiceActive || _voiceClient != null || hadRefreshPending;
            bool hasNewWorkToInterrupt = _session?.HasActiveWorkForStop ?? false;
            if (_activeEmergencyStopTask is { IsCompleted: false } existing && !hasNewWorkToInterrupt && !hasLiveVoice)
            {
                existingTask = existing;
            }
            else
            {
                hadVoice = hasLiveVoice;
                detachedVoice = _voiceClient;
                _session?.InvalidateVoiceSessionGeneration(markSessionInactive: true);
                detachedVoiceCts = _voiceCts;
                _voiceClient = null;
                _voiceCts = null;
                _audioEngine = null;
                _voiceActive = false;
                previousStop = _stopVoiceTask;
                stopCueGen = ++_voiceCueGeneration;
                _activeEmergencyStopTask = stopTcs.Task;
                _stopVoiceTask = stopTcs.Task;
                interruptToken = _session?.BeginEmergencyInterruptSynchronously(reason);
                // R2 P1 #2: Fire IdleRecoveryCheckRequested strictly AFTER stopTcs.Task completes (including faults!)
                // so IsVoiceStartingOrStopping is guaranteed false when the HUD checks deferred recovery!
                _ = stopTcs.Task.ContinueWith(
                    _ => { if (!_disposed) IdleRecoveryCheckRequested?.Invoke(); },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        if (existingTask is not null)
            return existingTask;

        bool hadActiveTask = interruptToken?.HadActiveWork ?? false;

        try { detachedVoiceCts?.Cancel(); } catch { }

        if (hadVoice)
        {
            _audioMeterDispatchGate.Reset();
            _partialTranscriptTracker.Reset(clearSpeechActive: true);
            AudioLevelChanged?.Invoke(0.0, 0.0);
            VoiceDormancyChanged?.Invoke(false);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await ExecuteEmergencyStopCoreAsync(
                    reason,
                    detachedVoice,
                    detachedVoiceCts,
                    previousStop,
                    hadVoice,
                    hadActiveTask,
                    interruptToken,
                    stopCueGen).ConfigureAwait(false);
                stopTcs.TrySetResult();
            }
            catch (Exception ex)
            {
                stopTcs.TrySetException(ex);
            }
            finally
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_activeEmergencyStopTask, stopTcs.Task))
                        _activeEmergencyStopTask = null;
                }
            }
        });

        return stopTcs.Task;
    }

    private async Task ExecuteEmergencyStopCoreAsync(
        string reason,
        PersistentVoiceClient? detachedVoice,
        CancellationTokenSource? detachedVoiceCts,
        Task previousStop,
        bool hadVoice,
        bool hadActiveTask,
        AgentSession.EmergencyInterruptToken? interruptToken,
        long stopCueGen)
    {
        bool StillOwnsEpoch() => _session is null || interruptToken is null || _session.TurnEpoch == interruptToken.RevokedEpoch;

        InterruptNarration(NarrationInterruptReason.EscapeInterrupt);
        _prewarmCoordinator?.CancelAllPrewarmTasks();

        if (_session != null && interruptToken is not null)
            await _session.CompleteEmergencyInterruptAsync(interruptToken, reason).ConfigureAwait(false);

        // Close ONLY the voice instance detached by this EmergencyStop (never touching a newly started voice session!).
        try { await previousStop.ConfigureAwait(false); } catch { }
        if (detachedVoice != null)
        {
            _telemetry?.RecordEvent("voice_session_stopped", _session?.Snapshot.TurnId ?? 0, new Dictionary<string, object?>
            {
                ["reason"] = reason
            });
            try { await detachedVoice.StopVoiceTranscriptionAsync().ConfigureAwait(false); } catch { }
            detachedVoice.Dispose();
        }
        detachedVoiceCts?.Dispose();

        // PR #129: Interrupting an active turn preserves desktop annotations; stopping an idle voice session clears
        // desktop annotations via ClearDesktopAnnotationsByUser() ONLY while this stop still owns the turn epoch!
        if (reason != SessionUnavailable && hadVoice && !hadActiveTask && !_disposed && StillOwnsEpoch())
        {
            try
            {
                bool cleared = _session is not null
                    ? _session.ClearDesktopAnnotationsByUser()
                    : (_overlay?.ClearDesktopAnnotationsPreservingCanvases().Changed ?? false);
                if (cleared)
                    InterruptNarration(NarrationInterruptReason.ClearCommand);
            }
            catch { }
        }

        if (hadVoice && StillOwnsEpoch())
        {
            try { _session?.OnVoiceSessionStopped(triggerConsolidation: !_disposed && reason != SessionUnavailable); } catch { }
        }

        if (_desktop != null && StillOwnsEpoch())
            await _desktop.ReleaseAllHeldInputsAsync().ConfigureAwait(false);

        lock (_sync)
        {
            if (reason != SessionUnavailable && !_disposed && !_voiceActive && _voiceCueGeneration == stopCueGen)
            {
                if (hadActiveTask)
                    _voiceCuePlayer.Play(VoiceCueKind.Interrupt);
                else if (hadVoice)
                    _voiceCuePlayer.Play(VoiceCueKind.StopListening);
            }
        }

        TryFlushHtmlReplay();
        if (StillOwnsEpoch())
            RaiseSnapshot("已紧急停止，所有按住的键位已释放");
    }

    public Task ClearOverlaysAsync()
    {
        bool cleared = _session is not null
            ? _session.ClearDesktopAnnotationsByUser()
            : (_overlay?.ClearDesktopAnnotationsPreservingCanvases().Changed ?? false);
        if (cleared)
        {
            InterruptNarration(NarrationInterruptReason.ClearCommand);
            RaiseSnapshot(VoiceActive ? "正在聆听… · 已清除桌面标注" : "已清除全部桌面标注");
        }
        return Task.CompletedTask;
    }

    public void ResetConversation()
    {
        _voiceShortcut.Reset();
        CancelAccessCheck();
        InterruptNarration(NarrationInterruptReason.ClearCommand);
        _partialTranscriptTracker.Reset(clearSpeechActive: true);
        _prewarmCoordinator?.CancelAllPrewarmTasks();
        _session?.ResetSession();
        RaiseSnapshot("已开启新对话");
    }

    public void OpenMemoryNotesWindow(NotesWindowTab initialTab = NotesWindowTab.Memory)
    {
        if (_disposed)
            return;

        MemoryNotesWindowController controller;
        lock (_sync)
        {
            _memory ??= new VFSMemoryStore();
            if (_memoryNotesController is null)
            {
                _memoryNotesController = new MemoryNotesWindowController(_memory, _dispatcher);
                _memoryNotesController.MemoryStoreMutated += notices => _session?.OnMemoryStoreMutated(notices);
                _memoryNotesController.MemoryCleared += () => _session?.OnMemoryCleared();
            }
            controller = _memoryNotesController;
        }
        controller.Show(initialTab);
    }

    public string? OpenLogsAndReplayFolder()
    {
        string? reportPath = TryFlushHtmlReplay();
        string dir = TelemetryDirectory;
        Directory.CreateDirectory(dir);
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = reportPath != null && File.Exists(reportPath) ? reportPath : dir,
                UseShellExecute = true
            });
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
            }
            catch { }
        }
        return reportPath ?? dir;
    }

    private AgentSession EnsureSession()
    {
        OnnxSpeakerEmbeddingBackend? onnxBackendToInit = null;
        AgentSession createdOrExisting;
        lock (_sync)
        {
            // P1 #3: Strictly reject post-Dispose session/native-backend creation inside _sync
            // (serialized atomically with Dispose's `_disposed = true` + backend detachment!).
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session != null) return _session;

            string telemetryDir = _qaIsolatedTelemetryDir ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CopilotSkydive", "telemetry");

            _telemetry ??= _telemetryEnabled
                ? new TelemetryLogger(telemetryDir, saveFrames: true)
                : null;
            ITelemetrySink sink = _telemetry != null ? _telemetry : NullTelemetrySink.Instance;

            _memory ??= _qaIsolatedVfsDir is not null
                ? new VFSMemoryStore(_qaIsolatedVfsDir)
                : new VFSMemoryStore();
            if (_memoryNotesController is null)
            {
                _memoryNotesController = new MemoryNotesWindowController(_memory, _dispatcher);
                _memoryNotesController.MemoryStoreMutated += notices => _session?.OnMemoryStoreMutated(notices);
                _memoryNotesController.MemoryCleared += () => _session?.OnMemoryCleared();
            }

            _connection ??= AzureCliSignIn.Connect();
            SpeakerAdmissionRuntimeMode speakerAdmissionMode = SkydiveEnvConfig.ResolveSpeakerAdmissionMode();
            if (_model is null)
            {
                _model = new TerraResponsesClient(
                    _connection,
                    TerraClientOptions.FromEnvironment(
                        enableChaining: true,
                        defaultReasoningEffort: "none",
                        includeVoiceAdmissionRules: speakerAdmissionMode == SpeakerAdmissionRuntimeMode.Active),
                    sink,
                    vfsMemory: _memory,
                    prewarmConnection: AzureCliSignIn.Connect(cachedOnly: true));
                // PR #49: predict live active display picture geometry (cursor display -> pinned -> primary,
                // skipped under test harnesses) so cold-start Tier-1 KV Cache warmup matches Turn 1 byte-for-byte.
                if (ScreenCaptureService.PredictLiveActiveDisplayPictureGeometry(
                        _targetMonitorHandle,
                        foregroundHwnd: _desktop?.AppTracker.GetCurrentForegroundInfo().Hwnd ?? 0) is { } predicted)
                {
                    _ = _model.SyncPictureGeometry(
                        predicted.Width,
                        predicted.Height,
                        predicted.DisplayPointsPerPixel,
                        _cursorSpeed);
                }
            }
            else if (_model.Options.IncludeVoiceAdmissionRules)
            {
                speakerAdmissionMode = SpeakerAdmissionRuntimeMode.Active;
            }
            else if (speakerAdmissionMode == SpeakerAdmissionRuntimeMode.Active)
            {
                speakerAdmissionMode = SpeakerAdmissionRuntimeMode.Shadow;
            }
            if (_prewarmCoordinator is null)
            {
                _prewarmCoordinator = new ModelPrewarmCoordinator(_model);
                _prewarmCoordinator.MarkConnected(triggerBackgroundPrewarm: true);
            }
            _memoryConsolidator ??= new MemoryConsolidator(
                _memory,
                _connection,
                sink,
                enabled: _qaConfig is null && MemoryConsolidator.ResolveEnabledFromEnvironment(),
                rateLimitGate: _model.RateLimitGate);
            if (_desktop is null)
            {
                _desktop = new DesktopEnvironmentAdapter(_dispatcher);
                _desktop.CaptureService.IsCaptureBlocked = () => ScreenAccessDenied || !_screenAccessEnabled;
                _desktop.CaptureService.AccessDenied += OnCaptureAccessDenied;
            }
            _desktop.OwnInput.HotKeys = _registeredHotKeys;
            _desktop.OwnInput.TrackVoiceShortcut = PushToTalkEnabled;
            if (_qaSandboxPolicy is not null)
            {
                _desktop.ActionGate.QaSandboxPolicy = _qaSandboxPolicy;
                _desktop.ActionGate.SandboxBlocked += (target, reason) =>
                    _telemetry?.RecordEvent("qa.sandbox_blocked", _session?.Snapshot.TurnId ?? 0, new Dictionary<string, object?>
                    {
                        ["target"] = target,
                        ["reason"] = reason
                    });
            }
            _desktop.CursorSpeed = _cursorSpeed;
            _desktop.TargetMonitorHandle = _targetMonitorHandle;
            _desktop.ComposerBoundsProvider = _composerBoundsProvider;
            _desktop.CaptureService.ExcludeFromSettleDiffProvider = () => _overlayCapturable ? _desktop.GetComposerExclusionRect() : null;
            _desktop.CaptureService.SecondaryExcludeFromSettleDiffProvider = () => _overlayCapturable ? _narrationCapsule?.GetPhysicalBounds() : null;
            _desktop.CaptureService.EnsureOverlayPublishedForCaptureAsync = (ct, onBeforeDwmFlush) =>
                _overlay?.EnsurePersistentOverlaysPublishedForCaptureAsync(ct, onBeforeDwmFlush) ?? Task.FromResult(false);
            _desktop.CaptureService.HasPendingOverlayPublish = () =>
                _overlay?.HasPendingOverlayPublish == true;
            _overlay ??= new OverlayPresenter(_dispatcher)
            {
                OverlayCapturable = _overlayCapturable,
                ClickEffectStyle = _clickEffectStyle
            };
            _overlay.OverlayCapturable = _overlayCapturable;
            _overlay.ClickEffectStyle = _clickEffectStyle;
            if (_overlay.FaceTrackerForTesting is null)
                _overlay.ConfigureFaceTracking(_desktop.CaptureService);
            _overlay.ExternalAppPidProvider = _desktop.AppTracker.GetActiveExternalAppPid;
            _overlay.SetActiveExternalAppPid(_desktop.AppTracker.GetActiveExternalAppPid());
            _desktop.AppTracker.ActiveExternalAppChanged += pid => _overlay?.SetActiveExternalAppPid(pid);
            _overlay.AnswerStyleChanged += style => AnswerStyleChanged?.Invoke(style);
            _overlay.SystemEnvironmentCursorDismissed += reason =>
            {
                _desktop?.NotifyDisplayTopologyChanged();
                if (_desktop?.CursorSession is { } cs)
                {
                    long ep = cs.Dismiss(reason, out _);
                    _overlay?.DismissCursorsForEpoch(ep);
                }
            };

            _archive ??= new ScreenHistoryArchive(Path.Combine(telemetryDir, "archive"));

            _speakerProfileStore ??= WindowsPrivateSpeakerProfileStorage.CreateStore(
                storagePath: _qaConfig is not null
                    ? Path.Combine(telemetryDir, "qa-speaker-profiles.json")
                    : null,
                configuration: SpeakerProfileStore.Configuration.FromEnv(),
                loadFromDisk: _qaConfig is null);
            _activeCallHintDetector ??= new ActiveCallHintDetector(WindowsActiveCallHintSnapshotCollector.CollectLiveSnapshot);
            // v1.81.0 (#136/#143/#187): Lightweight ONNX CAM++ backend constructed inside _sync;
            // background initialization runs off-lock after _sync exits (zero startup blocking; safe fallback if model/DLL absent).
            if (_qaConfig is null && SkydiveEnvConfig.ResolveSpeakerEmbeddingEnabled())
            {
                if (_onnxSpeakerBackend is null)
                {
                    _onnxSpeakerBackend = OnnxSpeakerEmbeddingBackend.CreateFromEnv();
                    onnxBackendToInit = _onnxSpeakerBackend;
                }
            }
            var speakerEngine = SpeakerEmbeddingEngine.FromEnv(availableBackend: _onnxSpeakerBackend);
            bool dualRailEnabled = SkydiveEnvConfig.ResolveDualRailDiarizationEnabled();
            _speakerAudioTap ??= new VoiceSpeakerAudioTap(
                speakerEngine,
                _speakerProfileStore,
                dualRailEnabled: dualRailEnabled,
                deviceBucketProvider: () => _audioEngine?.ActiveDeviceBucket ?? AudioDeviceBucket.Unknown,
                    routeEpochProvider: () => _audioEngine?.ActiveRouteEpoch ?? 0UL,
                    liveSlidingWindowEnabled: speakerAdmissionMode == SpeakerAdmissionRuntimeMode.Active);
            _dualRailClient ??= new DualRailDiarizationClient(
                DualRailDiarizationConfiguration.FromEnv(),
                connection: _connection,
                telemetry: sink);

            var session = new AgentSession(
                _model,
                SkydiveWireProtocol.Default,
                _desktop,
                _overlay,
                sink,
                _archive,
                _memory,
                new AgentSessionOptions
                {
                    MaxStepsPerTurn = SkydiveEnvConfig.ResolveMaxContinuationTurns(),
                    ContinuationSpeechHoldMs = SkydiveEnvConfig.ResolveContinuationSpeechHoldMs(),
                    VisualKvWarmupEnabled = SkydiveEnvConfig.ResolveVisualKvWarmupEnabled(),
                    MaxCommandsPerBatch = 100,
                    MaxContinuationScreenshots = 5,
                    SettleMaxWaitMs = 900,
                    AllowDesktopControl = _desktopControlEnabled,
                    VoiceInteractionMode = _voiceInteractionMode,
                    PushToTalkEnabled = _voiceInteractionMode == VoiceInteractionMode.PushToTalk,
                    VoiceHoldEnabled = SkydiveEnvConfig.ResolveVoiceHoldEnabled(),
                    ReplyActionOrder = _model.EffectiveReplyActionOrder,
                    SpeakerAdmissionMode = speakerAdmissionMode,
                    DualRailDiarizationEnabled = dualRailEnabled,
                    EnableAutoCaptureOnTurnStart = true
                },
                memoryConsolidator: _memoryConsolidator,
                // v1.80.0 (#187/#190): Decouple voice router / decision sidecar from _telemetryEnabled so disabling
                // telemetry never silently drops an explicitly configured local Gemma or cloud voice router
                // (sink already falls back to NullTelemetrySink.Instance; QA isolation stays intact!).
                cloudDecision: _qaConfig is null
                    ? CloudDecisionSidecar.FromEnvironment(() => AzureCliSignIn.Connect(cachedOnly: true), sink, _desktop.TryGetDecisionApp)
                    : null,
                speakerEmbeddingEngine: speakerEngine,
                speakerProfileStore: _speakerProfileStore,
                speakerAudioTap: _speakerAudioTap,
                dualRailDiarizationClient: _dualRailClient,
                activeCallHintDetector: _activeCallHintDetector);

            session.IsTextComposingProvider = () => _isTextComposing;
            session.MemoryStoreMutated += () => _memoryNotesController?.RefreshMemoryFromDisk();
            session.ScreenAccessEnabled = _screenAccessEnabled;
            session.DesktopControlEnabled = _desktopControlEnabled;
            session.SnapshotChanged += snap =>
            {
                // Ensure any open streaming narration capsule exits streaming mode (stopping its 60ms hover timer)
                // when a turn ends via Error / Interrupted / Idle / Listening without finalizing the stream.
                if (_narrationIsStreaming &&
                    snap.State is AgentSessionState.Error or AgentSessionState.Interrupted or AgentSessionState.Idle or AgentSessionState.Listening)
                {
                    InterruptNarration(NarrationInterruptReason.EscapeInterrupt);
                }
                var merged = snap with { VoiceActive = _voiceActive };
                SnapshotChanged?.Invoke(merged);
            };
            session.TranscriptFeedback.Changed += feedback => TranscriptFeedbackChanged?.Invoke(feedback);
            session.VoiceTurnCompleted += report =>
            {
                if (report is null || report.TurnId <= 0)
                    return;
                TryFlushHtmlReplay();
                if (report.StopReason is { } reason && reason.StartsWith("error:", StringComparison.Ordinal))
                {
                    DispatchError($"执行失败：{reason[6..]}");
                }
                else if (!string.IsNullOrWhiteSpace(report.FinalSay))
                {
                    string admittedUserText = !string.IsNullOrWhiteSpace(report.EffectiveUserInput)
                        ? report.EffectiveUserInput
                        : string.Empty;
                    if (!string.IsNullOrEmpty(admittedUserText))
                        _memoryNotesController?.AppendHistory(admittedUserText, report.FinalSay);
                    if (!string.Equals(report.FinalSay.Trim(), _lastShownNarrationText, StringComparison.Ordinal))
                    {
                        bool hasVisualOverlay = !string.IsNullOrWhiteSpace(_overlay?.DescribeVisibleOverlays());
                        byte[]? backdrop = session.LatestBackdropJpeg ?? session.LatestCapturedFrame?.EffectiveBackdropJpeg;
                        bool usesLightPill = BackdropContrastResolver.ResolveNarrationUsesLightPill(backdrop);
                        ShowNarration(report.FinalSay, hasVisualAnswer: hasVisualOverlay, isMidTask: false, usesLightPill: usesLightPill, isStreaming: false);
                        DispatchMessage(report.FinalSay);
                    }
                }
            };
            session.NarrationUpdated += OnSessionNarrationUpdated;
            session.SayUpdated += text =>
            {
                DispatchMessage(text);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    string trimmedSay = text.Trim();
                    if (!string.Equals(trimmedSay, _lastStreamingProseText, StringComparison.Ordinal))
                    {
                        bool hasVisualOverlay = !string.IsNullOrWhiteSpace(_overlay?.DescribeVisibleOverlays());
                        bool midTask = session.Snapshot.State is AgentSessionState.Thinking or AgentSessionState.Executing or AgentSessionState.Observing;
                        byte[]? backdrop = session.LatestBackdropJpeg ?? session.LatestCapturedFrame?.EffectiveBackdropJpeg;
                        bool usesLightPill = BackdropContrastResolver.ResolveNarrationUsesLightPill(backdrop);
                        ShowNarration(trimmedSay, hasVisualAnswer: hasVisualOverlay, isMidTask: midTask, usesLightPill: usesLightPill, isStreaming: false);
                    }
                }
                else
                {
                    _lastStreamingProseText = null;
                    InterruptNarration(NarrationInterruptReason.NewTask);
                }
            };

            _session = session;

            try
            {
                if (_telemetry is not null)
                {
                    SkydiveEnvConfig.RecordStartupConfigTelemetry(
                        _telemetry,
                        SkydiveEnvConfig.LoadCurrentSnapshot(),
                        _model.Options.Model,
                        session.ReplyActionOrder);
                }
            }
            catch
            {
                // Best-effort telemetry only; never leave session construction disrupted.
            }

            createdOrExisting = _session;
        }

        // Kick off CAM++ ONNX background initialization strictly OUTSIDE _sync (never stalls UI or audio startup).
        onnxBackendToInit?.StartBackgroundInitialize();
        return createdOrExisting;
    }

    private string? TryFlushHtmlReplay()
    {
        try { return _telemetry?.GenerateHtmlReport(); }
        catch { return null; }
    }

    private void DispatchMessage(string message) =>
        LiveMessageChanged?.Invoke(message);

    private void DispatchError(string message) =>
        ErrorMessageChanged?.Invoke(message);

    private void RaiseSnapshot(string statusText)
    {
        var current = _session?.Snapshot;
        var snap = current != null
            ? current with
            {
                StatusText = statusText,
                VoiceActive = _voiceActive,
                DesktopControlEnabled = _desktopControlEnabled,
                ScreenAccessEnabled = _screenAccessEnabled
            }
            : new AgentHudSnapshot(
                _voiceActive ? AgentSessionState.Listening : AgentSessionState.Idle,
                statusText,
                string.Empty,
                string.Empty,
                0,
                0,
                Array.Empty<string>(),
                _voiceActive,
                _desktopControlEnabled,
                _screenAccessEnabled);
        SnapshotChanged?.Invoke(snap);
    }

    private bool ResolveCachedNarrationUsesLightPill(byte[]? backdrop)
    {
        if (backdrop is null || backdrop.Length == 0)
            return false;
        if (ReferenceEquals(backdrop, _lastNarrationBackdropRef))
            return _lastNarrationUsesLightPill;

        bool usesLightPill = BackdropContrastResolver.ResolveNarrationUsesLightPill(backdrop);
        _lastNarrationBackdropRef = backdrop;
        _lastNarrationUsesLightPill = usesLightPill;
        return usesLightPill;
    }

    private void OnSessionNarrationUpdated(ProseNarrationEvent ev)
    {
        if (_disposed || string.IsNullOrWhiteSpace(ev.Text))
            return;

        string trimmed = ev.Text.Trim();
        byte[]? backdrop = ev.BackdropFrame?.EffectiveBackdropJpeg ?? _session?.LatestBackdropJpeg;
        if (ev.IsStreaming)
        {
            _lastStreamingProseText = trimmed;
            bool usesLightPill = ResolveCachedNarrationUsesLightPill(backdrop);
            ShowNarration(trimmed, ev.HasFormalVisualAnswer, ev.IsTurnContinuing, usesLightPill, isStreaming: true);
        }
        else if (string.Equals(_lastStreamingProseText, trimmed, StringComparison.Ordinal))
        {
            CompleteNarrationStream(ev.HasFormalVisualAnswer, ev.IsTurnContinuing);
        }
        else
        {
            _lastStreamingProseText = trimmed;
            bool usesLightPill = ResolveCachedNarrationUsesLightPill(backdrop);
            ShowNarration(trimmed, ev.HasFormalVisualAnswer, ev.IsTurnContinuing, usesLightPill, isStreaming: false);
        }
    }

    private void ShowNarration(
        string text,
        bool hasVisualAnswer,
        bool isMidTask,
        bool usesLightPill = false,
        bool isStreaming = false)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        _lastShownNarrationText = text.Trim();
        _narrationIsStreaming = isStreaming;
        _ = _dispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            _narrationCapsule ??= new NarrationCapsuleWindow { Capturable = _overlayCapturable };
            _narrationCapsule.ShowNarration(text, hasVisualAnswer, isMidTask, _targetMonitorHandle, usesLightPill, isStreaming);
        });
    }

    private void CompleteNarrationStream(bool hasVisualAnswer, bool isMidTask)
    {
        _narrationIsStreaming = false;
        _lastStreamingProseText = null;
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        _ = _dispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            _narrationCapsule?.CompleteNarrationStream(hasVisualAnswer, isMidTask);
        });
    }

    private void InterruptNarration(NarrationInterruptReason reason)
    {
        _narrationIsStreaming = false;
        _lastStreamingProseText = null;
        _lastShownNarrationText = null;
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        _ = _dispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            _narrationCapsule?.Interrupt(reason);
        });
    }

    public void Dispose()
    {
        OnnxSpeakerEmbeddingBackend? detachedOnnxBackend;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            detachedOnnxBackend = _onnxSpeakerBackend;
            _onnxSpeakerBackend = null;
        }
        CancelAccessCheck();
        _onboarding.Dispose();
        if (_desktop is not null)
            _desktop.CaptureService.AccessDenied -= OnCaptureAccessDenied;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _voiceForwardingGate.DisableAndAdvance();

        bool wasVoiceActive = _voiceClient != null;
        if (wasVoiceActive)
        {
            try
            {
                _telemetry?.RecordEvent("voice_session_stopped", _session?.Snapshot.TurnId ?? 0, new Dictionary<string, object?>
                {
                    ["reason"] = "disposed"
                });
            }
            catch { }
        }

        try { _voiceCts?.Cancel(); } catch { }
        try { _voiceClient?.Dispose(); } catch { }
        try { _voiceCts?.Dispose(); } catch { }
        try { _speakerAudioTap?.Dispose(); } catch { }
        try { detachedOnnxBackend?.Dispose(); } catch { }
        try { _dualRailClient?.Dispose(); } catch { }
        try { _voiceCuePlayer.Dispose(); } catch { }
        _partialTranscriptTracker.Reset(clearSpeechActive: true);
        try { _prewarmCoordinator?.Disconnect(); } catch { }
        try { _prewarmCoordinator?.Dispose(); } catch { }
        try { _narrationCapsule?.Dispose(); } catch { }
        try { _memoryNotesController?.Dispose(); } catch { }
        try { _session?.Dispose(); } catch { }
        try { _memoryConsolidator?.Dispose(); } catch { }
        try { _overlay?.StopFaceTracking(); } catch { }
        try { _desktop?.ReleaseAllHeldInputsAsync().GetAwaiter().GetResult(); } catch { }
        try { _desktop?.Dispose(); } catch { }
        try { _overlay?.Dispose(); } catch { }
        try { _model?.Dispose(); } catch { }
        try { _telemetry?.GenerateHtmlReport(); } catch { }
        try { _telemetry?.Dispose(); } catch { }
    }
}
