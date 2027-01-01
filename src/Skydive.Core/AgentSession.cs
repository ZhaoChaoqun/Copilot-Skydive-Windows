using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Skydive.Core;

public sealed class AgentSessionOptions
{
    /// <summary>Maximum LLM continuation turns per user request (default 150; 0 = unlimited, aligned with macOS 9d392ed / PR #126).</summary>
    public int MaxStepsPerTurn { get; set; } = SkydiveEnvConfig.DefaultMaxContinuationTurns;
    /// <summary>Bounded continuation-boundary hold window (ms) for active follow-up voice speech (`SKYDIVE_CONTINUATION_SPEECH_HOLD_MS`, macOS #170 + #173 default `2800ms`; `0` disables).</summary>
    public double ContinuationSpeechHoldMs { get; set; } = SkydiveEnvConfig.ResolveContinuationSpeechHoldMs();
    /// <summary>Brief UI settle wait (ms) after a commit key (`press enter`/`return`/`ctrl+enter`) before continuation screenshot (`SKYDIVE_POST_ENTER_SETTLE_MS`, macOS #196 default `350ms`; `0` disables).</summary>
    public double PostEnterSettleMs { get; set; } = SkydiveEnvConfig.ResolvePostEnterSettleMs();
    /// <summary>Enables speech-start static-desktop visual KV cache warmup and exact screenshot reuse (`SKYDIVE_VISUAL_KV_WARMUP`, macOS #168 + #173, default `true`).</summary>
    public bool VisualKvWarmupEnabled { get; set; } = SkydiveEnvConfig.ResolveVisualKvWarmupEnabled();
    /// <summary>Per-batch command safety cap (default 100; 0 = unlimited, aligned with macOS 9d392ed &amp; 00e911e).</summary>
    public int MaxCommandsPerBatch { get; set; } = 100;
    public int MaxContinuationScreenshots { get; set; } = 5;
    public int SettleMaxWaitMs { get; set; } = 900;
    public bool RequireScreenAccessForDesktop { get; set; } = true;
    public bool AllowDesktopControl { get; set; } = true;
    public bool EnableAutoCaptureOnTurnStart { get; set; } = true;
    public int PrefetchedFrameMaxAgeMs { get; set; } = 2000;
    /// <summary>Inter-command transition pacing (80ms after click/hotkey, 30ms between non-rapid press/text, 0ms rapid press).</summary>
    public bool EnableInterCommandPacing { get; set; } = true;
    public int ClickOrHotkeySettleMs { get; set; } = 80;
    public int KeystrokeSettleMs { get; set; } = 30;
    /// <summary>Windows Search (`Win+S` / `hotkey search`) overlay focus verification timeout (PR #32 Issue #29).</summary>
    public int SearchLauncherVerificationTimeoutMs { get; set; } = 350;
    /// <summary>Windows Search overlay focus verification poll interval (PR #32 Issue #29).</summary>
    public int SearchLauncherVerificationPollIntervalMs { get; set; } = 25;
    /// <summary>Enables isolated Partial ASR speculative inference with Final verification gate (default true, `SKYDIVE_SPECULATIVE_PARTIAL_ASR`, PR #53).</summary>
    public bool SpeculativePartialAsrEnabled { get; set; } = SkydiveEnvConfig.ResolveSpeculativePartialAsrEnabled();
    public JevMode JevMode { get; set; } = SkydiveEnvConfig.ResolveJevMode();
    public bool PushToTalkEnabled { get; set; }
    /// <summary>Opt-in client-side VAD commit barrier (`SKYDIVE_VOICE_HOLD_ENABLED`, default `false`, macOS PR #150 / #146).</summary>
    public bool VoiceHoldEnabled { get; set; } = SkydiveEnvConfig.ResolveVoiceHoldEnabled();
    /// <summary>
    /// Controls narration vs. action ordering in system prompt (`SKYDIVE_REPLY_ACTION_ORDER`, default `action_before_reply`, macOS PR #175).
    /// When null, <see cref="AgentSession"/> inherits the frozen value from <see cref="TerraResponsesClient.Options"/> when backed by Terra,
    /// or resolves <c>SKYDIVE_REPLY_ACTION_ORDER</c> from the environment.
    /// </summary>
    public ReplyActionOrder? ReplyActionOrder { get; set; }
    /// <summary>Default voice interaction mode (`SKYDIVE_VOICE_INTERACTION_MODE`, macOS PR #139).</summary>
    public VoiceInteractionMode VoiceInteractionMode { get; set; } = SkydiveEnvConfig.ResolveVoiceInteractionMode();
    /// <summary>
    /// Runtime speaker admission enforcement (`SKYDIVE_SPEAKER_ADMISSION_MODE`: off|shadow|active, default shadow, macOS PR #139).
    /// When null, <see cref="AgentSession"/> resolves <c>SKYDIVE_SPEAKER_ADMISSION_MODE</c> from the environment and
    /// synchronizes static Active rules into <see cref="IAgentModelClient.SyncSystemPromptOptions"/>.
    /// </summary>
    public SpeakerAdmissionRuntimeMode? SpeakerAdmissionMode { get; set; }
    /// <summary>Opt-in selective Dual-Rail cloud diarization (`SKYDIVE_DUAL_RAIL_DIARIZATION_ENABLED`, default false, macOS PR #139).</summary>
    public bool DualRailDiarizationEnabled { get; set; } = SkydiveEnvConfig.ResolveDualRailDiarizationEnabled();
    /// <summary>Whether telemetry events may include short raw text previews (false redacts `discarded_preview` as `&lt;redacted:N&gt;`, PR #53).</summary>
    public bool KeepTelemetryText { get; set; } = true;
    /// <summary>Near-field utterance peak linear RMS floor for voice/speculative gating (PR #39 / #53).</summary>
    public double VadMinUtterancePeakRms { get; set; } = SkydiveEnvConfig.ResolveVadMinUtterancePeakRms();
    /// <summary>Stricter near-field peak RMS floor required to barge in on an active turn (PR #39).</summary>
    public double VadActiveTurnMinPeakRms { get; set; } = SkydiveEnvConfig.ResolveVadActiveTurnMinPeakRms();
}

public sealed record AgentTurnReport(
    int TurnId,
    bool Completed,
    bool Interrupted,
    bool BudgetExhausted,
    string FinalSay,
    int StepsExecuted,
    int ToolCallsExecuted,
    string? StopReason,
    string? EffectiveUserInput = null,
    string? EffectiveUtteranceId = null);

public sealed partial class AgentSession : IDisposable
{
    private static readonly HashSet<string> DesktopControlToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "move", "click", "hold", "release", "text", "press_keys", "hotkey",
        "scroll", "open_app", "open_url", "list_windows", "focus_window",
        "read_clipboard", "write_clipboard", "confirm", "confirm.cancel"
    };

    private static readonly HashSet<string> ScreenCaptureToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "see_screen", "zoom"
    };

    private readonly record struct KeyboardFocusLoss(string Reason, KeyboardDeliveryState Delivery)
    {
        public string DeliveryState => Delivery.ToWireTag();

        public string RecoveryHint =>
            $"Keyboard focus lost ({Reason}, delivery_state={DeliveryState}). " +
            "Inspect the fresh screen and left-click the intended target, call focus_window, or re-verify Search with hotkey search before typing, pasting, or submitting.";
    }

    private sealed record TurnOpenedSearchState(
        long TurnEpoch,
        nint WindowHandle,
        int ProcessId,
        nint DisplayHandle,
        bool DeliveredQueryText,
        long VerifiedFocusGeneration);

    private sealed class TurnRunState(long epoch, int turnId, CancellationTokenSource cts, Func<double> monotonicNow, string visualGoal)
    {
        public long Epoch { get; } = epoch;
        public int TurnId { get; } = turnId;
        public CancellationTokenSource Cts { get; } = cts;
        public volatile string? InterruptReason;
        public VisualProgressTracker VisualProgress { get; set; } = new(visualGoal);
        public string? DeliveredVisualSummary;
        public long ActiveStepUserClearedNoticeRevision;
        public long StartedDesktopClearRevision;
        public bool VisualActionsFinished;
        public SteeringInbox SteeringInbox { get; } = new();
        public EffectLedger EffectLedger { get; } = new();
        public ExecutionPermit Permit { get; set; } = new(epoch, monotonicNow);
        public PendingActionReview? Review { get; set; }
        /// <summary>
        /// Non-null while a named <see cref="VoiceBrakeIntentKind.BrakeAndSteer"/> Final preflight is
        /// gating an active yielding steering window on THIS exact turn instance: blocks
        /// <c>CanDeliverSteeringLocked</c> from minting an open permit until Final either enqueues
        /// cooperative steering or hard-revokes this turn (zero timers, strictly scoped to this turn!).
        /// </summary>
        public bool FromVoice { get; init; }
        public int VoiceCompletionNotified;
        public string? PreflightSteeringBrakeUid { get; set; }
        public PhysicalInputGate? PhysicalInput { get; set; }
        public volatile PhysicalYieldFence? PhysicalYield;
        public volatile CommandInputScope InputDemand;
        public Task PhysicalRelease { get; set; } = Task.CompletedTask;
        public CancellationTokenSource? StepCts { get; set; }
        public bool YieldRequested { get; set; }
        public ulong? YieldingResponseGeneration { get; set; }
        public bool ExecutingNonSleepCommand { get; set; }
        public bool AcceptingSteering { get; set; } = true;
        public bool HardRevoked { get; set; }
        public string? InitialVoiceUtteranceId { get; set; }
        public string? EffectiveUserInput { get; set; }
        public string? EffectiveUtteranceId { get; set; }
        /// <summary>
        /// P0 #1/#2/#3: Per-turn confirmation state strictly bound to THIS TurnRunState (never reads mutable global
        /// coordinator plan that mute/disconnect/stale-CompleteTurn can clear, and NEVER flips true on a revised dirty
        /// Final until the revised dirty continuation step actually dispatches!).
        /// </summary>
        public bool SpeechConfirmedForDispatchedGoal { get; set; } = true;
        public HashSet<string> ActiveFollowUpSpeechUids { get; } = new(StringComparer.Ordinal);
        public HashSet<string> TimedOutFollowUpSpeechUids { get; } = new(StringComparer.Ordinal);
        public TaskCompletionSource<bool>? ContinuationSpeechHoldWaiter { get; set; }
    }

    private readonly record struct PreActionSleepBaseline(int? Pid, StreamThumbnailSample? Sample, long ScreenAccessRevision);

    private readonly IAgentModelClient _model;
    private readonly IWireProtocol _wire;
    private readonly IDesktopEnvironment _desktop;
    private readonly IOverlayPresenter _overlay;
    private readonly ITelemetrySink _telemetry;
    private readonly IScreenArchive _archive;
    private readonly IMemoryStore _memory;
    private readonly MemoryConsolidator? _memoryConsolidator;
    private readonly CloudDecisionSidecar? _cloudDecision;
    private readonly string? _userCustomInstructions;
    private readonly AgentSessionOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<double> _monotonicNowProvider;
    private readonly Stopwatch _sessionClock = Stopwatch.StartNew();
    private readonly TaskQueueState _tasks = new();
    private readonly TurnEpochCoordinator _epochCoordinator = new();
    private readonly AdaptiveWaitController _waitController;
    private readonly SessionCaptureCoordinator _captureCoordinator;
    private readonly DesktopOverlayProjector _overlayProjector;
    private readonly TranscriptHudModel _transcriptFeedback = new();

    public TaskQueueState Tasks => _tasks;
    public AdaptiveWaitController WaitController => _waitController;
    public SessionCaptureCoordinator CaptureCoordinator => _captureCoordinator;
    public DesktopOverlayProjector OverlayProjector => _overlayProjector;
    public MemoryConsolidator? MemoryConsolidator => _memoryConsolidator;
    /// <summary>Leaf observable for immediate &lt;200ms live transcript &amp; turn acknowledgement HUD feedback (zero SnapshotChanged fanout, PR #50).</summary>
    public TranscriptHudModel TranscriptFeedback => _transcriptFeedback;

    private readonly object _turnControlGate = new();
    private readonly object _snapshotGate = new();
    private readonly object _memoryGate = new();
    private readonly SemaphoreSlim _turnExecutionLock = new(1, 1);

    private TurnRunState? _activeTurn;
    private AgentHudSnapshot _snapshot;
    private int _turnCounter;
    private bool _screenAccessEnabled = true;
    private long _screenAccessRevision;
    private CancellationTokenSource _screenAccessCts = new();
    private bool _desktopControlEnabled;
    private bool _disposed;
    private string? _lastInterruptedActionSummary;
    private readonly LateReceiptEpochRouter _lateReceiptRouter = new();
    internal LateReceiptEpochRouter LateReceiptRouterForTesting => _lateReceiptRouter;
    private int _lastSyncedPictureWidth;
    private int _lastSyncedPictureHeight;
    private double? _lastSyncedPointsPerPixel;
    private CursorSpeedPreset? _lastSyncedCursorSpeedPreset;

    // PR #45: Cross-session memory read/write closed-loop + async consolidator state
    private string? _frozenMemorySnapshot;
    private ulong _memoryRevision;
    private readonly List<string> _pendingMemoryUpdateNotices = [];
    private readonly List<MemoryTrajectoryRecord> _unconsolidatedTrajectories = [];
    private string _activeTurnUserPrompt = string.Empty;
    private readonly List<string> _activeTurnFrontmostApps = [];
    private readonly List<MemoryExecutedCommand> _activeTurnExecutedMemoryCommands = [];
    private bool _activeTurnAppliedLongTermMemoryPatch;
    private bool _activeTurnAppliedAnyVfsPatch;
    private int _activeTurnPatchSummariesCount;
    private Task? _memoryConsolidationTask;
    private CancellationTokenSource? _memoryConsolidationCts;
    private ulong _memoryConsolidationTaskId;
    private ulong _memoryClearEpoch;
    private int _consolidationRetryCount;
    private const int MaxConsolidationRetries = 3;
    private readonly Dictionary<Guid, (CancellationTokenSource Cts, Task Task)> _pendingVfsPatchTasks = [];

    // Keep original timestamps and UIDs in one place through deferral, replay and unacted barge-in.
    private readonly UnactedVoiceFragmentBuffer _unactedVoiceBuffer = new();
    private readonly Func<DateTimeOffset> _voiceClock;
    private string? _activeTurnInputSource;
    private string? _activeTurnTaskId;

    // PR #50: Monotonic TTFT latency telemetry milestones & live streaming ink text1 dismissal state
    private readonly object _latencyGate = new();
    private double? _activeTurnLatencyOrigin;
    private double? _lastSpeechStoppedAtMonotonic;
    private double _activeTurnLastMilestoneMs;
    private bool _activeTurnLoggedTtfAcknowledge;
    private bool _activeTurnLoggedTtfMeaningful;
    private bool _activeTurnLoggedTtfAction;

    // PR #108: Visual progress & provisional 3-stage handoff (pending -> provisional -> committed)
    private sealed class VisualProgressTracker
    {
        private readonly List<string> _recent = new(5);
        private readonly HashSet<WireCommand> _recordedCommands = new(ReferenceEqualityComparer.Instance);
        private readonly string _originalRequestQuoted;

        public VisualProgressTracker(string request = "")
        {
            string trimmed = (request ?? string.Empty).Trim();
            if (trimmed.Length > 160)
                trimmed = trimmed[..160];
            _originalRequestQuoted = JsonSerializer.Serialize(trimmed);
        }

        public int Count { get; private set; }
        public bool Paused { get; set; }

        public bool Record(WireCommand cmd)
        {
            if (!_recordedCommands.Add(cmd))
                return false;

            Paused = false;
            var sb = new StringBuilder(64);
            sb.Append(cmd.ToolName);
            switch (cmd.Action)
            {
                case DrawShapeAction shape:
                    sb.Append(' ').Append(shape.Kind);
                    if (shape.Gesture != InkGestureKind.Stroke)
                        sb.Append(' ').Append(shape.Gesture.ToString().ToLowerInvariant());
                    if (shape.InkPoints is { Count: > 0 } inkPts)
                    {
                        var lastInk = inkPts[^1];
                        if (lastInk.IsAbsolute)
                            sb.Append(FormattableString.Invariant($" at {lastInk.X:0},{lastInk.Y:0}"));
                    }
                    else if (shape.Points is { Count: > 0 } pts)
                    {
                        var last = pts[^1];
                        sb.Append(FormattableString.Invariant($" at {last.X:0},{last.Y:0}"));
                    }
                    if (!string.IsNullOrWhiteSpace(shape.CanvasId))
                        sb.Append(" on ").Append(TruncateId(shape.CanvasId));
                    if (!string.IsNullOrWhiteSpace(shape.Id))
                        sb.Append(" id ").Append(TruncateId(shape.Id));
                    break;
                case CanvasAction canvas:
                    sb.Append(' ').Append(canvas.Operation);
                    if (!string.IsNullOrWhiteSpace(canvas.Id))
                        sb.Append(" id ").Append(TruncateId(canvas.Id));
                    break;
                case PlatterAction platter:
                    if (!string.IsNullOrWhiteSpace(platter.CanvasId))
                        sb.Append(" on ").Append(TruncateId(platter.CanvasId));
                    if (!string.IsNullOrWhiteSpace(platter.Id))
                        sb.Append(" id ").Append(TruncateId(platter.Id));
                    break;
                case LabelAction label:
                    if (label.IsInkText)
                        sb.Append(" text1");
                    if (!string.IsNullOrWhiteSpace(label.CanvasId))
                        sb.Append(" on ").Append(TruncateId(label.CanvasId));
                    if (!string.IsNullOrWhiteSpace(label.Id))
                        sb.Append(" id ").Append(TruncateId(label.Id));
                    break;
                case InkBackgroundAction bg:
                    sb.Append(' ').Append(bg.Gesture.ToString().ToLowerInvariant());
                    break;
                case EraserAction eraser:
                    if (eraser.Gesture != InkGestureKind.Stroke)
                        sb.Append(' ').Append(eraser.Gesture.ToString().ToLowerInvariant());
                    if (!string.IsNullOrWhiteSpace(eraser.CanvasId))
                        sb.Append(" on ").Append(TruncateId(eraser.CanvasId));
                    break;
            }

            Count++;
            if (_recent.Count == 5)
                _recent.RemoveAt(0);
            _recent.Add(sb.ToString());
            return true;
        }

        public string BuildSummary() =>
            $"Original request (already started, do not replay completed steps): {_originalRequestQuoted}. " +
            $"Visual commands applied: {Count} (latest: {string.Join(", ", _recent)}).";

        private static string TruncateId(string id)
        {
            string trimmed = id.Trim();
            return trimmed.Length <= 32 ? trimmed : trimmed[..32];
        }
    }

    public const string UserClearedAnnotationsNotice =
        "User cleared desktop shapes, labels and ink. Tools reset. Start with absolute coordinates.";

    private readonly object _visualProgressGate = new();
    private readonly AsyncLocal<TurnRunState?> _visualMutationTurn = new();
    private string? _pendingVisualSummary;
    private long _desktopClearRevision;
    private string? _pendingUserClearedNotice;
    private long _pendingUserClearedNoticeRevision;

    internal string? PendingVisualSummaryForTesting
    {
        get { lock (_visualProgressGate) return _pendingVisualSummary; }
    }

    internal string? PendingUserClearedNoticeForTesting
    {
        get { lock (_visualProgressGate) return _pendingUserClearedNotice; }
    }

    internal long CurrentDesktopClearRevision
    {
        get { lock (_visualProgressGate) return _desktopClearRevision; }
    }

    /// <summary>
    /// True when the session has an active turn or pending single-track voice work
    /// (unified Stop/Double-Escape busy predicate, macOS PR #129 + #190).
    /// </summary>
    public bool HasActiveWorkForStop => HasActiveTurn || _voiceCoordinator.HasPendingWork;

    /// <summary>
    /// True when any desktop overlay annotation or active ink tool/background tint is present outside open floating Canvases.
    /// </summary>
    public bool HasDesktopAnnotations => _overlayProjector.HasDesktopAnnotations;

    /// <summary>
    /// Canonical user-initiated clear-all for desktop annotations (HUD button, Tray menu, idle Double-Escape, idle voice stop):
    /// clears desktop shapes/labels/platters/highlights/cards/ink &amp; resets active ink tools while preserving open floating Canvas
    /// windows and conversation KV cache. Only emits the one-shot model notice and invalidates prewarmed/speculative state
    /// when something was actually cleared (macOS PR #129).
    /// </summary>
    public bool ClearDesktopAnnotationsByUser()
    {
        var result = _overlayProjector.ClearDesktopAnnotationsPreservingCanvasesSafe();
        if (!result.Changed)
            return false;

        // PR #129 R1 P1 #7/#8: NEVER wildcard an empty RemovedStreamingIds list (which would swallow a preserved
        // floating Canvas's active streaming text!). Only latch dismissal for streaming IDs actually removed.
        if (result.RemovedStreamingIds.Count > 0)
        {
            var removedSet = new HashSet<string>(result.RemovedStreamingIds, StringComparer.OrdinalIgnoreCase);
            lock (_streamingPreviewGate)
            {
                if (_activeStreamingInkTextId is { } activeId &&
                    removedSet.Contains(InkTextRecord.FormatSyncId(activeId)))
                {
                    _activeStreamingInkTextId = null;
                    _activeStreamingInkTextLastPreview = null;
                    _dismissedStreamingText1 = true;
                    _dismissedStreamingInkTextIds.Add(activeId);
                }

                foreach (var inFlightId in _inFlightFinalizingStreamingInkTextIds)
                {
                    if (removedSet.Contains(InkTextRecord.FormatSyncId(inFlightId)))
                        _dismissedStreamingInkTextIds.Add(inFlightId);
                }
            }
        }

        // PR #129 R1 P1 #5: Linearize _desktopClearRevision publication with SubmitTurnCoreAsync's
        // _turnControlGate adoption check (preserving canonical lock order _turnControlGate -> _visualProgressGate).
        lock (_turnControlGate)
        {
            lock (_visualProgressGate)
            {
                long rev = ++_desktopClearRevision;
                _pendingVisualSummary = null;
                _pendingUserClearedNotice = UserClearedAnnotationsNotice;
                _pendingUserClearedNoticeRevision = rev;
            }
        }

        _captureCoordinator.InvalidatePrewarmedFrames();
        return true;
    }

    /// <summary>
    /// 3-tier Double-Escape handler (macOS PR #129):
    /// 1) composing text → ignored;
    /// 2) busy (active turn or speculative turn) → interrupts active turn ONLY (preserving desktop annotations);
    /// 3) idle with desktop annotations → calls <see cref="ClearDesktopAnnotationsByUser"/> (preserving floating Canvases &amp; voice session);
    /// 4) idle with empty desktop → no-op.
    /// </summary>
    public async Task<DoubleEscapeOutcome> HandleDoubleEscapeAsync(bool isTextComposing, CancellationToken ct = default)
    {
        if (isTextComposing)
            return DoubleEscapeOutcome.IgnoredComposing;

        if (HasActiveWorkForStop)
        {
            await InterruptAsync("double_escape").ConfigureAwait(false);
            return DoubleEscapeOutcome.InterruptedActiveTurn;
        }

        if (ClearDesktopAnnotationsByUser())
            return DoubleEscapeOutcome.ClearedDesktopAnnotations;

        return DoubleEscapeOutcome.NoOp;
    }

    // PR #50 + PR #129 R1 P1 #7: Active + in-flight finalizing streaming ink text1 tracking & non-resurrection
    private readonly object _streamingPreviewGate = new();
    private Guid? _activeStreamingInkTextId;
    private PartialInkText1Preview? _activeStreamingInkTextLastPreview;
    private bool _dismissedStreamingText1;
    private readonly HashSet<Guid> _inFlightFinalizingStreamingInkTextIds = [];
    private readonly HashSet<Guid> _dismissedStreamingInkTextIds = [];
    private string? _streamedPartialProse;

    // PR #53: Deterministic monotonic responseGeneration tracking
    private ulong? _activeResponseGeneration;

    private readonly ReplyActionOrder _replyActionOrder;
    public ReplyActionOrder ReplyActionOrder => _replyActionOrder;

    internal ulong? ActiveResponseGenerationForTesting { get { lock (_turnControlGate) return _activeResponseGeneration; } }

    public AgentSession(
        IAgentModelClient model,
        IWireProtocol wire,
        IDesktopEnvironment desktop,
        IOverlayPresenter overlay,
        ITelemetrySink telemetry,
        IScreenArchive archive,
        IMemoryStore memory,
        AgentSessionOptions? options = null,
        Func<DateTimeOffset>? clock = null,
        MemoryConsolidator? memoryConsolidator = null,
        string? userCustomInstructions = null,
        Func<double>? monotonicNowProvider = null,
        CloudDecisionSidecar? cloudDecision = null,
        SpeakerEmbeddingEngine? speakerEmbeddingEngine = null,
        SpeakerProfileStore? speakerProfileStore = null,
        VoiceAdmissionPolicy? voiceAdmissionPolicy = null,
        RecentAmbientBuffer? recentAmbientBuffer = null,
        VoiceSpeakerAudioTap? speakerAudioTap = null,
        DualRailDiarizationClient? dualRailDiarizationClient = null,
        ActiveCallHintDetector? activeCallHintDetector = null)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _wire = wire ?? throw new ArgumentNullException(nameof(wire));
        _desktop = desktop ?? throw new ArgumentNullException(nameof(desktop));
        _overlay = overlay ?? throw new ArgumentNullException(nameof(overlay));
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        _archive = archive ?? throw new ArgumentNullException(nameof(archive));
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _memoryConsolidator = memoryConsolidator;
        _cloudDecision = cloudDecision;
        _model.RateLimitRetryScheduled += OnModelRateLimitRetryScheduled;
        _userCustomInstructions = string.IsNullOrWhiteSpace(userCustomInstructions) ? null : userCustomInstructions.Trim();
        _options = options ?? new AgentSessionOptions();
        _replyActionOrder = _options.ReplyActionOrder
            ?? _model.DefaultReplyActionOrder
            ?? SkydiveEnvConfig.ResolveReplyActionOrder();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _monotonicNowProvider = monotonicNowProvider ?? DefaultMonotonicSeconds;
        // Preserve compatibility with callers setting only PushToTalkEnabled = true.
        if (_options.PushToTalkEnabled && _options.VoiceInteractionMode != VoiceInteractionMode.PushToTalk)
            _options.VoiceInteractionMode = VoiceInteractionMode.PushToTalk;
        else if (_options.VoiceInteractionMode == VoiceInteractionMode.PushToTalk)
            _options.PushToTalkEnabled = true;
        _voiceInteractionMode = _options.VoiceInteractionMode;
        SpeakerAdmissionRuntimeMode resolvedAdmissionMode =
            _options.SpeakerAdmissionMode ?? SkydiveEnvConfig.ResolveSpeakerAdmissionMode();
        Volatile.Write(ref _speakerAdmissionModeRaw, (int)resolvedAdmissionMode);
        _model.SyncSystemPromptOptions(_replyActionOrder, resolvedAdmissionMode == SpeakerAdmissionRuntimeMode.Active);
        _speakerEmbeddingEngine = speakerEmbeddingEngine ?? new SpeakerEmbeddingEngine(UnavailableSpeakerEmbeddingBackend.Instance);
        _speakerProfileStore = speakerProfileStore ?? new SpeakerProfileStore(
            Path.Combine(Path.GetTempPath(), $"skydive-speaker-profiles-session-{Guid.NewGuid():N}.json"),
            SpeakerProfileStore.Configuration.FromEnv(),
            loadFromDisk: false);
        _voiceAdmissionPolicy = voiceAdmissionPolicy ?? new VoiceAdmissionPolicy();
        _routerRecentAmbientBuffer = new RouterRecentAmbientBuffer(clock: _monotonicNowProvider);
        _activeCallHintDetector = activeCallHintDetector ?? new ActiveCallHintDetector();
        if (speakerAudioTap is not null)
        {
            _speakerAudioTap = speakerAudioTap;
            _ownsSpeakerTap = false;
        }
        else
        {
            _speakerAudioTap = new VoiceSpeakerAudioTap(
                _speakerEmbeddingEngine,
                _speakerProfileStore,
                dualRailEnabled: _options.DualRailDiarizationEnabled,
                nowProvider: _monotonicNowProvider,
                liveSlidingWindowEnabled: resolvedAdmissionMode == SpeakerAdmissionRuntimeMode.Active);
            _ownsSpeakerTap = true;
        }
        if (dualRailDiarizationClient is not null)
        {
            _dualRailClient = dualRailDiarizationClient;
            _ownsDualRailClient = false;
        }
        else
        {
            _dualRailClient = new DualRailDiarizationClient(
                new DualRailDiarizationConfiguration(enabled: _options.DualRailDiarizationEnabled),
                telemetry: _telemetry);
            _ownsDualRailClient = true;
        }
        var voiceOrigin = DateTimeOffset.UtcNow;
        long timestamp = Stopwatch.GetTimestamp();
        _voiceClock = clock ?? (() => voiceOrigin + Stopwatch.GetElapsedTime(timestamp));
        _unactedVoiceBuffer.Evicted += OnVoiceFragmentsEvicted;
        _waitController = new AdaptiveWaitController(_epochCoordinator, _desktop, _telemetry, _options);
        _captureCoordinator = new SessionCaptureCoordinator(_desktop, _overlay, _telemetry, _options, _clock)
        {
            OnVisualWarmupInvalidated = () => _model.CancelVisualKvWarmup()
        };
        _overlayProjector = new DesktopOverlayProjector(_overlay);
        _overlayProjector.StreamingInkTextDismissed += HandleStreamingInkTextDismissed;

        if (_memory is VFSMemoryStore vfs)
        {
            string snap = vfs.ReadLongTermMemorySnapshotSync();
            _frozenMemorySnapshot = string.IsNullOrWhiteSpace(snap) ? null : snap.Trim();
        }

        _desktopControlEnabled = _options.AllowDesktopControl;
        _overlay.PersistentVisualMutated += OnOverlayPersistentVisualMutated;
        _snapshot = new AgentHudSnapshot(
            State: AgentSessionState.Idle,
            StatusText: "Ready",
            LiveSayText: string.Empty,
            LiveTranscript: string.Empty,
            TurnId: 0,
            StepCount: 0,
            HeldInputs: Array.Empty<string>(),
            VoiceActive: false,
            DesktopControlEnabled: _desktopControlEnabled,
            ScreenAccessEnabled: _screenAccessEnabled);
        InitializeSingleTrackVoiceCoordinator();
    }

    public AgentHudSnapshot Snapshot
    {
        get
        {
            lock (_snapshotGate)
                return _snapshot;
        }
    }

    public event Action<AgentHudSnapshot>? SnapshotChanged;

    public event Action<string>? SayUpdated;

    public event Action<ProseNarrationEvent>? NarrationUpdated;

    public event Action? MemoryStoreMutated;

    public ulong MemoryRevision { get { lock (_memoryGate) return _memoryRevision; } }
    public string? FrozenMemorySnapshot { get { lock (_memoryGate) return _frozenMemorySnapshot; } }
    internal IReadOnlyList<string> PendingMemoryUpdateNotices { get { lock (_memoryGate) return _pendingMemoryUpdateNotices.ToArray(); } }
    internal IReadOnlyList<MemoryTrajectoryRecord> UnconsolidatedTrajectories { get { lock (_memoryGate) return _unconsolidatedTrajectories.ToArray(); } }
    internal int UnactedVoiceFragmentCount { get { lock (_turnControlGate) return _unactedVoiceBuffer.Count; } }

    /// <summary>Queues single-line Tier-2 `[Memory updated]` notices for the next turn without mutating Tier-1.</summary>
    public void QueueMemoryUpdateNotices(IEnumerable<string> notices)
    {
        if (notices is null)
            return;
        lock (_memoryGate)
        {
            bool addedAny = false;
            foreach (string raw in notices)
            {
                string trimmed = (raw ?? string.Empty).Trim();
                if (trimmed.Length == 0)
                    continue;
                if (_pendingMemoryUpdateNotices.Count == 0 ||
                    !string.Equals(_pendingMemoryUpdateNotices[^1], trimmed, StringComparison.Ordinal))
                {
                    _pendingMemoryUpdateNotices.Add(trimmed);
                    addedAny = true;
                }
            }
            if (addedAny)
                unchecked { _memoryRevision++; }
            if (_pendingMemoryUpdateNotices.Count > 12)
                _pendingMemoryUpdateNotices.RemoveRange(0, _pendingMemoryUpdateNotices.Count - 12);
        }
    }

    internal (IReadOnlyList<string> Notices, int Count) PeekMemoryUpdateNotices()
    {
        lock (_memoryGate)
            return (_pendingMemoryUpdateNotices.ToArray(), _pendingMemoryUpdateNotices.Count);
    }

    internal void ConsumePeekedMemoryUpdateNotices(int count)
    {
        if (count <= 0)
            return;
        lock (_memoryGate)
        {
            int remove = Math.Min(count, _pendingMemoryUpdateNotices.Count);
            if (remove > 0)
                _pendingMemoryUpdateNotices.RemoveRange(0, remove);
        }
    }

    internal IReadOnlyList<string> ConsumeMemoryUpdateNotices()
    {
        lock (_memoryGate)
        {
            if (_pendingMemoryUpdateNotices.Count == 0)
                return [];
            var result = _pendingMemoryUpdateNotices.ToArray();
            _pendingMemoryUpdateNotices.Clear();
            return result;
        }
    }

    public void OnMemoryStoreMutated(IEnumerable<string> notices)
    {
        QueueMemoryUpdateNotices(notices);
        lock (_memoryGate)
            unchecked { _memoryRevision++; }
        MemoryStoreMutated?.Invoke();
    }

    /// <summary>
    /// Cancels in-flight background consolidation AND pending inline VFS patch tasks, advances the clear epoch,
    /// invalidates the frozen memory snapshot &amp; pending notices, and updates the model's memory prefix so
    /// Clear-All can NEVER be resurrected or leak deleted facts into the next turn (aligned with macOS PR #45).
    /// </summary>
    public void OnMemoryCleared()
    {
        CancelMemoryConsolidation(clearBufferedTrajectories: true);
        CancellationTokenSource[] pendingCts;
        lock (_memoryGate)
        {
            pendingCts = _pendingVfsPatchTasks.Values.Select(static v => v.Cts).ToArray();
            _pendingVfsPatchTasks.Clear();
            _pendingMemoryUpdateNotices.Clear();
            _frozenMemorySnapshot = null;
            unchecked { _memoryClearEpoch++; }
            unchecked { _memoryRevision++; }
        }
        foreach (var cts in pendingCts)
            TryCancel(cts);
        _model.ResetConversation(rotateCacheKey: true);
        MemoryStoreMutated?.Invoke();
    }

    internal void CancelMemoryConsolidation(bool clearBufferedTrajectories)
    {
        CancellationTokenSource? ctsToCancel;
        lock (_memoryGate)
        {
            unchecked { _memoryConsolidationTaskId++; }
            ctsToCancel = _memoryConsolidationCts;
            _memoryConsolidationCts = null;
            _memoryConsolidationTask = null;
            _consolidationRetryCount = 0;
            if (clearBufferedTrajectories)
                _unconsolidatedTrajectories.Clear();
        }
        TryCancel(ctsToCancel);
    }

    internal void AddTrajectoryForTesting(MemoryTrajectoryRecord record)
    {
        lock (_memoryGate)
        {
            _unconsolidatedTrajectories.Add(record);
            if (_unconsolidatedTrajectories.Count > 12)
                _unconsolidatedTrajectories.RemoveRange(0, _unconsolidatedTrajectories.Count - 12);
        }
    }

    public void OnVoiceSessionStopped(bool triggerConsolidation = true)
    {
        InvalidateVoiceSessionGeneration(markSessionInactive: true);
        // P0 #1: Revoke/interrupt any still-unconfirmed partial turn BEFORE clearing coordinator state
        // (confirmed active turns continue unaffected!).
        CancelUnconfirmedActiveTurnOnVoiceEnd("voice_session_stopped_unconfirmed");
        lock (_voiceStateGate)
        {
            _voiceMuted = false;
            Volatile.Write(ref _voiceMutedFlag, 0);
        }
        ClearAllPartialBrakes(markResolved: true);
        ReleaseVoiceHolds(discard: true);
        WakeContinuationSpeechHoldWaiter(clearFollowUpUids: true);

        bool hadActive = HasActiveTurn;
        ResetVoiceAdmissionState(resetSessionClusters: true);
        IReadOnlyList<string> endedUids = _voiceCoordinator.RetireAllWorkAndReset(clearCompletedAnchor: true, clearAmbient: false);
        MarkUtterancesResolved(endedUids);
        ClearPendingVoiceTranscriptionHud(cancelAwaitingFinal: !hadActive);

        // PR #150: Do NOT prematurely record or wipe an active running turn's memory trajectory when the voice
        // session stops or faults without cancelling the turn — CompleteTurn / InterruptInternalAsync owns settlement!
        if (triggerConsolidation)
            _ = ScheduleMemoryConsolidationIfNeeded(isSessionEnding: true);
    }

    internal async Task ApplyVfsPatchBlockForTesting(string patchText) =>
        _ = await ApplyVfsPatchBlockAsync(patchText, captureEpoch: TurnEpoch, syncTurnState: true).ConfigureAwait(false);

    private Task<ToolExecutionResult> ApplyVfsPatchBlockAsync(string patchText, long captureEpoch, bool syncTurnState)
    {
        lock (_turnControlGate)
            _unactedVoiceBuffer.Clear();

        if (_memory is not VFSMemoryStore vfsStore)
            return Task.FromResult(ToolExecutionResult.Failure("apply_patch.unsupported", "VFS memory store is not configured."));

        var patchId = Guid.NewGuid();
        var patchCts = new CancellationTokenSource();
        ulong clearEpochAtSchedule;
        lock (_memoryGate)
            clearEpochAtSchedule = _memoryClearEpoch;
        ulong longTermGenAtSchedule = vfsStore.CurrentLongTermGeneration();
        var gateTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<ToolExecutionResult> task = Task.Run(async () =>
        {
            await gateTcs.Task.ConfigureAwait(false);
            try
            {
                lock (_memoryGate)
                {
                    if (_memoryClearEpoch != clearEpochAtSchedule || patchCts.IsCancellationRequested)
                        return ToolExecutionResult.Failure("apply_patch.cancelled", "Memory was cleared before patch could be applied.");
                }

                var summary = await ApplyPatchProcessor.ApplyAsync(
                    patchText,
                    vfsStore,
                    patchCts.Token,
                    expectedLongTermGeneration: longTermGenAtSchedule).ConfigureAwait(false);

                lock (_memoryGate)
                {
                    if (_memoryClearEpoch != clearEpochAtSchedule || patchCts.IsCancellationRequested)
                        return ToolExecutionResult.Failure("apply_patch.cancelled", "Memory was cleared while applying patch.");
                }

                if (summary.EffectiveMemoryNotices.Count > 0)
                    QueueMemoryUpdateNotices(summary.EffectiveMemoryNotices);

                lock (_memoryGate)
                    unchecked { _memoryRevision++; }

                MemoryStoreMutated?.Invoke();
                _telemetry.RecordEvent("vfs_patch_applied", Snapshot.TurnId, new Dictionary<string, object?>
                {
                    ["summary"] = summary.Description
                });

                if (syncTurnState && captureEpoch == TurnEpoch)
                {
                    lock (_memoryGate)
                    {
                        _activeTurnAppliedAnyVfsPatch = true;
                        _activeTurnPatchSummariesCount++;
                        if (summary.MutatedLongTermMemory)
                            _activeTurnAppliedLongTermMemoryPatch = true;
                    }
                }

                return ToolExecutionResult.Success(JsonSerializer.Serialize(new
                {
                    ok = true,
                    tool = "apply_patch",
                    summary = summary.Description
                }));
            }
            catch (OperationCanceledException)
            {
                // Cancelled cleanly by OnMemoryCleared() — do not resurrect cleared memories.
                return ToolExecutionResult.Failure("apply_patch.cancelled", "Memory patch was cancelled.");
            }
            catch (Exception ex)
            {
                _telemetry.RecordEvent("vfs_patch_error", Snapshot.TurnId, new Dictionary<string, object?>
                {
                    ["error"] = ex.Message
                });
                return ToolExecutionResult.Failure("apply_patch.error", ex.Message);
            }
            finally
            {
                lock (_memoryGate)
                    _pendingVfsPatchTasks.Remove(patchId);
                patchCts.Dispose();
            }
        });

        lock (_memoryGate)
        {
            _pendingVfsPatchTasks[patchId] = (patchCts, task);
        }
        gateTcs.TrySetResult();

        return task;
    }

    private void ClearActiveTurnTrajectoryWithoutRecording()
    {
        lock (_memoryGate)
        {
            _activeTurnUserPrompt = string.Empty;
            _activeTurnFrontmostApps.Clear();
            _activeTurnExecutedMemoryCommands.Clear();
            _activeTurnAppliedLongTermMemoryPatch = false;
            _activeTurnAppliedAnyVfsPatch = false;
            _activeTurnPatchSummariesCount = 0;
        }
    }

    private void RecordActiveTurnTrajectoryIfNonEmpty(bool interrupted)
    {
        lock (_memoryGate)
        {
            string prompt = _activeTurnUserPrompt.Trim();
            if (prompt.Length == 0 && _activeTurnExecutedMemoryCommands.Count == 0)
                return;

            var record = new MemoryTrajectoryRecord(
                UserPrompt: prompt,
                FrontmostApps: _activeTurnFrontmostApps.ToArray(),
                ExecutedCommands: _activeTurnExecutedMemoryCommands.ToArray(),
                Interrupted: interrupted,
                AppliedLongTermMemoryPatch: _activeTurnAppliedLongTermMemoryPatch,
                Timestamp: _clock());
            _unconsolidatedTrajectories.Add(record);
            if (_unconsolidatedTrajectories.Count > 12)
                _unconsolidatedTrajectories.RemoveRange(0, _unconsolidatedTrajectories.Count - 12);

            _activeTurnUserPrompt = string.Empty;
            _activeTurnFrontmostApps.Clear();
            _activeTurnExecutedMemoryCommands.Clear();
            _activeTurnAppliedLongTermMemoryPatch = false;
            _activeTurnAppliedAnyVfsPatch = false;
            _activeTurnPatchSummariesCount = 0;
        }
    }

    private static bool IsRetryableConsolidationSkipReason(string? skipReason)
    {
        if (string.IsNullOrEmpty(skipReason))
            return false;
        return skipReason is "cooldown" or "rate_limit_cooldown" or "in_flight" or "error" or "http_429" ||
               skipReason.StartsWith("http_5", StringComparison.Ordinal);
    }

    internal Task? ScheduleMemoryConsolidationIfNeeded(bool isSessionEnding)
    {
        if (_memoryConsolidator is null || !_memoryConsolidator.IsEnabled)
            return null;

        MemoryTrajectoryRecord[] batch;
        MemoryConsolidationReason reason;
        ulong taskId;
        ulong clearEpochAtSchedule;
        var consolidationCts = new CancellationTokenSource();

        lock (_memoryGate)
        {
            if (_unconsolidatedTrajectories.Count == 0)
            {
                consolidationCts.Dispose();
                return null;
            }

            var evaluated = MemoryConsolidationTrigger.Evaluate(_unconsolidatedTrajectories, isSessionEnding);
            if (evaluated is null)
            {
                consolidationCts.Dispose();
                return null;
            }

            if (_memoryConsolidationTask is not null && !_memoryConsolidationTask.IsCompleted)
            {
                consolidationCts.Dispose();
                return _memoryConsolidationTask;
            }

            reason = evaluated.Value;
            batch = _unconsolidatedTrajectories.ToArray();
            _unconsolidatedTrajectories.Clear();
            unchecked { _memoryConsolidationTaskId++; }
            taskId = _memoryConsolidationTaskId;
            clearEpochAtSchedule = _memoryClearEpoch;
            _memoryConsolidationCts = consolidationCts;
        }

        var consolidator = _memoryConsolidator;
        Task task = Task.Run(async () =>
        {
            try
            {
                lock (_memoryGate)
                {
                    if (_memoryConsolidationTaskId != taskId || _memoryClearEpoch != clearEpochAtSchedule || consolidationCts.IsCancellationRequested)
                        return;
                }

                var result = await consolidator.ConsolidateAsync(batch, reason, consolidationCts.Token).ConfigureAwait(false);
                bool shouldReschedule = false;
                bool didMutate = false;

                lock (_memoryGate)
                {
                    if (_memoryConsolidationTaskId != taskId || _memoryClearEpoch != clearEpochAtSchedule)
                        return;
                    _memoryConsolidationTask = null;
                    if (ReferenceEquals(_memoryConsolidationCts, consolidationCts))
                        _memoryConsolidationCts = null;

                    if (result.Skipped && IsRetryableConsolidationSkipReason(result.SkipReason))
                    {
                        bool isCooldownOrInFlight = result.SkipReason is "cooldown" or "rate_limit_cooldown" or "in_flight";
                        if (isCooldownOrInFlight || _consolidationRetryCount < MaxConsolidationRetries)
                        {
                            if (!isCooldownOrInFlight)
                                _consolidationRetryCount++;
                            _unconsolidatedTrajectories.InsertRange(0, batch);
                            if (_unconsolidatedTrajectories.Count > 12)
                                _unconsolidatedTrajectories.RemoveRange(0, _unconsolidatedTrajectories.Count - 12);
                        }
                        else
                        {
                            _consolidationRetryCount = 0;
                        }
                        return;
                    }

                    _consolidationRetryCount = 0;
                    if (result.DidMutate)
                    {
                        didMutate = true;
                        unchecked { _memoryRevision++; }
                    }
                    if (_unconsolidatedTrajectories.Count > 0 && !(result.Skipped && result.SkipReason == "disabled"))
                        shouldReschedule = true;
                }

                if (didMutate)
                {
                    QueueMemoryUpdateNotices(result.NoticeLines);
                    MemoryStoreMutated?.Invoke();
                }

                if (shouldReschedule)
                    _ = ScheduleMemoryConsolidationIfNeeded(isSessionEnding: false);
            }
            finally
            {
                lock (_memoryGate)
                {
                    if (_memoryConsolidationTaskId == taskId)
                        _memoryConsolidationTask = null;
                    if (ReferenceEquals(_memoryConsolidationCts, consolidationCts))
                        _memoryConsolidationCts = null;
                }
                consolidationCts.Dispose();
            }
        });

        lock (_memoryGate)
        {
            if (_memoryConsolidationTaskId == taskId)
                _memoryConsolidationTask = task;
        }

        return task;
    }

    public CapturedFrame? LatestCapturedFrame => _captureCoordinator.LatestCapturedFrame;

    /// <summary>Uncomposed primary display JPEG preserved across multi-display composition (Issue #27).</summary>
    public byte[]? LatestBackdropJpeg => _captureCoordinator.LatestBackdropJpeg;

    /// <summary>Active captured display handle published strictly after coordinate &amp; overlay sync (Issue #35).</summary>
    public nint ActiveCapturedDisplayHandle => _captureCoordinator.ActiveCapturedDisplayHandle;

    /// <summary>Single-use summary of external OS actions executed by an interrupted prior turn (Issue #29).</summary>
    internal string? LastInterruptedActionSummary { get { lock (_turnControlGate) return _lastInterruptedActionSummary; } }

    public bool ScreenAccessEnabled
    {
        get
        {
            lock (_snapshotGate)
                return _screenAccessEnabled;
        }
        set
        {
            CancellationTokenSource? revokedScreenCts = null;
            lock (_snapshotGate)
            {
                if (_screenAccessEnabled == value)
                    return;
                if (!value)
                {
                    _screenAccessRevision++;
                    _cloudDecision?.Reset();
                    revokedScreenCts = _screenAccessCts;
                    _screenAccessCts = new CancellationTokenSource();
                }
                _screenAccessEnabled = value;
            }

            if (revokedScreenCts is not null)
                TryCancel(revokedScreenCts);

            if (!value)
            {
                InvalidatePendingReviewAndSteering();
                _captureCoordinator.InvalidatePrewarmedFrames();
            }

            UpdateSnapshot(s => s with { ScreenAccessEnabled = value });
        }
    }

    private bool TryReadScreenAccessRevision(out long revision) =>
        TryReadScreenAccessRevision(out revision, out _);

    private bool TryReadScreenAccessRevision(out long revision, out CancellationToken revocationToken)
    {
        lock (_snapshotGate)
        {
            revision = _screenAccessRevision;
            revocationToken = _screenAccessCts.Token;
            return _screenAccessEnabled;
        }
    }

    private bool IsScreenAccessStillValid(long expectedRevision)
    {
        lock (_snapshotGate)
            return _screenAccessEnabled && _screenAccessRevision == expectedRevision;
    }

    private bool AreOutboundImagesAuthorized(IReadOnlyList<FrameAttachment> images, long? imagesAccessRevision)
    {
        if (images.Count == 0)
            return true;
        return imagesAccessRevision is { } rev && IsScreenAccessStillValid(rev);
    }

    public bool DesktopControlEnabled
    {
        get
        {
            lock (_snapshotGate)
                return _desktopControlEnabled;
        }
        set
        {
            lock (_snapshotGate)
            {
                if (_desktopControlEnabled == value)
                    return;
                if (!value)
                {
                    _cloudDecision?.Reset();
                }
                _desktopControlEnabled = value;
            }

            if (!value)
                InvalidatePendingReviewAndSteering();
            // Changing DesktopControlEnabled alters BuildEnabledTools() and therefore Tier-1 instructions;
            // invalidate any warmed visual KV candidate so no stale-instructions warmup survives.
            ClearWarmedSpeechStartFrame();
            UpdateSnapshot(s => s with { DesktopControlEnabled = value });
        }
    }

    public long TurnEpoch => _epochCoordinator.CurrentEpoch;

    private long AdvanceTurnEpoch()
    {
        _cloudDecision?.Reset();
        return _epochCoordinator.Advance();
    }

    public bool HasActiveTurn
    {
        get
        {
            lock (_turnControlGate)
                return _activeTurn is not null;
        }
    }

    public Task PreFetchVoiceFrameAsync(CancellationToken ct = default, long? onsetRevision = null) =>
        _captureCoordinator.PreFetchVoiceFrameAsync(
            Snapshot.TurnId,
            () =>
            {
                bool enabled = TryReadScreenAccessRevision(out long rev, out CancellationToken revokeCt);
                return (enabled, rev, revokeCt);
            },
            ct,
            onsetRevision,
            onCapturedAsync: MaybeLaunchSpeechStartVisualKvWarmupAsync);

    public void ClearWarmedSpeechStartFrame() => _captureCoordinator.ClearWarmedSpeechStartFrame();

    internal WarmedSpeechStartFrame? WarmedSpeechStartFrameForTesting => _captureCoordinator.WarmedSpeechStartFrameSnapshot;

    private string BuildTurnSystemInstructions(CapturedFrame? frame, bool summaryOnly = false)
    {
        IReadOnlyList<string> enabledTools = BuildEnabledTools(summaryOnly);
        return _wire.BuildSystemPrompt(
            enabledTools,
            frame?.ImageWidth ?? 0,
            frame?.ImageHeight ?? 0,
            visibleOverlaysSummary: null,
            memorySnapshot: FrozenMemorySnapshot,
            userCustomInstructions: _userCustomInstructions,
            includeVoiceAdmissionRules: IsActiveSpeakerAdmissionEnabled,
            replyActionOrder: _replyActionOrder);
    }

    /// <summary>
    /// Computes DIP points-per-picture-pixel matching WPF <c>OverlayPresenter</c> (<c>(effectiveDesktopWidth / dpiScale) / ImageWidth</c>,
    /// using the zoomed ROI's mapped desktop width on zoomed frames) so Tier-2 <c>points_per_pixel</c> and
    /// <c>default_text1_px</c> stay accurate across mixed-DPI monitors and zoom captures (macOS PR #185 + Codex R1 P2 #2).
    /// </summary>
    internal static double? ResolveDisplayPointsPerPixelForTier2(CapturedFrame? frame)
    {
        if (frame is null || frame.ImageWidth <= 0 || !frame.DesktopBounds.IsValid)
            return null;
        double desktopWidth = frame.DesktopBounds.Width;
        if (frame.IsZoomed &&
            frame.ZoomRegionInFullImage is { IsValid: true } roi &&
            frame.FullImageWidth > 0 &&
            frame.FullImageHeight > 0 &&
            (roi.Left > 0 || roi.Top > 0 || roi.Width < frame.FullImageWidth || roi.Height < frame.FullImageHeight))
        {
            var fullMap = new ScreenshotMap(
                frame.FullImageWidth,
                frame.FullImageHeight,
                frame.DesktopBounds.Left,
                frame.DesktopBounds.Top,
                frame.DesktopBounds.Width,
                frame.DesktopBounds.Height);
            if (fullMap.TryMapRegion(roi, out var zoomedDesktop) && zoomedDesktop.IsValid)
                desktopWidth = zoomedDesktop.Width;
        }
        double dpiScale = double.IsFinite(frame.DpiScale) && frame.DpiScale >= 0.75 ? frame.DpiScale : 1.0;
        double ppp = (desktopWidth / dpiScale) / frame.ImageWidth;
        return double.IsFinite(ppp) && ppp > 0 ? ppp : null;
    }

    private void LogSessionVisualKvWarmupSkipped(string reason)
    {
        _telemetry.RecordEvent("terra.visual_kv_warmup_done", Snapshot.TurnId, new Dictionary<string, object?>
        {
            ["status_code"] = 0,
            ["elapsed_ms"] = 0,
            ["duration_ms"] = 0,
            ["input_tokens"] = 0,
            ["cached_tokens"] = 0,
            ["output_tokens"] = 0,
            ["skipped_reason"] = reason
        });
    }

    private async ValueTask<StreamThumbnailSample?> SampleMotionThumbnailAuthorizedAsync(
        long expectedScreenAccessRevision,
        CancellationToken revocationCt,
        CancellationToken ct)
    {
        if (!IsScreenAccessStillValid(expectedScreenAccessRevision))
            return null;
        using var linked = revocationCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, revocationCt)
            : CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var sample = await _desktop.SampleMotionThumbnailAsync(linked.Token).ConfigureAwait(false);
            return IsScreenAccessStillValid(expectedScreenAccessRevision) ? sample : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !IsScreenAccessStillValid(expectedScreenAccessRevision))
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private Task MaybeLaunchSpeechStartVisualKvWarmupAsync(
        CapturedFrame frame,
        DateTimeOffset onsetCaptureStartedAt,
        StreamThumbnailSample? preSample,
        StreamThumbnailSample? postSample,
        int onsetPid,
        nint onsetWindowHandle,
        nint onsetDisplayHandle,
        long desktopRevision,
        long screenAccessRevision,
        long visualGeneration,
        long onsetRevision,
        CancellationToken ct)
    {
        if (!_options.VisualKvWarmupEnabled)
        {
            ClearWarmedSpeechStartFrame();
            LogSessionVisualKvWarmupSkipped("disabled");
            return Task.CompletedTask;
        }
        if (frame.Jpeg is not { Length: > 0 } || ct.IsCancellationRequested)
            return Task.CompletedTask;
        // PR #168 R1 P2 #11 + PR #185: Ephemeral unnamed desktop ink text1 pills are cleared at formal turn start
        // (changing captured pixels); skip visual warmup cleanly.
        if (_overlayProjector.HasEphemeralDesktopInkTexts)
        {
            _captureCoordinator.ClearWarmedSpeechStartFrameIfMatching(visualGeneration, onsetRevision);
            LogSessionVisualKvWarmupSkipped("ephemeral_overlay");
            return Task.CompletedTask;
        }

        long onsetEpoch;
        bool voiceEligible;
        bool turnBusy;
        lock (_voiceStateGate)
        {
            voiceEligible = _voiceSessionActive && !_voiceMuted && _voiceUtteranceActive && !_awaitingVoiceUtteranceFinal;
            lock (_turnControlGate)
            {
                onsetEpoch = TurnEpoch;
                turnBusy = _activeTurn is not null;
            }
        }
        if (turnBusy)
        {
            LogSessionVisualKvWarmupSkipped("active_turn");
            return Task.CompletedTask;
        }
        if (!voiceEligible || !IsScreenAccessStillValid(screenAccessRevision))
            return Task.CompletedTask;

        IReadOnlyList<StreamThumbnailSample> recentSamples = _desktop.GetRecentStreamThumbnails(
            frame.MonitorHandle != 0 ? frame.MonitorHandle : null,
            maxAgeSeconds: 0.6);
        if (!WarmedSpeechStartFrame.IsDesktopStaticFromRecentThumbnails(recentSamples, _monotonicNowProvider()))
        {
            _captureCoordinator.ClearWarmedSpeechStartFrameIfMatching(visualGeneration, onsetRevision);
            LogSessionVisualKvWarmupSkipped("screen_moving");
            return Task.CompletedTask;
        }

        // Before Turn 1 has synced geometry, sync once while idle so visual warmup and Turn 1 share identical
        // geometry-dependent prompt state. After Turn 1, check geometry read-only without resetting chain.
        if (_lastSyncedPictureWidth <= 0)
        {
            SyncTransportPictureGeometryIfNeeded(frame);
        }
        else if (!IsPictureGeometryCompatibleForSpeculation(frame))
        {
            _captureCoordinator.ClearWarmedSpeechStartFrameIfMatching(visualGeneration, onsetRevision);
            LogSessionVisualKvWarmupSkipped("geometry_changed");
            return Task.CompletedTask;
        }

        string effectiveInstructions = BuildTurnSystemInstructions(frame);
        string instructionsHash = WarmedSpeechStartFrame.Sha256Hex(effectiveInstructions);
        DateTimeOffset nowUtc = _clock();

        // Preserve an already-warmed (or currently warming) static speech-start screenshot across
        // rapid VAD flickers ONLY when full-resolution pixels match within TTL — never advancing original TTL/sequence.
        if (_captureCoordinator.WarmedSpeechStartFrameSnapshot is { } existing &&
            existing.IsWithinTtl(nowUtc) &&
            existing.CapturedAtUtc >= _captureCoordinator.LastExternalActionAtUtc &&
            existing.ScreenAccessRevision == screenAccessRevision &&
            existing.DesktopRevision == desktopRevision &&
            string.Equals(existing.InstructionsHash, instructionsHash, StringComparison.Ordinal) &&
            existing.OnsetPid == onsetPid &&
            existing.OnsetWindowHandle == onsetWindowHandle &&
            existing.OnsetDisplayHandle == onsetDisplayHandle &&
            existing.MatchesUnchangedFrame(frame))
        {
            CapturedFrame preservedFrame = existing.SubstitutingExactWarmedJpeg(frame);
            _captureCoordinator.ReplacePrefetchedFramePreservingOnset(
                preservedFrame,
                existing.StreamSequence,
                existing.DesktopRevision,
                existing.ScreenAccessRevision,
                existing.CapturedAtUtc,
                existing.OnsetPid,
                existing.OnsetWindowHandle,
                existing.OnsetDisplayHandle,
                onsetRevision);
            LogSessionVisualKvWarmupSkipped(existing.IsWarmed ? "already_warm" : "in_flight");
            return Task.CompletedTask;
        }

        if (ct.IsCancellationRequested ||
            !IsScreenAccessStillValid(screenAccessRevision) ||
            _desktop.CaptureDesktopRevision != desktopRevision ||
            _captureCoordinator.VisualWarmupGeneration != visualGeneration ||
            !_captureCoordinator.VerifyOnsetRevisionStillCurrent(onsetRevision) ||
            TurnEpoch != onsetEpoch ||
            HasActiveTurn)
        {
            return Task.CompletedTask;
        }

        // PR #168 + #173: Bind StreamSequence ONLY when pre- and post-capture sequences on the exact display match
        // with no pending overlay publish. Tolerate 1px taskbar/cursor micro-flicker by warming with StreamSequence=null
        // so reuse ALWAYS verifies exact full-resolution pixel/JPEG SHA-256 against a guaranteed fresh capture.
        long? boundStreamSequence;
        if (preSample is not null && postSample is not null &&
            preSample.DisplayHandle == postSample.DisplayHandle &&
            (frame.MonitorHandle == 0 || preSample.DisplayHandle == frame.MonitorHandle))
        {
            if (preSample.Sequence == postSample.Sequence && !_desktop.HasPendingOverlayPublish)
            {
                boundStreamSequence = preSample.Sequence;
            }
            else if (postSample.Sequence > preSample.Sequence &&
                     WarmedSpeechStartFrame.IsMicroFlickerStatic(preSample.Thumbnail, postSample.Thumbnail))
            {
                boundStreamSequence = null;
            }
            else
            {
                _captureCoordinator.ClearWarmedSpeechStartFrameIfMatching(visualGeneration, onsetRevision);
                LogSessionVisualKvWarmupSkipped("screen_moving");
                return Task.CompletedTask;
            }
        }
        else
        {
            boundStreamSequence = null;
        }

        if (!TryReadScreenAccessRevision(out long liveRev, out CancellationToken liveRevokeCt) ||
            liveRev != screenAccessRevision)
        {
            return Task.CompletedTask;
        }

        var warmed = WarmedSpeechStartFrame.Create(
            frame,
            onsetCaptureStartedAt,
            onsetPid,
            onsetWindowHandle,
            onsetDisplayHandle,
            boundStreamSequence,
            desktopRevision,
            screenAccessRevision,
            effectiveInstructions,
            isWarmed: false);

        var warmupCts = liveRevokeCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(liveRevokeCt)
            : new CancellationTokenSource();
        CancellationToken warmupToken = warmupCts.Token;
        if (!_captureCoordinator.TrySetInFlightVisualWarmup(warmed, visualGeneration, onsetRevision, warmupCts))
        {
            warmupCts.Dispose();
            return Task.CompletedTask;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (warmupToken.IsCancellationRequested ||
                    !IsScreenAccessStillValid(screenAccessRevision) ||
                    TurnEpoch != onsetEpoch ||
                    HasActiveTurn)
                {
                    _captureCoordinator.ClearInFlightVisualWarmupIfMatching(warmed.FrameHash, visualGeneration, warmupCts);
                    return;
                }

                TerraKvWarmupOutcome outcome = await _model.PrewarmVisualKvCacheAsync(
                    warmed.Frame.Jpeg,
                    warmed.FrameHash,
                    effectiveInstructions,
                    warmupToken,
                    hardRevocationToken: liveRevokeCt).ConfigureAwait(false);

                if (warmupToken.IsCancellationRequested ||
                    !IsScreenAccessStillValid(screenAccessRevision) ||
                    _desktop.CaptureDesktopRevision != desktopRevision ||
                    TurnEpoch != onsetEpoch ||
                    HasActiveTurn)
                {
                    _captureCoordinator.ClearInFlightVisualWarmupIfMatching(warmed.FrameHash, visualGeneration, warmupCts);
                    return;
                }

                if (outcome is TerraKvWarmupOutcome.Warmed or
                    TerraKvWarmupOutcome.SkippedCooldown or
                    TerraKvWarmupOutcome.CoalescedInFlight)
                {
                    _ = _captureCoordinator.TryPromoteInFlightVisualWarmup(warmed.FrameHash, visualGeneration, warmupCts);
                }
                else
                {
                    _captureCoordinator.ClearInFlightVisualWarmupIfMatching(warmed.FrameHash, visualGeneration, warmupCts);
                }
            }
            catch
            {
                _captureCoordinator.ClearInFlightVisualWarmupIfMatching(warmed.FrameHash, visualGeneration, warmupCts);
            }
            finally
            {
                try { warmupCts.Dispose(); } catch { }
            }
        });

        return Task.CompletedTask;
    }

    private readonly record struct ResolvedInitialVoiceFrame(
        CapturedFrame? Frame,
        bool ReusedPrefetch,
        bool ReusedWarmedScreenshot,
        double PrefetchAgeMs);

    /// <summary>
    /// Unified initial-turn &amp; speculative voice frame resolver (PR #168 + #173 Playbook A subtraction #1):
    /// supports consume-once formal turn start (<paramref name="consume"/> = <c>true</c>) and strictly read-only
    /// speculative peek (<paramref name="consume"/> = <c>false</c>) while enforcing TTL, screen-access revision,
    /// desktop revision, overlay-publish cleanliness, zero-damage WGC sequence equality, and forced-fresh exact
    /// pixel/JPEG SHA-256 verification.
    /// </summary>
    private async Task<ResolvedInitialVoiceFrame> ResolveInitialVoiceFrameAsync(
        bool consume,
        bool invalidatedByInterruptedTurn,
        bool forceFreshCapture,
        int livePid,
        nint liveWindowHandle,
        nint liveDisplayHandle,
        long expectedScreenAccessRevision,
        CancellationToken revocationCt,
        CancellationToken ct)
    {
        using var captureCts = revocationCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, revocationCt)
            : CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken capToken = captureCts.Token;

        async Task<CapturedFrame?> CaptureAuthorizedAsync(bool requireFresh)
        {
            if (!IsScreenAccessStillValid(expectedScreenAccessRevision))
                return null;
            try
            {
                CapturedFrame captured = requireFresh
                    ? await _desktop.CaptureFreshVerificationFrameAsync(capToken).ConfigureAwait(false)
                    : await _desktop.CaptureScreenAsync(highDetail: false, roiOnFullImage: null, capToken).ConfigureAwait(false);
                return IsScreenAccessStillValid(expectedScreenAccessRevision) ? captured : null;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && !IsScreenAccessStillValid(expectedScreenAccessRevision))
            {
                return null;
            }
        }

        if (forceFreshCapture || invalidatedByInterruptedTurn)
        {
            if (consume)
                _captureCoordinator.InvalidatePrewarmedFrames(preserveVisualWarmup: false);
            CapturedFrame? freshForced = await CaptureAuthorizedAsync(requireFresh: true).ConfigureAwait(false);
            return new ResolvedInitialVoiceFrame(freshForced, ReusedPrefetch: false, ReusedWarmedScreenshot: false, PrefetchAgeMs: 0.0);
        }

        var (warmedCandidate, prewarmedCandidate, lastExternalAt, onsetRev, _) =
            _captureCoordinator.SnapshotOrConsumeInitialCandidates(consume);

        if (warmedCandidate is { IsWarmed: true } warmed)
        {
            DateTimeOffset nowUtc = _clock();
            nint activeCapturedDisplay = _captureCoordinator.ActiveCapturedDisplayHandle;
            bool metadataStillValid =
                warmed.IsWithinTtl(nowUtc) &&
                warmed.CapturedAtUtc >= lastExternalAt &&
                warmed.ScreenAccessRevision == expectedScreenAccessRevision &&
                IsScreenAccessStillValid(expectedScreenAccessRevision) &&
                !_desktop.HasPendingOverlayPublish &&
                _desktop.CaptureDesktopRevision == warmed.DesktopRevision &&
                (activeCapturedDisplay == 0 || warmed.Frame.MonitorHandle == 0 || activeCapturedDisplay == warmed.Frame.MonitorHandle) &&
                SessionCaptureCoordinator.IsPrefetchedFrameCompatible(
                    warmed.Frame,
                    warmed.OnsetPid,
                    warmed.OnsetWindowHandle,
                    warmed.OnsetDisplayHandle,
                    livePid,
                    liveWindowHandle,
                    liveDisplayHandle);

            if (metadataStillValid)
            {
                if (warmed.StreamSequence is { } boundSeq)
                {
                    StreamThumbnailSample? liveSample = await SampleMotionThumbnailAuthorizedAsync(
                        expectedScreenAccessRevision, revocationCt, ct).ConfigureAwait(false);
                    if (!IsScreenAccessStillValid(expectedScreenAccessRevision))
                        return new ResolvedInitialVoiceFrame(null, ReusedPrefetch: false, ReusedWarmedScreenshot: false, PrefetchAgeMs: 0.0);

                    // PR #168 R1 P1 #5: Re-verify live foreground PID/HWND/display AFTER the async WGC probe!
                    int postProbePid = _desktop.ActiveExternalProcessId;
                    nint postProbeWin = _desktop.ActiveExternalWindowHandle;
                    nint postProbeDisp = _desktop.ActiveDisplayHandle;
                    bool postProbeFocusOk = SessionCaptureCoordinator.IsPrefetchedFrameCompatible(
                        warmed.Frame,
                        warmed.OnsetPid,
                        warmed.OnsetWindowHandle,
                        warmed.OnsetDisplayHandle,
                        postProbePid,
                        postProbeWin,
                        postProbeDisp);

                    if (postProbeFocusOk &&
                        liveSample is not null &&
                        (warmed.Frame.MonitorHandle == 0 || liveSample.DisplayHandle == warmed.Frame.MonitorHandle) &&
                        liveSample.Sequence == boundSeq &&
                        !_desktop.HasPendingOverlayPublish &&
                        _desktop.CaptureDesktopRevision == warmed.DesktopRevision &&
                        IsScreenAccessStillValid(expectedScreenAccessRevision) &&
                        warmed.IsWithinTtl(_clock()) &&
                        warmed.CapturedAtUtc >= _captureCoordinator.LastExternalActionAtUtc &&
                        (!consume || _captureCoordinator.VerifyOnsetRevisionStillCurrent(onsetRev)))
                    {
                        double ageMs = Math.Max(0.0, (_clock() - warmed.CapturedAtUtc).TotalMilliseconds);
                        return new ResolvedInitialVoiceFrame(warmed.Frame, ReusedPrefetch: true, ReusedWarmedScreenshot: true, PrefetchAgeMs: ageMs);
                    }
                }

                // Fail closed: capture a guaranteed fresh frame bypassing cached WGC bitmaps and verify exact pixel/JPEG SHA-256!
                CapturedFrame? freshVerify = await CaptureAuthorizedAsync(requireFresh: true).ConfigureAwait(false);
                if (freshVerify is not null &&
                    IsScreenAccessStillValid(expectedScreenAccessRevision) &&
                    warmed.IsWithinTtl(_clock()) &&
                    warmed.CapturedAtUtc >= _captureCoordinator.LastExternalActionAtUtc &&
                    warmed.MatchesUnchangedFrame(freshVerify))
                {
                    CapturedFrame substituted = warmed.SubstitutingExactWarmedJpeg(freshVerify);
                    return new ResolvedInitialVoiceFrame(substituted, ReusedPrefetch: false, ReusedWarmedScreenshot: true, PrefetchAgeMs: 0.0);
                }
                return new ResolvedInitialVoiceFrame(freshVerify, ReusedPrefetch: false, ReusedWarmedScreenshot: false, PrefetchAgeMs: 0.0);
            }

            // PR #168 R1 P1 #4: A rejected/stale candidate MUST force a fresh compositor capture (never stale WGC cache)!
            CapturedFrame? freshStale = await CaptureAuthorizedAsync(requireFresh: true).ConfigureAwait(false);
            return new ResolvedInitialVoiceFrame(freshStale, ReusedPrefetch: false, ReusedWarmedScreenshot: false, PrefetchAgeMs: 0.0);
        }

        if (prewarmedCandidate is { } pre)
        {
            double ageMs = (_clock() - pre.CapturedAtUtc).TotalMilliseconds;
            bool preMetaValid =
                pre.CapturedAtUtc >= lastExternalAt &&
                pre.Frame.CapturedAtUtc >= lastExternalAt &&
                ageMs >= 0.0 && ageMs < _options.PrefetchedFrameMaxAgeMs &&
                pre.ScreenAccessRevision == expectedScreenAccessRevision &&
                IsScreenAccessStillValid(expectedScreenAccessRevision) &&
                !_desktop.HasPendingOverlayPublish &&
                _desktop.CaptureDesktopRevision == pre.DesktopRevision &&
                SessionCaptureCoordinator.IsPrefetchedFrameCompatible(
                    pre.Frame,
                    pre.OnsetPid,
                    pre.OnsetWindowHandle,
                    pre.OnsetDisplayHandle,
                    livePid,
                    liveWindowHandle,
                    liveDisplayHandle);

            if (preMetaValid)
            {
                // PR #173 P1 + R1 P1 #3/#5: On live WGC environments (SupportsLiveStreamThumbnails == true),
                // strictly require a NON-NULL same-display exact zero-damage StreamSequence (busy lock / GDI /
                // cleared cache / COM error MUST fail closed to a guaranteed fresh capture!).
                // Only synthetic stubs explicitly without live stream thumbnails keep TTL-validated prefetch reuse.
                StreamThumbnailSample? liveSample = await SampleMotionThumbnailAuthorizedAsync(
                    expectedScreenAccessRevision, revocationCt, ct).ConfigureAwait(false);
                if (!IsScreenAccessStillValid(expectedScreenAccessRevision))
                    return new ResolvedInitialVoiceFrame(null, ReusedPrefetch: false, ReusedWarmedScreenshot: false, PrefetchAgeMs: 0.0);

                bool sequenceValid = liveSample is not null
                    ? (pre.StreamSequence is { } preSeq &&
                       (pre.Frame.MonitorHandle == 0 || liveSample.DisplayHandle == pre.Frame.MonitorHandle) &&
                       liveSample.Sequence == preSeq)
                    : !_desktop.SupportsLiveStreamThumbnails;

                int postProbePid = _desktop.ActiveExternalProcessId;
                nint postProbeWin = _desktop.ActiveExternalWindowHandle;
                nint postProbeDisp = _desktop.ActiveDisplayHandle;
                bool postProbeFocusOk = SessionCaptureCoordinator.IsPrefetchedFrameCompatible(
                    pre.Frame,
                    pre.OnsetPid,
                    pre.OnsetWindowHandle,
                    pre.OnsetDisplayHandle,
                    postProbePid,
                    postProbeWin,
                    postProbeDisp);

                double postAgeMs = (_clock() - pre.CapturedAtUtc).TotalMilliseconds;
                if (sequenceValid &&
                    postProbeFocusOk &&
                    postAgeMs >= 0.0 && postAgeMs < _options.PrefetchedFrameMaxAgeMs &&
                    !_desktop.HasPendingOverlayPublish &&
                    _desktop.CaptureDesktopRevision == pre.DesktopRevision &&
                    IsScreenAccessStillValid(expectedScreenAccessRevision) &&
                    (!consume || _captureCoordinator.VerifyOnsetRevisionStillCurrent(onsetRev)))
                {
                    return new ResolvedInitialVoiceFrame(pre.Frame, ReusedPrefetch: true, ReusedWarmedScreenshot: false, PrefetchAgeMs: postAgeMs);
                }
            }

            CapturedFrame? freshRejectedPre = await CaptureAuthorizedAsync(requireFresh: true).ConfigureAwait(false);
            return new ResolvedInitialVoiceFrame(freshRejectedPre, ReusedPrefetch: false, ReusedWarmedScreenshot: false, PrefetchAgeMs: 0.0);
        }

        CapturedFrame? freshFallback = await CaptureAuthorizedAsync(requireFresh: false).ConfigureAwait(false);
        return new ResolvedInitialVoiceFrame(freshFallback, ReusedPrefetch: false, ReusedWarmedScreenshot: false, PrefetchAgeMs: 0.0);
    }

    /// <summary>
    /// Handles an empty final transcript (`completed("")`) cleanly (aligned with macOS 00e911e + PR #50/#53):
    /// logs `transcription.empty_completed`, clears stale prefetched voice frame &amp; TranscriptFeedback,
    /// discards pending speculation with reason <c>"empty_final"</c>, and restores HUD state when idle.
    /// </summary>
    public void HandleEmptyVoiceTranscript(int rawLength = 0, bool voiceActive = true, string? utteranceId = null)
    {
        bool hadActiveTurn;
        lock (_turnControlGate)
            hadActiveTurn = _activeTurn is not null;

        // Route empty Final into SingleTrackVoiceCoordinator so an unconfirmed in-flight turn owned by this
        // utterance is cleanly cancelled while unrelated turns or younger utterances remain untouched!
        _voiceCoordinator.IngestFinal(string.Empty, utteranceId);
        CancelSpeechStoppedWatchdog();
        ClearPrefetchedFrame();
        lock (_voiceStateGate)
        {
            _awaitingVoiceUtteranceFinal = false;
            _voiceUtteranceActive = false;
            _activeUtteranceId = null;
            _transcriptBuffer = string.Empty;
        }
        lock (_latencyGate)
            _lastSpeechStoppedAtMonotonic = null;

        _telemetry.RecordEvent("transcription.empty_completed", Snapshot.TurnId, new Dictionary<string, object?>
        {
            ["raw_length"] = rawLength,
            ["had_active_turn"] = hadActiveTurn
        });

        if (!hadActiveTurn)
        {
            _transcriptFeedback.Clear();
            UpdateSnapshot(s => s with
            {
                State = voiceActive ? AgentSessionState.Listening : AgentSessionState.Idle,
                StatusText = voiceActive ? "Listening" : "Ready",
                LiveTranscript = string.Empty,
                VoiceActive = voiceActive
            });
        }
    }

    private string? PeekInterruptedActionSummary()
    {
        lock (_turnControlGate)
            return _lastInterruptedActionSummary;
    }

    private void ConsumePeekedInterruptedActionSummary(string? expected)
    {
        if (expected is null)
            return;
        lock (_turnControlGate)
        {
            if (string.Equals(_lastInterruptedActionSummary, expected, StringComparison.Ordinal))
                _lastInterruptedActionSummary = null;
        }
    }

    private bool HandleInterruptedExternalActionsIfNeeded(TurnRunState? turn)
    {
        if (turn is null || !turn.EffectLedger.HasExternalSideEffect)
            return false;

        _captureCoordinator.InvalidatePrewarmedFrames();
        turn.EffectLedger.ConvertExecutingExternalToUnknownIfActive();
        string? summary = turn.EffectLedger.InterruptedExternalSummary;
        if (!string.IsNullOrWhiteSpace(summary))
            _lastInterruptedActionSummary = summary;
        return true;
    }

    private string? ConsumeInterruptedActionSummary()
    {
        lock (_turnControlGate)
        {
            string? summary = _lastInterruptedActionSummary;
            _lastInterruptedActionSummary = null;
            return summary;
        }
    }

    private static bool IsVisualMutationCommand(WireCommand cmd) =>
        cmd.Action is DrawShapeAction
            or PlatterAction
            or LabelAction
            or InkBackgroundAction
            or EraserAction
            or MoveShapesAction
            or ScaleShapesAction
            or PasteShapesAction
            or UndoShapeAction
            or ClearOverlayAction
            or ClearLabelsAction
            or ClearCardsAction
        || (cmd.Action is CanvasAction c && !string.Equals(c.Operation, "list", StringComparison.OrdinalIgnoreCase));

    private static bool IsEffectiveVisualMutation(WireCommand cmd, ToolExecutionResult? result)
    {
        if (!IsVisualMutationCommand(cmd))
            return false;
        if (result is null)
            return true;
        if (!result.Ok)
            return false;

        // Ignore confirmed no-op mutations (empty undo stack or zero removed items) so they never block voice coalescing.
        if (cmd.Action is UndoShapeAction &&
            result.SummaryJson.Contains("\"undone\":false", StringComparison.OrdinalIgnoreCase))
            return false;
        if (cmd.Action is ClearOverlayAction or ClearLabelsAction or ClearCardsAction &&
            result.SummaryJson.Contains("\"removed\":0", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    private static void RecordOverlayEffect(EffectLedger ledger, WireCommand cmd, ToolExecutionResult result)
    {
        if (cmd.Action is ClearOverlayAction { TargetId: not null } && !IsEffectiveVisualMutation(cmd, result))
            return;
        ledger.RecordExecuted(SessionCaptureCoordinator.FormatCompactExternalActionDescription(cmd.Action),
            isExternalAction: false, isVisualAction: true);
    }

    private static string BuildDrawingPausedHint(bool hasCommittedStrokes) =>
        hasCommittedStrokes
            ? "Drawing paused. Ink is preserved. Restart tools with absolute coordinates."
            : "Drawing paused. No ink was retained. Restart tools with absolute coordinates.";

    private string? PeekVisualSummary()
    {
        lock (_visualProgressGate)
            return _pendingVisualSummary;
    }

    private (string? Notice, long Revision) PeekUserClearedNotice()
    {
        lock (_visualProgressGate)
            return (_pendingUserClearedNotice, _pendingUserClearedNoticeRevision);
    }

    private void DeliverVisualSummary(TurnRunState turn, string? summary)
    {
        if (string.IsNullOrEmpty(summary))
            return;
        lock (_visualProgressGate)
        {
            if (string.Equals(_pendingVisualSummary, summary, StringComparison.Ordinal))
            {
                turn.DeliveredVisualSummary = summary;
                _pendingVisualSummary = null;
            }
        }
    }

    private void RecordStepUserClearedNoticeRevision(TurnRunState turn, long revision)
    {
        lock (_visualProgressGate)
            turn.ActiveStepUserClearedNoticeRevision = revision;
    }

    private void CommitDeliveredVisualSummary(TurnRunState turn)
    {
        lock (_visualProgressGate)
        {
            turn.DeliveredVisualSummary = null;
            if (turn.ActiveStepUserClearedNoticeRevision > 0 &&
                _pendingUserClearedNoticeRevision == turn.ActiveStepUserClearedNoticeRevision)
            {
                _pendingUserClearedNotice = null;
                _pendingUserClearedNoticeRevision = 0;
            }
            turn.ActiveStepUserClearedNoticeRevision = 0;
        }
    }

    private void OnOverlayPersistentVisualMutated(WireCommand cmd)
    {
        if (!IsVisualMutationCommand(cmd))
            return;
        if (_visualMutationTurn.Value is not { } ownerTurn)
            return;
        lock (_turnControlGate)
        {
            if (TurnEpoch != ownerTurn.Epoch)
                return;
            _unactedVoiceBuffer.Clear();
            lock (_visualProgressGate)
                ownerTurn.VisualProgress.Record(cmd);
        }
    }

    private void RecordVisualCommandAppliedIfCurrent(TurnRunState turn, WireCommand cmd, ToolExecutionResult result)
    {
        if (!IsEffectiveVisualMutation(cmd, result))
            return;

        lock (_turnControlGate)
        {
            if (TurnEpoch != turn.Epoch)
                return;
            _unactedVoiceBuffer.Clear();
            lock (_visualProgressGate)
                turn.VisualProgress.Record(cmd);
        }
    }

    /// <summary>
    /// Seals active ink gestures OUTSIDE `_turnControlGate` (zero AB-BA UI-thread deadlock!) and transitions
    /// per-turn provisional visual handoff summaries safely across interruptions, rollbacks, and normal completion (PR #108).
    /// Idempotent per <see cref="TurnRunState"/> so old turns can NEVER clobber a newer turn's progress.
    /// </summary>
    private void FinishTurnVisualActions(TurnRunState? turn, bool interrupted)
    {
        if (turn is not null)
        {
            lock (_visualProgressGate)
            {
                if (turn.VisualActionsFinished)
                    return;
                turn.VisualActionsFinished = true;
            }
        }

        // Seal ink tools OUTSIDE _turnControlGate so Dispatcher.Invoke inside OverlayPresenter can never deadlock!
        var inkOutcome = _overlayProjector.CancelActiveInkToolsWithOutcomeSafe();

        lock (_visualProgressGate)
        {
            if (turn is null)
            {
                if (interrupted && inkOutcome.HadActiveGesture && _pendingVisualSummary is null)
                    _pendingVisualSummary = BuildDrawingPausedHint(inkOutcome.HasCommittedStrokes);
                return;
            }

            bool clearedDuringTurn = _desktopClearRevision != turn.StartedDesktopClearRevision;
            if (!clearedDuringTurn)
            {
                bool paused = inkOutcome.HadActiveGesture || turn.VisualProgress.Paused;
                if (!interrupted)
                {
                    _pendingVisualSummary = null;
                }
                else if (turn.VisualProgress.Count > 0)
                {
                    string hint = BuildDrawingPausedHint(inkOutcome.HasCommittedStrokes);
                    _pendingVisualSummary = turn.VisualProgress.BuildSummary() + (paused ? " " + hint : string.Empty);
                }
                else if (paused)
                {
                    _pendingVisualSummary = BuildDrawingPausedHint(inkOutcome.HasCommittedStrokes);
                }
                else if (_pendingVisualSummary is null)
                {
                    // Preserve provisional summary when the receiving turn rolled back before committing!
                    _pendingVisualSummary = turn.DeliveredVisualSummary;
                }
            }

            turn.DeliveredVisualSummary = null;
            turn.ActiveStepUserClearedNoticeRevision = 0;
        }
    }

    private void ClearVisualProgressState()
    {
        lock (_visualProgressGate)
        {
            _pendingVisualSummary = null;
            _pendingUserClearedNotice = null;
            _pendingUserClearedNoticeRevision = 0;
        }
    }

    private void SyncTransportPictureGeometryIfNeeded(CapturedFrame? frame)
    {
        if (frame is null || frame.ImageWidth <= 0 || frame.ImageHeight <= 0 || !frame.DesktopBounds.IsValid)
            return;

        int w = Math.Max(1, frame.ImageWidth);
        int h = Math.Max(1, frame.ImageHeight);
        double rawPpp = ResolveDisplayPointsPerPixelForTier2(frame) ?? (frame.DesktopBounds.Width / (double)w);
        double ppp = Math.Round(rawPpp * 100.0) / 100.0;
        CursorSpeedPreset speed = _desktop.CursorSpeed;
        if (_lastSyncedPictureWidth == w &&
            _lastSyncedPictureHeight == h &&
            _lastSyncedPointsPerPixel is { } prevPpp &&
            Math.Abs(prevPpp - ppp) < 0.01 &&
            _lastSyncedCursorSpeedPreset == speed &&
            _model.MatchesSyncedPictureGeometry(w, h, ppp, speed))
        {
            return;
        }

        _lastSyncedPictureWidth = w;
        _lastSyncedPictureHeight = h;
        _lastSyncedPointsPerPixel = ppp;
        _lastSyncedCursorSpeedPreset = speed;
        _ = _model.SyncPictureGeometry(w, h, ppp, speed);
    }

    public Task<AgentTurnReport> SubmitTurnAsync(
        string userInput,
        bool fromVoice,
        CancellationToken externalCt = default) =>
        SubmitTurnCoreAsync(userInput, fromVoice, externalCt, forceFreshCapture: false);

    private async Task<AgentTurnReport> SubmitTurnCoreAsync(
        string userInput,
        bool fromVoice,
        CancellationToken externalCt,
        bool forceFreshCapture,
        string? voiceUtteranceId = null,
        string? deferredFlushReason = null,
        bool allowCompoundRedirect = false,
        Func<bool>? entryStillValid = null,
        long? expectedEpochForFallback = null,
        bool speechConfirmed = true,
        IReadOnlyList<SingleTrackPlan.GoalSegment>? goalSegments = null,
        IReadOnlyList<string>? goalUtteranceIds = null,
        TaskCompletionSource<bool>? adoptedSignal = null)
    {
        var turnStopwatch = Stopwatch.StartNew();
        string trimmedInput = string.Empty;
        TurnRunState? previousTurn = null;
        TurnRunState currentTurn = null!;
        ulong? previousCancelBarrierGeneration = null;
        bool invalidatedPrewarmedFrame = forceFreshCapture;
        string effectivePrompt = string.Empty;
        IReadOnlyList<string> turnUtteranceIds = [];
        string? resolvedVoiceUid = null;

        try
        {
        ObjectDisposedException.ThrowIf(_disposed, this);
        userInput ??= string.Empty;

        if (externalCt.IsCancellationRequested ||
            (entryStillValid is not null && !entryStillValid()) ||
            (expectedEpochForFallback is { } earlyEpoch && TurnEpoch != earlyEpoch))
        {
            adoptedSignal?.TrySetResult(false);
            return new AgentTurnReport(0, false, true, false, string.Empty, 0, 0, "Turn cancelled before adoption.");
        }

        trimmedInput = userInput.Trim();
        List<TaskCompletionSource<bool>>? previousPermitWaiters = null;
        string initialActiveApp = _desktop.ActiveAppName;

        resolvedVoiceUid = string.IsNullOrWhiteSpace(voiceUtteranceId) ? null : voiceUtteranceId.Trim();
        if (fromVoice && resolvedVoiceUid is null && deferredFlushReason is null)
        {
            lock (_voiceStateGate)
                resolvedVoiceUid = _activeVoiceTelemetryUtteranceId;
            resolvedVoiceUid ??= _telemetry.AllocateUtteranceId();
        }

        bool rejectedNonPromoted = false;
        CancellationTokenSource? retiredWatchdog = null;
        CancellationTokenSource? previousGateHoldTimer = null;
        List<CancellationTokenSource>? retiredVoiceTimers = null;
        TaskCompletionSource<bool>? previousHoldWaiter = null;
        // Publish the turn and retire the speech it replaces together, before any
        // prewarm cancellation callbacks can deliver the next onset or Final.
        lock (_voiceStateGate)
        lock (_turnControlGate)
        {
            DateTimeOffset nowUtc = _voiceClock();
            bool hadDeferredFragments = fromVoice && HasLiveDeferredFragmentsLocked(nowUtc);
            if (externalCt.IsCancellationRequested ||
                (entryStillValid is not null && !entryStillValid()) ||
                (deferredFlushReason is not null && (!hadDeferredFragments || _activeTurn is not null)) ||
                (expectedEpochForFallback is { } reqEpoch && TurnEpoch != reqEpoch))
            {
                rejectedNonPromoted = true;
            }

            if (!rejectedNonPromoted)
            {
                // Only retire/resolve the active voice utterance ID when speech is confirmed; an unconfirmed
                // Active-mode partial turn MUST keep its UID open so its authoritative Final (confirmation,
                // revision, or empty-Final cancel) is never falsely rejected as already resolved!
                if (speechConfirmed &&
                    (!fromVoice || _activeVoiceTelemetryUtteranceId is null || _activeVoiceTelemetryUtteranceId == resolvedVoiceUid))
                {
                    RetirePendingSpeechLocked();
                    retiredWatchdog = DetachSpeechStoppedWatchdogLocked();
                }
            _hasDeferredPreemptedVoiceFragments = false;
            previousTurn = _activeTurn;
            bool previousWasUnactedVoiceTurn = false;

            if (previousTurn is not null)
            {
                previousTurn.HardRevoked = true;
                previousTurn.AcceptingSteering = false;
                if (previousTurn.PreflightSteeringBrakeUid is { } prevGateUid)
                {
                    previousTurn.PreflightSteeringBrakeUid = null;
                    RemovePendingBargeInLocked(prevGateUid, out previousGateHoldTimer);
                    lock (_speculativeGate)
                        _ = _voiceUtteranceLedger.Insert(prevGateUid, VoiceUtteranceFlags.Resolved);
                }
                previousPermitWaiters = previousTurn.Permit.RevokeDetachingWaiters();
                previousCancelBarrierGeneration = _model.ReserveResponseGeneration();
                bool hasExternalAction = previousTurn.EffectLedger.HasExternalSideEffect || previousTurn.EffectLedger.ConfirmedCount > 0;

                bool hasVfsMutation;
                lock (_memoryGate)
                {
                    hasVfsMutation = _activeTurnPatchSummariesCount > 0 ||
                                     _activeTurnAppliedLongTermMemoryPatch ||
                                     _activeTurnAppliedAnyVfsPatch ||
                                     _pendingVfsPatchTasks.Count > 0;
                }

                bool hasVisualProgress;
                lock (_visualProgressGate)
                    hasVisualProgress = previousTurn.VisualProgress.Count > 0;

                previousWasUnactedVoiceTurn =
                    string.Equals(_activeTurnInputSource, "voice", StringComparison.Ordinal) &&
                    !hasExternalAction &&
                    !hasVisualProgress &&
                    !hasVfsMutation &&
                    !previousTurn.SteeringInbox.HasSteered;

                previousTurn.InterruptReason ??= "new_turn";
                invalidatedPrewarmedFrame = HandleInterruptedExternalActionsIfNeeded(previousTurn);

                if (previousWasUnactedVoiceTurn)
                {
                    ClearActiveTurnTrajectoryWithoutRecording();
                    if (!string.IsNullOrEmpty(_activeTurnTaskId))
                    {
                        try { _tasks.Dismiss(_activeTurnTaskId); } catch { }
                        _activeTurnTaskId = null;
                    }
                }
                else
                {
                    RecordActiveTurnTrajectoryIfNonEmpty(interrupted: true);
                }
            }

            string rawVisualGoal = trimmedInput;
            if (deferredFlushReason is not null)
            {
                var replay = _unactedVoiceBuffer.ComposeRetainedPrompt();
                effectivePrompt = userInput = trimmedInput = replay.Prompt;
                turnUtteranceIds = replay.UtteranceIds;
                rawVisualGoal = string.Join(" | ", _unactedVoiceBuffer.Entries.Select(static f => f.Text));
                _telemetry.RecordEvent("voice.deferred_fragments_flushed", Snapshot.TurnId, new Dictionary<string, object?>
                {
                    ["reason"] = deferredFlushReason,
                    ["fragment_count"] = _unactedVoiceBuffer.Count,
                    ["utterance_ids"] = turnUtteranceIds
                });
            }
            else if (fromVoice)
            {
                if (!previousWasUnactedVoiceTurn && !hadDeferredFragments)
                    _unactedVoiceBuffer.Clear();
                var composed = _unactedVoiceBuffer.ComposePromptWithLineage(trimmedInput, resolvedVoiceUid, nowUtc, allowCompoundRedirect);
                effectivePrompt = composed.Prompt;
                turnUtteranceIds = composed.UtteranceIds;
                if (composed.DiscardedCount > 0)
                {
                    _telemetry.RecordEvent("voice.unacted_discarded", Snapshot.TurnId, new Dictionary<string, object?>
                    {
                        ["reason"] = "explicit_cancel",
                        ["discarded_count"] = composed.DiscardedCount
                    });
                }
                if (composed.CoalescedCount > 0)
                {
                    rawVisualGoal = string.Join(" | ", _unactedVoiceBuffer.Entries.Select(static f => f.Text).Append(trimmedInput));
                    var coalesceFields = new Dictionary<string, object?>
                    {
                        ["fragment_count"] = composed.CoalescedCount,
                        ["utterance_ids"] = turnUtteranceIds
                    };
                    if (hadDeferredFragments)
                        coalesceFields["deferred_before_submit"] = true;
                    _telemetry.RecordEvent("voice.unacted_coalesced", Snapshot.TurnId, coalesceFields);
                }
                _unactedVoiceBuffer.Record(trimmedInput, nowUtc, nowUtc, resolvedVoiceUid, allowCompoundRedirect);
            }
            else
            {
                _unactedVoiceBuffer.Clear();
                effectivePrompt = trimmedInput;
            }

            _activeTurnInputSource = fromVoice ? "voice" : "text";

            long previousEpoch = TurnEpoch;
            long nextEpoch = AdvanceTurnEpoch();
            int nextTurnId = Interlocked.Increment(ref _turnCounter);
            var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            string? effectiveUtteranceId = turnUtteranceIds.Count > 0
                ? turnUtteranceIds[^1]
                : (fromVoice ? resolvedVoiceUid : null);
            currentTurn = new TurnRunState(nextEpoch, nextTurnId, cts, _monotonicNowProvider, rawVisualGoal)
            {
                FromVoice = fromVoice,
                StartedDesktopClearRevision = CurrentDesktopClearRevision,
                InitialVoiceUtteranceId = effectiveUtteranceId,
                EffectiveUserInput = effectivePrompt,
                EffectiveUtteranceId = effectiveUtteranceId,
                SpeechConfirmedForDispatchedGoal = !fromVoice || speechConfirmed
            };
            // P0 #5: When an unconfirmed PTT active partial starts a new turn, atomically migrate its held onset
            // from previousEpoch -> nextEpoch so its authoritative Final / empty Final / brake remain owned!
            if (fromVoice && !speechConfirmed && _options.PushToTalkEnabled && !string.IsNullOrEmpty(resolvedVoiceUid))
            {
                lock (_speculativeGate)
                    _voiceUtteranceLedger.MigrateHeldOnsetEpoch(resolvedVoiceUid, previousEpoch, nextEpoch);
            }
            previousHoldWaiter = DetachContinuationHoldWaiterLocked(previousTurn, clearFollowUpUids: true);
            if (_pendingBargeIns.Count > 0)
                retiredVoiceTimers = TransferPendingBargeInsOnTurnAdoptLocked(null, nextEpoch, currentTurn);
            _focusDriftedDuringVoiceHold = false;
            if (HasAnyVoiceHoldsLocked())
            {
                _holdFocusBaseline ??= TryCaptureHoldFocusBaseline();
                currentTurn.Permit.Hold();
            }
            else
            {
                _holdFocusBaseline = null;
            }
            _activeTurn = currentTurn;
            // P0 #2: Bind SingleTrackPlan INSIDE _turnControlGate (canonical lock order _voiceStateGate -> _turnControlGate
            // -> _voiceCoordinator._gate) so no stale Turn A CompleteTurn can interleave between _activeTurn swap and plan bind!
            IReadOnlyList<string> boundPlanUids = goalUtteranceIds is { Count: > 0 }
                ? goalUtteranceIds
                : (turnUtteranceIds.Count > 0 ? turnUtteranceIds : (currentTurn.EffectiveUtteranceId is { } uid0 ? [uid0] : []));
            _voiceCoordinator.BindActiveTurnPlan(effectivePrompt, currentTurn.Epoch, !fromVoice || speechConfirmed, boundPlanUids, goalSegments);
            // Atomically migrate any retained post-stop receipt epochs to Active for this newly admitted turn,
            // and register previous turn's ledger on preemption so late receipts survive redirect -> stop -> run!
            if (previousTurn is not null)
                _lateReceiptRouter.RegisterEpoch(previousTurn.Epoch, LateReceiptTarget.ActiveEffectLedger, previousTurn.EffectLedger);
            _lateReceiptRouter.MigrateTargets(LateReceiptTarget.RetainedPostStopLedger, LateReceiptTarget.ActiveEffectLedger);
            lock (_memoryGate)
            {
                _activeTurnUserPrompt = effectivePrompt;
                _activeTurnFrontmostApps.Clear();
                if (!string.IsNullOrWhiteSpace(initialActiveApp))
                    _activeTurnFrontmostApps.Add(initialActiveApp);
                _activeTurnExecutedMemoryCommands.Clear();
                _activeTurnAppliedLongTermMemoryPatch = false;
                _activeTurnAppliedAnyVfsPatch = false;
                _activeTurnPatchSummariesCount = 0;
            }
            }
        }
        TryCancel(retiredWatchdog);
        TryCancel(previousGateHoldTimer);
        if (retiredVoiceTimers is not null)
            foreach (var timer in retiredVoiceTimers)
                TryCancel(timer);
        ExecutionPermit.ResumeWaiters(previousPermitWaiters);
        previousHoldWaiter?.TrySetResult(true);

        if (rejectedNonPromoted)
        {
            adoptedSignal?.TrySetResult(false);
            return new AgentTurnReport(0, false, true, false, string.Empty, 0, 0, "Turn cancelled before adoption.");
        }

        adoptedSignal?.TrySetResult(true);
        }
        finally
        {
            adoptedSignal?.TrySetResult(false);
        }

        _model.CancelPrewarmTasks();
        ResetStreamingPreviewState();
        ResetTurnLatencyMilestones(origin: _monotonicNowProvider());
        string turnSource = fromVoice ? "voice" : "text";
        _transcriptFeedback.ShowAcknowledged(trimmedInput, turnSource);

        if (previousTurn is not null)
        {
            // PR #108 P0: Cancel old turn CTS FIRST, then seal active ink & publish visual handoff OUTSIDE _turnControlGate!
            TryCancel(previousTurn.Cts);
            _overlayProjector.CancelAllStreamingInkTextsSafe();
            FinishTurnVisualActions(previousTurn, interrupted: true);
            _model.CancelInFlightTurn(previousCancelBarrierGeneration);
            _telemetry.RecordEvent("turn.interrupted", previousTurn.TurnId, new Dictionary<string, object?>
            {
                ["reason"] = previousTurn.InterruptReason ?? "new_turn",
                ["superseded_by_turn"] = currentTurn.TurnId
            });

            if (_desktop.HeldInputs.Count > 0)
                await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);
        }

        bool lockAcquired = false;
        int stepsExecuted = 0;
        int totalToolCalls = 0;
        long totalCaptureMs = 0;
        long firstTtfbMs = -1;
        long totalToolExecMs = 0;
        VirtualCursorSessionController? cursorSession = _desktop.CursorSession;
        Action? inputChanged = null;
        bool pointerTurnStarted = false;
        bool? inputObservationStarted = false;
        bool physicalMouseMonitorStarted = false;
        bool turnCompletedCleanly = false;

        try
        {
            await _turnExecutionLock.WaitAsync(currentTurn.Cts.Token).ConfigureAwait(false);
            lockAcquired = true;
            if (cursorSession is not null)
            {
                cursorSession.BeginPointerTurn(currentTurn.Epoch);
                pointerTurnStarted = true;
            }

            CancellationToken turnCt = currentTurn.Cts.Token;
            CapturedFrame FinalizeFrame(CapturedFrame frame) => _captureCoordinator.FinalizeCapturedFrame(frame, ct: turnCt);
            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

            // Auto-register user goal into the task queue; any interrupted prior active task becomes Queued.
            string turnTaskId = _tasks.EnqueueAndActivate(effectivePrompt);
            lock (_turnControlGate)
                _activeTurnTaskId = turnTaskId;

            // New turns retire transient replies across displays, not named ink or canvas contents.
            _overlayProjector.ClearDesktopInkTextsSafe();

            bool isPartialDispatch = fromVoice && !speechConfirmed;
            var startFields = new Dictionary<string, object?>
            {
                ["user_input"] = effectivePrompt,
                ["task_id"] = turnTaskId,
                ["from_voice"] = fromVoice,
                ["is_final"] = !isPartialDispatch,
                ["input_stage"] = isPartialDispatch ? "partial" : "final",
                ["epoch"] = currentTurn.Epoch,
                ["screen_access"] = ScreenAccessEnabled,
                ["desktop_control"] = DesktopControlEnabled
            };
            if (fromVoice)
            {
                string nowIso = _clock().ToString("O");
                if (isPartialDispatch)
                {
                    // #162: Unconfirmed Partial-started turns have NOT reached speech_end / stt_final yet;
                    // stamp partial_dispatch_at instead so latency statistics are never distorted!
                    startFields["partial_dispatch_at"] = nowIso;
                }
                else
                {
                    startFields["speech_end"] = nowIso;
                    startFields["stt_final"] = nowIso;
                }
                if (turnUtteranceIds.Count > 0)
                    startFields["utterance_ids"] = turnUtteranceIds;
            }
            _telemetry.RecordEvent("turn.start", currentTurn.TurnId, startFields);
            EmitTurnTtfAcknowledgeIfNeeded(currentTurn.TurnId, turnSource, isPartialDispatch);

            UpdateSnapshot(s => s with
            {
                State = AgentSessionState.Thinking,
                StatusText = "Preparing turn...",
                LiveSayText = string.Empty,
                LiveTranscript = fromVoice ? userInput : s.LiveTranscript,
                TurnId = currentTurn.TurnId,
                StepCount = 0,
                VoiceActive = fromVoice,
                HeldInputs = _desktop.HeldInputs.ToArray()
            });

            // Restore external window focus when the prompt came from the text HUD,
            // or on a voice turn if Skydive's own window still holds foreground focus (e.g. after clicking the HUD mic).
            if (!fromVoice || _desktop.IsForegroundSelf)
            {
                await _desktop.RestoreExternalFocusAsync(turnCt).ConfigureAwait(false);
                if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
            }

            // Start before capture: a gesture during encoding or inference belongs to this turn too.
            if (DesktopControlEnabled && (!_options.RequireScreenAccessForDesktop || ScreenAccessEnabled))
                inputObservationStarted = _desktop.TryStartInputObservation(currentTurn.Epoch);
            if (inputObservationStarted == true && _desktop.PhysicalInput is { } physical)
            {
                currentTurn.PhysicalInput = physical;
                inputChanged = () => OnPhysicalInput(currentTurn, physical);
                physical.Changed += inputChanged;
                if (physical.StopRequested)
                    inputChanged();
            }
            uint lastKnownInputTick = _desktop.GetLastInputTick();

            // Capture initial frame (or reuse fresh non-stale prefetched voice frame).
            CapturedFrame? activeFrame = null;
            List<FrameAttachment> nextImages = [];
            string? initialFrameSummaryForStep0 = null;
            long? nextImagesAccessRevision = null;
            double? nextLivePictureTime = null;
            if (TryReadScreenAccessRevision(out long initAccessRev, out CancellationToken initRevokeCt) && _options.EnableAutoCaptureOnTurnStart)
            {
                var captureSw = Stopwatch.StartNew();
                bool reusedPrefetch = false;
                bool reusedWarmedScreenshot = false;
                if (fromVoice)
                {
                    int livePid = _desktop.ActiveExternalProcessId;
                    nint liveWin = _desktop.ActiveExternalWindowHandle;
                    nint liveDisp = _desktop.ActiveDisplayHandle;
                    ResolvedInitialVoiceFrame resolvedInit = await ResolveInitialVoiceFrameAsync(
                        consume: true,
                        invalidatedByInterruptedTurn: invalidatedPrewarmedFrame,
                        forceFreshCapture: forceFreshCapture,
                        livePid: livePid,
                        liveWindowHandle: liveWin,
                        liveDisplayHandle: liveDisp,
                        expectedScreenAccessRevision: initAccessRev,
                        revocationCt: initRevokeCt,
                        ct: turnCt).ConfigureAwait(false);
                    activeFrame = resolvedInit.Frame;
                    reusedPrefetch = resolvedInit.ReusedPrefetch;
                    reusedWarmedScreenshot = resolvedInit.ReusedWarmedScreenshot;
                    if (reusedPrefetch && activeFrame is not null)
                    {
                        _telemetry.RecordEvent("capture.prefetch_reused", currentTurn.TurnId, new Dictionary<string, object?>
                        {
                            ["age_ms"] = Math.Round(resolvedInit.PrefetchAgeMs, 1),
                            ["frame_id"] = activeFrame.FrameId,
                            ["capture_ms"] = 0,
                            ["reused_warmed_screenshot"] = reusedWarmedScreenshot
                        });
                    }
                }
                else
                {
                    ClearPrefetchedFrame();
                    using var initCapCts = initRevokeCt.CanBeCanceled
                        ? CancellationTokenSource.CreateLinkedTokenSource(turnCt, initRevokeCt)
                        : CancellationTokenSource.CreateLinkedTokenSource(turnCt);
                    try
                    {
                        activeFrame = (forceFreshCapture || invalidatedPrewarmedFrame)
                            ? await _desktop.CaptureFreshVerificationFrameAsync(initCapCts.Token).ConfigureAwait(false)
                            : await _desktop.CaptureScreenAsync(highDetail: false, roiOnFullImage: null, initCapCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!turnCt.IsCancellationRequested && !IsScreenAccessStillValid(initAccessRev))
                    {
                        activeFrame = null;
                    }
                }

                captureSw.Stop();
                if (!reusedPrefetch)
                    totalCaptureMs += captureSw.ElapsedMilliseconds;

                if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                if (!IsScreenAccessStillValid(initAccessRev) || activeFrame is null)
                {
                    const string permMsg = "屏幕访问已关闭，已暂停验证。";
                    EmitSay(permMsg);
                    return CompleteTurn(
                        currentTurn,
                        completed: false,
                        budgetExhausted: false,
                        finalSay: permMsg,
                        stepsExecuted: stepsExecuted,
                        totalToolCalls: totalToolCalls,
                        stopReason: "capture_permission_revoked",
                        totalCaptureMs: totalCaptureMs,
                        firstTtfbMs: firstTtfbMs,
                        totalToolExecMs: totalToolExecMs,
                        turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                }
                else
                {
                    // Atomic Issue #35 frame finalization: LatestFrame+Backdrop -> CoordinateSpace -> Overlay Display Sync -> DisplayHandle publish.
                    activeFrame = FinalizeFrame(activeFrame!);
                    SyncTransportPictureGeometryIfNeeded(activeFrame);

                    int seq = _archive.RecordFrame(
                        activeFrame.Jpeg,
                        activeFrame.ImageWidth,
                        activeFrame.ImageHeight,
                        activeFrame.ActiveApp,
                        activeFrame.ActiveWindowTitle,
                        "turn_start",
                        TruncateHint(userInput));

                    _telemetry.SaveFrame(currentTurn.TurnId, 0, "initial", activeFrame.Jpeg);
                    _telemetry.RecordEvent("capture.initial", currentTurn.TurnId, new Dictionary<string, object?>
                    {
                        ["capture_ms"] = reusedPrefetch ? 0 : captureSw.ElapsedMilliseconds,
                        ["reused_prefetch"] = reusedPrefetch,
                        ["reused_warmed_screenshot"] = reusedWarmedScreenshot,
                        ["frame_seq"] = seq,
                        ["width"] = activeFrame.ImageWidth,
                        ["height"] = activeFrame.ImageHeight,
                        ["app"] = activeFrame.ActiveApp,
                        ["window"] = activeFrame.ActiveWindowTitle
                    });

                    // PR #168: Keep initial single screenshot uncaptioned so TerraConversationWindow places
                    // input_image BEFORE dynamic turnHeader/prompt text (byte-identical prefix with visual KV warmup),
                    // while preserving [Screen #seq | ...] metadata inside dynamic text for the model!
                    initialFrameSummaryForStep0 = BuildInitialFrameCaption(activeFrame, seq);
                    nextImages.Add(new FrameAttachment(
                        activeFrame.Jpeg,
                        activeFrame.ImageWidth,
                        activeFrame.ImageHeight,
                        string.Empty));
                    nextImagesAccessRevision = initAccessRev;
                }
            }
            else if (!fromVoice)
            {
                ClearPrefetchedFrame();
            }

            // Anchor state scoped to the active frame and active window.
            DesktopPixel? anchoredPixel = null;
            (double X, double Y)? anchoredImagePoint = null;
            string? anchorApp = null;
            string? anchorWindowTitle = null;

            string nextUserText = effectivePrompt;
            bool isContinuation = false;
            RolledBackRetryStepPayload? pendingRolledBackRetry = null;
            SingleTrackPlan.DirtyGoalSnapshot? queuedDirtyGoalForNextStep = null;
            long? queuedDirtyGoalVoiceGen = null;
            bool queuedDirtyWasMidTurnContinuation = false;
            bool queuedDirtyPriorDispatchedConfirmed = true;
            int maxSteps = _options.MaxStepsPerTurn <= 0 ? int.MaxValue : _options.MaxStepsPerTurn;
            int maxBatchCommands = _options.MaxCommandsPerBatch <= 0 ? int.MaxValue : _options.MaxCommandsPerBatch;
            int consecutiveParseErrorSteps = 0;
            int consecutiveIncompleteProseSteps = 0;
            double? lastModelRttSeconds = null;
            bool turnHasFormalVisualAnswer = false;
            string? pendingInterruptedSummary = ConsumeInterruptedActionSummary();
            // PR #47 + PR #80 + PR #173: Preserve search launcher verification state, pre-hotkey snapshot,
            // and turn-scoped Search ownership / bounded ResultReady recovery candidate across responses.
            bool awaitingLauncherVerification = false;
            bool launcherVerificationUsesSnapshot = false;
            SearchLauncherWindowSnapshot? preHotkeyLauncherSnapshot = null;
            TurnOpenedSearchState? turnOpenedSearch = null;
            TurnOpenedSearchState? revokedSearchRecoveryCandidate = null;
            LiveFocusIdentity? queryKeyboardTarget = null;
            LiveFocusIdentity? keyboardTarget = null;
            LiveFocusIdentity? pendingSubmitTarget = null;
            KeyboardFocusLoss? keyboardFocusLoss = null;
            // PR #165 R2 P1 #4: Survive steering yields across responses until a verified post-input CaptureAfterInputAsync frame is obtained.
            bool requiresFreshObservation = false;
            // PR #80: One transition recheck budget per transition kind per user turn (at most two).
            var checkedTransitions = new HashSet<TransitionRecheckKind>();
            // PR #93: At most 1 bounded self-heal continuation per user turn when `done`/`stop` follows command/parse errors.
            bool stopErrorSelfHealUsedInTurn = false;
            // PR #62: Track last outbound screenshot snapshot to deduplicate unchanged pure-sleep continuation frames.
            SessionCaptureCoordinator.SleepScreenSnapshot? lastSentScreenSnapshot =
                SessionCaptureCoordinator.SleepScreenSnapshot.TryCreate(activeFrame);
            // PR #120: Cooperative voice steering state across steps within the same turn/epoch.
            bool steeringContinuationPending = false;
            bool requestCommitted = false;

            for (int step = 0; step < maxSteps; step++)
            {
                if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(turnCt);
                CancellationToken stepCt = stepCts.Token;
                ulong? stepGeneration = null;
                IReadOnlyList<SteeringInboxItem> deliveredSteeringItems = [];

                bool stepStillOwned;
                lock (_turnControlGate)
                {
                    stepStillOwned = ReferenceEquals(_activeTurn, currentTurn) &&
                                     !currentTurn.HardRevoked &&
                                     !currentTurn.Permit.IsRevoked &&
                                     !turnCt.IsCancellationRequested;
                    if (stepStillOwned)
                    {
                        currentTurn.StepCts = stepCts;
                        if (!steeringContinuationPending && (currentTurn.YieldRequested || currentTurn.SteeringInbox.HasPending))
                            steeringContinuationPending = true;
                    }
                }
                if (!stepStillOwned)
                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                if (!steeringContinuationPending)
                {
                    stepGeneration = _model.ReserveResponseGeneration();
                    lock (_turnControlGate)
                        _activeResponseGeneration = stepGeneration;
                }

                bool isSteeringStep = steeringContinuationPending;
                string? steeringInterruptedDrawing = null;
                string? deliveredSteeringAdmissionHeader = null;
                Func<string?>? deliveredSteeringAmbientProvider = null;
                PhysicalYieldFence? handoff = null;
                if (isSteeringStep)
                {
                    pendingRolledBackRetry = null;
                    queuedDirtyGoalForNextStep = null;
                    queuedDirtyGoalVoiceGen = null;
                    steeringContinuationPending = false;
                    nextLivePictureTime = null;
                    await currentTurn.PhysicalRelease.ConfigureAwait(false);

                    // PR #120 Round-1 P1 #5 + PR #175 R2 P1 #1: Centralize pre-steering cleanup so even late steering arriving
                    // during WaitForSettleAsync or response.incomplete ALWAYS releases held inputs and fails closed if stuck!
                    if (_desktop.HeldInputs.Count > 0)
                    {
                        await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);
                        lastKnownInputTick = _desktop.GetLastInputTick();
                        if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        if (_desktop.HeldInputs.Count > 0)
                        {
                            return CompleteTurn(
                                currentTurn,
                                completed: false,
                                budgetExhausted: false,
                                finalSay: string.Empty,
                                stepsExecuted: stepsExecuted,
                                totalToolCalls: totalToolCalls,
                                stopReason: "held_input_release_failed",
                                totalCaptureMs: totalCaptureMs,
                                firstTtfbMs: firstTtfbMs,
                                totalToolExecMs: totalToolExecMs,
                                turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                        }
                    }
                    FinishTurnVisualActions(currentTurn, interrupted: true);
                    _captureCoordinator.InvalidatePrewarmedFrames();

                    // Wait only in the owner of the yielded plan, never on the ASR event thread.
                    // The next picture and response generation must both postdate the wait.
                    SteeringInbox.CoalesceWindow? window;
                    lock (_turnControlGate)
                        window = currentTurn.SteeringInbox.Window;
                    if (window is not null)
                    {
                        await window.WaitAsync(_monotonicNowProvider(), turnCt).ConfigureAwait(false);
                        CancellationTokenSource? expiredWindowGateTimer = null;
                        lock (_turnControlGate)
                        {
                            stepStillOwned = CanDeliverSteeringLocked(currentTurn, turnCt);
                            if (!stepStillOwned)
                            {
                                currentTurn.AcceptingSteering = false;
                                if (ReferenceEquals(_activeTurn, currentTurn) &&
                                    currentTurn.Epoch == TurnEpoch &&
                                    currentTurn.PreflightSteeringBrakeUid is { } expiredGateUid)
                                {
                                    currentTurn.PreflightSteeringBrakeUid = null;
                                    RemovePendingBargeInLocked(expiredGateUid, out expiredWindowGateTimer);
                                    _lateReceiptRouter.MigrateTargets(LateReceiptTarget.ActiveEffectLedger, LateReceiptTarget.RetainedPostStopLedger);
                                    _lateReceiptRouter.RegisterEpoch(currentTurn.Epoch, LateReceiptTarget.RetainedPostStopLedger, currentTurn.EffectLedger);
                                }
                            }
                        }
                        TryCancel(expiredWindowGateTimer);
                        if (!stepStillOwned)
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                    }

                    nextImages = [];
                    nextImagesAccessRevision = null;
                    bool voiceHoldDriftedAtSteering;
                    lock (_turnControlGate)
                        voiceHoldDriftedAtSteering = _focusDriftedDuringVoiceHold;

                    if (currentTurn.PhysicalInput?.Current is null && IsCurrentTurn(currentTurn.Epoch, turnCt))
                    {
                        if (requiresFreshObservation)
                        {
                            if (!TryReadScreenAccessRevision(out long steerAccessRev))
                            {
                                const string permMsg = "屏幕访问已关闭，已暂停验证。";
                                EmitSay(permMsg);
                                return CompleteTurn(
                                    currentTurn,
                                    completed: false,
                                    budgetExhausted: false,
                                    finalSay: permMsg,
                                    stepsExecuted: stepsExecuted,
                                    totalToolCalls: totalToolCalls,
                                    stopReason: "capture_permission_revoked",
                                    totalCaptureMs: totalCaptureMs,
                                    firstTtfbMs: firstTtfbMs,
                                    totalToolExecMs: totalToolExecMs,
                                    turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                            }

                            CapturedFrame fresh;
                            try
                            {
                                fresh = await _desktop.CaptureAfterInputAsync(turnCt).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (turnCt.IsCancellationRequested)
                            {
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                            }
                            catch
                            {
                                fresh = new CapturedFrame(0, DateTimeOffset.UtcNow, [], 0, 0, default, 0, 0, string.Empty, string.Empty);
                            }

                            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                            if (!IsScreenAccessStillValid(steerAccessRev))
                            {
                                const string permMsg = "屏幕访问已关闭，已暂停验证。";
                                EmitSay(permMsg);
                                return CompleteTurn(
                                    currentTurn,
                                    completed: false,
                                    budgetExhausted: false,
                                    finalSay: permMsg,
                                    stepsExecuted: stepsExecuted,
                                    totalToolCalls: totalToolCalls,
                                    stopReason: "capture_permission_revoked",
                                    totalCaptureMs: totalCaptureMs,
                                    firstTtfbMs: firstTtfbMs,
                                    totalToolExecMs: totalToolExecMs,
                                    turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                            }

                            if (fresh.Jpeg is null || fresh.Jpeg.Length == 0)
                            {
                                const string failMsg = "无法获取操作后的新屏幕画面，已暂停后续输入。";
                                EmitSay(failMsg);
                                return CompleteTurn(
                                    currentTurn,
                                    completed: false,
                                    budgetExhausted: false,
                                    finalSay: failMsg,
                                    stepsExecuted: stepsExecuted,
                                    totalToolCalls: totalToolCalls,
                                    stopReason: "fresh_capture_unavailable",
                                    totalCaptureMs: totalCaptureMs,
                                    firstTtfbMs: firstTtfbMs,
                                    totalToolExecMs: totalToolExecMs,
                                    turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                            }

                            activeFrame = FinalizeFrame(fresh);
                            SyncTransportPictureGeometryIfNeeded(activeFrame);
                            InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);
                            int seq = _archive.RecordFrame(activeFrame.Jpeg, activeFrame.ImageWidth, activeFrame.ImageHeight,
                                activeFrame.ActiveApp, activeFrame.ActiveWindowTitle, "voice_steering", "fresh");
                            _telemetry.SaveFrame(currentTurn.TurnId, step + 1, "voice_steering", activeFrame.Jpeg);
                            nextImages.Add(new FrameAttachment(activeFrame.Jpeg, activeFrame.ImageWidth, activeFrame.ImageHeight,
                                BuildFrameCaption(activeFrame, seq, changed: true, settled: true, clickPoint: null)));
                            nextImagesAccessRevision = steerAccessRev;
                            lastSentScreenSnapshot = SessionCaptureCoordinator.SleepScreenSnapshot.TryCreate(activeFrame);
                            requiresFreshObservation = false;
                        }
                        else if (TryReadScreenAccessRevision(out long steerAccessRev))
                        {
                            CapturedFrame fresh = voiceHoldDriftedAtSteering
                                ? await _desktop.CaptureAfterInputAsync(turnCt).ConfigureAwait(false)
                                : await _desktop.CaptureScreenAsync(highDetail: false, roiOnFullImage: null, turnCt).ConfigureAwait(false);
                            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                            if (IsScreenAccessStillValid(steerAccessRev) && fresh.Jpeg is { Length: > 0 })
                            {
                                activeFrame = FinalizeFrame(fresh);
                                SyncTransportPictureGeometryIfNeeded(activeFrame);
                                InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);
                                int seq = _archive.RecordFrame(activeFrame.Jpeg, activeFrame.ImageWidth, activeFrame.ImageHeight,
                                    activeFrame.ActiveApp, activeFrame.ActiveWindowTitle, "voice_steering", "fresh");
                                _telemetry.SaveFrame(currentTurn.TurnId, step + 1, "voice_steering", activeFrame.Jpeg);
                                nextImages.Add(new FrameAttachment(activeFrame.Jpeg, activeFrame.ImageWidth, activeFrame.ImageHeight,
                                    BuildFrameCaption(activeFrame, seq, changed: true, settled: true, clickPoint: null)));
                                nextImagesAccessRevision = steerAccessRev;
                                lastSentScreenSnapshot = SessionCaptureCoordinator.SleepScreenSnapshot.TryCreate(activeFrame);
                            }
                        }
                    }
                    if (currentTurn.PhysicalInput is { Current: not null } gate)
                    {
                        var observation = await CaptureForHandoffAsync(currentTurn, gate, turnCt).ConfigureAwait(false);
                        if (!IsScreenAccessStillValid(observation.ScreenAccessRevision))
                        {
                            const string permMsg = "屏幕访问已关闭，已暂停验证。";
                            EmitSay(permMsg);
                            return CompleteTurn(
                                currentTurn,
                                completed: false,
                                budgetExhausted: false,
                                finalSay: permMsg,
                                stepsExecuted: stepsExecuted,
                                totalToolCalls: totalToolCalls,
                                stopReason: "capture_permission_revoked",
                                totalCaptureMs: totalCaptureMs,
                                firstTtfbMs: firstTtfbMs,
                                totalToolExecMs: totalToolExecMs,
                                turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                        }
                        handoff = observation.Fence;
                        queuedDirtyGoalForNextStep = null;
                        queuedDirtyGoalVoiceGen = null;
                        activeFrame = FinalizeFrame(observation.Frame);
                        SyncTransportPictureGeometryIfNeeded(activeFrame);
                        InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);
                        awaitingLauncherVerification = false;
                        launcherVerificationUsesSnapshot = false;
                        preHotkeyLauncherSnapshot = null;
                        turnOpenedSearch = null;
                        revokedSearchRecoveryCandidate = null;
                        queryKeyboardTarget = null;
                        int seq = _archive.RecordFrame(activeFrame.Jpeg, activeFrame.ImageWidth, activeFrame.ImageHeight,
                            activeFrame.ActiveApp, activeFrame.ActiveWindowTitle, "physical_yield", "fresh");
                        _telemetry.SaveFrame(currentTurn.TurnId, step + 1, "physical_yield", activeFrame.Jpeg);
                        nextImages = [new FrameAttachment(activeFrame.Jpeg, activeFrame.ImageWidth, activeFrame.ImageHeight,
                            BuildFrameCaption(activeFrame, seq, changed: true, settled: true, clickPoint: null))];
                        nextImagesAccessRevision = observation.ScreenAccessRevision;
                        lastSentScreenSnapshot = SessionCaptureCoordinator.SleepScreenSnapshot.TryCreate(activeFrame);
                        lastKnownInputTick = _desktop.GetLastInputTick();
                        isContinuation = true;
                        requiresFreshObservation = false;
                    }

                    // PR #120 Round-3 P0 #1: Re-verify turn ownership, HardRevoked == false, and Yielding
                    // (non-Revoked) permit atomically under `_turnControlGate` BEFORE minting a fresh Open permit!
                    List<TaskCompletionSource<bool>>? oldPermitWaiters;
                    CancellationTokenSource? expiredPermitGateTimer = null;
                    bool steeringPermitValid;
                    lock (_turnControlGate)
                    {
                        steeringPermitValid = CanDeliverSteeringLocked(currentTurn, turnCt);
                        if (!steeringPermitValid)
                        {
                            currentTurn.AcceptingSteering = false;
                            if (ReferenceEquals(_activeTurn, currentTurn) &&
                                currentTurn.Epoch == TurnEpoch &&
                                currentTurn.PreflightSteeringBrakeUid is { } expiredGateUid)
                            {
                                currentTurn.PreflightSteeringBrakeUid = null;
                                RemovePendingBargeInLocked(expiredGateUid, out expiredPermitGateTimer);
                                _lateReceiptRouter.MigrateTargets(LateReceiptTarget.ActiveEffectLedger, LateReceiptTarget.RetainedPostStopLedger);
                                _lateReceiptRouter.RegisterEpoch(currentTurn.Epoch, LateReceiptTarget.RetainedPostStopLedger, currentTurn.EffectLedger);
                            }
                        }

                        if (steeringPermitValid)
                        {
                            stepGeneration = _model.ReserveResponseGeneration();
                            _activeResponseGeneration = stepGeneration;
                            deliveredSteeringItems = currentTurn.SteeringInbox.Deliver(forGeneration: stepGeneration);
                            oldPermitWaiters = currentTurn.Permit.RevokeDetachingWaiters();
                            var nextPermit = new ExecutionPermit(currentTurn.Epoch, _monotonicNowProvider);
                            if (_focusDriftedDuringVoiceHold)
                            {
                                // PR #173 R2 P2 #5: Preserve unresolved PartiallyDelivered / SubmissionUncertain /
                                // Submitted severity across voice-hold drift instead of downgrading to NotStarted!
                                KeyboardDeliveryState voiceDriftDelivery =
                                    keyboardFocusLoss is { } prevLoss && !prevLoss.Delivery.AllowsSearchRecovery()
                                        ? prevLoss.Delivery
                                        : KeyboardDeliveryState.NotStarted;
                                keyboardFocusLoss = new KeyboardFocusLoss("voice_hold_focus_drift", voiceDriftDelivery);
                                keyboardTarget = null;
                                pendingSubmitTarget = null;
                                queryKeyboardTarget = null;
                                turnOpenedSearch = null;
                                revokedSearchRecoveryCandidate = null;
                                awaitingLauncherVerification = false;
                                launcherVerificationUsesSnapshot = false;
                                preHotkeyLauncherSnapshot = null;
                            }
                            _focusDriftedDuringVoiceHold = false;
                            if (HasAnyVoiceHoldsLocked())
                            {
                                _holdFocusBaseline ??= TryCaptureHoldFocusBaseline();
                                nextPermit.Hold();
                            }
                            else
                            {
                                _holdFocusBaseline = null;
                            }
                            currentTurn.Permit = nextPermit;
                            currentTurn.PhysicalYield = null;
                            currentTurn.InputDemand = CommandInputScope.Passive;
                            currentTurn.YieldRequested = false;
                            currentTurn.YieldingResponseGeneration = null;
                        }
                        else
                        {
                            oldPermitWaiters = currentTurn.Permit.RevokeDetachingWaiters();
                        }
                    }
                    ExecutionPermit.ResumeWaiters(oldPermitWaiters);
                    TryCancel(expiredPermitGateTimer);
                    if (!steeringPermitValid)
                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                    // PR #108 + PR #120: Deliver any sealed interrupted-drawing summary into the steering step
                    // BEFORE resetting per-subgoal VisualProgress so a rollback on this steering step preserves it!
                    steeringInterruptedDrawing = PeekVisualSummary();
                    if (steeringInterruptedDrawing is not null)
                        DeliverVisualSummary(currentTurn, steeringInterruptedDrawing);

                    if (handoff is not null)
                    {
                        nextUserText = HandoffNotice(currentTurn, handoff, activeFrame?.CapturedAtMonotonic,
                            deliveredSteeringItems.Count > 0, requestCommitted ? null : effectivePrompt);
                        lock (_visualProgressGate)
                            currentTurn.VisualActionsFinished = false;
                    }
                    if (deliveredSteeringItems.Count > 0)
                    {
                        consecutiveIncompleteProseSteps = 0;
                        for (int si = deliveredSteeringItems.Count - 1; si >= 0; si--)
                        {
                            deliveredSteeringAdmissionHeader ??= deliveredSteeringItems[si].AdmissionHeader;
                            deliveredSteeringAmbientProvider ??= deliveredSteeringItems[si].EphemeralAmbientProvider;
                            if (deliveredSteeringAdmissionHeader is not null && deliveredSteeringAmbientProvider is not null)
                                break;
                        }
                        string steeringRequest = string.Join("\n", deliveredSteeringItems.Select(static s => s.Text));
                        lock (_visualProgressGate)
                        {
                            currentTurn.VisualProgress = new VisualProgressTracker(steeringRequest);
                            currentTurn.VisualActionsFinished = false;
                        }

                        string priorGoal;
                        lock (_memoryGate)
                            priorGoal = _activeTurnUserPrompt ?? string.Empty;

                        var sbSteer = new StringBuilder(nextUserText.Length + steeringRequest.Length + 512);
                        if (!string.IsNullOrWhiteSpace(nextUserText))
                            sbSteer.AppendLine(nextUserText);
                        // [EffectLedger] is rendered once via the unified Tier-2 TurnHeader below (no duplicate injection).
                        sbSteer.AppendLine("Update: voice_steering");
                        if (steeringInterruptedDrawing is null && !string.IsNullOrWhiteSpace(priorGoal))
                        {
                            string cleanedPrior = SkydiveWireProtocol.SanitizeGoalContext(priorGoal, maxLength: 320);
                            if (cleanedPrior.Length > 0)
                                sbSteer.Append("Prior goal (context only): \"").Append(cleanedPrior).AppendLine("\"");
                        }
                        sbSteer.AppendLine("Latest user request:");
                        sbSteer.Append(steeringRequest);
                        nextUserText = sbSteer.ToString();

                        lock (_turnControlGate)
                            _activeTurnInputSource = "voice";
                        _transcriptFeedback.ShowAcknowledged(steeringRequest, "voice");
                        _telemetry.RecordEvent("voice.steering_delivered", currentTurn.TurnId, new Dictionary<string, object?>
                        {
                            ["step"] = step + 1,
                            ["utterance_ids"] = deliveredSteeringItems.Select(static s => s.Id).ToArray()
                        });
                    }
                }

                try
                {
                int round = step + 1;
                string callId = TelemetryLogger.FormatCallId(currentTurn.TurnId, round);
                stepsExecuted = round;
                UpdateSnapshot(s => s with
                {
                    State = AgentSessionState.Thinking,
                    StatusText = step == 0 ? "Thinking..." : $"Thinking (step {step + 1})...",
                    StepCount = step + 1,
                    HeldInputs = _desktop.HeldInputs.ToArray()
                });

                string instructions = BuildTurnSystemInstructions(activeFrame, summaryOnly: false);
                ExecutionPermit stepPermit = currentTurn.Permit;
                var (reviewSummary, observedRevision) = stepPermit.ObserveReviewForStep();

                ModelTurnRequest request;
                IReadOnlyList<(long Epoch, long LedgerRevision)> pendingDeliveredHistoricalEpochs = [];
                string stepBaseUserText;
                string? stepFocusedUiSummary = null;
                SingleTrackPlan.DirtyGoalSnapshot? currentStepDirtyGoalAck = null;
                long? currentStepDirtyGoalVoiceGen = null;
                bool currentStepDirtyWasMidTurnContinuation = false;
                bool currentStepDirtyPriorDispatchedConfirmed = true;
                bool stepGoalExplicitlyUnconfirmed = false;
                if (pendingRolledBackRetry is { } replayStep)
                {
                    pendingRolledBackRetry = null;
                    handoff = replayStep.Handoff;
                    nextLivePictureTime = replayStep.LivePictureTime;
                    isContinuation = replayStep.IsContinuation;
                    currentStepDirtyGoalAck = replayStep.DirtyGoalAck;
                    currentStepDirtyGoalVoiceGen = replayStep.DirtyGoalVoiceGeneration;
                    currentStepDirtyWasMidTurnContinuation = replayStep.DirtyGoalWasMidTurnContinuation;
                    currentStepDirtyPriorDispatchedConfirmed = replayStep.DirtyGoalPriorDispatchedConfirmed;
                    stepGoalExplicitlyUnconfirmed = currentStepDirtyGoalAck is { SpeechConfirmed: false };
                    if (stepGoalExplicitlyUnconfirmed &&
                        !VerifyAndDowngradeUnconfirmedDirtyVoice(currentTurn, currentStepDirtyGoalVoiceGen, turnCt))
                    {
                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                    }
                    // Codex R2 P1 #2: Atomically rebind the already-in-flight steering batch to this retry's
                    // freshly reserved stepGeneration without absorbing newly arrived pending steering items!
                    lock (_turnControlGate)
                        currentTurn.SteeringInbox.RebindInFlightGeneration(stepGeneration);
                    IReadOnlyList<FrameAttachment> replayImages = replayStep.Request.Images;
                    long? replayAccessRev = replayStep.ImagesAccessRevision;
                    if (replayImages.Count > 0 && !AreOutboundImagesAuthorized(replayImages, replayAccessRev))
                    {
                        if (handoff is not null || replayStep.RequiresAuthorizedImage)
                        {
                            const string permMsg = "屏幕访问已关闭，已暂停验证。";
                            EmitSay(permMsg);
                            return CompleteTurn(
                                currentTurn,
                                completed: false,
                                budgetExhausted: false,
                                finalSay: permMsg,
                                stepsExecuted: stepsExecuted,
                                totalToolCalls: totalToolCalls,
                                stopReason: "capture_permission_revoked",
                                totalCaptureMs: totalCaptureMs,
                                firstTtfbMs: firstTtfbMs,
                                totalToolExecMs: totalToolExecMs,
                                turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                        }
                        replayImages = Array.Empty<FrameAttachment>();
                        replayAccessRev = null;
                    }
                    nextImages = [.. replayImages];
                    nextImagesAccessRevision = replayAccessRev;
                    stepBaseUserText = replayStep.BaseUserText;
                    pendingDeliveredHistoricalEpochs = replayStep.DeliveredHistoricalEpochs ?? [];
                    request = replayStep.Request with
                    {
                        Instructions = instructions,
                        Images = nextImages
                    };
                }
                else
                {
                    currentStepDirtyGoalAck = queuedDirtyGoalForNextStep;
                    currentStepDirtyGoalVoiceGen = queuedDirtyGoalVoiceGen;
                    currentStepDirtyWasMidTurnContinuation = queuedDirtyWasMidTurnContinuation;
                    currentStepDirtyPriorDispatchedConfirmed = queuedDirtyPriorDispatchedConfirmed;
                    stepGoalExplicitlyUnconfirmed = currentStepDirtyGoalAck is { SpeechConfirmed: false };
                    queuedDirtyGoalForNextStep = null;
                    queuedDirtyGoalVoiceGen = null;
                    queuedDirtyWasMidTurnContinuation = false;
                    queuedDirtyPriorDispatchedConfirmed = true;
                    // R4 P1: Downgrade turn-level confirmation & verify live voice generation/unmuted/ownership
                    // BEFORE the very first await (InspectFocusedUiAsync) so mute mid-UIA immediately cancels B!
                    if (stepGoalExplicitlyUnconfirmed &&
                        !VerifyAndDowngradeUnconfirmedDirtyVoice(currentTurn, currentStepDirtyGoalVoiceGen, turnCt))
                    {
                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                    }
                    string? focusedUiSummary = null;
                    if (ScreenAccessEnabled)
                    {
                        try { focusedUiSummary = await _desktop.InspectFocusedUiAsync(turnCt).ConfigureAwait(false); }
                        catch (OperationCanceledException) { throw; }
                        catch { /* Best-effort UIA context; never block the turn. */ }
                    }
                    stepFocusedUiSummary = focusedUiSummary;

                    PixelRect? composerPictureRect = ComputeComposerPictureRect(_desktop.GetComposerExclusionRect(), activeFrame);
                    string? stepInterruptedSummary = step == 0 ? pendingInterruptedSummary : null;
                    pendingInterruptedSummary = null;
                    string? stepInterruptedDrawing = steeringInterruptedDrawing ??
                        (step == 0 ? PeekVisualSummary() : null);
                    if (steeringInterruptedDrawing is null && stepInterruptedDrawing is not null)
                        DeliverVisualSummary(currentTurn, stepInterruptedDrawing);
                    string? stepUserClearedNotice = null;
                    var (peekedClearNotice, peekedClearRev) = PeekUserClearedNotice();
                    if (peekedClearNotice is not null)
                    {
                        stepUserClearedNotice = peekedClearNotice;
                        RecordStepUserClearedNoticeRevision(currentTurn, peekedClearRev);
                    }
                    else
                    {
                        RecordStepUserClearedNoticeRevision(currentTurn, 0);
                    }
                    IReadOnlyList<string> memoryUpdateNotices = ConsumeMemoryUpdateNotices();
                    (string? stepVoiceAdmissionHeader, Func<string?>? stepEphemeralAmbientProvider) =
                        step == 0 && !isContinuation && fromVoice
                            ? PrepareVoiceAdmissionForTurn(voiceUtteranceId, consume: true, lineageUtteranceIds: turnUtteranceIds)
                            : (deliveredSteeringAdmissionHeader, deliveredSteeringAmbientProvider);
                    // Unified Tier-2 4-state [EffectLedger] block across continuation, post-stop lazy sync,
                    // physical-yield handoff, and voice-steering turns (rendered once per turn, never duplicated!).
                    // Capture exact delivered epoch snapshots and clear ONLY AFTER StreamTurnAsync succeeds!
                    bool needsLedgerForHandoffOrSteer = deliveredSteeringItems.Count > 0 || handoff is not null;
                    string? stepEffectLedgerBlock = null;
                    IReadOnlyList<(long Epoch, long LedgerRevision)> stepDeliveredHistoricalEpochs = [];
                    if (isContinuation || step > 0 || needsLedgerForHandoffOrSteer || _lateReceiptRouter.TrackedCount > 0)
                    {
                        (stepEffectLedgerBlock, stepDeliveredHistoricalEpochs) =
                            _lateReceiptRouter.RenderTier2BlockWithSnapshot(currentTurn.EffectLedger, LateReceiptTarget.ActiveEffectLedger);
                    }
                    if (stepEffectLedgerBlock is null && needsLedgerForHandoffOrSteer)
                        stepEffectLedgerBlock = currentTurn.EffectLedger.BuildSummary();
                    pendingDeliveredHistoricalEpochs = stepDeliveredHistoricalEpochs;
                    string turnHeader = _wire.BuildTurnHeader(
                        _clock(),
                        _sessionClock.Elapsed.TotalSeconds,
                        lastModelRttSeconds,
                        activeFrame?.ImageWidth ?? 0,
                        activeFrame?.ImageHeight ?? 0,
                        _desktop.HeldInputs,
                        focusedUiSummary,
                        _tasks.FormatSummaryLine(),
                        inputSource: fromVoice ? "voice" : "text",
                        composerPictureRect: composerPictureRect,
                        multiDisplaySummary: _desktop.DescribeMultiDisplayTopology(),
                        interruptedActionsSummary: stepInterruptedSummary,
                        memoryUpdateNotices: memoryUpdateNotices,
                        interruptedDrawingSummary: stepInterruptedDrawing,
                        userClearedAnnotationsNotice: stepUserClearedNotice,
                        reviewSummary: reviewSummary,
                        voiceAdmissionHeader: stepVoiceAdmissionHeader,
                        displayPointsPerPixel: ResolveDisplayPointsPerPixelForTier2(activeFrame),
                        cursorSpeedPreset: _desktop.CursorSpeed,
                        visibleOverlaysSummary: _overlayProjector.DescribeVisibleOverlays(),
                        effectLedgerBlock: stepEffectLedgerBlock);
                    string? stepInitialFrameSummary = step == 0 && !isContinuation ? initialFrameSummaryForStep0 : null;
                    initialFrameSummaryForStep0 = null;
                    string headerWithFrame = string.IsNullOrWhiteSpace(stepInitialFrameSummary)
                        ? turnHeader
                        : string.IsNullOrWhiteSpace(turnHeader)
                            ? stepInitialFrameSummary
                            : $"{turnHeader}\n{stepInitialFrameSummary}";
                    string framedUserText = string.IsNullOrWhiteSpace(headerWithFrame)
                        ? nextUserText
                        : $"{headerWithFrame}\n\n{nextUserText}";
                    // P0 #185/#190 Tier-2 isolation: LivePartialTier2Header is prepended ONLY to dynamic Tier-2
                    // UserText while live speech is unconfirmed (NEVER mutating Tier-1 system prompt or memory!).
                    // P0 #1/#2/#3 & #185 Tier-2 isolation: evaluate strictly from this carrier step's frozen dirty snapshot
                    // (allowing true -> false when a confirmed turn drains an unconfirmed partial!) or per-turn confirmation.
                    if (stepGoalExplicitlyUnconfirmed ||
                        (!currentTurn.SpeechConfirmedForDispatchedGoal && currentStepDirtyGoalAck is not { SpeechConfirmed: true }))
                    {
                        framedUserText = $"{SingleTrackVoiceCoordinator.LivePartialTier2Header}\n\n{framedUserText}";
                    }

                    stepBaseUserText = framedUserText;
                    request = new ModelTurnRequest(
                        Instructions: instructions,
                        UserText: framedUserText,
                        Images: nextImages,
                        IsContinuation: isContinuation,
                        EphemeralUserContextProvider: stepEphemeralAmbientProvider);
                }

                IWireStreamParser parser = _wire.CreateResilientStreamParser();
                (double Width, double Height)? stepPictureBounds = activeFrame is { ImageWidth: > 0, ImageHeight: > 0 }
                    ? (activeFrame.ImageWidth, activeFrame.ImageHeight)
                    : null;
                ResetStreamingPreviewState();
                var parsedCommands = new List<WireCommand>();
                var stepProseLines = new List<string>();
                string? latestStepProse = null;
                bool holdingPartialRefusalProse = false;
                string? heldFirstProseLine = null;
                var liveSayBuilder = new StringBuilder();

                void ReleaseHeldFirstProseLineIfAny(bool isTurnContinuing = true)
                {
                    if (heldFirstProseLine is not { } held)
                        return;
                    heldFirstProseLine = null;
                    latestStepProse = held;
                    EmitNarration(DesktopOverlayProjector.BuildProseNarrationEvent(
                        text: held,
                        isStreaming: isTurnContinuing,
                        hasFormalVisualAnswer: turnHasFormalVisualAnswer,
                        isTurnContinuing: isTurnContinuing,
                        activeFrame: activeFrame,
                        uncomposedBackdropJpeg: _captureCoordinator.LatestBackdropJpeg));
                    EmitTurnTtfMeaningfulIfNeeded(currentTurn.TurnId, kind: "prose", streamed: false);
                }
                bool suppressLiveSay = false;
                bool liveSayEmittedInStep = false;
                string lastEmittedSay = string.Empty;

                // Live SSE streaming FIFO dispatch for pure overlay/drawing commands (e.g. pen/circle/label),
                // with strict FIFO barrier across ALL overlay commands so incremental `ink text1` previews never
                // overtake queued prior strokes, clears, or overlapping pills (PR #50).
                bool liveOverlayStreamingActive = true;
                bool liveOverlayChainAborted = false;
                int streamedCommandsCount = 0;
                // PR #66 P1-1 + PR #165: once `done`/`stop`/`hangup` or a Quit shortcut (`Alt+F4`/`Ctrl+Q`) is queued
                // in the stream, lock out all trailing same-delta & late-delta commands, patch blocks, prose, and previews.
                bool terminationQueued = false;
                var streamedSimHeldKeys = new List<string>(_desktop.HeldInputs);
                int pendingOverlayChainCount = 0;
                Task liveOverlayChain = Task.CompletedTask;
                var streamedOverlayResults = new Dictionary<int, Task<ToolExecutionResult>>();
                var overlayChainGate = new object();

                bool CanStreamInkText1PreviewNow()
                {
                    if (!liveOverlayStreamingActive || terminationQueued)
                        return false;
                    lock (overlayChainGate)
                    {
                        if (pendingOverlayChainCount > 0)
                            return false;
                    }
                    return true;
                }

                void UpdatePartialLineStreamingPreview()
                {
                    if (!IsCurrentTurn(currentTurn.Epoch, turnCt) || terminationQueued)
                        return;

                    PartialLinePreview preview = parser.GetCurrentPartialPreview(stepPictureBounds);
                    switch (preview.Kind)
                    {
                        case PartialLinePreviewKind.InkText1 when preview.InkText1 is { } inkPreview:
                        {
                            Guid streamingId;
                            bool allocatedNew = false;
                            lock (_streamingPreviewGate)
                            {
                                if (_dismissedStreamingText1 || !CanStreamInkText1PreviewNow())
                                    return;
                                if (_activeStreamingInkTextId is { } existingId)
                                {
                                    if (_activeStreamingInkTextLastPreview == inkPreview)
                                        return;
                                    streamingId = existingId;
                                }
                                else
                                {
                                    // PR #129 Codex P1 #2: Register streamingId BEFORE calling ProjectStreamingInkText1Safe
                                    // so a dismissal or clear arriving during first projection latches _dismissedStreamingText1!
                                    streamingId = Guid.NewGuid();
                                    _activeStreamingInkTextId = streamingId;
                                    allocatedNew = true;
                                }
                            }

                            if (_overlayProjector.ProjectStreamingInkText1Safe(streamingId, inkPreview, activeFrame))
                            {
                                bool stillLive;
                                lock (_streamingPreviewGate)
                                {
                                    stillLive = !_dismissedStreamingText1 && _activeStreamingInkTextId == streamingId;
                                    if (stillLive)
                                        _activeStreamingInkTextLastPreview = inkPreview;
                                }
                                if (!stillLive)
                                {
                                    _overlayProjector.CancelStreamingInkText1Safe(streamingId);
                                    return;
                                }
                                turnHasFormalVisualAnswer = true;
                                if (!string.IsNullOrWhiteSpace(inkPreview.Text))
                                    EmitTurnTtfMeaningfulIfNeeded(currentTurn.TurnId, kind: "ink_text1", streamed: true);
                            }
                            else if (allocatedNew)
                            {
                                lock (_streamingPreviewGate)
                                {
                                    if (_activeStreamingInkTextId == streamingId)
                                    {
                                        _activeStreamingInkTextId = null;
                                        _activeStreamingInkTextLastPreview = null;
                                    }
                                }
                            }
                            break;
                        }

                        case PartialLinePreviewKind.Prose when !string.IsNullOrWhiteSpace(preview.ProseText):
                        {
                            string trimmedPartial = preview.ProseText!.Trim();
                            if (trimmedPartial.Length == 0)
                                return;
                            if (parsedCommands.Count == 0 && stepProseLines.Count == 0 && heldFirstProseLine is null &&
                                ResponseSafetyHelper.ShouldHoldRefusalProsePreview(trimmedPartial, holdingPartialRefusalProse))
                            {
                                holdingPartialRefusalProse = true;
                                return;
                            }
                            holdingPartialRefusalProse = false;
                            // Codex R1 P2 #3: Release held first prose line BEFORE emitting line 2's partial preview so HUD stays strictly FIFO!
                            if (heldFirstProseLine is not null)
                                ReleaseHeldFirstProseLineIfAny(isTurnContinuing: true);
                            lock (_streamingPreviewGate)
                            {
                                if (string.Equals(_streamedPartialProse, trimmedPartial, StringComparison.Ordinal))
                                    return;
                                _streamedPartialProse = trimmedPartial;
                            }
                            EmitNarration(DesktopOverlayProjector.BuildProseNarrationEvent(
                                text: trimmedPartial,
                                isStreaming: true,
                                hasFormalVisualAnswer: turnHasFormalVisualAnswer,
                                isTurnContinuing: true,
                                activeFrame: activeFrame,
                                uncomposedBackdropJpeg: _captureCoordinator.LatestBackdropJpeg));
                            EmitTurnTtfMeaningfulIfNeeded(currentTurn.TurnId, kind: "prose", streamed: true);
                            break;
                        }
                    }
                }

                void CancelActiveStreamingInkPreviewIfAny()
                {
                    Guid? activeId;
                    lock (_streamingPreviewGate)
                    {
                        activeId = _activeStreamingInkTextId;
                        _activeStreamingInkTextId = null;
                        _activeStreamingInkTextLastPreview = null;
                    }
                    if (activeId is { } id)
                        _overlayProjector.CancelStreamingInkText1Safe(id);
                }

                var modelSw = Stopwatch.StartNew();
                long stepTtfbMs = -1;

                void ProcessStreamedCommands(IReadOnlyList<WireCommand> newlyParsed)
                {
                    foreach (WireCommand cmd in newlyParsed)
                    {
                        if (terminationQueued)
                        {
                            if (cmd.Action is CancelReviewAction && parsedCommands[^1].Action is ConfirmAction)
                                parsedCommands[^1] = cmd;
                            CancelActiveStreamingInkPreviewIfAny();
                            continue;
                        }

                        if (cmd.Action is ProseNarrationAction prose)
                        {
                            string? previouslyStreamed;
                            lock (_streamingPreviewGate)
                            {
                                _dismissedStreamingText1 = false;
                                previouslyStreamed = _streamedPartialProse;
                                _streamedPartialProse = null;
                            }
                            CancelActiveStreamingInkPreviewIfAny();
                            holdingPartialRefusalProse = false;

                            string trimmedProse = prose.Text.Trim();
                            if (heldFirstProseLine is not null)
                                ReleaseHeldFirstProseLineIfAny(isTurnContinuing: true);

                            bool isFirstProseLine = parsedCommands.Count == 0 && stepProseLines.Count == 0;
                            parsedCommands.Add(cmd);

                            if (!string.IsNullOrEmpty(trimmedProse))
                            {
                                stepProseLines.Add(trimmedProse);
                                if (isFirstProseLine &&
                                    previouslyStreamed is null &&
                                    ResponseSafetyHelper.IsStandardizedRefusalLine(trimmedProse))
                                {
                                    heldFirstProseLine = trimmedProse;
                                    continue;
                                }

                                latestStepProse = trimmedProse;
                                if (!string.Equals(previouslyStreamed, trimmedProse, StringComparison.Ordinal))
                                {
                                    EmitNarration(DesktopOverlayProjector.BuildProseNarrationEvent(
                                        text: trimmedProse,
                                        isStreaming: true,
                                        hasFormalVisualAnswer: turnHasFormalVisualAnswer,
                                        isTurnContinuing: true,
                                        activeFrame: activeFrame,
                                        uncomposedBackdropJpeg: _captureCoordinator.LatestBackdropJpeg));
                                }
                                EmitTurnTtfMeaningfulIfNeeded(currentTurn.TurnId, kind: "prose", streamed: previouslyStreamed is not null);
                            }
                            continue;
                        }

                        holdingPartialRefusalProse = false;
                        if (heldFirstProseLine is not null)
                            ReleaseHeldFirstProseLineIfAny(isTurnContinuing: true);

                        if (cmd.Action is ApplyPatchAction or InvalidCommandAction)
                        {
                            lock (_streamingPreviewGate)
                            {
                                _dismissedStreamingText1 = false;
                                _streamedPartialProse = null;
                            }
                            CancelActiveStreamingInkPreviewIfAny();
                            parsedCommands.Add(cmd);
                            if (cmd.Action is InvalidCommandAction)
                                liveOverlayStreamingActive = false;
                            continue;
                        }

                        bool wasDismissedStreamingText1;
                        Guid? matchedStreamingInkId = null;
                        lock (_streamingPreviewGate)
                        {
                            _streamedPartialProse = null;
                            wasDismissedStreamingText1 = _dismissedStreamingText1;
                            _dismissedStreamingText1 = false;
                            if (!wasDismissedStreamingText1 &&
                                cmd.Action is LabelAction { IsInkText: true } &&
                                _activeStreamingInkTextId is { } activeStreamId)
                            {
                                matchedStreamingInkId = activeStreamId;
                                _activeStreamingInkTextId = null;
                                _activeStreamingInkTextLastPreview = null;
                                _inFlightFinalizingStreamingInkTextIds.Add(activeStreamId);
                            }
                        }

                        // PR #50: If the user explicitly dismissed this in-flight streaming `ink text1` pill mid-line,
                        // do NOT resurrect it when the terminating newline arrives.
                        if (wasDismissedStreamingText1 && cmd.Action is LabelAction { IsInkText: true })
                        {
                            CancelActiveStreamingInkPreviewIfAny();
                            continue;
                        }

                        if (matchedStreamingInkId is null)
                            CancelActiveStreamingInkPreviewIfAny();

                        parsedCommands.Add(cmd);

                        if (currentTurn.PhysicalInput is { } observing)
                        {
                            currentTurn.InputDemand |= PhysicalInputGate.Classify(cmd.Action);
                            if (observing.Current?.Conflicts(currentTurn.InputDemand) == true)
                                observing.Notify();
                        }

                        if (cmd.Action is DoneAction or ConfirmAction or CancelReviewAction ||
                            SessionCaptureCoordinator.IsQuitShortcut(cmd.Action, streamedSimHeldKeys, out _))
                        {
                            terminationQueued = true;
                            liveOverlayStreamingActive = false;
                            CancelActiveStreamingInkPreviewIfAny();
                            continue;
                        }

                        if (cmd.Action is HoldAction simHold && !VirtualCursorSessionController.IsMouseHoldTarget(simHold.Target))
                        {
                            if (!streamedSimHeldKeys.Any(k => string.Equals(k, simHold.Target, StringComparison.OrdinalIgnoreCase)))
                                streamedSimHeldKeys.Add(simHold.Target);
                        }
                        else if (cmd.Action is ReleaseAction)
                        {
                            streamedSimHeldKeys.Clear();
                        }

                        if (cmd.Action is LabelAction { IsInkText: true } or PlatterAction)
                            turnHasFormalVisualAnswer = true;

                        if (liveOverlayStreamingActive && _wire.IsOverlayTool(cmd.ToolName))
                        {
                            // Codex R2 P1: Enforce per-batch command cap BEFORE queuing streamed overlay execution
                            // so over-budget drawings can never land on screen before the batch loop checks maxBatchCommands!
                            if (streamedCommandsCount >= maxBatchCommands)
                            {
                                liveOverlayStreamingActive = false;
                            }
                            else
                            {
                                streamedCommandsCount++;
                                WireCommand overlayCmd = cmd;
                                CapturedFrame? overlayFrame = activeFrame;
                                Guid? finalizeId = matchedStreamingInkId;
                                var tcs = new TaskCompletionSource<ToolExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                                streamedOverlayResults[overlayCmd.LineIndex] = tcs.Task;
                                lock (overlayChainGate)
                                    pendingOverlayChainCount++;
                                Task previous = liveOverlayChain;
                                liveOverlayChain = Task.Run(async () =>
                                {
                                    _visualMutationTurn.Value = currentTurn;
                                    try
                                    {
                                        await previous.ConfigureAwait(false);
                                        bool aborted;
                                        lock (overlayChainGate)
                                            aborted = liveOverlayChainAborted;
                                        if (aborted || !IsCurrentTurn(currentTurn.Epoch, turnCt) || stepCt.IsCancellationRequested)
                                        {
                                            tcs.TrySetCanceled(turnCt);
                                            return;
                                        }
                                        ToolExecutionResult overlayRes;
                                        if (finalizeId is { } sid)
                                        {
                                            bool dismissedBeforeFinalize;
                                            lock (_streamingPreviewGate)
                                                dismissedBeforeFinalize = _dismissedStreamingInkTextIds.Contains(sid);
                                            if (dismissedBeforeFinalize)
                                            {
                                                lock (_streamingPreviewGate)
                                                    _inFlightFinalizingStreamingInkTextIds.Remove(sid);
                                                overlayRes = ToolExecutionResult.Success("{\"ok\":true,\"tool\":\"ink_text1\",\"skipped\":\"dismissed_by_user\"}");
                                            }
                                            else
                                            {
                                                try
                                                {
                                                    overlayRes = await _overlayProjector.FinalizeStreamingInkText1SafeAsync(sid, overlayCmd, overlayFrame, turnCt).ConfigureAwait(false);
                                                }
                                                finally
                                                {
                                                    bool dismissedDuringFinalize;
                                                    lock (_streamingPreviewGate)
                                                    {
                                                        _inFlightFinalizingStreamingInkTextIds.Remove(sid);
                                                        dismissedDuringFinalize = _dismissedStreamingInkTextIds.Contains(sid);
                                                    }
                                                    if (dismissedDuringFinalize)
                                                    {
                                                        string syncId = InkTextRecord.FormatSyncId(sid);
                                                        _overlayProjector.HandleLabelDismissed(syncId);
                                                    }
                                                }
                                            }
                                        }
                                        else
                                        {
                                            overlayRes = await _overlayProjector.ExecuteOverlaySafeAsync(overlayCmd, overlayFrame, turnCt).ConfigureAwait(false);
                                        }
                                        if (overlayRes.Ok)
                                        {
                                            RecordVisualCommandAppliedIfCurrent(currentTurn, overlayCmd, overlayRes);
                                            if (overlayCmd.Action is LabelAction lbl && !string.IsNullOrWhiteSpace(lbl.Text))
                                            {
                                                EmitTurnTtfMeaningfulIfNeeded(
                                                    currentTurn.TurnId,
                                                    kind: lbl.IsInkText ? "ink_text1" : "label",
                                                    streamed: finalizeId.HasValue);
                                            }
                                        }
                                        else
                                        {
                                            // PR #108 P1: Short-circuit all subsequent queued streamed overlay commands on first failure
                                            // so trailing `ink pen move`/`up` can never execute after a failed command!
                                            lock (overlayChainGate)
                                                liveOverlayChainAborted = true;
                                        }
                                        tcs.TrySetResult(overlayRes);
                                    }
                                    catch (OperationCanceledException)
                                    {
                                        tcs.TrySetCanceled(turnCt);
                                    }
                                    catch (Exception ex)
                                    {
                                        tcs.TrySetResult(ToolExecutionResult.Failure("overlay.error", ex.Message));
                                    }
                                    finally
                                    {
                                        _visualMutationTurn.Value = null;
                                        bool drained;
                                        lock (overlayChainGate)
                                        {
                                            pendingOverlayChainCount = Math.Max(0, pendingOverlayChainCount - 1);
                                            drained = pendingOverlayChainCount == 0;
                                        }
                                        if (drained && IsCurrentTurn(currentTurn.Epoch, turnCt))
                                            UpdatePartialLineStreamingPreview();
                                    }
                                });
                            }
                        }
                        else if (cmd.Action is not (SayAction or DoneAction))
                        {
                            liveOverlayStreamingActive = false;
                        }
                        else
                        {
                            streamedCommandsCount++;
                        }

                        if (cmd.Action is SayAction say)
                        {
                            if (!suppressLiveSay)
                            {
                                if (liveSayBuilder.Length > 0)
                                    liveSayBuilder.Append('\n');
                                liveSayBuilder.Append(say.Text);
                                string currentSay = liveSayBuilder.ToString();
                                liveSayEmittedInStep = true;
                                lastEmittedSay = currentSay;
                                EmitSay(currentSay);
                            }
                        }
                        else if (cmd.Action is not (DoneAction or ApplyPatchAction) && CommandForcesContinuation(cmd))
                        {
                            if (!suppressLiveSay)
                            {
                                suppressLiveSay = true;
                                if (liveSayEmittedInStep)
                                {
                                    liveSayBuilder.Clear();
                                    liveSayEmittedInStep = false;
                                    lastEmittedSay = string.Empty;
                                    EmitSay(string.Empty);
                                }
                            }
                        }
                    }
                }

                var stepRawWire = new StringBuilder();
                if (stepGeneration is null)
                {
                    stepGeneration = _model.ReserveResponseGeneration();
                    lock (_turnControlGate)
                        _activeResponseGeneration = stepGeneration;
                }

                void HandleIncomingModelDelta(string delta)
                {
                    if (stepGeneration is { } expectedGen && !IsResponseGenerationCurrent(expectedGen))
                        return;

                    if (stepTtfbMs < 0 && !string.IsNullOrEmpty(delta))
                    {
                        stepTtfbMs = modelSw.ElapsedMilliseconds;
                        if (firstTtfbMs < 0)
                            firstTtfbMs = stepTtfbMs;
                        _telemetry.RecordEvent("protocol.timing", currentTurn.TurnId, new Dictionary<string, object?>
                        {
                            ["round"] = round,
                            ["call_id"] = callId,
                            ["stage"] = "first_token",
                            ["command_protocol"] = SkydiveWireProtocol.CanonicalProtocolLabel,
                            ["latency_ms"] = stepTtfbMs,
                            ["schema_prompt_chars"] = instructions.Length
                        });
                    }

                    if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                        return;

                    if (stepRawWire.Length < 16_384 && !string.IsNullOrEmpty(delta))
                        stepRawWire.Append(delta);

                    try
                    {
                        IReadOnlyList<WireCommand> cmds = parser.Feed(delta);
                        if (cmds.Count > 0)
                            ProcessStreamedCommands(cmds);
                        UpdatePartialLineStreamingPreview();
                    }
                    catch (Exception parseEx)
                    {
                        _telemetry.RecordEvent("wire.parse_error", currentTurn.TurnId, new Dictionary<string, object?>
                        {
                            ["step"] = round,
                            ["round"] = round,
                            ["call_id"] = callId,
                            ["error"] = parseEx.Message,
                            ["raw_wire"] = stepRawWire.ToString()
                        });
                        throw;
                    }
                }

                bool IsSteeringYieldRequested()
                {
                    lock (_turnControlGate)
                        return !currentTurn.HardRevoked && !currentTurn.Permit.IsRevoked &&
                               (currentTurn.YieldRequested || currentTurn.SteeringInbox.HasPending);
                }

                async Task PrepareSteeringYieldContinuationAsync(IReadOnlyList<WireCommand> unexecuted, int startIdx)
                {
                    currentTurn.InputDemand = CommandInputScope.Passive;
                    if (currentTurn.PhysicalInput?.FinishPicture(stepGeneration, committed: false) == false)
                        throw new AssistantException("无法核对被取消的接管请求，操作已停止。");
                    // PR #120 Round-1 P1 #11: Abort queued streamed overlays FIRST, await in-flight prefix,
                    // then record ONLY genuinely unexecuted commands as CancelledUnexecuted while crediting
                    // already-executed streamed overlays as ConfirmedExecuted!
                    lock (overlayChainGate)
                        liveOverlayChainAborted = true;
                    CancelActiveStreamingInkPreviewIfAny();
                    _overlayProjector.CancelAllStreamingInkTextsSafe();
                    try { await liveOverlayChain.ConfigureAwait(false); } catch { }

                    for (int idx = startIdx; idx < unexecuted.Count; idx++)
                    {
                        WireCommand skipped = unexecuted[idx];
                        if (skipped.Action is ProseNarrationAction or SayAction or DoneAction)
                            continue;
                        if (streamedOverlayResults.TryGetValue(skipped.LineIndex, out var preTask) &&
                            preTask.IsCompletedSuccessfully &&
                            preTask.Result.Ok)
                        {
                            RecordOverlayEffect(currentTurn.EffectLedger, skipped, preTask.Result);
                        }
                        else
                        {
                            bool isExt = SessionCaptureCoordinator.IsExternalOsAction(skipped.Action);
                            bool isVis = IsVisualOverlayCommand(skipped.Action);
                            currentTurn.EffectLedger.RecordCancelled(
                                SessionCaptureCoordinator.FormatCompactExternalActionDescription(skipped.Action),
                                isExternalAction: isExt,
                                isVisualAction: isVis);
                        }
                    }

                    nextUserText = string.Empty;
                    queuedDirtyGoalForNextStep = null;
                    queuedDirtyGoalVoiceGen = null;
                    isContinuation = true;
                    steeringContinuationPending = true;
                    // PR #120 Round-1 P1 #6: Grant 1 step grace if accepted steering yielded the final budget step
                    // so accepted steering is NEVER silently lost into summary-only budget exhaustion!
                    if (step + 1 >= maxSteps && maxSteps < int.MaxValue)
                        maxSteps++;
                }

                // Single-track dirty-goal drain: captures a mandatory fresh post-input screenshot (fail-closed on capture
                // failure or revoked screen access!) and queues a single_track_drain continuation with full ActiveGoal!
                async Task<(bool Queued, AgentTurnReport? TerminalReport)> PrepareSingleTrackDirtyGoalContinuationAsync(
                    SingleTrackPlan.DirtyGoalSnapshot dirtyGoal,
                    bool isMidTurnContinuation = false,
                    bool? preservedPriorDispatchedConfirmed = null)
                {
                    long? dirtyVoiceGen = dirtyGoal.VoiceGeneration;
                    bool priorDispatchedConfirmed;
                    if (preservedPriorDispatchedConfirmed is { } preserved)
                    {
                        priorDispatchedConfirmed = preserved;
                    }
                    else
                    {
                        lock (_turnControlGate)
                            priorDispatchedConfirmed = currentTurn.SpeechConfirmedForDispatchedGoal;
                    }
                    if (!dirtyGoal.SpeechConfirmed)
                    {
                        // R4/R5 P1: Before the very first await (SafeReleaseAllHeldInputsAsync / CaptureAfterInputAsync),
                        // verify against the FROZEN voice generation captured when the partial entered SingleTrackPlan
                        // (falling back to current generation only when unset), verify unmuted/active/owned, and downgrade
                        // turn confirmation atomically so mute->unmute even BEFORE Prepare can NEVER borrow a new generation!
                        lock (_voiceStateGate)
                        lock (_turnControlGate)
                        {
                            if (!_voiceSessionActive || _voiceMuted ||
                                (dirtyVoiceGen.HasValue && _voiceSessionGeneration != dirtyVoiceGen.Value) ||
                                !ReferenceEquals(_activeTurn, currentTurn) ||
                                currentTurn.HardRevoked ||
                                turnCt.IsCancellationRequested)
                            {
                                return (false, BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds));
                            }
                            dirtyVoiceGen ??= _voiceSessionGeneration;
                            currentTurn.SpeechConfirmedForDispatchedGoal = false;
                        }
                    }

                    if (_desktop.HeldInputs.Count > 0)
                        await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);

                    CapturedFrame? freshFrame = null;
                    long? freshAccessRev = null;
                    if (TryReadScreenAccessRevision(out long dirtyAccessRev, out CancellationToken dirtyRevokeCt))
                    {
                        using var dirtyCapCts = CancellationTokenSource.CreateLinkedTokenSource(turnCt, dirtyRevokeCt);
                        try
                        {
                            // P1 #7: Use CaptureAfterInputAsync to guarantee a genuinely fresh post-action WGC frame!
                            freshFrame = await _desktop.CaptureAfterInputAsync(dirtyCapCts.Token).ConfigureAwait(false);
                            if (freshFrame is not null && IsScreenAccessStillValid(dirtyAccessRev) && freshFrame.Jpeg.Length > 0)
                            {
                                freshFrame = FinalizeFrame(freshFrame);
                                SyncTransportPictureGeometryIfNeeded(freshFrame);
                                freshAccessRev = dirtyAccessRev;
                            }
                            else
                            {
                                freshFrame = null;
                            }
                        }
                        catch (OperationCanceledException) when (!turnCt.IsCancellationRequested)
                        {
                            freshFrame = null;
                        }
                        catch
                        {
                            freshFrame = null;
                        }
                    }

                    // P0 fail-closed invariant: NEVER dispatch a single_track_drain goal update without a fresh picture!
                    if (freshFrame is null || !freshAccessRev.HasValue)
                    {
                        const string capFailMsg = "无法获取操作后的屏幕画面，已暂停验证。";
                        EmitSay(capFailMsg);
                        return (false, CompleteTurn(
                            currentTurn,
                            completed: false,
                            budgetExhausted: false,
                            finalSay: capFailMsg,
                            stepsExecuted: stepsExecuted,
                            totalToolCalls: totalToolCalls,
                            stopReason: "capture_failed",
                            totalCaptureMs: totalCaptureMs,
                            firstTtfbMs: firstTtfbMs,
                            totalToolExecMs: totalToolExecMs,
                            turnDoneMs: turnStopwatch.ElapsedMilliseconds));
                    }

                    // PR #196 R1/R2 P1#7: Re-verify plan revision AFTER async screenshot capture so an unconfirmed
                    // partial removed by voice.barge_in_ignored during capture is NEVER submitted to the main LLM
                    // AND the original confirmed turn's SpeechConfirmedForDispatchedGoal is cleanly restored!
                    if (!_voiceCoordinator.IsPlanRevisionCurrent(currentTurn.Epoch, dirtyGoal.PlanRevision))
                    {
                        if (_voiceCoordinator.PeekDirtyGoalForContinuation(currentTurn.Epoch) is not { } refreshed)
                        {
                            lock (_turnControlGate)
                            {
                                if (ReferenceEquals(_activeTurn, currentTurn))
                                    currentTurn.SpeechConfirmedForDispatchedGoal = priorDispatchedConfirmed;
                            }
                            return (false, null);
                        }
                        dirtyGoal = refreshed;
                        dirtyVoiceGen = refreshed.VoiceGeneration ?? dirtyVoiceGen;
                        if (dirtyGoal.SpeechConfirmed)
                        {
                            lock (_turnControlGate)
                            {
                                if (ReferenceEquals(_activeTurn, currentTurn))
                                    currentTurn.SpeechConfirmedForDispatchedGoal = priorDispatchedConfirmed;
                            }
                        }
                    }

                    if (!dirtyGoal.SpeechConfirmed &&
                        !VerifyAndDowngradeUnconfirmedDirtyVoice(currentTurn, dirtyVoiceGen, turnCt))
                    {
                        return (false, BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds));
                    }

                    activeFrame = freshFrame;
                    int seq = _archive.RecordFrame(
                        freshFrame.Jpeg,
                        freshFrame.ImageWidth,
                        freshFrame.ImageHeight,
                        freshFrame.ActiveApp,
                        freshFrame.ActiveWindowTitle,
                        "single_track_drain",
                        TruncateHint(dirtyGoal.Goal));
                    nextImages = [new FrameAttachment(freshFrame.Jpeg, freshFrame.ImageWidth, freshFrame.ImageHeight, string.Empty)];
                    nextImagesAccessRevision = freshAccessRev;
                    nextLivePictureTime = freshFrame.CapturedAtMonotonic;
                    queuedDirtyGoalForNextStep = dirtyGoal;
                    queuedDirtyGoalVoiceGen = dirtyVoiceGen;
                    queuedDirtyWasMidTurnContinuation = isMidTurnContinuation;
                    queuedDirtyPriorDispatchedConfirmed = priorDispatchedConfirmed;
                    nextUserText = $"[Updated goal]\n{dirtyGoal.Goal}";
                    isContinuation = true;
                    if (step + 1 >= maxSteps && maxSteps < int.MaxValue)
                        maxSteps++;

                    int nextRound = round + 1;
                    _telemetry.RecordEvent("continuation.input", currentTurn.TurnId, new Dictionary<string, object?>
                    {
                        ["round"] = nextRound,
                        ["call_id"] = TelemetryLogger.FormatCallId(currentTurn.TurnId, nextRound),
                        ["trigger"] = "single_track_drain",
                        ["utterance_ids"] = dirtyGoal.UtteranceIds,
                        ["screenshot_count"] = 1,
                        ["frame_seq"] = seq,
                        ["picture_w"] = freshFrame.ImageWidth,
                        ["picture_h"] = freshFrame.ImageHeight
                    });
                    return (true, null);
                }

                ModelTurnOutcome outcome;
                try
                {
                    if (!AreOutboundImagesAuthorized(request.Images, nextImagesAccessRevision))
                    {
                        const string permMsg = "屏幕访问已关闭，已暂停验证。";
                        EmitSay(permMsg);
                        return CompleteTurn(
                            currentTurn,
                            completed: false,
                            budgetExhausted: false,
                            finalSay: permMsg,
                            stepsExecuted: stepsExecuted,
                            totalToolCalls: totalToolCalls,
                            stopReason: "capture_permission_revoked",
                            totalCaptureMs: totalCaptureMs,
                            firstTtfbMs: firstTtfbMs,
                            totalToolExecMs: totalToolExecMs,
                            turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                    }
                    if (!StageInputPicture(currentTurn, request, stepGeneration, handoff, activeFrame, nextLivePictureTime, turnCt))
                    {
                        if (!IsSteeringYieldRequested() && !TryYieldToPhysicalInput(currentTurn, CommandInputScope.MouseButton))
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        await PrepareSteeringYieldContinuationAsync([], 0).ConfigureAwait(false);
                        continue;
                    }
                    if (handoff is not null)
                        {
                            _telemetry.RecordEvent("continuation.input", currentTurn.TurnId, new Dictionary<string, object?>
                            {
                                ["round"] = round, ["call_id"] = callId, ["trigger"] = "physical_yield_nack",
                                ["revision"] = handoff.Revision, ["screenshot_count"] = request.Images.Count,
                                ["picture_w"] = activeFrame?.ImageWidth, ["picture_h"] = activeFrame?.ImageHeight
                            });
                        }
                        // PR #165 R4 P0 #1: Final authorization check immediately before StreamTurnAsync (covers StageInputPicture + telemetry).
                        if (!AreOutboundImagesAuthorized(request.Images, nextImagesAccessRevision))
                        {
                            currentTurn.PhysicalInput?.FinishPicture(stepGeneration, committed: false);
                            const string permMsg = "屏幕访问已关闭，已暂停验证。";
                            EmitSay(permMsg);
                            return CompleteTurn(
                                currentTurn,
                                completed: false,
                                budgetExhausted: false,
                                finalSay: permMsg,
                                stepsExecuted: stepsExecuted,
                                totalToolCalls: totalToolCalls,
                                stopReason: "capture_permission_revoked",
                                totalCaptureMs: totalCaptureMs,
                                firstTtfbMs: firstTtfbMs,
                                totalToolExecMs: totalToolExecMs,
                                turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                        }
                        // R4 P1: Final atomic re-check of voice generation, unmuted state, and turn ownership
                        // immediately before StreamTurnAsync for any unconfirmed dirty continuation step!
                        if (stepGoalExplicitlyUnconfirmed &&
                            !VerifyAndDowngradeUnconfirmedDirtyVoice(currentTurn, currentStepDirtyGoalVoiceGen, turnCt))
                        {
                            currentTurn.PhysicalInput?.FinishPicture(stepGeneration, committed: false);
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        }
                        // PR #196 R1/R2 P1#7: Re-verify dirty plan revision immediately before StreamTurnAsync so a
                        // partial discarded by voice.barge_in_ignored between capture and send is NEVER sent to the LLM;
                        // if discarded on a mid-turn non-terminal continuation, restore prior confirmed state and continue
                        // normal observation instead of prematurely completing an unfinished task!
                        if (currentStepDirtyGoalAck is { } pendingDirtyAck &&
                            !_voiceCoordinator.IsPlanRevisionCurrent(currentTurn.Epoch, pendingDirtyAck.PlanRevision))
                        {
                            currentTurn.PhysicalInput?.FinishPicture(stepGeneration, committed: false);
                            if (_voiceCoordinator.PeekDirtyGoalForContinuation(currentTurn.Epoch) is { } refreshedBeforeSend)
                            {
                                var (reQueued, reTerm) = await PrepareSingleTrackDirtyGoalContinuationAsync(
                                    refreshedBeforeSend,
                                    isMidTurnContinuation: currentStepDirtyWasMidTurnContinuation,
                                    preservedPriorDispatchedConfirmed: currentStepDirtyPriorDispatchedConfirmed).ConfigureAwait(false);
                                if (reTerm is not null)
                                    return reTerm;
                                if (reQueued)
                                    continue;
                            }
                            lock (_turnControlGate)
                            {
                                if (ReferenceEquals(_activeTurn, currentTurn))
                                    currentTurn.SpeechConfirmedForDispatchedGoal = currentStepDirtyPriorDispatchedConfirmed;
                            }
                            if (currentStepDirtyWasMidTurnContinuation)
                            {
                                nextUserText = string.Empty;
                                isContinuation = true;
                                continue;
                            }
                            return CompleteTurn(
                                currentTurn,
                                completed: true,
                                budgetExhausted: false,
                                finalSay: string.Empty,
                                stepsExecuted: stepsExecuted,
                                totalToolCalls: totalToolCalls,
                                stopReason: "completed",
                                totalCaptureMs: totalCaptureMs,
                                firstTtfbMs: firstTtfbMs,
                                totalToolExecMs: totalToolExecMs,
                                turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                        }
                        outcome = await _model.StreamTurnAsync(
                            request,
                            HandleIncomingModelDelta,
                            stepGeneration,
                            stepCt).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!turnCt.IsCancellationRequested && IsSteeringYieldRequested())
                {
                    await PrepareSteeringYieldContinuationAsync(parsedCommands, 0).ConfigureAwait(false);
                    continue;
                }

                modelSw.Stop();
                lastModelRttSeconds = modelSw.Elapsed.TotalSeconds;

                if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                {
                    currentTurn.PhysicalInput?.FinishPicture(outcome.ResponseGeneration, committed: false);
                    _overlayProjector.CancelAllStreamingInkTextsSafe();
                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                }

                bool stepCommittedHistory = false;
                bool stepPictureFinished = false;
                PhysicalYieldFence? releasedPresentedFence = null;

                bool CommitStepHistoryAndPicture()
                {
                    if (stepCommittedHistory)
                        return true;
                    if (!stepPictureFinished)
                    {
                        stepPictureFinished = true;
                        if (currentTurn.PhysicalInput?.FinishPicture(outcome.ResponseGeneration, committed: true) == false)
                            return false;
                    }
                    ulong? committedGen = stepGeneration.HasValue ? outcome.ResponseGeneration : null;
                    bool generationMatches = !stepGeneration.HasValue || committedGen == stepGeneration;
                    AcknowledgeSteering(currentTurn, committedGen);
                    if (generationMatches)
                    {
                        requestCommitted = true;
                        CommitDeliveredVisualSummary(currentTurn);
                        // P1 #5/#6: Clear delivered historical ledger epochs ONLY when step history & picture actually commit
                        // (never on failed/cancelled/zero-action-incomplete rollbacks!), verified by exact LedgerRevision!
                        if (pendingDeliveredHistoricalEpochs.Count > 0)
                        {
                            _lateReceiptRouter.ClearDeliveredEpochs(pendingDeliveredHistoricalEpochs, LateReceiptTarget.ActiveEffectLedger);
                            pendingDeliveredHistoricalEpochs = [];
                        }
                        // Two-phase single-track dirty-goal acknowledgement: commit ONLY when THIS exact carrier
                        // step's history commits (generationMatches) AND PlanRevision still matches (acked == true)!
                        // Allows BOTH true -> false (confirmed Turn A draining unconfirmed Partial B) AND false -> true
                        // ONLY when dirtyAck.SpeechConfirmed == true && acked == true (never leaks confirmation across revisions!).
                        if (currentStepDirtyGoalAck is { } dirtyAck)
                        {
                            bool dirtyAcked = _voiceCoordinator.AcknowledgeDirtyGoalDispatched(dirtyAck.PlanRevision, dirtyAck.Goal, dirtyAck.UtteranceIds);
                            lock (_turnControlGate)
                            {
                                if (ReferenceEquals(_activeTurn, currentTurn))
                                {
                                    currentTurn.SpeechConfirmedForDispatchedGoal = dirtyAcked && dirtyAck.SpeechConfirmed;
                                    currentTurn.EffectiveUserInput = dirtyAck.Goal;
                                    if (dirtyAck.UtteranceIds.Count > 0)
                                        currentTurn.EffectiveUtteranceId = dirtyAck.UtteranceIds[^1];
                                }
                            }
                            currentStepDirtyGoalAck = null;
                        }
                    }
                    stepCommittedHistory = true;
                    return true;
                }

                bool TryRollbackZeroActionIncompleteAndCaptureRetry(string? appendSuffix, bool captureReplayPayload = true)
                {
                    if (!outcome.IsIncomplete)
                        return false;
                    bool rolledBack = _model.RollbackUncommittedZeroActionGeneration(outcome.ResponseGeneration);
                    if (!rolledBack)
                        return false;
                    if (!stepPictureFinished)
                    {
                        stepPictureFinished = true;
                        currentTurn.PhysicalInput?.FinishPicture(outcome.ResponseGeneration, committed: false);
                    }
                    else if ((releasedPresentedFence ?? handoff) is { } fenceToRestore)
                    {
                        // Codex R3 P1 #1: Restore the exact staged fence (both explicit handoff AND normal continuation
                        // non-handoff fences staged in StageInputPicture) when rolling back zero-action incomplete!
                        currentTurn.PhysicalInput?.RestoreRolledBackFence(fenceToRestore);
                    }
                    if (!captureReplayPayload)
                    {
                        pendingRolledBackRetry = null;
                        return true;
                    }

                    IReadOnlyList<FrameAttachment> replayImages = request.Images;
                    long? replayAccessRev = nextImagesAccessRevision;
                    string baseText = stepBaseUserText;
                    string replayUserText = string.IsNullOrWhiteSpace(appendSuffix)
                        ? baseText
                        : $"{baseText}\n\n{appendSuffix}";

                    pendingRolledBackRetry = new RolledBackRetryStepPayload(
                        Request: request with { UserText = replayUserText, Images = replayImages },
                        BaseUserText: baseText,
                        ImagesAccessRevision: replayAccessRev,
                        Handoff: handoff,
                        LivePictureTime: nextLivePictureTime,
                        IsContinuation: request.IsContinuation,
                        DeliveredHistoricalEpochs: pendingDeliveredHistoricalEpochs,
                        RequiresAuthorizedImage: handoff is not null || currentStepDirtyGoalAck is not null,
                        DirtyGoalAck: currentStepDirtyGoalAck,
                        DirtyGoalVoiceGeneration: currentStepDirtyGoalVoiceGen,
                        DirtyGoalWasMidTurnContinuation: currentStepDirtyWasMidTurnContinuation,
                        DirtyGoalPriorDispatchedConfirmed: currentStepDirtyPriorDispatchedConfirmed);
                    return true;
                }

                async Task DrainLiveOverlaysBeforeIncompleteSettlementAsync()
                {
                    lock (overlayChainGate)
                        liveOverlayChainAborted = true;
                    CancelActiveStreamingInkPreviewIfAny();
                    _overlayProjector.CancelAllStreamingInkTextsSafe();
                    try { await liveOverlayChain.ConfigureAwait(false); } catch { }
                }

                // PR #179: Unified hard safety / native refusal / explicit 0/0 incomplete cutoff gate.
                // Never execute commands, never retry, never leak buffered English refusal prose,
                // never acknowledge steering or write turn.done(completed=true), release held inputs, and show localized notice.
                if (outcome.IsHardSafetyOrZeroUsageStop)
                {
                    stepPictureFinished = true;
                    if (currentTurn.PhysicalInput?.FinishPicture(outcome.ResponseGeneration, committed: false) == false)
                    {
                        _overlayProjector.CancelAllStreamingInkTextsSafe();
                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                    }

                    lock (overlayChainGate)
                        liveOverlayChainAborted = true;
                    CancelActiveStreamingInkPreviewIfAny();
                    _overlayProjector.CancelAllStreamingInkTextsSafe();
                    _ = parser.DiscardIncompleteTrailingBuffer();
                    holdingPartialRefusalProse = false;
                    heldFirstProseLine = null;
                    lock (_streamingPreviewGate)
                        _streamedPartialProse = null;
                    try { await liveOverlayChain.ConfigureAwait(false); } catch { }

                    // Codex R1 P2 #4: Unconditionally re-verify turn ownership after awaiting liveOverlayChain!
                    if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                    bool hardHeldReleaseFailed = false;
                    if (_desktop.HeldInputs.Count > 0)
                    {
                        await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);
                        lastKnownInputTick = _desktop.GetLastInputTick();
                        if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        hardHeldReleaseFailed = _desktop.HeldInputs.Count > 0;
                    }

                    ResponseTerminalMetadata? hardMeta = outcome.TerminalMetadata;
                    ResponseOutcomeKind hardKind = hardMeta?.Outcome ?? ResponseOutcomeKind.Filtered;
                    string hardWireStatus = hardMeta?.TelemetryStatus ?? outcome.Status;
                    string hardStopReason = hardHeldReleaseFailed ? "held_input_release_failed" : hardWireStatus;
                    string hardNotice = hardHeldReleaseFailed
                        ? string.Empty
                        : ResponseSafetyHelper.LocalizedNonCompletedNotice(hardKind);

                    _telemetry.RecordEvent("model.turn", currentTurn.TurnId, new Dictionary<string, object?>
                    {
                        ["step"] = round,
                        ["round"] = round,
                        ["call_id"] = callId,
                        ["is_continuation"] = isContinuation,
                        ["ttfb_ms"] = stepTtfbMs >= 0 ? stepTtfbMs : modelSw.ElapsedMilliseconds,
                        ["model_ms"] = modelSw.ElapsedMilliseconds,
                        ["status"] = hardWireStatus,
                        ["outcome"] = hardWireStatus,
                        ["reason"] = hardMeta?.EffectiveReasonDetail,
                        ["hard_safety_stop"] = true,
                        ["zero_usage_signature"] = hardMeta?.IsZeroUsageSignature == true,
                        ["response_id"] = outcome.ResponseId,
                        ["images_count"] = nextImages.Count,
                        ["commands_parsed"] = 0
                    });

                    if (IsCurrentTurn(currentTurn.Epoch, turnCt))
                    {
                        if (!string.IsNullOrEmpty(hardNotice))
                            EmitSay(hardNotice);
                        else if (liveSayEmittedInStep)
                            EmitSay(string.Empty);
                    }

                    return CompleteTurn(
                        currentTurn,
                        completed: false,
                        budgetExhausted: false,
                        finalSay: hardNotice,
                        stepsExecuted: stepsExecuted,
                        totalToolCalls: totalToolCalls,
                        stopReason: hardStopReason,
                        totalCaptureMs: totalCaptureMs,
                        firstTtfbMs: firstTtfbMs,
                        totalToolExecMs: totalToolExecMs,
                        turnDoneMs: turnStopwatch.ElapsedMilliseconds,
                        hadHardRefusal: true);
                }

                // PR #120 + PR #179 R2: Commit history & acknowledge steering immediately on CompletedCleanly;
                // for non-hard response.incomplete, defer commit/ACK until zero-action vs retained-action is settled!
                if (outcome.CompletedCleanly)
                {
                    if (!CommitStepHistoryAndPicture())
                    {
                        _overlayProjector.CancelAllStreamingInkTextsSafe();
                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                    }
                }
                else if (!outcome.IsIncomplete)
                {
                    stepPictureFinished = true;
                    if (currentTurn.PhysicalInput?.FinishPicture(outcome.ResponseGeneration, committed: false) == false)
                    {
                        _overlayProjector.CancelAllStreamingInkTextsSafe();
                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                    }
                }

                string? discardedPartialProse = null;
                void FinalizeIncompleteNarration(bool turnContinuing)
                {
                    if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                        return;
                    string? partialProse = discardedPartialProse;
                    lock (_streamingPreviewGate)
                    {
                        partialProse ??= _streamedPartialProse;
                        _streamedPartialProse = null;
                    }
                    discardedPartialProse = null;

                    if (latestStepProse is not null)
                    {
                        EmitNarration(DesktopOverlayProjector.BuildProseNarrationEvent(
                            text: latestStepProse,
                            isStreaming: false,
                            hasFormalVisualAnswer: turnHasFormalVisualAnswer,
                            isTurnContinuing: turnContinuing,
                            activeFrame: activeFrame,
                            uncomposedBackdropJpeg: _captureCoordinator.LatestBackdropJpeg));
                    }
                    else if (partialProse is not null)
                    {
                        EmitSay(string.Empty);
                    }
                }

                if (IsSteeringYieldRequested())
                {
                    if (outcome.IsIncomplete)
                    {
                        await DrainLiveOverlaysBeforeIncompleteSettlementAsync().ConfigureAwait(false);
                        if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        bool anyStreamedOverlayOk = streamedOverlayResults.Values.Any(static t => t.IsCompletedSuccessfully && t.Result.Ok);
                        if (anyStreamedOverlayOk || !TryRollbackZeroActionIncompleteAndCaptureRetry(null, captureReplayPayload: false))
                            _ = CommitStepHistoryAndPicture();
                        FinalizeIncompleteNarration(turnContinuing: true);
                    }
                    if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                    await PrepareSteeringYieldContinuationAsync(parsedCommands, 0).ConfigureAwait(false);
                    continue;
                }

                if (!outcome.CompletedCleanly && !outcome.IsIncomplete)
                {
                    // Failed or server-cancelled model response MUST discard trailing partial buffer
                    // and NEVER execute residual desktop commands (Codex P1 fix).
                    CancelActiveStreamingInkPreviewIfAny();
                    _overlayProjector.CancelAllStreamingInkTextsSafe();
                    _ = parser.DiscardIncompleteTrailingBuffer();
                    throw new AssistantException($"Model response ended with status '{outcome.Status}'.");
                }
                else if (outcome.IsIncomplete)
                {
                    // PR #53 Hygiene Fix #3: response.incomplete MUST discard any unfinalized partial line or
                    // unterminated patch block instead of flushing half-line commands through parser.Finish().
                    CancelActiveStreamingInkPreviewIfAny();
                    lock (_streamingPreviewGate)
                    {
                        discardedPartialProse = _streamedPartialProse;
                        _streamedPartialProse = null;
                    }
                    int textIndex = parsedCommands.FindIndex(c => c.Action is TextAction);
                    if (textIndex >= 0 || parser.HasPendingText)
                    {
                        // Preserve completed non-text work, but never post a truncated edit or its dependent save.
                        if (textIndex >= 0)
                            parsedCommands.RemoveRange(textIndex, parsedCommands.Count - textIndex);
                        parsedCommands.Add(SkydiveWireProtocol.RejectedText(parsedCommands.Count,
                            "Incomplete text response. No text or following actions were sent."));
                    }
                    string? discarded = parser.DiscardIncompleteTrailingBuffer();
                    if (!string.IsNullOrEmpty(discarded))
                    {
                        string preview = _options.KeepTelemetryText
                            ? (discarded.Length <= 80 ? discarded : discarded[..80])
                            : $"<redacted:{discarded.Length}>";
                        _telemetry.RecordEvent("response.incomplete_trailing_discarded", currentTurn.TurnId, new Dictionary<string, object?>
                        {
                            ["discarded_chars"] = discarded.Length,
                            ["discarded_preview"] = preview
                        });
                    }
                }
                else
                {
                    IReadOnlyList<WireCommand> trailing;
                    try
                    {
                        trailing = parser.Finish();
                    }
                    catch (Exception parseEx)
                    {
                        _overlayProjector.CancelAllStreamingInkTextsSafe();
                        _telemetry.RecordEvent("wire.parse_error", currentTurn.TurnId, new Dictionary<string, object?>
                        {
                            ["step"] = round,
                            ["round"] = round,
                            ["call_id"] = callId,
                            ["error"] = parseEx.Message,
                            ["raw_wire"] = stepRawWire.ToString()
                        });
                        throw;
                    }
                    if (trailing.Count > 0)
                        ProcessStreamedCommands(trailing);
                }

                if (IsSteeringYieldRequested())
                {
                    if (outcome.IsIncomplete)
                    {
                        await DrainLiveOverlaysBeforeIncompleteSettlementAsync().ConfigureAwait(false);
                        if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        bool anyStreamedOverlayOk = streamedOverlayResults.Values.Any(static t => t.IsCompletedSuccessfully && t.Result.Ok);
                        if (anyStreamedOverlayOk || !TryRollbackZeroActionIncompleteAndCaptureRetry(null, captureReplayPayload: false))
                            _ = CommitStepHistoryAndPicture();
                        FinalizeIncompleteNarration(turnContinuing: true);
                    }
                    if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                    await PrepareSteeringYieldContinuationAsync(parsedCommands, 0).ConfigureAwait(false);
                    continue;
                }

                bool rejectedText = parsedCommands.Any(c => c.Action is InvalidCommandAction { RejectsText: true });
                string rawWireFull = _options.KeepTelemetryText && !rejectedText
                    ? stepRawWire.ToString() : $"<redacted:{stepRawWire.Length}>";
                bool rawWireTruncated = rawWireFull.Length > 4000;
                string rawWireLogged = rawWireTruncated ? rawWireFull[..4000] : rawWireFull;
                _telemetry.RecordEvent("model.turn", currentTurn.TurnId, new Dictionary<string, object?>
                {
                    ["step"] = round,
                    ["round"] = round,
                    ["call_id"] = callId,
                    ["is_continuation"] = isContinuation,
                    ["ttfb_ms"] = stepTtfbMs >= 0 ? stepTtfbMs : modelSw.ElapsedMilliseconds,
                    ["model_ms"] = modelSw.ElapsedMilliseconds,
                    ["status"] = outcome.Status,
                    ["response_id"] = outcome.ResponseId,
                    ["images_count"] = nextImages.Count,
                    ["commands_parsed"] = parsedCommands.Count,
                    ["raw_wire"] = rawWireLogged,
                    ["raw_wire_truncated"] = rawWireTruncated
                });

                // Plain text / prose-only reply (zero non-prose Wire commands parsed).
                bool hasNonProseCommands = parsedCommands.Any(static c => c.Action is not ProseNarrationAction);
                if (!hasNonProseCommands)
                {
                    // PR #175 + PR #179: Any response.incomplete without non-prose commands MUST NEVER
                    // be misclassified as completed; roll back uncommitted zero-action generation cleanly,
                    // release held inputs, preserve one-shot context/handoff/authorized frame on retry,
                    // cap consecutive no-progress retries, finalize narration, and honor late steering.
                    if (outcome.IsIncomplete)
                    {
                        heldFirstProseLine = null;
                        holdingPartialRefusalProse = false;
                        bool rolledBackZeroAction = TryRollbackZeroActionIncompleteAndCaptureRetry(
                            "[INCOMPLETE_RESPONSE] Your previous response was truncated before completing. Continue from the current screen.");
                        if (!rolledBackZeroAction)
                        {
                            if (!CommitStepHistoryAndPicture())
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        }

                        bool heldInputReleaseFailed = false;
                        if (_desktop.HeldInputs.Count > 0)
                        {
                            await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);
                            lastKnownInputTick = _desktop.GetLastInputTick();
                            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                            heldInputReleaseFailed = _desktop.HeldInputs.Count > 0;
                        }

                        bool canRetryIncomplete = !heldInputReleaseFailed &&
                                                  step + 1 < maxSteps &&
                                                  ++consecutiveIncompleteProseSteps <= 2;

                        if (canRetryIncomplete)
                        {
                            FinalizeIncompleteNarration(turnContinuing: true);
                            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                            if (IsSteeringYieldRequested())
                            {
                                pendingRolledBackRetry = null;
                                consecutiveIncompleteProseSteps = 0;
                                await PrepareSteeringYieldContinuationAsync(parsedCommands, 0).ConfigureAwait(false);
                                continue;
                            }
                            UpdateSnapshotIf(
                                () => IsCurrentTurn(currentTurn.Epoch, turnCt),
                                s => s with
                                {
                                    State = AgentSessionState.Thinking,
                                    StatusText = "Continuing...",
                                    HeldInputs = _desktop.HeldInputs.ToArray()
                                });
                            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                            if (!rolledBackZeroAction)
                            {
                                nextUserText = "[INCOMPLETE_RESPONSE] Your previous response was truncated before completing. Continue from the current screen.";
                                nextImages = [];
                                nextImagesAccessRevision = null;
                                isContinuation = true;
                            }
                            continue;
                        }

                        pendingRolledBackRetry = null;
                        bool yieldBeforeIncompleteStop;
                        lock (_turnControlGate)
                        {
                            yieldBeforeIncompleteStop = !heldInputReleaseFailed &&
                                                        (currentTurn.YieldRequested || currentTurn.SteeringInbox.HasPending);
                            if (!yieldBeforeIncompleteStop)
                                CloseTurnFollowUpWindowLocked(currentTurn);
                        }
                        if (yieldBeforeIncompleteStop)
                        {
                            FinalizeIncompleteNarration(turnContinuing: true);
                            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                            consecutiveIncompleteProseSteps = 0;
                            await PrepareSteeringYieldContinuationAsync(parsedCommands, 0).ConfigureAwait(false);
                            continue;
                        }

                        FinalizeIncompleteNarration(turnContinuing: false);
                        if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        string incompleteFinalSay = heldInputReleaseFailed
                            ? string.Empty
                            : ResponseSafetyHelper.IncompleteResponseNoticeZh;
                        if (!string.IsNullOrEmpty(incompleteFinalSay) && IsCurrentTurn(currentTurn.Epoch, turnCt))
                            EmitSay(incompleteFinalSay);
                        return CompleteTurn(
                            currentTurn,
                            completed: false,
                            budgetExhausted: false,
                            finalSay: incompleteFinalSay,
                            stepsExecuted: stepsExecuted,
                            totalToolCalls: totalToolCalls,
                            stopReason: heldInputReleaseFailed ? "held_input_release_failed" : "incomplete_response",
                            totalCaptureMs: totalCaptureMs,
                            firstTtfbMs: firstTtfbMs,
                            totalToolExecMs: totalToolExecMs,
                            turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                    }

                    heldFirstProseLine = null;
                    holdingPartialRefusalProse = false;

                    bool yieldBeforePlainDone;
                    SingleTrackPlan.DirtyGoalSnapshot? dirtyBeforePlainDone = null;
                    lock (_turnControlGate)
                    {
                        yieldBeforePlainDone = currentTurn.YieldRequested || currentTurn.SteeringInbox.HasPending;
                        if (!yieldBeforePlainDone)
                        {
                            // P1 #4: Atomically check dirty OR close _plan.FollowUpClosed inside _voiceCoordinator._gate!
                            dirtyBeforePlainDone = _voiceCoordinator.PeekDirtyGoalOrCloseFollowUp(
                                currentTurn.Epoch, allowDirty: !IsVoiceMutedNow);
                            if (dirtyBeforePlainDone is null)
                                currentTurn.AcceptingSteering = false;
                        }
                    }
                    if (yieldBeforePlainDone)
                    {
                        await PrepareSteeringYieldContinuationAsync(parsedCommands, 0).ConfigureAwait(false);
                        continue;
                    }
                    if (dirtyBeforePlainDone is { } plainDirtyGoal)
                    {
                        var (queued, failReport) = await PrepareSingleTrackDirtyGoalContinuationAsync(plainDirtyGoal).ConfigureAwait(false);
                        if (failReport is not null)
                            return failReport;
                        if (queued)
                            continue;
                    }
                    if (_desktop.HeldInputs.Count > 0)
                        await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);

                    string plainText = stepProseLines.Count > 0
                        ? string.Join("\n", stepProseLines)
                        : (outcome.FullText ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(plainText))
                    {
                        EmitNarration(DesktopOverlayProjector.BuildProseNarrationEvent(
                            text: plainText,
                            isStreaming: false,
                            hasFormalVisualAnswer: turnHasFormalVisualAnswer,
                            isTurnContinuing: false,
                            activeFrame: activeFrame,
                            uncomposedBackdropJpeg: _captureCoordinator.LatestBackdropJpeg));
                        if (plainText != lastEmittedSay)
                            EmitSay(plainText);
                    }

                    turnCompletedCleanly = true;
                    return CompleteTurn(
                        currentTurn,
                        completed: true,
                        budgetExhausted: false,
                        finalSay: plainText,
                        stepsExecuted: stepsExecuted,
                        totalToolCalls: totalToolCalls,
                        stopReason: "completed",
                        totalCaptureMs: totalCaptureMs,
                        firstTtfbMs: firstTtfbMs,
                        totalToolExecMs: totalToolExecMs,
                        turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                }

                    // Codex R2 P1 #1 + R3 P1 #1: Clear physical picture presentation barrier BEFORE entering command batch
                    // execution while capturing the actual staged fence (handoff OR normal continuation) for zero-action rollback!
                    if (outcome.IsIncomplete && !stepPictureFinished)
                    {
                        stepPictureFinished = true;
                        if (currentTurn.PhysicalInput?.FinishPicture(outcome.ResponseGeneration, committed: true, out releasedPresentedFence) == false)
                        {
                            _overlayProjector.CancelAllStreamingInkTextsSafe();
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        }
                    }

                // Execute parsed commands serially in FIFO order.
                var executedCommands = new List<WireCommand>(parsedCommands.Count);
                var lineResults = new List<WireLineResult>(parsedCommands.Count);
                var batchSayLines = new List<string>();
                var recalledAttachments = new List<FrameAttachment>();
                long? recalledAttachmentsAccessRev = null;
                var explicitAttachments = new List<FrameAttachment>();
                long? explicitAttachmentsAccessRev = null;
                var sleepCapturedFrames = new List<CapturedFrame>();
                bool anyFailed = false;
                bool lastExecutedCommandSucceeded = false;
                bool batchTruncated = false;
                bool needsPostActionSettle = false;
                bool submittedLauncherCommitInBatch = false;
                bool capturedFreshForStep = false;
                bool batchHasObservingCommand = parsedCommands.Any(c => _wire.RequiresPostActionObservation(c.ToolName));
                bool prematureCompletionSuppressed = false;
                bool abortedOnBatchCap = false;
                bool loggedFirstCommandDispatch = false;
                bool anchorIsVirtualOnly = false;
                bool invalidatedVirtualAnchor = false;
                var rapidBurstState = new AdaptiveWaitController.RapidPressBurstBatchState();
                PreActionSleepBaseline? preActionSleepBaseline = null;
                int batchInitialFrontmostPid = 0;
                bool observedForegroundAppSwitch = false;
                int batchExternalOsActionsExecuted = 0;
                int batchCommandsRun = 0;
                int effectiveCompletedCommandCount = 0;
                bool stepHadPartialOrUnknownSideEffect = false;
                // Intermediate captures (e.g. sleep) were not visible to the model that chose this batch.
                nint observedWindow = activeFrame?.WindowHandle ?? 0;
                bool continuingQuery = awaitingLauncherVerification && preHotkeyLauncherSnapshot?.QueryFocus is not null;
                // PR #165: KeyboardFocusLoss is turn-scoped and persists across responses until explicit recovery;
                // pendingSubmitTarget survives across responses so split text -> Return verifies the original control.
                if ((PhysicalInputGate.HeldScope(_desktop.HeldInputs) & CommandInputScope.Keyboard) == 0)
                {
                    keyboardTarget = null;
                }
                else if (keyboardTarget is not { IsValid: true })
                {
                    keyboardFocusLoss ??= new KeyboardFocusLoss("held_key_unverified_target", KeyboardDeliveryState.NotStarted);
                }

                void RevokeKeyboardFocus(string reason, KeyboardDeliveryState deliveryState)
                {
                    // PR #173 R1 P2 #6: Never downgrade an unresolved PartiallyDelivered / SubmissionUncertain /
                    // Submitted severity to NotStarted on a later failed retry!
                    KeyboardDeliveryState effectiveDelivery =
                        keyboardFocusLoss is { } existingLoss &&
                        !existingLoss.Delivery.AllowsSearchRecovery() &&
                        deliveryState.AllowsSearchRecovery()
                            ? existingLoss.Delivery
                            : deliveryState;
                    keyboardFocusLoss = new KeyboardFocusLoss(reason, effectiveDelivery);
                    var priorSearch = turnOpenedSearch;
                    keyboardTarget = null;
                    pendingSubmitTarget = null;
                    queryKeyboardTarget = null;
                    turnOpenedSearch = null;
                    awaitingLauncherVerification = false;
                    launcherVerificationUsesSnapshot = false;
                    preHotkeyLauncherSnapshot = null;
                    requiresFreshObservation = true;
                    needsPostActionSettle = ScreenAccessEnabled;
                    // PR #173 Red Line: Retain cross-round ResultReady recovery candidate ONLY when
                    // reason == search_not_query_ready, effectiveDelivery is strictly NotStarted/FullyDelivered
                    // (NEVER PartiallyDelivered / SubmissionUncertain / Submitted), and a complete query was delivered!
                    if (string.Equals(reason, "search_not_query_ready", StringComparison.Ordinal) &&
                        effectiveDelivery.AllowsSearchRecovery() &&
                        priorSearch is { DeliveredQueryText: true, WindowHandle: not 0 } &&
                        priorSearch.TurnEpoch == currentTurn.Epoch)
                    {
                        revokedSearchRecoveryCandidate = priorSearch;
                    }
                    else
                    {
                        revokedSearchRecoveryCandidate = null;
                    }
                    _telemetry.RecordEvent("keyboard.target_guard_blocked", currentTurn.TurnId, new Dictionary<string, object?>
                    {
                        ["step"] = step + 1,
                        ["reason"] = reason,
                        ["delivery_state"] = effectiveDelivery.ToWireTag()
                    });
                }
                (string ActionName, DesktopPixel? ScreenPixel, (double X, double Y)? ImagePoint)? lastPointerAction = null;
                CapturedFrame? lastAttachedSourceFrame = null;
                SessionCaptureCoordinator.SleepScreenSnapshot? lastAttachedSleepSnapshot = null;
                bool yieldedToSteeringInBatch = false;
                int steeringYieldCommandIndex = parsedCommands.Count;
                bool reviewBoundary = false;
                var queuedScopes = currentTurn.PhysicalInput is null ? null : PhysicalInputGate.QueuedScopes(parsedCommands);

                for (int i = 0; i < parsedCommands.Count; i++)
                {
                    if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                    if (queuedScopes is not null)
                    {
                        currentTurn.InputDemand = queuedScopes[i];
                        if (parsedCommands[i].Action is SleepAction)
                            currentTurn.InputDemand |= CommandInputScope.Sleep;
                        TryYieldToPhysicalInput(currentTurn);
                    }
                    if (IsSteeringYieldRequested())
                    {
                        yieldedToSteeringInBatch = true;
                        steeringYieldCommandIndex = i;
                        break;
                    }

                    WireCommand cmd = parsedCommands[i];

                    if (cmd.Action is ProseNarrationAction)
                    {
                        executedCommands.Add(cmd);
                        continue;
                    }

                    if (!loggedFirstCommandDispatch)
                    {
                        loggedFirstCommandDispatch = true;
                        _telemetry.RecordEvent("protocol.timing", currentTurn.TurnId, new Dictionary<string, object?>
                        {
                            ["round"] = round,
                            ["call_id"] = callId,
                            ["stage"] = "first_command_dispatch",
                            ["command_protocol"] = SkydiveWireProtocol.CanonicalProtocolLabel,
                            ["latency_ms"] = modelSw.ElapsedMilliseconds,
                            ["schema_prompt_chars"] = instructions.Length,
                            ["tool"] = cmd.ToolName
                        });
                    }

                    if (batchCommandsRun >= maxBatchCommands)
                    {
                        anyFailed = true;
                        batchTruncated = true;
                        abortedOnBatchCap = true;
                        needsPostActionSettle = false;
                        _telemetry.RecordEvent("batch.cap_exceeded", currentTurn.TurnId, new Dictionary<string, object?>
                        {
                            ["step"] = step + 1,
                            ["cap"] = maxBatchCommands,
                            ["parsed_count"] = parsedCommands.Count
                        });
                        var capErr = ToolExecutionResult.Failure(
                            "batch.cap_exceeded",
                            $"Exceeded per-batch command cap ({maxBatchCommands}). Split large command bursts across continuation turns.");
                        lineResults.Add(new WireLineResult(cmd.RawLine, cmd.ToolName, false, capErr.SummaryJson));
                        break;
                    }
                    batchCommandsRun++;

                    if (cmd.Action is SayAction sayAction)
                    {
                        executedCommands.Add(cmd);
                        batchSayLines.Add(sayAction.Text);
                        continue;
                    }

                    if (cmd.Action is DoneAction)
                    {
                        // PR #80: Keep done/stop's held-input release intact even if a transition recheck continues!
                        if (_desktop.HeldInputs.Count > 0)
                        {
                            await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);
                            lastKnownInputTick = _desktop.GetLastInputTick();
                        }
                        executedCommands.Add(cmd);
                        ResetStreamingPreviewState();
                        _overlayProjector.CancelAllStreamingInkTextsSafe();
                        break;
                    }

                    // PR #32 Issue #29 + PR #47 Guard 2 + PR #80 + PR #173: Deterministic 4-state Windows Search
                    // (`QueryReady` / `ResultReady` / `ActionOnly` / `Closed`) focus verification with external editable
                    // focus red line before firing trailing keyboard/text commands (including across continuation turns).
                    // Escape passes through pending verification to dismiss a failed Search without authorizing trailing text/submit.
                    nint verifiedSearchTargetHwnd = 0;
                    SearchOverlayState verifiedSearchState = SearchOverlayState.Closed;
                    long? requiredSearchFocusGeneration = null;
                    KeyboardControlIdentity? requiredSearchControl = null;
                    if (awaitingLauncherVerification &&
                        !SessionCaptureCoordinator.IsEscapeKeyPress(cmd.Action))
                    {
                        bool shouldVerifySearch = SessionCaptureCoordinator.IsLauncherGuardedFollowUp(cmd.Action, continuingQuery);
                        // PR #173 R1/R2 P1 #1: Under continuingQuery, arrow keys may bypass Search ONLY for THIS
                        // single arrow command when live Win32 enumeration succeeds and confirms !liveSnap.IsVisible —
                        // NEVER disarm awaitingLauncherVerification so trailing edit/submit commands remain guarded!
                        if (!shouldVerifySearch && continuingQuery && SessionCaptureCoordinator.IsArrowKeyPress(cmd.Action))
                        {
                            var (liveActive, liveSnap) = _desktop.CaptureSearchLauncherSnapshot();
                            if (liveActive && (liveSnap is null || liveSnap.IsVisible))
                                shouldVerifySearch = true;
                        }

                        if (shouldVerifySearch)
                        {
                            IReadOnlyList<string> liveHeldForSearch = _desktop.HeldInputs;
                            SearchReadinessRequirement searchReq = SessionCaptureCoordinator.RequiredSearchReadiness(cmd.Action, liveHeldForSearch);
                            TurnOpenedSearchState? currentBoundSearch =
                                turnOpenedSearch is { WindowHandle: not 0 } s && s.TurnEpoch == currentTurn.Epoch
                                    ? s
                                    : null;
                            nint? sameTurnContinuityHwnd =
                                currentBoundSearch is { DeliveredQueryText: true } delivered &&
                                _desktop.FocusGeneration == delivered.VerifiedFocusGeneration
                                    ? delivered.WindowHandle
                                    : null;
                            nint? boundHwnd = currentBoundSearch?.WindowHandle ?? preHotkeyLauncherSnapshot?.QueryFocus?.WindowHandle;
                            Func<bool>? boundGenCheck = currentBoundSearch is not null
                                ? () => _desktop.FocusGeneration == currentBoundSearch.VerifiedFocusGeneration
                                : null;
                            SearchLauncherVerificationResult searchRes = await _captureCoordinator
                                .VerifySearchLauncherDetailedAsync(
                                    _waitController,
                                    currentTurn.Epoch,
                                    turnCt,
                                    usePreHotkeySnapshot: launcherVerificationUsesSnapshot,
                                    preHotkeySnapshot: preHotkeyLauncherSnapshot,
                                    requireQueryFocus: inputObservationStarted == true,
                                    requirement: searchReq,
                                    sameTurnQueryDeliveredWindowHandle: sameTurnContinuityHwnd,
                                    boundSearchWindowHandle: boundHwnd,
                                    focusGenerationMatches: boundGenCheck)
                                .ConfigureAwait(false);
                            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                            // PR #173: ALWAYS replace preHotkeyLauncherSnapshot with the freshly acquired snapshot
                            // (never merge stale QueryFocus onto a newer ActionOnly snapshot!).
                            if (searchRes.LatestSnapshot is not null)
                                preHotkeyLauncherSnapshot = searchRes.LatestSnapshot;

                            verifiedSearchState = searchRes.State;
                            verifiedSearchTargetHwnd = searchRes.TargetWindowHandle;
                            requiredSearchControl = searchRes.VerifiedControl;
                            if (searchRes.Visible == true && verifiedSearchTargetHwnd != 0)
                            {
                                // PR #173 R3 P1 #2: Establish bound panel HWND + FocusGeneration immediately on the
                                // FIRST verified Search command (even without prior text, e.g. hotkey search -> down -> return),
                                // keeping DeliveredQueryText strictly separate for cross-round self-heal eligibility!
                                if (currentBoundSearch is null)
                                {
                                    LiveFocusIdentity? bindFocus = TryCaptureLiveFocusSnapshot(keyboard: false);
                                    turnOpenedSearch = new TurnOpenedSearchState(
                                        currentTurn.Epoch,
                                        verifiedSearchTargetHwnd,
                                        bindFocus?.ProcessId ?? 0,
                                        bindFocus?.DisplayHandle ?? 0,
                                        DeliveredQueryText: false,
                                        VerifiedFocusGeneration: _desktop.FocusGeneration);
                                    requiredSearchFocusGeneration = turnOpenedSearch.VerifiedFocusGeneration;
                                }
                                else
                                {
                                    requiredSearchFocusGeneration = currentBoundSearch.VerifiedFocusGeneration;
                                }
                            }
                            if (searchRes.Visible == false)
                            {
                                int skippedCount = parsedCommands.Count - i;
                                anyFailed = true;
                                batchTruncated = true;
                                RevokeKeyboardFocus("search_not_query_ready", KeyboardDeliveryState.NotStarted);
                                _telemetry.RecordEvent("search_launcher.focus_verification_failed", currentTurn.TurnId, new Dictionary<string, object?>
                                {
                                    ["step"] = step + 1,
                                    ["aborted_command"] = cmd.ToolName,
                                    ["skipped_commands"] = skippedCount,
                                    ["search_state"] = searchRes.State.ToWireTag()
                                });
                                var launcherErr = ToolExecutionResult.Failure(
                                    "launcher.focus_verification_failed",
                                    SessionCaptureCoordinator.SearchLauncherVerificationFailureDiagnostic);
                                lineResults.Add(new WireLineResult(cmd.RawLine, cmd.ToolName, false, launcherErr.SummaryJson));
                                break;
                            }
                            if (searchRes.Visible == true &&
                                keyboardFocusLoss is { } priorLoss &&
                                priorLoss.Delivery.AllowsSearchRecovery() &&
                                (verifiedSearchTargetHwnd != 0 || inputObservationStarted != true))
                            {
                                keyboardFocusLoss = null;
                            }
                        }
                    }

                    // PR #36 + PR #142: 3-state focus-aware speculative micro-batch watchdog pre-step guard
                    // for rapid unmodified `press` bursts (protecting Step 1, passive overlays, unknown focus,
                    // and same-PID different-HWND switches!).
                    var (preAbort, preStepInterrupted) = await _waitController.PrepareRapidPressPreStepAsync(
                        rapidBurstState,
                        cmd,
                        parsedCommands,
                        i,
                        _desktop.HeldInputs,
                        currentTurn.Epoch,
                        stepCt,
                        shouldAbort: () => IsSteeringYieldRequested() || currentTurn.PhysicalInput?.Current is not null,
                        fallbackExpectedPid: keyboardTarget?.ProcessId ?? pendingSubmitTarget?.ProcessId,
                        fallbackExpectedWindowHandle: verifiedSearchTargetHwnd != 0
                            ? verifiedSearchTargetHwnd
                            : (keyboardTarget?.WindowHandle ?? pendingSubmitTarget?.WindowHandle ?? observedWindow),
                        isVerifiedSearchTarget: verifiedSearchTargetHwnd != 0,
                        allowPendingSearchSelfHeal: revokedSearchRecoveryCandidate is not null).ConfigureAwait(false);
                    if (preStepInterrupted)
                    {
                        if (!turnCt.IsCancellationRequested &&
                            (IsSteeringYieldRequested() || TryYieldToPhysicalInput(currentTurn, CommandInputScope.Keyboard)))
                        {
                            yieldedToSteeringInBatch = true;
                            steeringYieldCommandIndex = i;
                            break;
                        }
                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                    }
                    if (preAbort is not null)
                    {
                        int droppedCount = Math.Max(preAbort.AbortedCount, parsedCommands.Count - i);
                        string diag = RapidPressBurstWatchdog.FormatDiagnostic(preAbort.Reason, droppedCount);
                        anyFailed = true;
                        batchTruncated = true;
                        _telemetry.RecordEvent("rapid_press_burst.aborted", currentTurn.TurnId, new Dictionary<string, object?>
                        {
                            ["step"] = step + 1,
                            ["reason"] = preAbort.ReasonTag,
                            ["aborted_steps"] = droppedCount,
                            ["executed_steps"] = preAbort.ExecutedInBurst
                        });
                        var abortErr = ToolExecutionResult.Failure("rapid_press_burst.aborted", diag);
                        lineResults.Add(new WireLineResult(cmd.RawLine, cmd.ToolName, false, abortErr.SummaryJson));
                        break;
                    }

                    double stepStartedAtSeconds = StreamThumbnailBuffer.MonotonicNowSeconds();

                    UpdateSnapshot(s => s with
                    {
                        State = AgentSessionState.Executing,
                        StatusText = $"Running {cmd.ToolName}...",
                        HeldInputs = _desktop.HeldInputs.ToArray()
                    });

                    var toolSw = Stopwatch.StartNew();
                    ToolExecutionResult result;
                    bool isDesktopAction = IsDesktopAction(cmd.Action);
                    bool sealedBatchOnQuit = false;
                    bool selectionFocusDrifted = false;

                    if (cmd.Action is InvalidCommandAction invalidCmd)
                    {
                        _telemetry.RecordEvent("wire.parse_error", currentTurn.TurnId, new Dictionary<string, object?>
                        {
                            ["step"] = round,
                            ["round"] = round,
                            ["call_id"] = callId,
                            ["raw_line"] = cmd.RawLine,
                            ["error"] = invalidCmd.ErrorMessage,
                            ["hint"] = invalidCmd.UsageHint
                        });
                        result = ToolExecutionResult.Failure(
                            "wire.parse_error",
                            $"{invalidCmd.ErrorMessage} {invalidCmd.UsageHint}".Trim());
                    }
                    else if (cmd.Action is CancelReviewAction)
                    {
                        totalToolCalls++;
                        if (stepPermit.EvaluateReview() is { } pending)
                            stepPermit.TryResolveReview(pending.Id, currentTurn.Epoch, approve: false);
                        reviewBoundary = true;
                        needsPostActionSettle = ScreenAccessEnabled;
                        result = ToolExecutionResult.Success("{\"review\":\"cancelled_by_command\",\"executed\":false}");
                    }
                    else if (cmd.Action is TaskActivateAction taskActivate)
                    {
                        totalToolCalls++;
                        result = ExecuteTaskCommand(() => _tasks.Activate(taskActivate.TaskId), "task.activate");
                    }
                    else if (cmd.Action is TaskDismissAction taskDismiss)
                    {
                        totalToolCalls++;
                        result = ExecuteTaskCommand(() => _tasks.Dismiss(taskDismiss.TaskId), "task.dismiss");
                    }
                    else if (cmd.Action is TaskFinishAction taskFinish)
                    {
                        if (batchHasObservingCommand)
                        {
                            // Suppress premature task.finish in an action turn (mirrors premature say/done suppression).
                            prematureCompletionSuppressed = true;
                            continue;
                        }
                        totalToolCalls++;
                        result = ExecuteTaskCommand(() => _tasks.Finish(taskFinish.TaskId), "task.finish");
                    }
                    else if (cmd.Action is InspectAction)
                    {
                        totalToolCalls++;
                        string uiSummary = await _desktop.InspectFocusedUiAsync(turnCt).ConfigureAwait(false);
                        result = ToolExecutionResult.Success(JsonSerializer.Serialize(new
                        {
                            ok = true,
                            focused_ui = uiSummary
                        }));
                    }
                    else if (_wire.IsOverlayTool(cmd.ToolName))
                    {
                        totalToolCalls++;
                        bool wasStreamed = streamedOverlayResults.TryGetValue(cmd.LineIndex, out var preStarted);
                        if (wasStreamed)
                        {
                            try
                            {
                                result = await preStarted!.ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!turnCt.IsCancellationRequested && IsSteeringYieldRequested())
                            {
                                yieldedToSteeringInBatch = true;
                                steeringYieldCommandIndex = i;
                                break;
                            }
                        }
                        else
                        {
                            _visualMutationTurn.Value = currentTurn;
                            try { result = await _overlayProjector.ExecuteOverlaySafeAsync(cmd, activeFrame, turnCt).ConfigureAwait(false); }
                            finally { _visualMutationTurn.Value = null; }
                        }
                        if (!wasStreamed && result.Ok)
                        {
                            RecordVisualCommandAppliedIfCurrent(currentTurn, cmd, result);
                            if (cmd.Action is LabelAction lbl && !string.IsNullOrWhiteSpace(lbl.Text))
                            {
                                EmitTurnTtfMeaningfulIfNeeded(
                                    currentTurn.TurnId,
                                    kind: lbl.IsInkText ? "ink_text1" : "label",
                                    streamed: false);
                            }
                        }
                        if (result.Ok)
                            RecordOverlayEffect(currentTurn.EffectLedger, cmd, result);
                    }
                    else if (cmd.Action is ApplyPatchAction applyPatch)
                    {
                        totalToolCalls++;
                        result = await ApplyVfsPatchBlockAsync(applyPatch.PatchText, currentTurn.Epoch, syncTurnState: true)
                            .ConfigureAwait(false);
                    }
                    else if (cmd.Action is ReadMemoryAction readMem)
                    {
                        totalToolCalls++;
                        result = ExecuteReadMemory(readMem);
                    }
                    else if (cmd.Action is PatchMemoryAction patchMem)
                    {
                        totalToolCalls++;
                        result = ExecutePatchMemory(patchMem);
                    }
                    else if (cmd.Action is RecallScreenAction recall)
                    {
                        totalToolCalls++;
                        result = ExecuteRecallScreen(recall, recalledAttachments, ref recalledAttachmentsAccessRev);
                    }
                    else if (cmd.Action is SeeScreenAction see)
                    {
                        if (!TryReadScreenAccessRevision(out long seeAccessRev))
                        {
                            result = ToolExecutionResult.Failure("permission.denied", "Screen access is disabled.");
                        }
                        else
                        {
                            totalToolCalls++;
                            var capSw = Stopwatch.StartNew();
                            CapturedFrame captured = await _desktop.CaptureScreenAsync(see.HighDetail, roiOnFullImage: null, turnCt).ConfigureAwait(false);
                            capSw.Stop();
                            totalCaptureMs += capSw.ElapsedMilliseconds;

                            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                            if (!IsScreenAccessStillValid(seeAccessRev))
                            {
                                result = ToolExecutionResult.Failure("permission.denied", "Screen access was revoked during capture.");
                            }
                            else
                            {
                                activeFrame = FinalizeFrame(captured);
                                SyncTransportPictureGeometryIfNeeded(activeFrame);
                                InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);
                                needsPostActionSettle = false;
                                if (lastPointerAction is { } prevSeePointer)
                                    lastPointerAction = prevSeePointer.ScreenPixel.HasValue ? prevSeePointer with { ImagePoint = null } : null;

                                int seq = _archive.RecordFrame(
                                    activeFrame.Jpeg,
                                    activeFrame.ImageWidth,
                                    activeFrame.ImageHeight,
                                    activeFrame.ActiveApp,
                                    activeFrame.ActiveWindowTitle,
                                    "see_screen",
                                    see.HighDetail ? "high_detail" : string.Empty);
                                _telemetry.SaveFrame(currentTurn.TurnId, step + 1, "see_screen", activeFrame.Jpeg);

                                if (explicitAttachmentsAccessRev is { } prevSeeRev && prevSeeRev != seeAccessRev)
                                {
                                    explicitAttachments.Clear();
                                    sleepCapturedFrames.Clear();
                                }
                                explicitAttachments.Add(new FrameAttachment(
                                    activeFrame.Jpeg,
                                    activeFrame.ImageWidth,
                                    activeFrame.ImageHeight,
                                    $"[Screen capture #{seq} | {activeFrame.ActiveApp} | {SafeTitle(activeFrame.ActiveWindowTitle)}]"));
                                explicitAttachmentsAccessRev = seeAccessRev;

                                result = ToolExecutionResult.Success(
                                    JsonSerializer.Serialize(new
                                    {
                                        ok = true,
                                        seq,
                                        width = activeFrame.ImageWidth,
                                        height = activeFrame.ImageHeight,
                                        app = activeFrame.ActiveApp,
                                        window = activeFrame.ActiveWindowTitle
                                    }),
                                    explicitFrame: activeFrame);
                            }
                        }
                    }
                    else if (cmd.Action is ZoomAction zoom)
                    {
                        if (!TryReadScreenAccessRevision(out long zoomAccessRev))
                        {
                            result = ToolExecutionResult.Failure("permission.denied", "Screen access is disabled.");
                        }
                        else
                        {
                            bool zoomRevoked = false;
                            if (activeFrame is null)
                            {
                                CapturedFrame baseCap = await _desktop.CaptureScreenAsync(highDetail: false, roiOnFullImage: null, turnCt).ConfigureAwait(false);
                                if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                if (!IsScreenAccessStillValid(zoomAccessRev))
                                    zoomRevoked = true;
                                else
                                    activeFrame = FinalizeFrame(baseCap);
                            }

                            if (zoomRevoked)
                            {
                                result = ToolExecutionResult.Failure("permission.denied", "Screen access was revoked during capture.");
                            }
                            else if (!TryComputeZoomRoi(zoom, activeFrame!, _captureCoordinator.LastFullFrameWidth, _captureCoordinator.LastFullFrameHeight, out PixelRect roi))
                            {
                                result = ToolExecutionResult.Failure("zoom.invalid_roi", "Zoom region is empty or outside the full frame.");
                            }
                            else
                            {
                                totalToolCalls++;
                                var capSw = Stopwatch.StartNew();
                                CapturedFrame zoomed = await _desktop.CaptureScreenAsync(highDetail: true, roiOnFullImage: roi, turnCt).ConfigureAwait(false);
                                capSw.Stop();
                                totalCaptureMs += capSw.ElapsedMilliseconds;

                                if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                                if (!IsScreenAccessStillValid(zoomAccessRev))
                                {
                                    result = ToolExecutionResult.Failure("permission.denied", "Screen access was revoked during capture.");
                                }
                                else
                                {
                                    activeFrame = FinalizeFrame(zoomed);
                                    InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);
                                    needsPostActionSettle = false;
                                    if (lastPointerAction is { } prevZoomPointer)
                                        lastPointerAction = prevZoomPointer.ScreenPixel.HasValue ? prevZoomPointer with { ImagePoint = null } : null;

                                    int seq = _archive.RecordFrame(
                                        activeFrame.Jpeg,
                                        activeFrame.ImageWidth,
                                        activeFrame.ImageHeight,
                                        activeFrame.ActiveApp,
                                        activeFrame.ActiveWindowTitle,
                                        "zoom",
                                        $"{roi.Left},{roi.Top},{roi.Width}x{roi.Height}");
                                    _telemetry.SaveFrame(currentTurn.TurnId, step + 1, "zoom", activeFrame.Jpeg);

                                    if (explicitAttachmentsAccessRev is { } prevZoomRev && prevZoomRev != zoomAccessRev)
                                    {
                                        explicitAttachments.Clear();
                                        sleepCapturedFrames.Clear();
                                    }
                                    explicitAttachments.Add(new FrameAttachment(
                                        activeFrame.Jpeg,
                                        activeFrame.ImageWidth,
                                        activeFrame.ImageHeight,
                                        $"[Zoom #{seq} roi=({roi.Left},{roi.Top},{roi.Width}x{roi.Height}) on {activeFrame.EffectiveFullWidth}x{activeFrame.EffectiveFullHeight}]"));
                                    explicitAttachmentsAccessRev = zoomAccessRev;

                                    result = ToolExecutionResult.Success(
                                        JsonSerializer.Serialize(new
                                        {
                                            ok = true,
                                            seq,
                                            roi = new { left = roi.Left, top = roi.Top, width = roi.Width, height = roi.Height },
                                            width = activeFrame.ImageWidth,
                                            height = activeFrame.ImageHeight
                                        }),
                                        explicitFrame: activeFrame);
                                }
                            }
                        }
                    }
                    else if (cmd.Action is SleepAction sleep)
                    {
                        totalToolCalls++;
                        int sleepMs = Math.Clamp(sleep.Milliseconds, 0, 60_000);
                        // PR #170: Consume one-shot pre-action sleep baseline once per sleep; hard/short/fallback sleeps never use it.
                        PreActionSleepBaseline? consumedSleepBaseline = preActionSleepBaseline;
                        preActionSleepBaseline = null;
                        SleepExecutionOutcome sleepOutcome;

                        if (sleep.Hard)
                        {
                            UpdateSnapshot(s => s with
                            {
                                State = AgentSessionState.Observing,
                                StatusText = $"Sleeping {sleepMs}ms (hard)..."
                            });

                            sleepOutcome = await _waitController
                                .PerformAdaptiveSleepAsync(sleepMs, hard: true, currentTurn.Epoch, stepCt)
                                .ConfigureAwait(false);
                            _telemetry.RecordEvent("sleep.executed", currentTurn.TurnId, sleepOutcome.ToTelemetryFields());

                            if (sleepOutcome.ExitReason == SleepExitReason.Cancelled && !turnCt.IsCancellationRequested && IsSteeringYieldRequested())
                            {
                                yieldedToSteeringInBatch = true;
                                steeringYieldCommandIndex = i + 1;
                                break;
                            }
                            if (sleepOutcome.ExitReason == SleepExitReason.Cancelled || !IsCurrentTurn(currentTurn.Epoch, turnCt))
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                            if (activeFrame is not null && TryReadScreenAccessRevision(out long hardSleepAccessRev))
                            {
                                var capSw = Stopwatch.StartNew();
                                CapturedFrame postFrame = await _desktop.CaptureScreenAsync(highDetail: false, roiOnFullImage: null, turnCt).ConfigureAwait(false);
                                capSw.Stop();
                                totalCaptureMs += capSw.ElapsedMilliseconds;

                                if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                                if (IsScreenAccessStillValid(hardSleepAccessRev))
                                {
                                    activeFrame = FinalizeFrame(postFrame);
                                    SyncTransportPictureGeometryIfNeeded(activeFrame);
                                    needsPostActionSettle = false;

                                    int seq = _archive.RecordFrame(
                                        activeFrame.Jpeg,
                                        activeFrame.ImageWidth,
                                        activeFrame.ImageHeight,
                                        activeFrame.ActiveApp,
                                        activeFrame.ActiveWindowTitle,
                                        "sleep",
                                        "hard");
                                    _telemetry.SaveFrame(currentTurn.TurnId, step + 1, "sleep", activeFrame.Jpeg);

                                    if (explicitAttachmentsAccessRev is { } prevHardRev && prevHardRev != hardSleepAccessRev)
                                    {
                                        explicitAttachments.Clear();
                                        sleepCapturedFrames.Clear();
                                    }
                                    explicitAttachments.Add(new FrameAttachment(
                                        activeFrame.Jpeg,
                                        activeFrame.ImageWidth,
                                        activeFrame.ImageHeight,
                                        BuildFrameCaption(activeFrame, seq, changed: true, settled: true, clickPoint: null)));
                                    explicitAttachmentsAccessRev = hardSleepAccessRev;
                                    sleepCapturedFrames.Add(activeFrame);
                                }
                            }

                            result = ToolExecutionResult.Success(
                                JsonSerializer.Serialize(new
                                {
                                    ok = true,
                                    slept_ms = (int)Math.Round(sleepOutcome.ActualMs),
                                    requested_ms = sleepMs,
                                    hard = true,
                                    early_exited = false
                                }),
                                explicitFrame: activeFrame);
                        }
                        else if (_desktop.GetLatestStreamThumbnail() is not null || activeFrame is null || !ScreenAccessEnabled)
                        {
                            if (activeFrame is not null && ScreenAccessEnabled)
                            {
                                UpdateSnapshot(s => s with
                                {
                                    State = AgentSessionState.Observing,
                                    StatusText = $"Sleeping {sleepMs}ms..."
                                });
                            }

                            bool allowPreBaseline = sleepMs >= EarlyExitWaitDetector.ActivationThresholdMs;
                            bool sleepScreenOk = TryReadScreenAccessRevision(out long sleepAccessRev, out CancellationToken sleepRevokeCt);
                            bool baselineMatchesRev = allowPreBaseline && sleepScreenOk &&
                                consumedSleepBaseline is { } baselineData &&
                                baselineData.ScreenAccessRevision == sleepAccessRev;
                            Func<bool> sleepVisualAuth = sleepScreenOk
                                ? () => IsScreenAccessStillValid(sleepAccessRev)
                                : static () => false;
                            Func<CancellationToken, ValueTask<StreamThumbnailSample?>> sleepSampleProvider = sleepScreenOk
                                ? async token =>
                                {
                                    if (!IsScreenAccessStillValid(sleepAccessRev))
                                        return null;
                                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, sleepRevokeCt);
                                    try
                                    {
                                        var sampled = await _desktop.SampleMotionThumbnailAsync(linked.Token).ConfigureAwait(false);
                                        return IsScreenAccessStillValid(sleepAccessRev) ? sampled : null;
                                    }
                                    catch (OperationCanceledException) when (!token.IsCancellationRequested && !IsScreenAccessStillValid(sleepAccessRev))
                                    {
                                        return null;
                                    }
                                }
                                : static _ => ValueTask.FromResult<StreamThumbnailSample?>(null);
                            sleepOutcome = await _waitController
                                .PerformAdaptiveSleepAsync(
                                    sleepMs,
                                    hard: false,
                                    currentTurn.Epoch,
                                    stepCt,
                                    streamSampleProvider: sleepSampleProvider,
                                    preActionBaselinePid: baselineMatchesRev ? consumedSleepBaseline!.Value.Pid : null,
                                    preActionBaselineSample: baselineMatchesRev ? consumedSleepBaseline!.Value.Sample : null,
                                    visualSamplingAuthorized: sleepVisualAuth)
                                .ConfigureAwait(false);
                            _telemetry.RecordEvent("sleep.executed", currentTurn.TurnId, sleepOutcome.ToTelemetryFields());

                            if (sleepOutcome.ExitReason == SleepExitReason.Cancelled && !turnCt.IsCancellationRequested && IsSteeringYieldRequested())
                            {
                                yieldedToSteeringInBatch = true;
                                steeringYieldCommandIndex = i + 1;
                                break;
                            }
                            if (sleepOutcome.ExitReason == SleepExitReason.Cancelled || !IsCurrentTurn(currentTurn.Epoch, turnCt))
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                            if (activeFrame is not null && TryReadScreenAccessRevision(out long softSleepAccessRev))
                            {
                                var capSw = Stopwatch.StartNew();
                                CapturedFrame postFrame = await _desktop.CaptureScreenAsync(highDetail: false, roiOnFullImage: null, turnCt).ConfigureAwait(false);
                                capSw.Stop();
                                totalCaptureMs += capSw.ElapsedMilliseconds;

                                if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                                if (IsScreenAccessStillValid(softSleepAccessRev))
                                {
                                    activeFrame = FinalizeFrame(postFrame);
                                    SyncTransportPictureGeometryIfNeeded(activeFrame);
                                    needsPostActionSettle = false;

                                    int seq = _archive.RecordFrame(
                                        activeFrame.Jpeg,
                                        activeFrame.ImageWidth,
                                        activeFrame.ImageHeight,
                                        activeFrame.ActiveApp,
                                        activeFrame.ActiveWindowTitle,
                                        "sleep",
                                        sleepOutcome.EarlyExited ? "early_exit" : "completed");
                                    _telemetry.SaveFrame(currentTurn.TurnId, step + 1, "sleep", activeFrame.Jpeg);

                                    if (explicitAttachmentsAccessRev is { } prevSoftRev && prevSoftRev != softSleepAccessRev)
                                    {
                                        explicitAttachments.Clear();
                                        sleepCapturedFrames.Clear();
                                    }
                                    explicitAttachments.Add(new FrameAttachment(
                                        activeFrame.Jpeg,
                                        activeFrame.ImageWidth,
                                        activeFrame.ImageHeight,
                                        BuildFrameCaption(activeFrame, seq, changed: sleepOutcome.EarlyExited, settled: true, clickPoint: null)));
                                    explicitAttachmentsAccessRev = softSleepAccessRev;
                                    sleepCapturedFrames.Add(activeFrame);
                                }
                            }

                            result = ToolExecutionResult.Success(
                                JsonSerializer.Serialize(new
                                {
                                    ok = true,
                                    slept_ms = (int)Math.Round(sleepOutcome.ActualMs),
                                    requested_ms = sleepMs,
                                    hard = false,
                                    early_exited = sleepOutcome.EarlyExited
                                }),
                                visualChange: sleepOutcome.EarlyExited,
                                explicitFrame: activeFrame);
                        }
                        else
                        {
                            UpdateSnapshot(s => s with
                            {
                                State = AgentSessionState.Observing,
                                StatusText = $"Sleeping {sleepMs}ms..."
                            });

                            if (!TryReadScreenAccessRevision(out long earlyExitAccessRev, out CancellationToken earlyExitRevokeCt))
                            {
                                sleepOutcome = await _waitController
                                    .PerformAdaptiveSleepAsync(
                                        sleepMs,
                                        hard: false,
                                        currentTurn.Epoch,
                                        stepCt,
                                        streamSampleProvider: static _ => ValueTask.FromResult<StreamThumbnailSample?>(null),
                                        visualSamplingAuthorized: static () => false)
                                    .ConfigureAwait(false);
                                _telemetry.RecordEvent("sleep.executed", currentTurn.TurnId, sleepOutcome.ToTelemetryFields());

                                if (sleepOutcome.ExitReason == SleepExitReason.Cancelled && !turnCt.IsCancellationRequested && IsSteeringYieldRequested())
                                {
                                    yieldedToSteeringInBatch = true;
                                    steeringYieldCommandIndex = i + 1;
                                    break;
                                }
                                if (sleepOutcome.ExitReason == SleepExitReason.Cancelled || !IsCurrentTurn(currentTurn.Epoch, turnCt))
                                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                                result = ToolExecutionResult.Success(
                                    JsonSerializer.Serialize(new
                                    {
                                        ok = true,
                                        slept_ms = (int)Math.Round(sleepOutcome.ActualMs),
                                        requested_ms = sleepMs,
                                        hard = false,
                                        early_exited = sleepOutcome.EarlyExited
                                    }),
                                    visualChange: sleepOutcome.EarlyExited);
                            }
                            else
                            {
                                var waitSw = Stopwatch.StartNew();
                                CapturedFrame? settledFrame = null;
                                bool changed = false;
                                bool settled = false;
                                bool revokedDuringEarlyExit = false;
                                using (var earlyExitCts = CancellationTokenSource.CreateLinkedTokenSource(stepCt, earlyExitRevokeCt))
                                {
                                    try
                                    {
                                        (settledFrame, changed, settled) = await _desktop
                                            .WaitForEarlyExitAsync(activeFrame, sleepMs, earlyExitCts.Token)
                                            .ConfigureAwait(false);
                                    }
                                    catch (OperationCanceledException) when (!turnCt.IsCancellationRequested && IsSteeringYieldRequested())
                                    {
                                        yieldedToSteeringInBatch = true;
                                        steeringYieldCommandIndex = i + 1;
                                        break;
                                    }
                                    catch (OperationCanceledException) when (!stepCt.IsCancellationRequested && !turnCt.IsCancellationRequested && !IsScreenAccessStillValid(earlyExitAccessRev))
                                    {
                                        revokedDuringEarlyExit = true;
                                    }
                                }

                                // PR #170 R3 P2 #4: If screen access was revoked even when WaitForEarlyExitAsync returned
                                // normally (without throwing OCE), STILL wait the remaining sleep duration literally!
                                if (!revokedDuringEarlyExit && !IsScreenAccessStillValid(earlyExitAccessRev))
                                {
                                    revokedDuringEarlyExit = true;
                                    settledFrame = null;
                                }

                                if (revokedDuringEarlyExit)
                                {
                                    int remainingMs = Math.Max(0, sleepMs - (int)Math.Floor(waitSw.Elapsed.TotalMilliseconds));
                                    bool completedRemaining = remainingMs <= 0 ||
                                        await _waitController.SleepCheckingEpochAsync(remainingMs, currentTurn.Epoch, stepCt).ConfigureAwait(false);
                                    waitSw.Stop();

                                    if (!completedRemaining && !turnCt.IsCancellationRequested && IsSteeringYieldRequested())
                                    {
                                        yieldedToSteeringInBatch = true;
                                        steeringYieldCommandIndex = i + 1;
                                        break;
                                    }
                                    if (!completedRemaining || !IsCurrentTurn(currentTurn.Epoch, turnCt))
                                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                }
                                else
                                {
                                    waitSw.Stop();
                                    totalCaptureMs += waitSw.ElapsedMilliseconds;
                                }

                                if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                                bool effectiveHard = sleepMs < EarlyExitWaitDetector.ActivationThresholdMs;
                                bool earlyExited = !revokedDuringEarlyExit && settledFrame is not null &&
                                                   IsScreenAccessStillValid(earlyExitAccessRev) &&
                                                   !effectiveHard && settled &&
                                                   waitSw.Elapsed.TotalMilliseconds < sleepMs - 20.0;
                                sleepOutcome = new SleepExecutionOutcome(
                                    RequestedMs: sleepMs,
                                    ActualMs: waitSw.Elapsed.TotalMilliseconds,
                                    RequestedHard: false,
                                    EffectiveHard: effectiveHard,
                                    EarlyExited: earlyExited,
                                    ExitReason: earlyExited ? SleepExitReason.EarlyExit : SleepExitReason.Completed);
                                _telemetry.RecordEvent("sleep.executed", currentTurn.TurnId, sleepOutcome.ToTelemetryFields());

                                // PR #170 R3 P1 #3: Re-verify live screen-access revision AFTER telemetry callback
                                // before updating activeFrame, archiving, or saving frame artifacts!
                                if (!revokedDuringEarlyExit && settledFrame is not null && IsScreenAccessStillValid(earlyExitAccessRev))
                                {
                                    activeFrame = FinalizeFrame(settledFrame!);
                                    SyncTransportPictureGeometryIfNeeded(activeFrame);
                                    if (changed)
                                        InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);

                                    needsPostActionSettle = false;

                                    int seq = _archive.RecordFrame(
                                        activeFrame.Jpeg,
                                        activeFrame.ImageWidth,
                                        activeFrame.ImageHeight,
                                        activeFrame.ActiveApp,
                                        activeFrame.ActiveWindowTitle,
                                        "sleep",
                                        changed ? "changed" : "unchanged");
                                    _telemetry.SaveFrame(currentTurn.TurnId, step + 1, "sleep", activeFrame.Jpeg);

                                    if (explicitAttachmentsAccessRev is { } prevEarlyRev && prevEarlyRev != earlyExitAccessRev)
                                    {
                                        explicitAttachments.Clear();
                                        sleepCapturedFrames.Clear();
                                    }
                                    explicitAttachments.Add(new FrameAttachment(
                                        activeFrame.Jpeg,
                                        activeFrame.ImageWidth,
                                        activeFrame.ImageHeight,
                                        BuildFrameCaption(activeFrame, seq, changed, settled, clickPoint: null)));
                                    explicitAttachmentsAccessRev = earlyExitAccessRev;
                                    sleepCapturedFrames.Add(activeFrame);

                                    result = ToolExecutionResult.Success(
                                        JsonSerializer.Serialize(new
                                        {
                                            ok = true,
                                            slept_ms = (int)Math.Round(waitSw.Elapsed.TotalMilliseconds),
                                            requested_ms = sleepMs,
                                            hard = false,
                                            visual_change = changed,
                                            settled,
                                            early_exited = earlyExited
                                        }),
                                        visualChange: changed,
                                        explicitFrame: activeFrame);
                                }
                                else
                                {
                                    result = ToolExecutionResult.Success(
                                        JsonSerializer.Serialize(new
                                        {
                                            ok = true,
                                            slept_ms = (int)Math.Round(waitSw.Elapsed.TotalMilliseconds),
                                            requested_ms = sleepMs,
                                            hard = false,
                                            visual_change = false,
                                            settled = false,
                                            early_exited = false
                                        }),
                                        visualChange: false);
                                }
                            }
                        }
                    }
                    else if (isDesktopAction)
                    {
                        // Pre-action guard 1: Epoch & cancellation.
                        if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                        // Pre-action guard 2: Permissions (NEVER execute when disabled).
                        if (!DesktopControlEnabled)
                        {
                            result = ToolExecutionResult.Failure("permission.denied", "Desktop control is disabled.");
                        }
                        else if (_options.RequireScreenAccessForDesktop && !ScreenAccessEnabled)
                        {
                            result = ToolExecutionResult.Failure("permission.denied", "Screen access is required for desktop control.");
                        }
                        else
                        {
                            // Pre-action guard 3: User takeover detection via real-time WH_MOUSE_LL tracker OR GetLastInputTick.
                            uint currentTick = _desktop.GetLastInputTick();
                            bool physicalMouseTakeover = cursorSession?.TakeoverTracker.IsTakenOver == true;
                            if (physicalMouseTakeover || HasUnattributedInput(ref lastKnownInputTick, currentTick))
                            {
                                BlockForPhysicalTakeover(currentTurn);
                                _telemetry.RecordEvent("turn.user_interrupted", currentTurn.TurnId, new Dictionary<string, object?>
                                {
                                    ["step"] = step + 1,
                                    ["tool"] = cmd.ToolName,
                                    ["previous_tick"] = lastKnownInputTick,
                                    ["current_tick"] = currentTick,
                                    ["physical_mouse_takeover"] = physicalMouseTakeover
                                });

                                if (_desktop.HeldInputs.Count > 0)
                                    await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);
                                await SafeHideAgentCursorAsync().ConfigureAwait(false);

                                if (liveSayEmittedInStep)
                                    EmitSay(string.Empty);

                                UpdateSnapshot(s => s with
                                {
                                    State = AgentSessionState.Interrupted,
                                    StatusText = "Interrupted (user took over input)",
                                    HeldInputs = _desktop.HeldInputs.ToArray()
                                });

                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                            }

                            // Invalidate anchor if the active window or app changed since the anchor was set.
                            string preActionApp = _desktop.ActiveAppName;
                            string preActionTitle = _desktop.ActiveWindowTitle;
                            if (anchoredPixel is not null &&
                                (!string.Equals(preActionApp, anchorApp, StringComparison.Ordinal) ||
                                 !string.Equals(preActionTitle, anchorWindowTitle, StringComparison.Ordinal)))
                            {
                                if (anchorIsVirtualOnly)
                                    invalidatedVirtualAnchor = true;
                                anchorIsVirtualOnly = false;
                                InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);
                            }

                            CapturedFrame frameForAction = activeFrame ?? CreateSyntheticEmptyFrame(_desktop);
                            totalToolCalls++;

                            // PR #91 (Round-1 P1/P2): Compute virtual move semantics BEFORE recording external OS actions
                            // so pure virtual moves neither clear unacted voice fragments nor borrow the OS cursor.
                            WireAction? nextActionInBatch = i + 1 < parsedCommands.Count ? parsedCommands[i + 1].Action : null;
                            var heldInputs = _desktop.HeldInputs;
                            var heldScope = PhysicalInputGate.HeldScope(heldInputs);
                            bool isMouseButtonHeld = (heldScope & CommandInputScope.MouseButton) != 0;
                            bool isKeyHeld = (heldScope & CommandInputScope.Keyboard) != 0;
                            bool isVirtualMove =
                                cursorSession is not null &&
                                cmd.Action is MoveAction moveAction &&
                                VirtualCursorSessionController.ShouldVirtualizeMove(moveAction, nextActionInBatch, isMouseButtonHeld);
                            bool isAnchorConsumingMouseHold =
                                cmd.Action is HoldAction holdCheck &&
                                VirtualCursorSessionController.IsMouseHoldTarget(holdCheck.Target) &&
                                !holdCheck.X.HasValue && !holdCheck.Y.HasValue;
                            bool isAnchorConsumingScroll =
                                cmd.Action is ScrollAction scrollCheck &&
                                !scrollCheck.AtX.HasValue && !scrollCheck.AtY.HasValue;
                            bool borrowsRealOsPointer =
                                cursorSession is not null &&
                                !isVirtualMove &&
                                (cmd.Action is MoveAction or ClickAction or ScrollAction ||
                                 VirtualCursorSessionController.IsMouseHoldAction(cmd.Action));
                            CommandInputScope commandScope = PhysicalInputGate.Classify(cmd.Action, isMouseButtonHeld);
                            if (commandScope != CommandInputScope.Passive && currentTurn.PhysicalInput is not null)
                                commandScope |= heldScope;
                            currentTurn.InputDemand |= commandScope;
                            long pointerDismissEpoch = cursorSession?.CursorDismissEpoch ?? 0;

                            // PR #25: plain left-click dismisses hit desktop `ink text1` pill before/alongside click.
                            if (cmd.Action is ClickAction clickAct &&
                                string.Equals(clickAct.Button, "left", StringComparison.OrdinalIgnoreCase) &&
                                anchoredImagePoint is { } clickAnchorImg)
                            {
                                _overlayProjector.TryDismissDesktopInkTextAtSafe(clickAnchorImg.X, clickAnchorImg.Y, activeFrame);
                            }

                            // PR #32 Issue #29 + PR #47 Guard 2: capture pre-hotkey launcher window snapshot BEFORE firing hotkey!
                            bool isLauncherHotkey = SessionCaptureCoordinator.IsSearchLauncherHotkey(cmd.Action);
                            bool capturedSnapshotActive = false;
                            SearchLauncherWindowSnapshot? capturedPreHotkeySnapshot = null;
                            if (isLauncherHotkey)
                            {
                                (capturedSnapshotActive, capturedPreHotkeySnapshot) = _desktop.CaptureSearchLauncherSnapshot();
                            }

                            // PR #32 Issue #29 + PR #120: track executed external OS actions via per-turn EffectLedger
                            // and enforce ExecutionPermit commit barrier + live focus drift revalidation before SendInput!
                            bool isExternalOsAction = !isVirtualMove && SessionCaptureCoordinator.IsExternalOsAction(cmd.Action);
                            string cmdDesc = SessionCaptureCoordinator.FormatCompactExternalActionDescription(cmd.Action);
                            bool keyboardHold = cmd.Action is HoldAction held && !VirtualCursorSessionController.IsMouseHoldTarget(held.Target);
                            bool keyboard = cmd.Action is TextAction or PressKeysAction or HotkeyAction || keyboardHold;
                            bool reusingQuery = isLauncherHotkey && capturedSnapshotActive && capturedPreHotkeySnapshot?.QueryFocus is not null;
                            bool isSearchSubmitOrSelection = SessionCaptureCoordinator.IsSearchSubmitOrSelectionKey(cmd.Action, heldInputs);
                            bool isSearchSelectionOnly = SessionCaptureCoordinator.IsSearchSelectionOnlyKey(cmd.Action, heldInputs);
                            bool isSearchQueryEditing = SessionCaptureCoordinator.IsSearchQueryEditingCommand(cmd.Action, heldInputs);
                            bool isKeyboardSelectionOrNav = SessionCaptureCoordinator.IsKeyboardSelectionOrNavigationKey(cmd.Action);
                            bool fieldNavigation = verifiedSearchTargetHwnd == 0 && SessionCaptureCoordinator.IsFieldNavigation(cmd.Action, heldInputs);
                            bool requiresKeyboardFocus = SessionCaptureCoordinator.RequiresKeyboardFocus(cmd.Action, heldInputs);
                            bool isQuitShortcut = SessionCaptureCoordinator.IsQuitShortcut(cmd.Action, heldInputs, out bool quitMultiOrRepeat);
                            bool isSubmitAction = SessionCaptureCoordinator.IsSubmitAction(cmd.Action, heldInputs);
                            bool isSplitCommit = pendingSubmitTarget.HasValue && isSubmitAction;
                            bool bindsField = cmd.Action is TextAction || keyboardHold || fieldNavigation;
                            LiveFocusIdentity? coupledTarget = keyboard ? keyboardTarget : null;
                            if (verifiedSearchTargetHwnd != 0 || reusingQuery)
                                coupledTarget ??= queryKeyboardTarget;
                            bool pinKeyboard = keyboard && (bindsField || requiresKeyboardFocus || isQuitShortcut ||
                                coupledTarget.HasValue || isSplitCommit ||
                                verifiedSearchTargetHwnd != 0 || reusingQuery ||
                                VoiceCommitRisk.RequiresBarrier(cmd.Action, heldInputs));
                            // PR #173: Bounded cross-round ResultReady self-heal strictly for unmodified submit/selection keys
                            // after a non-partial search_not_query_ready revocation on a turn-owned Search window with zero focus drift!
                            if (keyboardFocusLoss is { Reason: "search_not_query_ready" } lossForHeal &&
                                lossForHeal.Delivery.AllowsSearchRecovery() &&
                                !isLauncherHotkey &&
                                verifiedSearchTargetHwnd == 0 &&
                                isSearchSubmitOrSelection &&
                                revokedSearchRecoveryCandidate is { DeliveredQueryText: true, WindowHandle: not 0 } healCandidate &&
                                healCandidate.TurnEpoch == currentTurn.Epoch)
                            {
                                bool healed = false;
                                if (_desktop.FocusGeneration == healCandidate.VerifiedFocusGeneration)
                                {
                                    for (int healAttempt = 0; healAttempt <= SessionCaptureCoordinator.SearchCommitReprobeMaxAttempts; healAttempt++)
                                    {
                                        if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                        // PR #173 R1 P1 #3: Re-verify original FocusGeneration BEFORE and AFTER every re-probe!
                                        if (_desktop.FocusGeneration != healCandidate.VerifiedFocusGeneration)
                                            break;
                                        var (healActive, healSnap) = _desktop.CaptureSearchLauncherSnapshot();
                                        if (!healActive || healSnap is null || healSnap.ExternalEditableFocusDetected ||
                                            _desktop.FocusGeneration != healCandidate.VerifiedFocusGeneration)
                                            break;
                                        SearchOverlayState healState = SessionCaptureCoordinator.ClassifySearchOverlay(
                                            healSnap, sameTurnQueryDeliveredWindowHandle: healCandidate.WindowHandle);
                                        if (healState is SearchOverlayState.QueryReady or SearchOverlayState.ResultReady)
                                        {
                                            nint healHwnd = SessionCaptureCoordinator.ResolveSearchTargetWindowHandle(
                                                healSnap, healState, sameTurnQueryDeliveredWindowHandle: healCandidate.WindowHandle);
                                            LiveFocusIdentity? liveHealFocus = TryCaptureLiveFocusSnapshot(keyboard: true);
                                            bool liveFgMatches = liveHealFocus is { IsValid: true } lf &&
                                                lf.WindowHandle == healCandidate.WindowHandle &&
                                                (healCandidate.ProcessId <= 0 || lf.ProcessId == healCandidate.ProcessId) &&
                                                (healCandidate.DisplayHandle == 0 || lf.DisplayHandle == healCandidate.DisplayHandle);
                                            bool controlMatches = healSnap.VerifiedControl is not { } healCtrl ||
                                                (liveHealFocus is { IsValid: true } lfc && lfc.KeyboardControl == healCtrl);
                                            if (healHwnd == healCandidate.WindowHandle &&
                                                healSnap.IsFullSizeSearchPanel(healCandidate.WindowHandle) &&
                                                _desktop.FocusGeneration == healCandidate.VerifiedFocusGeneration &&
                                                controlMatches &&
                                                (inputObservationStarted != true || liveFgMatches))
                                            {
                                                verifiedSearchTargetHwnd = healCandidate.WindowHandle;
                                                verifiedSearchState = healState;
                                                requiredSearchFocusGeneration = healCandidate.VerifiedFocusGeneration;
                                                requiredSearchControl = healSnap.VerifiedControl;
                                                // PR #173 R1 P2 #7: Recompute fieldNavigation after self-heal so a self-healed
                                                // Tab stays inside Search selection instead of falling into external fieldNavigation!
                                                fieldNavigation = false;
                                                keyboardFocusLoss = null;
                                                revokedSearchRecoveryCandidate = null;
                                                turnOpenedSearch = healCandidate;
                                                preHotkeyLauncherSnapshot = healSnap;
                                                awaitingLauncherVerification = true;
                                                launcherVerificationUsesSnapshot = true;
                                                pinKeyboard = true;
                                                healed = true;
                                                _telemetry.RecordEvent("search_launcher.self_healed", currentTurn.TurnId, new Dictionary<string, object?>
                                                {
                                                    ["step"] = step + 1,
                                                    ["command"] = cmd.ToolName,
                                                    ["search_state"] = healState.ToWireTag()
                                                });
                                                break;
                                            }
                                        }
                                        if (healState == SearchOverlayState.Closed || healAttempt >= SessionCaptureCoordinator.SearchCommitReprobeMaxAttempts)
                                            break;
                                        bool sleptHeal = await _waitController.SleepCheckingEpochAsync(
                                            SessionCaptureCoordinator.SearchCommitReprobeIntervalMs, currentTurn.Epoch, turnCt).ConfigureAwait(false);
                                        if (!sleptHeal)
                                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                        if (_desktop.FocusGeneration != healCandidate.VerifiedFocusGeneration)
                                            break;
                                    }
                                }
                                if (!healed)
                                    revokedSearchRecoveryCandidate = null;
                            }
                            // Bind before any permit wait, approval or UIA preflight. Retries must keep this same destination.
                            LiveFocusIdentity? preCommandFocus = TryCaptureLiveFocusSnapshot(pinKeyboard);
                            bool checkFrameOwner = (bindsField || requiresKeyboardFocus || isQuitShortcut) &&
                                inputObservationStarted == true &&
                                verifiedSearchTargetHwnd == 0 && observedWindow != 0;

                            bool executedAnyOsMutation = false;
                            bool dispatchYieldedToSteering = false;
                            bool dispatchUnknownOutcome = false;
                            CommandDispatchCounter? activeCmdCounter = null;
                            string? activeCmdId = null;
                            bool revokedFocusForCurrentCommand = false;
                            WithheldBeforeDispatchException? retryAfterBlock = null;

                            currentTurn.ExecutingNonSleepCommand = true;
                            result = ToolExecutionResult.Failure("action.aborted", "Action did not run.");
                            try
                            {
                                while (true)
                                {
                                    if ((inputObservationStarted == false || !ReferenceEquals(currentTurn.PhysicalInput, _desktop.PhysicalInput)) &&
                                        IsInteractiveInput(cmd.Action, isVirtualMove))
                                    {
                                        result = ToolExecutionResult.Failure("input.monitor_unavailable",
                                            "Input observation is unavailable; refusing interactive desktop control.");
                                        break;
                                    }
                                    if (TryYieldToPhysicalInput(currentTurn, commandScope))
                                    {
                                        dispatchYieldedToSteering = true;
                                        break;
                                    }
                                    if (isQuitShortcut && quitMultiOrRepeat)
                                    {
                                        requiresFreshObservation = true;
                                        needsPostActionSettle = ScreenAccessEnabled;
                                        result = ToolExecutionResult.Failure("input.quit_shortcut_rejected",
                                            "Repeated or multi-action quit shortcuts are blocked to avoid closing multiple windows.");
                                        break;
                                    }
                                    if (keyboardFocusLoss is { } activeLoss && !isLauncherHotkey &&
                                        (requiresKeyboardFocus || fieldNavigation || isSearchQueryEditing || isSearchSubmitOrSelection || isKeyboardSelectionOrNav || (keyboard && isKeyHeld)))
                                    {
                                        requiresFreshObservation = true;
                                        needsPostActionSettle = ScreenAccessEnabled;
                                        revokedFocusForCurrentCommand = true;
                                        _telemetry.RecordEvent("keyboard.target_guard_blocked", currentTurn.TurnId, new Dictionary<string, object?>
                                        {
                                            ["step"] = step + 1,
                                            ["gate"] = "focus_lease",
                                            ["command"] = cmd.ToolName,
                                            ["reason"] = activeLoss.Reason,
                                            ["previous_delivery_state"] = activeLoss.DeliveryState
                                        });
                                        result = ToolExecutionResult.Failure("input.keyboard_focus_lost",
                                            $"Blocked {cmd.ToolName} until keyboard focus is re-established. {activeLoss.RecoveryHint}");
                                        break;
                                    }
                                    if (requiredSearchFocusGeneration is { } reqFocusGen && _desktop.FocusGeneration != reqFocusGen)
                                    {
                                        RevokeKeyboardFocus("focus_drift", KeyboardDeliveryState.NotStarted);
                                        revokedFocusForCurrentCommand = true;
                                        result = ToolExecutionResult.Failure("input.keyboard_target_changed",
                                            "Windows Search focus drifted before dispatch. Inspect the fresh screen before continuing.");
                                        break;
                                    }
                                    if (requiredSearchControl is { } reqCtrl &&
                                        (preCommandFocus is not { IsValid: true } preCtrlFocus || preCtrlFocus.KeyboardControl != reqCtrl))
                                    {
                                        RevokeKeyboardFocus("focus_drift", KeyboardDeliveryState.NotStarted);
                                        revokedFocusForCurrentCommand = true;
                                        result = ToolExecutionResult.Failure("input.keyboard_target_changed",
                                            "Windows Search focused control changed before dispatch. Inspect the fresh screen before continuing.");
                                        break;
                                    }
                                    // PR #142: 3-state transient overlay preflight guard (strictly excluded from Search exact-focus
                                    // pins and never relaxing any foreground/child-control/Review/PhysicalInput gate!).
                                    // Fails closed in 0ms on InteractiveOrSensitive mismatch; briefly pauses & re-verifies ONLY on
                                    // PassiveOverlay / Unknown / Pid <= 0, then RE-CAPTURES fresh preCommandFocus (incl. KeyboardControl)
                                    // and still runs ALL original observedWindow / coupledTarget / pendingSubmitTarget checks!
                                    bool isKeyboardOverlayPreflightCandidate =
                                        !isLauncherHotkey &&
                                        verifiedSearchTargetHwnd == 0 &&
                                        requiredSearchFocusGeneration is null &&
                                        requiredSearchControl is null &&
                                        (requiresKeyboardFocus || fieldNavigation || isQuitShortcut || keyboardHold);
                                    bool initialTargetMismatch =
                                        (pinKeyboard && inputObservationStarted == true && preCommandFocus is not { IsValid: true }) ||
                                        (checkFrameOwner && preCommandFocus?.WindowHandle != observedWindow) ||
                                        (coupledTarget is { } origPre && (preCommandFocus is not { IsValid: true } livePre || !origPre.MatchesKeyboard(livePre))) ||
                                        (isSplitCommit && pendingSubmitTarget is { } subPre && (preCommandFocus is not { IsValid: true } subLivePre || !subPre.MatchesKeyboard(subLivePre)));

                                    if (isKeyboardOverlayPreflightCandidate && initialTargetMismatch)
                                    {
                                        nint expectedPreflightHwnd = coupledTarget?.WindowHandle
                                            ?? pendingSubmitTarget?.WindowHandle
                                            ?? (checkFrameOwner ? observedWindow : 0);
                                        int expectedPreflightPid = coupledTarget?.ProcessId
                                            ?? pendingSubmitTarget?.ProcessId
                                            ?? 0;
                                        if (_desktop.ObserveLiveForegroundFocus(
                                                expectedPreflightPid > 0 ? expectedPreflightPid : null,
                                                expectedPreflightHwnd != 0 ? expectedPreflightHwnd : null) is { } preflightObs)
                                        {
                                            if (preflightObs.Disposition == FocusDisposition.InteractiveOrSensitive &&
                                                FocusDispositionClassifier.IsInteractiveOrSensitiveSystemProcess(preflightObs.RawFrontmost.ProcessName))
                                            {
                                                _telemetry.RecordEvent("keyboard.target_guard_blocked", currentTurn.TurnId, new Dictionary<string, object?>
                                                {
                                                    ["step"] = step + 1,
                                                    ["gate"] = "preflight",
                                                    ["command"] = cmd.ToolName,
                                                    ["reason"] = "sensitive_overlay_active",
                                                    ["focus_disposition"] = preflightObs.Disposition.ToWireValue(),
                                                    ["observed_pid"] = preflightObs.RawFrontmost.Pid,
                                                    ["observed_process"] = preflightObs.RawFrontmost.ProcessName
                                                });
                                                RevokeKeyboardFocus("sensitive_overlay_active", KeyboardDeliveryState.NotStarted);
                                                revokedFocusForCurrentCommand = true;
                                                result = ToolExecutionResult.Failure("input.keyboard_target_changed",
                                                    "Sensitive or interactive system overlay is active. Keyboard input was blocked.");
                                                break;
                                            }
                                            if (preflightObs.Disposition is FocusDisposition.PassiveOverlay or FocusDisposition.Unknown ||
                                                preflightObs.RawFrontmost.Pid <= 0)
                                            {
                                                // Codex R1 P1 #1: Without a concrete trusted original HWND, NEVER wait and
                                                // confirm an arbitrary window B as a keyboard target — fail closed immediately!
                                                if (expectedPreflightHwnd == 0)
                                                {
                                                    _telemetry.RecordEvent("keyboard.target_guard_blocked", currentTurn.TurnId, new Dictionary<string, object?>
                                                    {
                                                        ["step"] = step + 1,
                                                        ["gate"] = "preflight",
                                                        ["command"] = cmd.ToolName,
                                                        ["reason"] = "unconfirmed_target_ownership",
                                                        ["focus_disposition"] = preflightObs.Disposition.ToWireValue(),
                                                        ["observed_pid"] = preflightObs.RawFrontmost.Pid,
                                                        ["observed_process"] = preflightObs.RawFrontmost.ProcessName
                                                    });
                                                    RevokeKeyboardFocus("unconfirmed_target_ownership", KeyboardDeliveryState.NotStarted);
                                                    revokedFocusForCurrentCommand = true;
                                                    result = ToolExecutionResult.Failure("input.keyboard_target_changed",
                                                        "Keyboard target ownership could not be confirmed. Inspect the fresh screen before continuing.");
                                                    break;
                                                }

                                                var (confirmed, finalObs) = await _waitController.WaitForTransientOverlayClearIfNeededAsync(
                                                    expectedPreflightPid,
                                                    expectedPreflightHwnd,
                                                    preflightObs,
                                                    currentTurn.Epoch,
                                                    stepCt,
                                                    shouldAbort: () => IsSteeringYieldRequested() || currentTurn.PhysicalInput?.Current is not null).ConfigureAwait(false);

                                                if (TryYieldToPhysicalInput(currentTurn, commandScope) ||
                                                    (!turnCt.IsCancellationRequested && IsSteeringYieldRequested()))
                                                {
                                                    dispatchYieldedToSteering = true;
                                                    break;
                                                }
                                                if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                                                if (confirmed)
                                                {
                                                    // Mandatory fresh focus re-capture (including child KeyboardControl!) before re-running all gates.
                                                    preCommandFocus = TryCaptureLiveFocusSnapshot(pinKeyboard);
                                                }
                                                else
                                                {
                                                    string blockReason = finalObs.RawFrontmost.Pid <= 0 || finalObs.Disposition == FocusDisposition.Unknown
                                                        ? "unconfirmed_target_ownership"
                                                        : (FocusDispositionClassifier.IsInteractiveOrSensitiveSystemProcess(finalObs.RawFrontmost.ProcessName)
                                                            ? "sensitive_overlay_active"
                                                            : "focus_drift");
                                                    _telemetry.RecordEvent("keyboard.target_guard_blocked", currentTurn.TurnId, new Dictionary<string, object?>
                                                    {
                                                        ["step"] = step + 1,
                                                        ["gate"] = "preflight",
                                                        ["command"] = cmd.ToolName,
                                                        ["reason"] = blockReason,
                                                        ["focus_disposition"] = finalObs.Disposition.ToWireValue(),
                                                        ["observed_pid"] = finalObs.RawFrontmost.Pid,
                                                        ["observed_process"] = finalObs.RawFrontmost.ProcessName
                                                    });
                                                    RevokeKeyboardFocus(blockReason, KeyboardDeliveryState.NotStarted);
                                                    revokedFocusForCurrentCommand = true;
                                                    result = ToolExecutionResult.Failure("input.keyboard_target_changed",
                                                        blockReason == "sensitive_overlay_active"
                                                            ? "Sensitive or interactive system overlay is active. Keyboard input was blocked."
                                                            : "Keyboard target could not be confirmed after transient overlay. Inspect the fresh screen before continuing.");
                                                    break;
                                                }
                                            }
                                        }
                                    }

                                    // PR #173 R2 P1 #4: Allow controlled child-control transition (e.g. SearchBox -> ResultsList)
                                    // strictly when verifiedSearchState == ResultReady on the verified Search panel for an
                                    // unmodified single-repeat submit/selection key (NEVER relax QueryReady MatchesKeyboard!).
                                    bool allowSameSearchResultShift =
                                        verifiedSearchState == SearchOverlayState.ResultReady &&
                                        verifiedSearchTargetHwnd != 0 &&
                                        isSearchSubmitOrSelection;
                                    if ((pinKeyboard && inputObservationStarted == true && preCommandFocus is not { IsValid: true }) ||
                                        (checkFrameOwner && preCommandFocus?.WindowHandle != observedWindow) ||
                                        (coupledTarget is { } original && (preCommandFocus is not { IsValid: true } live ||
                                            !(allowSameSearchResultShift ? original.AllowsFieldNavigationTo(live) : original.MatchesKeyboard(live)))) ||
                                        (isSplitCommit && pendingSubmitTarget is { } submitOrigin && (preCommandFocus is not { IsValid: true } submitLive ||
                                            !(allowSameSearchResultShift ? submitOrigin.AllowsFieldNavigationTo(submitLive) : submitOrigin.MatchesKeyboard(submitLive)))))
                                    {
                                        RevokeKeyboardFocus("focus_drift", KeyboardDeliveryState.NotStarted);
                                        revokedFocusForCurrentCommand = true;
                                        result = ToolExecutionResult.Failure("input.keyboard_target_changed",
                                            "Keyboard focus changed. The remaining commands were not sent. Inspect the fresh screen before continuing.");
                                        break;
                                    }
                                    bool enforceKeyboardVoiceDrift = !isLauncherHotkey &&
                                        (requiresKeyboardFocus || fieldNavigation || isQuitShortcut || keyboardHold);
                                    var (allowedToDispatch, approvedRevision, voiceHoldKeyboardDrift) = await MayDispatchCommandAsync(
                                        cmd, currentTurn, stepPermit, observedRevision, preCommandFocus, stepCt, turnCt,
                                        retryAfterBlock, isVirtualMove, enforceKeyboardVoiceDrift: enforceKeyboardVoiceDrift).ConfigureAwait(false);
                                    if (voiceHoldKeyboardDrift)
                                    {
                                        RevokeKeyboardFocus("voice_hold_focus_drift", KeyboardDeliveryState.NotStarted);
                                        revokedFocusForCurrentCommand = true;
                                        result = ToolExecutionResult.Failure("input.keyboard_focus_lost",
                                            $"Blocked {cmd.ToolName} because focus changed during speech. {keyboardFocusLoss!.Value.RecoveryHint}");
                                        break;
                                    }
                                    if (!allowedToDispatch)
                                    {
                                        if (!turnCt.IsCancellationRequested && IsSteeringYieldRequested())
                                        {
                                            dispatchYieldedToSteering = true;
                                            break;
                                        }
                                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                    }

                                    if (cmd.Action is ConfirmAction)
                                    {
                                        if ((stepGoalExplicitlyUnconfirmed || !currentTurn.SpeechConfirmedForDispatchedGoal) &&
                                            IsBlockedForUnconfirmedPartialTurn(cmd, frameForAction, stepFocusedUiSummary, out string confirmPartialReason))
                                        {
                                            result = ToolExecutionResult.Failure(
                                                "voice.unconfirmed_partial_irreversible_blocked",
                                                confirmPartialReason);
                                            break;
                                        }
                                        var review = await ReviewCommandAsync(currentTurn, stepPermit, stepGeneration, cmd,
                                            frameForAction, anchoredPixel, preCommandFocus, approvedRevision,
                                            parsedCommands.Any(static c => c.Action is CancelReviewAction), stepCt).ConfigureAwait(false);
                                        if (IsSteeringYieldRequested())
                                        {
                                            dispatchYieldedToSteering = true;
                                            break;
                                        }
                                        if (review.Status is { } status)
                                        {
                                            if (status != ActionReviewStatus.Approved && status != ActionReviewStatus.Elapsed)
                                            {
                                                if (review.FromVoiceFinal)
                                                {
                                                    // PR #196: Verified Confirm Gate voice-Final rejection or spoken correction
                                                    // cleanly cancels/invalidates the review WITHOUT revoking ExecutionPermit or
                                                    // aborting the turn, feeding `[Action review]` + `[Updated goal]` to the LLM
                                                    // on the immediately following continuation round!
                                                    reviewBoundary = true;
                                                    needsPostActionSettle = true;
                                                    result = ToolExecutionResult.Success(
                                                        status == ActionReviewStatus.Cancelled
                                                            ? "{\"review\":\"cancelled_by_user\",\"executed\":false}"
                                                            : "{\"review\":\"invalidated_by_voice_correction\",\"executed\":false}");
                                                    break;
                                                }
                                                currentTurn.InterruptReason ??= $"review.{status.ToString().ToLowerInvariant()}";
                                                RecordCancelledCommands(currentTurn.EffectLedger, parsedCommands, i);
                                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                            }
                                            reviewBoundary = true;
                                            needsPostActionSettle = true;
                                            result = ToolExecutionResult.Success("{\"review\":\"observe_again\",\"executed\":false}");
                                            break;
                                        }
                                        if (!IsCurrentTurn(currentTurn.Epoch, turnCt) || stepCt.IsCancellationRequested ||
                                            preCommandFocus is not { IsValid: true } guardedFocus || !FocusMatches(guardedFocus) ||
                                            stepPermit.Revision != approvedRevision)
                                        {
                                            currentTurn.InterruptReason ??= "review.target_changed";
                                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                        }
                                    }

                                    // PR #170 + R2 P1 #1/#2: Sample one-shot pre-action sleep baseline BEFORE final dispatch
                                    // permission/takeover/review-focus verification and BEFORE BeginExecutingExternalAction so
                                    // permission revocations or steering yields during async sampling never bypass dispatch checks
                                    // or leak into turn.error!
                                    int? preActionPidForBaseline = null;
                                    if (isExternalOsAction)
                                    {
                                        if (!_desktop.IsForegroundSelf && _desktop.ActiveExternalProcessId is > 0 and int extPid)
                                        {
                                            preActionPidForBaseline = extPid;
                                            if (batchInitialFrontmostPid == 0)
                                                batchInitialFrontmostPid = extPid;
                                        }
                                        StreamThumbnailSample? preSample = null;
                                        long preRev = -1;
                                        if (TryReadScreenAccessRevision(out long capturedPreRev, out CancellationToken preRevokeCt))
                                        {
                                            using var preSampleCts = CancellationTokenSource.CreateLinkedTokenSource(stepCt, preRevokeCt);
                                            try
                                            {
                                                var sampled = await _desktop.SampleMotionThumbnailAsync(preSampleCts.Token).ConfigureAwait(false);
                                                if (IsScreenAccessStillValid(capturedPreRev))
                                                {
                                                    preSample = sampled;
                                                    preRev = capturedPreRev;
                                                }
                                            }
                                            catch (OperationCanceledException) when (!turnCt.IsCancellationRequested && IsSteeringYieldRequested())
                                            {
                                                dispatchYieldedToSteering = true;
                                                break;
                                            }
                                            catch (OperationCanceledException) when (turnCt.IsCancellationRequested || !IsCurrentTurn(currentTurn.Epoch, turnCt) || IsTurnHardRevoked(currentTurn))
                                            {
                                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                            }
                                            catch (OperationCanceledException) when (!IsScreenAccessStillValid(capturedPreRev))
                                            {
                                                preSample = null;
                                                preRev = -1;
                                            }
                                            catch
                                            {
                                                preSample = null;
                                                preRev = -1;
                                            }
                                        }
                                        preActionSleepBaseline = new PreActionSleepBaseline(preActionPidForBaseline, preSample, preRev);
                                    }

                                    // PR #170 R3 P1 #2: Check pending steering yield right after async pre-action sampling
                                    // returns normally (before guarded review-revision check can misclassify it as review.target_changed)!
                                    if (!turnCt.IsCancellationRequested && IsSteeringYieldRequested())
                                    {
                                        dispatchYieldedToSteering = true;
                                        break;
                                    }

                                    // PR #120 Round-1/2 P0/P1 + PR #165 R6 P1 #2: Re-verify permissions, speculative frame revision,
                                    // physical mouse takeover, AND user input tick right before dispatching to the OS!
                                    if (requiredSearchFocusGeneration is { } finalReqGen && _desktop.FocusGeneration != finalReqGen)
                                    {
                                        RevokeKeyboardFocus("focus_drift", KeyboardDeliveryState.NotStarted);
                                        revokedFocusForCurrentCommand = true;
                                        result = ToolExecutionResult.Failure("input.keyboard_target_changed",
                                            "Windows Search focus drifted before dispatch. Inspect the fresh screen before continuing.");
                                        break;
                                    }
                                    if (requiredSearchControl is { } finalReqCtrl &&
                                        (TryCaptureLiveFocusSnapshot(keyboard: true) is not { IsValid: true } finalCtrlFocus ||
                                         finalCtrlFocus.KeyboardControl != finalReqCtrl))
                                    {
                                        RevokeKeyboardFocus("focus_drift", KeyboardDeliveryState.NotStarted);
                                        revokedFocusForCurrentCommand = true;
                                        result = ToolExecutionResult.Failure("input.keyboard_target_changed",
                                            "Windows Search focused control changed before dispatch. Inspect the fresh screen before continuing.");
                                        break;
                                    }
                                    if (!DesktopControlEnabled || (_options.RequireScreenAccessForDesktop && !ScreenAccessEnabled))
                                    {
                                        result = ToolExecutionResult.Failure("permission.denied", "Desktop control permission was revoked before dispatch.");
                                        break;
                                    }
                                    uint liveTickNow = _desktop.GetLastInputTick();
                                    bool livePhysicalTakeover = cursorSession?.TakeoverTracker.IsTakenOver == true;
                                    if (livePhysicalTakeover || HasUnattributedInput(ref lastKnownInputTick, liveTickNow))
                                    {
                                        BlockForPhysicalTakeover(currentTurn);
                                        _telemetry.RecordEvent("turn.user_interrupted", currentTurn.TurnId, new Dictionary<string, object?>
                                        {
                                            ["step"] = step + 1,
                                            ["tool"] = cmd.ToolName,
                                            ["previous_tick"] = lastKnownInputTick,
                                            ["current_tick"] = liveTickNow,
                                            ["physical_mouse_takeover"] = livePhysicalTakeover
                                        });
                                        if (_desktop.HeldInputs.Count > 0)
                                            await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);
                                        await SafeHideAgentCursorAsync().ConfigureAwait(false);
                                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                    }

                                    if (isExternalOsAction)
                                    {
                                        activeCmdCounter ??= new CommandDispatchCounter();
                                        activeCmdId = currentTurn.EffectLedger.BeginExecutingExternalAction(cmdDesc, activeCmdCounter, activeCmdId);
                                    }

                                    try
                                    {
                                        using var counterScope = activeCmdCounter is not null
                                            ? CommandDispatchCounter.BeginScope(activeCmdCounter)
                                            : CommandDispatchCounter.SuppressScope();
                                        using var permitScope = ExecutionPermit.PushCurrent(stepPermit, approvedRevision,
                                            pinKeyboard ? preCommandFocus : null, currentTurn.PhysicalInput, commandScope);
                                        if (invalidatedVirtualAnchor && (isAnchorConsumingMouseHold || isAnchorConsumingScroll))
                                        {
                                            result = ToolExecutionResult.Failure(
                                                "anchor.invalidated_after_virtual_move",
                                                "Logical pointer anchor from preceding virtual move was invalidated by window change; refusing to act at user cursor position.");
                                        }
                                        else if (isVirtualMove)
                                        {
                                            result = await _desktop.ExecuteVirtualMoveAsync(
                                                cmd,
                                                frameForAction,
                                                anchoredPixel,
                                                anchoredImagePoint,
                                                turnCt).ConfigureAwait(false);
                                            if (result.Ok)
                                            {
                                                anchorIsVirtualOnly = true;
                                                invalidatedVirtualAnchor = false;
                                            }
                                        }
                                        else if (borrowsRealOsPointer && cursorSession is not null)
                                        {
                                            bool monitorReady = currentTurn.PhysicalInput is not null || physicalMouseMonitorStarted;
                                            if (!monitorReady)
                                            {
                                                monitorReady = _desktop.TryStartPhysicalMouseMonitor(currentTurn.Epoch, () =>
                                                {
                                                    if (BlockForPhysicalTakeover(currentTurn, cursorSession) is not { } takeoverEpoch)
                                                        return;
                                                    TryCancel(currentTurn.Cts);
                                                    _overlay.DismissCursorsForEpoch(takeoverEpoch);
                                                });
                                                if (monitorReady)
                                                    physicalMouseMonitorStarted = true;
                                            }

                                            if (!monitorReady)
                                            {
                                                result = ToolExecutionResult.Failure(
                                                    "input.monitor_unavailable",
                                                    "Unable to install physical mouse takeover monitor; refusing to borrow OS cursor.");
                                            }
                                            else
                                            {
                                                bool borrowOk = cursorSession.TryAcquireOsBorrow(
                                                    currentTurn.Epoch,
                                                    pointerDismissEpoch,
                                                    () => _desktop.TryGetLiveCursorPixel(out var px) ? px : null,
                                                    out DesktopPixel? newlyPinnedAnchor);
                                                if (!borrowOk)
                                                {
                                                    result = ToolExecutionResult.Failure(
                                                        "input.cursor_unavailable",
                                                        "Pointer action aborted because user took over input or cursor position could not be read.");
                                                }
                                                else
                                                {
                                                    if (newlyPinnedAnchor is { } anchorPx)
                                                        await _overlay.ShowUserCursorAnchorAsync(anchorPx, pointerDismissEpoch, turnCt).ConfigureAwait(false);

                                                    if (!cursorSession.IsAuthorized(currentTurn.Epoch, pointerDismissEpoch) || !IsCurrentTurn(currentTurn.Epoch, turnCt))
                                                    {
                                                        result = ToolExecutionResult.Failure(
                                                            "input.user_takeover",
                                                            "Pointer action aborted due to physical user takeover.");
                                                    }
                                                    else if (stepGoalExplicitlyUnconfirmed || !currentTurn.SpeechConfirmedForDispatchedGoal)
                                                    {
                                                        string? liveFocus1 = await CaptureLiveFocusedUiForUnconfirmedGateAsync(cmd, stepFocusedUiSummary, turnCt).ConfigureAwait(false);
                                                        if (IsBlockedForUnconfirmedPartialTurn(cmd, frameForAction, liveFocus1, out string partialBlockReason1))
                                                        {
                                                            result = ToolExecutionResult.Failure(
                                                                "voice.unconfirmed_partial_irreversible_blocked",
                                                                partialBlockReason1);
                                                        }
                                                        else
                                                        {
                                                            result = await _desktop.ExecuteDesktopActionAsync(
                                                                cmd,
                                                                frameForAction,
                                                                anchoredPixel,
                                                                anchoredImagePoint,
                                                                turnCt).ConfigureAwait(false);
                                                        }
                                                    }
                                                    else
                                                    {
                                                        result = await _desktop.ExecuteDesktopActionAsync(
                                                            cmd,
                                                            frameForAction,
                                                            anchoredPixel,
                                                            anchoredImagePoint,
                                                            turnCt).ConfigureAwait(false);
                                                        if (result.Ok)
                                                        {
                                                            executedAnyOsMutation = true;
                                                            anchorIsVirtualOnly = false;
                                                            invalidatedVirtualAnchor = false;
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                        else if (isLauncherHotkey &&
                                            capturedSnapshotActive &&
                                            capturedPreHotkeySnapshot?.QueryFocus is { } reuseFocus)
                                        {
                                            string chord = cmd.Action is HotkeyAction launcherHk ? launcherHk.Chord : "search";
                                            ToolExecutionResult? policyBlock = _desktop.CheckHotkeyPolicy(chord);
                                            if (policyBlock is not null)
                                            {
                                                result = policyBlock;
                                            }
                                            else if (_desktop.HeldInputs.Count > 0)
                                            {
                                                result = ToolExecutionResult.Failure(
                                                    "input.held_inputs_active",
                                                    "Cannot reuse Windows Search while held inputs are active; call release first.");
                                            }
                                            else
                                            {
                                                WireCommand[] clearSteps =
                                                [
                                                    new WireCommand(cmd.LineIndex, "hotkey ctrl+a", "hotkey", new HotkeyAction("ctrl+a")),
                                                    new WireCommand(cmd.LineIndex, "press backspace", "press", new PressKeysAction("backspace", 1))
                                                ];
                                                ToolExecutionResult? clearFailure = null;
                                                ulong? postedPrefixRevision = null;
                                                foreach (WireCommand clearStep in clearSteps)
                                                {
                                                    var (stepAllowed, clearApprovedRev, _) = await MayDispatchCommandAsync(
                                                        clearStep, currentTurn, stepPermit, observedRevision, preCommandFocus, stepCt, turnCt,
                                                        postedPrefixRevision: postedPrefixRevision).ConfigureAwait(false);
                                                    if (!stepAllowed)
                                                    {
                                                        if (executedAnyOsMutation)
                                                            throw new PartiallyDispatchedOutcomeUnknownException("Search clear interrupted after selecting the query.");
                                                        if (!turnCt.IsCancellationRequested && IsSteeringYieldRequested())
                                                        {
                                                            dispatchYieldedToSteering = true;
                                                            break;
                                                        }
                                                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                                    }

                                                    if (!DesktopControlEnabled || (_options.RequireScreenAccessForDesktop && !ScreenAccessEnabled))
                                                    {
                                                        clearFailure = ToolExecutionResult.Failure("permission.denied", "Desktop control permission was revoked before Search clear step.");
                                                        break;
                                                    }
                                                    if (cursorSession?.TakeoverTracker.IsTakenOver == true || HasUnattributedInput(ref lastKnownInputTick, _desktop.GetLastInputTick()))
                                                    {
                                                        BlockForPhysicalTakeover(currentTurn);
                                                        currentTurn.EffectLedger.ConvertExecutingExternalToUnknownIfActive();
                                                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                                    }

                                                    var (_, liveSnap) = _desktop.CaptureSearchLauncherSnapshot();
                                                    if (liveSnap?.QueryFocus != reuseFocus)
                                                    {
                                                        clearFailure = ToolExecutionResult.Failure(
                                                            "launcher.focus_lost",
                                                            "Windows Search lost query focus; stopped before modifying text.");
                                                        break;
                                                    }

                                                    using var clearScope = ExecutionPermit.PushCurrent(stepPermit, clearApprovedRev,
                                                        guardedFocus: preCommandFocus, physicalInput: currentTurn.PhysicalInput, inputScope: CommandInputScope.Keyboard);
                                                    ToolExecutionResult stepRes = await _desktop.ExecuteFocusedTargetKeyAsync(
                                                        clearStep,
                                                        reuseFocus.WindowHandle,
                                                        frameForAction,
                                                        anchoredPixel,
                                                        anchoredImagePoint,
                                                        turnCt).ConfigureAwait(false);
                                                    if (!stepRes.Ok)
                                                    {
                                                        clearFailure = stepRes;
                                                        break;
                                                    }
                                                    executedAnyOsMutation = true;
                                                    postedPrefixRevision = clearApprovedRev;
                                                    lastKnownInputTick = _desktop.GetLastInputTick();
                                                }

                                                if (dispatchYieldedToSteering)
                                                    break;

                                                result = clearFailure ?? ToolExecutionResult.Success(
                                                    "{\"ok\":true,\"reused_focused_search\":true,\"message\":\"Reused focused Windows Search and cleared its query.\"}",
                                                    visualChange: true,
                                                    mutatesDesktop: true);
                                            }
                                        }
                                        else
                                        {
                                            bool blockedUnconfirmed2 = false;
                                            string partialBlockReason2 = string.Empty;
                                            if (stepGoalExplicitlyUnconfirmed || !currentTurn.SpeechConfirmedForDispatchedGoal)
                                            {
                                                string? liveFocus2 = await CaptureLiveFocusedUiForUnconfirmedGateAsync(cmd, stepFocusedUiSummary, turnCt).ConfigureAwait(false);
                                                blockedUnconfirmed2 = IsBlockedForUnconfirmedPartialTurn(cmd, frameForAction, liveFocus2, out partialBlockReason2);
                                            }
                                            if (blockedUnconfirmed2)
                                            {
                                                result = ToolExecutionResult.Failure(
                                                    "voice.unconfirmed_partial_irreversible_blocked",
                                                    partialBlockReason2);
                                            }
                                            else
                                            {
                                                result = verifiedSearchTargetHwnd != 0
                                                    ? await _desktop.ExecuteFocusedTargetKeyAsync(
                                                        cmd,
                                                        verifiedSearchTargetHwnd,
                                                        frameForAction,
                                                        anchoredPixel,
                                                        anchoredImagePoint,
                                                        turnCt).ConfigureAwait(false)
                                                    : await _desktop.ExecuteDesktopActionAsync(
                                                        cmd,
                                                        frameForAction,
                                                        anchoredPixel,
                                                        anchoredImagePoint,
                                                        turnCt).ConfigureAwait(false);
                                            }
                                            if (result.Ok)
                                            {
                                                executedAnyOsMutation = true;
                                                stepHadPartialOrUnknownSideEffect = true;
                                            }
                                        }

                                        if (!result.Ok && (executedAnyOsMutation || ExecutionPermit.HasPostedInput))
                                            throw new PartiallyDispatchedOutcomeUnknownException($"Input interrupted after a partial dispatch ({result.Code}).");
                                        break; // Dispatch attempt finished cleanly
                                    }
                                    catch (WithheldBeforeDispatchException withheld) when (!executedAnyOsMutation)
                                    {
                                        currentTurn.EffectLedger.EndExecutingExternalAction();
                                        if (TryYieldToPhysicalInput(currentTurn, commandScope))
                                        {
                                            dispatchYieldedToSteering = true;
                                            break;
                                        }
                                        if (turnCt.IsCancellationRequested || !IsCurrentTurn(currentTurn.Epoch, turnCt) || stepPermit.IsRevoked)
                                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                        if (IsSteeringYieldRequested())
                                        {
                                            dispatchYieldedToSteering = true;
                                            break;
                                        }

                                        retryAfterBlock = withheld;
                                        continue;
                                    }
                                    catch (Exception partialEx) when (partialEx is PartiallyDispatchedOutcomeUnknownException ||
                                        (executedAnyOsMutation && partialEx is WithheldBeforeDispatchException or VoiceSupersededInputException))
                                    {
                                        int exPosted = partialEx is PartiallyDispatchedOutcomeUnknownException p ? p.PostedEvents : 0;
                                        int exUnits = partialEx is PartiallyDispatchedOutcomeUnknownException p2 ? p2.DeliveredUtf16Units : 0;
                                        int mergedPosted = Math.Max(exPosted, activeCmdCounter?.PostedEvents ?? 0);
                                        int mergedUnits = Math.Max(exUnits, activeCmdCounter?.DeliveredUtf16Units ?? 0);
                                        if (isExternalOsAction)
                                            currentTurn.EffectLedger.CompleteExecutingExternalAsUnknown(cmdDesc, mergedPosted, mergedUnits, expectedCommandId: activeCmdId);
                                        else
                                            currentTurn.EffectLedger.ConvertExecutingExternalToUnknownIfActive(mergedPosted, mergedUnits);
                                        TryYieldToPhysicalInput(currentTurn, commandScope);
                                        dispatchUnknownOutcome = true;
                                        result = ToolExecutionResult.Failure("input.partially_dispatched_outcome_unknown", partialEx.Message) with
                                        {
                                            PostedEvents = mergedPosted,
                                            DeliveredUtf16Units = mergedUnits
                                        };
                                        break;
                                    }
                                    catch (VoiceSupersededInputException)
                                    {
                                        currentTurn.EffectLedger.EndExecutingExternalAction();
                                        if (!turnCt.IsCancellationRequested && IsSteeringYieldRequested())
                                        {
                                            dispatchYieldedToSteering = true;
                                            break;
                                        }
                                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                    }
                                }
                            }
                            finally
                            {
                                // Closing the pill is not the end of a reviewed action. A takeover
                                // before the last post must still invalidate it, not resume it.
                                lock (_turnControlGate)
                                {
                                    currentTurn.Review = null;
                                    currentTurn.ExecutingNonSleepCommand = false;
                                }
                            }

                            if (dispatchYieldedToSteering)
                            {
                                currentTurn.EffectLedger.EndExecutingExternalAction();
                                yieldedToSteeringInBatch = true;
                                steeringYieldCommandIndex = i;
                                break;
                            }

                            if (dispatchUnknownOutcome)
                            {
                                stepHadPartialOrUnknownSideEffect = true;
                                if (isExternalOsAction)
                                    _captureCoordinator.RecordExternalOsActionExecuted();
                                if (keyboard || requiresKeyboardFocus)
                                    RevokeKeyboardFocus("partially_dispatched_outcome_unknown", KeyboardDeliveryState.PartiallyDelivered);
                                anyFailed = true;
                                batchTruncated = true;
                                needsPostActionSettle = true;
                                requiresFreshObservation = true;
                                await currentTurn.PhysicalRelease.ConfigureAwait(false);
                                if (_desktop.HeldInputs.Count > 0)
                                    await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);
                                RecordCancelledCommands(currentTurn.EffectLedger, parsedCommands, i + 1);
                                lineResults.Add(new WireLineResult(cmd.RawLine, cmd.ToolName, false, result.SummaryJson));
                                if (!IsCurrentTurn(currentTurn.Epoch, turnCt) || IsTurnHardRevoked(currentTurn))
                                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                break;
                            }

                            if (cmd.Action is ConfirmAction)
                            {
                                // Pacing is a local observation boundary, not evidence of an executed action.
                                needsPostActionSettle = true;
                            }
                            else if (result.Ok || executedAnyOsMutation)
                            {
                                bool settledExternalExecuted = false;
                                if (isExternalOsAction)
                                {
                                    settledExternalExecuted = currentTurn.EffectLedger.CompleteExecutingExternalAsExecuted(
                                        cmdDesc,
                                        postedEvents: Math.Max(result.PostedEvents, activeCmdCounter?.PostedEvents ?? 0),
                                        deliveredUtf16Units: Math.Max(result.DeliveredUtf16Units, activeCmdCounter?.DeliveredUtf16Units ?? 0),
                                        detail: result.Ok ? null : result.Code,
                                        expectedCommandId: activeCmdId);
                                }
                                else
                                {
                                    currentTurn.EffectLedger.RecordExecuted(cmdDesc, isExternalAction: false, isVisualAction: false);
                                }

                                // Codex R1 P1#3 + R2 P1: If an interrupt already settled this command as Interrupted, exit
                                // immediately without running post-success side effects, clearing _unactedVoiceBuffer,
                                // or recording into a newer turn's _activeTurnExecutedMemoryCommands!
                                if (isExternalOsAction && !settledExternalExecuted)
                                {
                                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                }

                                if (isExternalOsAction && settledExternalExecuted)
                                {
                                    // PR #50 + PR #170 R2 P2 #6: Count each completed external OS action strictly ONCE (never per retry)!
                                    batchExternalOsActionsExecuted++;
                                    if (result.Ok && verifiedSearchTargetHwnd != 0 && SessionCaptureCoordinator.IsSubmitKeyPress(cmd.Action))
                                        submittedLauncherCommitInBatch = true;
                                    EmitTurnTtfActionIfNeeded(currentTurn.TurnId, cmd.ToolName);
                                    _captureCoordinator.RecordExternalOsActionExecuted();
                                    if (!result.Ok)
                                        needsPostActionSettle = true;
                                    lock (_turnControlGate)
                                    {
                                        if (ReferenceEquals(_activeTurn, currentTurn) && TurnEpoch == currentTurn.Epoch)
                                            _unactedVoiceBuffer.Clear();
                                    }
                                }
                            }
                            else
                            {
                                if (isExternalOsAction)
                                {
                                    if (!currentTurn.EffectLedger.CompleteExecutingExternalAsFailed(cmdDesc, detail: result.Code, expectedCommandId: activeCmdId))
                                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                }
                                else
                                {
                                    currentTurn.EffectLedger.RecordFailed(cmdDesc, isExternalAction: false, isVisualAction: false, detail: result.Code);
                                }
                            }

                            // Record tick immediately after real OS actions (never on pure virtual moves so user input is never swallowed, PR #91).
                            if (!isVirtualMove)
                                lastKnownInputTick = _desktop.GetLastInputTick();

                            if (!result.Ok)
                            {
                                preActionSleepBaseline = null;
                            }
                            else if (isExternalOsAction && !_desktop.IsForegroundSelf)
                            {
                                int postPid = _desktop.ActiveExternalProcessId;
                                int refPid = preActionSleepBaseline?.Pid ?? batchInitialFrontmostPid;
                                if (refPid > 0 && postPid > 0 && postPid != refPid)
                                    observedForegroundAppSwitch = true;
                            }

                            if (result.Ok)
                            {
                                if (isQuitShortcut)
                                {
                                    // PR #165: Quit can expose another application or a save dialog; seal the batch,
                                    // clear keyboard targets & anchors, release held inputs, and force a fresh screenshot.
                                    sealedBatchOnQuit = true;
                                    keyboardTarget = null;
                                    pendingSubmitTarget = null;
                                    queryKeyboardTarget = null;
                                    turnOpenedSearch = null;
                                    revokedSearchRecoveryCandidate = null;
                                    awaitingLauncherVerification = false;
                                    launcherVerificationUsesSnapshot = false;
                                    preHotkeyLauncherSnapshot = null;
                                    requiresFreshObservation = true;
                                    needsPostActionSettle = ScreenAccessEnabled;
                                    InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);
                                }
                                else if (isLauncherHotkey)
                                {
                                    // Reuse cleared an existing field. A fresh launch has no verified query control yet.
                                    queryKeyboardTarget = reusingQuery ? preCommandFocus : null;
                                    revokedSearchRecoveryCandidate = null;
                                    turnOpenedSearch = reusingQuery && capturedPreHotkeySnapshot?.QueryFocus is { WindowHandle: not 0 } rq
                                        ? new TurnOpenedSearchState(
                                            currentTurn.Epoch,
                                            rq.WindowHandle,
                                            preCommandFocus?.ProcessId ?? 0,
                                            preCommandFocus?.DisplayHandle ?? 0,
                                            DeliveredQueryText: false,
                                            VerifiedFocusGeneration: _desktop.FocusGeneration)
                                        : null;
                                    if (!isKeyHeld)
                                        keyboardTarget = null;
                                    pendingSubmitTarget = null;
                                    continuingQuery = false;
                                    awaitingLauncherVerification = true;
                                    launcherVerificationUsesSnapshot = capturedSnapshotActive;
                                    preHotkeyLauncherSnapshot = capturedPreHotkeySnapshot;
                                }
                                else if (cmd.Action is ClickAction or FocusWindowAction || isSubmitAction)
                                {
                                    if (cmd.Action is ClickAction or FocusWindowAction)
                                    {
                                        bool isLeftClick = cmd.Action is ClickAction ca &&
                                                           VoiceCommitRisk.RequiresBarrierForMouseButton(ca.Button);
                                        bool canRecoverFocus = cmd.Action is FocusWindowAction || isLeftClick;
                                        bool invalidTransfer = isKeyHeld && (keyboardFocusLoss.HasValue ||
                                            keyboardTarget is not { } origin || result.KeyboardTarget is not { } selected ||
                                            !origin.AllowsFieldNavigationTo(selected));
                                        // PR #165 R1 P1 #4: Never fall back to arbitrary live foreground on FocusWindowAction
                                        // when DesktopActions could not verify the requested HWND took focus.
                                        var effectiveTarget = result.KeyboardTarget;
                                        if (invalidTransfer)
                                        {
                                            RevokeKeyboardFocus("invalid_held_transfer", KeyboardDeliveryState.NotStarted);
                                        }
                                        else if (canRecoverFocus)
                                        {
                                            if (effectiveTarget is { IsValid: true } validTarget)
                                            {
                                                keyboardTarget = validTarget;
                                                keyboardFocusLoss = null;
                                                pendingSubmitTarget = null;
                                                observedWindow = validTarget.WindowHandle;
                                            }
                                            else if (inputObservationStarted == true)
                                            {
                                                RevokeKeyboardFocus(cmd.Action is FocusWindowAction ? "unverified_focus_window_target" : "unverified_click_target", KeyboardDeliveryState.NotStarted);
                                            }
                                            else
                                            {
                                                keyboardTarget = effectiveTarget;
                                                keyboardFocusLoss = null;
                                                pendingSubmitTarget = null;
                                            }
                                        }
                                        else
                                        {
                                            // Right/middle clicks never recover a lost keyboard focus lease.
                                            pendingSubmitTarget = null;
                                        }
                                    }
                                    else
                                    {
                                        pendingSubmitTarget = null;
                                        if (keyboardHold)
                                            keyboardTarget = preCommandFocus is { IsValid: true } targetFocus ? targetFocus : null;
                                        else if (!isKeyHeld)
                                            keyboardTarget = null;
                                    }
                                    awaitingLauncherVerification = false;
                                    launcherVerificationUsesSnapshot = false;
                                    preHotkeyLauncherSnapshot = null;
                                    turnOpenedSearch = null;
                                    revokedSearchRecoveryCandidate = null;
                                    queryKeyboardTarget = null;
                                }
                                else if (fieldNavigation && preCommandFocus is { IsValid: true } prior)
                                {
                                    // An intentional field change (including Ctrl+L / Alt+D) may never authorize a different app or window.
                                    turnOpenedSearch = null;
                                    revokedSearchRecoveryCandidate = null;
                                    if (TryCaptureLiveFocusSnapshot(keyboard: true) is { } next && prior.AllowsFieldNavigationTo(next))
                                    {
                                        keyboardTarget = next;
                                        pendingSubmitTarget = null;
                                    }
                                    else
                                    {
                                        RevokeKeyboardFocus("field_navigation_escaped", KeyboardDeliveryState.NotStarted);
                                    }
                                }
                                else if (cmd.Action is HotkeyAction || SessionCaptureCoordinator.IsEscapeKeyPress(cmd.Action))
                                {
                                    // PR #173 R3/R4 P1 #2: ANY hotkey dispatched inside a verified Search window
                                    // (e.g. ctrl+a/v/x/z, shift+down, ctrl+home) retains bound panel HWND & original
                                    // VerifiedFocusGeneration (clearing DeliveredQueryText only on query-editing hotkeys);
                                    // external hotkeys and Escape retire Search ownership cleanly without disarming
                                    // awaitingLauncherVerification on Escape (PR #80).
                                    if (verifiedSearchTargetHwnd != 0 && cmd.Action is HotkeyAction)
                                    {
                                        revokedSearchRecoveryCandidate = null;
                                        if (isSearchQueryEditing && turnOpenedSearch is { } keptSearch)
                                            turnOpenedSearch = keptSearch with { DeliveredQueryText = false };
                                    }
                                    else
                                    {
                                        turnOpenedSearch = null;
                                        revokedSearchRecoveryCandidate = null;
                                    }
                                }
                                else if (cmd.Action is TextAction textAct || keyboardHold)
                                {
                                    // A split chord must keep the destination from the first modifier down;
                                    // delivered text records pendingSubmitTarget for a split Return in the next response.
                                    keyboardTarget = preCommandFocus is { IsValid: true } targetFocus ? targetFocus : null;
                                    if (cmd.Action is TextAction deliveredText)
                                    {
                                        pendingSubmitTarget = keyboardTarget;
                                        if (verifiedSearchTargetHwnd != 0 &&
                                            !string.IsNullOrWhiteSpace(deliveredText.Literal))
                                        {
                                            // PR #173 R4 P1 #1: NEVER overwrite the first-verified FocusGeneration with
                                            // post-dispatch _desktop.FocusGeneration — preserve original VerifiedFocusGeneration
                                            // so an A->B->A drift during text dispatch is caught immediately below!
                                            turnOpenedSearch = turnOpenedSearch is { } existingBound &&
                                                existingBound.TurnEpoch == currentTurn.Epoch &&
                                                existingBound.WindowHandle == verifiedSearchTargetHwnd
                                                ? existingBound with { DeliveredQueryText = true }
                                                : new TurnOpenedSearchState(
                                                    currentTurn.Epoch,
                                                    verifiedSearchTargetHwnd,
                                                    preCommandFocus?.ProcessId ?? 0,
                                                    preCommandFocus?.DisplayHandle ?? 0,
                                                    DeliveredQueryText: true,
                                                    VerifiedFocusGeneration: requiredSearchFocusGeneration ?? _desktop.FocusGeneration);
                                        }
                                    }
                                }
                                if (awaitingLauncherVerification && verifiedSearchTargetHwnd != 0)
                                {
                                    queryKeyboardTarget ??= preCommandFocus;
                                    if (turnOpenedSearch is { } existingSearch &&
                                        _desktop.FocusGeneration != existingSearch.VerifiedFocusGeneration)
                                    {
                                        // PR #173 R4 P1 #1/#2: Uniform post-dispatch FocusGeneration drift check across
                                        // EVERY verified-Search command (text, hotkeys like shift+down, arrows, tab):
                                        // revoke keyboard focus AND truncate the batch immediately!
                                        RevokeKeyboardFocus("focus_drift", KeyboardDeliveryState.NotStarted);
                                        anyFailed = true;
                                        selectionFocusDrifted = true;
                                    }
                                }

                                if (cmd.Action is MoveAction)
                                {
                                    if (result.LandedPixel is { } movedPx)
                                    {
                                        anchoredPixel = movedPx;
                                        anchoredImagePoint = result.LandedImagePoint ?? anchoredImagePoint;
                                        anchorApp = preActionApp;
                                        anchorWindowTitle = preActionTitle;
                                        // Pure virtual moves never warp the real OS cursor; record only actual OS pointer moves.
                                        if (!isVirtualMove && result.ExplicitFrame is null)
                                        {
                                            lastPointerAction = ("move", movedPx, anchoredImagePoint);
                                        }
                                        await SafeShowAgentCursorAsync(currentTurn, pointerDismissEpoch, movedPx, clickPulse: false, activeFrame, turnCt).ConfigureAwait(false);
                                    }
                                }
                                else if (cmd.Action is ClickAction)
                                {
                                    DesktopPixel? clickPx = result.LandedPixel ?? anchoredPixel;
                                    (double X, double Y)? clickImg = result.LandedImagePoint ?? anchoredImagePoint;
                                    if (clickPx is { } px)
                                        await SafeShowAgentCursorAsync(currentTurn, pointerDismissEpoch, px, clickPulse: true, activeFrame, turnCt).ConfigureAwait(false);
                                    if (result.ExplicitFrame is null && (clickPx.HasValue || clickImg.HasValue))
                                    {
                                        lastPointerAction = ("click", clickPx, clickImg);
                                    }

                                    if (result.LandedPixel is { } updatedPx)
                                    {
                                        anchoredPixel = updatedPx;
                                        anchoredImagePoint = clickImg;
                                        anchorApp = _desktop.ActiveAppName;
                                        anchorWindowTitle = _desktop.ActiveWindowTitle;
                                    }
                                }
                                else if (cmd.Action is HoldAction hold && VirtualCursorSessionController.IsMouseHoldTarget(hold.Target))
                                {
                                    DesktopPixel? holdPx = result.LandedPixel ?? anchoredPixel;
                                    if (holdPx is { } px)
                                    {
                                        anchoredPixel = px;
                                        anchoredImagePoint = result.LandedImagePoint ?? anchoredImagePoint;
                                        anchorApp = _desktop.ActiveAppName;
                                        anchorWindowTitle = _desktop.ActiveWindowTitle;
                                        if (result.ExplicitFrame is null)
                                            lastPointerAction = ("hold", px, anchoredImagePoint);
                                        await SafeShowAgentCursorAsync(currentTurn, pointerDismissEpoch, px, clickPulse: true, activeFrame, turnCt).ConfigureAwait(false);
                                    }
                                }
                                else if (cmd.Action is OpenAppAction or OpenUrlAction or FocusWindowAction)
                                {
                                    InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);
                                }

                                if (result.MutatesDesktop || IsMutatingDesktopAction(cmd.Action))
                                    needsPostActionSettle = true;

                                if (result.ExplicitFrame is { } returnedFrame)
                                {
                                    activeFrame = FinalizeFrame(returnedFrame);
                                    SyncTransportPictureGeometryIfNeeded(activeFrame);
                                    InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);
                                    if (lastPointerAction is { } prevExplicitPointer)
                                        lastPointerAction = prevExplicitPointer.ScreenPixel.HasValue ? prevExplicitPointer with { ImagePoint = null } : null;
                                    explicitAttachments.Add(new FrameAttachment(
                                        activeFrame.Jpeg,
                                        activeFrame.ImageWidth,
                                        activeFrame.ImageHeight,
                                        $"[Frame | {activeFrame.ActiveApp} | {SafeTitle(activeFrame.ActiveWindowTitle)}]"));
                                }

                                if (result.RecalledFrames is { Count: > 0 } extraRecalled)
                                    recalledAttachments.AddRange(extraRecalled);
                            }
                            else if (!revokedFocusForCurrentCommand &&
                                     (isLauncherHotkey || requiresKeyboardFocus || isSplitCommit ||
                                      (keyboard && (executedAnyOsMutation || result.Code.StartsWith("input.", StringComparison.Ordinal)))))
                            {
                                RevokeKeyboardFocus(result.Code, executedAnyOsMutation ? KeyboardDeliveryState.PartiallyDelivered : KeyboardDeliveryState.NotStarted);
                            }
                        }
                    }
                    else
                    {
                        result = ToolExecutionResult.Failure("tool.unsupported", $"Unsupported tool '{cmd.ToolName}'.");
                    }

                    currentTurn.InputDemand = queuedScopes?[i + 1] ?? CommandInputScope.Passive;
                    toolSw.Stop();
                    totalToolExecMs += toolSw.ElapsedMilliseconds;

                    executedCommands.Add(cmd);
                    lastExecutedCommandSucceeded = result.Ok;
                    lineResults.Add(new WireLineResult(cmd.RawLine, cmd.ToolName, result.Ok, result.SummaryJson));
                    if (result.Ok && cmd.Action is not InvalidCommandAction)
                        effectiveCompletedCommandCount++;
                    if (result.MutatesDesktop)
                        stepHadPartialOrUnknownSideEffect = true;

                    // Codex R2 P1: Verify active turn identity & epoch under canonical _turnControlGate -> _memoryGate
                    // so a superseded turn can never append commands into a newer turn's memory trajectory!
                    string appAfter = _desktop.ActiveAppName;
                    lock (_turnControlGate)
                    {
                        if (ReferenceEquals(_activeTurn, currentTurn) && TurnEpoch == currentTurn.Epoch)
                        {
                            lock (_memoryGate)
                            {
                                if (!string.IsNullOrWhiteSpace(appAfter) &&
                                    (_activeTurnFrontmostApps.Count == 0 || !string.Equals(_activeTurnFrontmostApps[^1], appAfter, StringComparison.Ordinal)))
                                {
                                    _activeTurnFrontmostApps.Add(appAfter);
                                }
                                _activeTurnExecutedMemoryCommands.Add(new MemoryExecutedCommand(
                                    Tool: cmd.ToolName,
                                    RawLine: cmd.RawLine,
                                    Ok: result.Ok,
                                    Error: result.Ok ? null : result.SummaryJson));
                            }
                        }
                    }

                    _telemetry.RecordEvent("tool.exec", currentTurn.TurnId, new Dictionary<string, object?>
                    {
                        ["step"] = round,
                        ["round"] = round,
                        ["call_id"] = callId,
                        ["tool"] = cmd.ToolName,
                        ["raw_line"] = cmd.RawLine,
                        ["ok"] = result.Ok,
                        ["code"] = result.Code,
                        ["summary"] = result.SummaryJson,
                        ["tool_exec_ms"] = toolSw.ElapsedMilliseconds,
                        ["mutates_desktop"] = result.MutatesDesktop
                    });

                    if (sealedBatchOnQuit || selectionFocusDrifted)
                    {
                        batchTruncated = true;
                        RecordCancelledCommands(currentTurn.EffectLedger, parsedCommands, i + 1);
                        break;
                    }

                    // Batch failure truncation: stop executing remaining commands in this batch.
                    // PR #108: Seal/discard any active open ink gesture ONLY on an aborted error batch
                    // (normal error-free continuations, including response.incomplete, keep open gestures intact).
                    if (!result.Ok)
                    {
                        anyFailed = true;
                        if (cmd.Action is FocusWindowAction or InvalidCommandAction { RejectsText: true } or TextAction { IsStructured: true })
                            needsPostActionSettle = ScreenAccessEnabled;
                        lock (overlayChainGate)
                            liveOverlayChainAborted = true;
                        try { await liveOverlayChain.ConfigureAwait(false); } catch { /* drained aborted tail */ }
                        ResetStreamingPreviewState();
                        _overlayProjector.CancelAllStreamingInkTextsSafe();
                        var inkAbort = _overlayProjector.CancelActiveInkToolsWithOutcomeSafe();
                        if (inkAbort.HadActiveGesture)
                        {
                            lock (_visualProgressGate)
                                currentTurn.VisualProgress.Paused = true;
                            string pausedHint = BuildDrawingPausedHint(inkAbort.HasCommittedStrokes);
                            lineResults.Add(new WireLineResult(
                                cmd.RawLine,
                                "ink.paused",
                                Ok: false,
                                JsonSerializer.Serialize(new
                                {
                                    ok = false,
                                    code = "ink.gesture_paused",
                                    message = $"{pausedHint} No ink tool remains active. Do not send move or up for the cancelled gesture."
                                })));
                        }
                        if (i + 1 < parsedCommands.Count)
                            batchTruncated = true;
                        break;
                    }

                    if (reviewBoundary)
                    {
                        RecordCancelledCommands(currentTurn.EffectLedger, parsedCommands, i + 1);
                        break;
                    }

                    // PR #36: Post-step rapid-press micro-batch watchdog (Tier 1 PID change + Tier 2 2-consecutive-no-ops).
                    var postAbort = _waitController.RecordRapidPressPostStep(
                        rapidBurstState,
                        cmd,
                        parsedCommands,
                        i,
                        _desktop.HeldInputs,
                        stepStartedAtSeconds);
                    if (postAbort is not null)
                    {
                        int droppedCount = Math.Max(postAbort.AbortedCount, parsedCommands.Count - (i + 1));
                        string diag = RapidPressBurstWatchdog.FormatDiagnostic(postAbort.Reason, droppedCount);
                        anyFailed = true;
                        batchTruncated = true;
                        _telemetry.RecordEvent("rapid_press_burst.aborted", currentTurn.TurnId, new Dictionary<string, object?>
                        {
                            ["step"] = step + 1,
                            ["reason"] = postAbort.ReasonTag,
                            ["aborted_steps"] = droppedCount,
                            ["executed_steps"] = postAbort.ExecutedInBurst
                        });
                        var abortErr = ToolExecutionResult.Failure("rapid_press_burst.aborted", diag);
                        string nextRaw = i + 1 < parsedCommands.Count ? parsedCommands[i + 1].RawLine : cmd.RawLine;
                        string nextTool = i + 1 < parsedCommands.Count ? parsedCommands[i + 1].ToolName : cmd.ToolName;
                        lineResults.Add(new WireLineResult(nextRaw, nextTool, false, abortErr.SummaryJson));
                        break;
                    }

                    // Inter-command transition pacing (aligned with macOS PR #36 & #41):
                    // 80ms after click/hotkey, 0ms between consecutive rapid unmodified press, 30ms other press/text, 0ms pointer/wait.
                    if (_options.EnableInterCommandPacing && i + 1 < parsedCommands.Count)
                    {
                        int settleMs = ComputeInterCommandPacingMs(cmd.Action, parsedCommands[i + 1].Action);
                        if (settleMs > 0)
                        {
                            await SleepCheckingEpochAsync(settleMs, currentTurn.Epoch, turnCt).ConfigureAwait(false);
                            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        }
                    }
                }

                if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                // Codex R1 P1 #7: Settle response.incomplete zero-action vs retained-action BEFORE parse-error cap,
                // steering yield, and terminalAllowed so zero-action incomplete can NEVER masquerade as completed:true
                // or leak uncommitted [user, assistant] turns on say/done/hangup/parse-error/steering exits!
                if (streamedOverlayResults.Values.Any(static t => t.IsCompletedSuccessfully && t.Result.Ok))
                    stepHadPartialOrUnknownSideEffect = true;

                bool isZeroActionIncomplete = outcome.IsIncomplete &&
                                              effectiveCompletedCommandCount == 0 &&
                                              !stepHadPartialOrUnknownSideEffect;
                bool rolledBackZeroActionBatch = false;

                if (!isZeroActionIncomplete)
                    consecutiveIncompleteProseSteps = 0;

                if (outcome.IsIncomplete && !isZeroActionIncomplete)
                {
                    if (!CommitStepHistoryAndPicture())
                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                }

                // Track consecutive pure parse-error self-correction retries (cap at 2 to prevent infinite syntax loops).
                bool onlyParseErrors = executedCommands.Count > 0 &&
                                       executedCommands.All(static c => c.Action is InvalidCommandAction or SayAction or DoneAction or ProseNarrationAction) &&
                                       executedCommands.Any(static c => c.Action is InvalidCommandAction);
                if (onlyParseErrors)
                {
                    if (++consecutiveParseErrorSteps > 2)
                    {
                        if (isZeroActionIncomplete)
                            _ = TryRollbackZeroActionIncompleteAndCaptureRetry(null, captureReplayPayload: false);
                        // Codex R3 P2 #1: Honor late-arriving steering atomically before exiting on parse-error cap!
                        bool yieldBeforeParseErrStop;
                        lock (_turnControlGate)
                        {
                            yieldBeforeParseErrStop = currentTurn.YieldRequested || currentTurn.SteeringInbox.HasPending;
                            if (!yieldBeforeParseErrStop)
                                CloseTurnFollowUpWindowLocked(currentTurn);
                        }
                        if (yieldBeforeParseErrStop)
                        {
                            consecutiveParseErrorSteps = 0;
                            await PrepareSteeringYieldContinuationAsync(parsedCommands, steeringYieldCommandIndex).ConfigureAwait(false);
                            continue;
                        }
                        string lastErr = executedCommands
                            .Select(static c => c.Action)
                            .OfType<InvalidCommandAction>()
                            .LastOrDefault()?.ErrorMessage ?? "Repeated Wire syntax error.";
                        return CompleteTurn(
                            currentTurn,
                            completed: false,
                            budgetExhausted: false,
                            finalSay: $"指令格式连续解析失败：{lastErr}",
                            stepsExecuted: stepsExecuted,
                            totalToolCalls: totalToolCalls,
                            stopReason: $"error:{lastErr}",
                            totalCaptureMs: totalCaptureMs,
                            firstTtfbMs: firstTtfbMs,
                            totalToolExecMs: totalToolExecMs,
                            turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                    }
                }
                else
                {
                    consecutiveParseErrorSteps = 0;
                }

                // PR #80: Check for premature `done` after an unresolved Windows Search or trailing soft sleep
                // (at most once per transition kind per user turn, independent budgets; skipped when ScreenAccessEnabled == false
                // or explicit `hangup`; only treats active QueryFocus/ClassicSearch as open so Windows 11 pre-warmed SearchHost
                // never false-triggers after `press return` closes Search!).
                TransitionRecheckKind? transitionRecheck = ScreenAccessEnabled
                    ? EvaluateUnverifiedTransitionAtDone(
                        executedCommands: executedCommands,
                        checkedTransitions: checkedTransitions,
                        anyFailed: anyFailed,
                        batchTruncated: batchTruncated,
                        hasSayReply: batchSayLines.Count > 0,
                        isExplicitCancelOrStopUtterance: ActiveTurnBargeInGuard.IsExplicitCancelOrStopUtterance(trimmedInput),
                        isSearchLauncherVisible: () =>
                        {
                            var (active, snap) = _desktop.CaptureSearchLauncherSnapshot();
                            if (active)
                                return snap is not null && (snap.QueryFocus is not null || snap.ClassicWindowHandles.Count > 0);
                            return _desktop.CheckSearchLauncherVisible() == true;
                        })
                    : null;

                // PR #93 + Round-1 P1: Bounded 1-per-turn self-heal when `done`/`stop` follows command/parse errors.
                // Explicit `hangup` always terminates immediately even if an earlier command failed before `hangup`.
                // A succeeded observing/OS command NEVER skips observation even if self-heal budget is exhausted.
                bool batchHadHangup = parsedCommands.Any(static c => c.Action is DoneAction { IsHangup: true });
                bool batchHadStop = parsedCommands.Any(static c => c.Action is DoneAction { IsHangup: false });
                bool batchSucceededRealObservingCommand = lineResults.Any(r =>
                    r.Ok && _wire.RequiresPostActionObservation(r.ToolName));
                bool batchContainedStopWithError =
                    (anyFailed || batchTruncated) &&
                    batchHadStop &&
                    !batchHadHangup &&
                    !ActiveTurnBargeInGuard.IsExplicitCancelOrStopUtterance(trimmedInput);
                bool stopErrorSelfHeal =
                    transitionRecheck is null &&
                    !stopErrorSelfHealUsedInTurn &&
                    batchContainedStopWithError;

                // Canonical 8-level post-response continuation priority rules (PR #66 + anti-premature-stop 26dfda9 + PR #80 + PR #93).
                bool shouldContinue = !batchHadHangup && (transitionRecheck is not null || ShouldContinueAfterResponse(
                    executedCommands: executedCommands,
                    wire: _wire,
                    anyFailed: anyFailed,
                    batchTruncated: batchTruncated,
                    hasActiveTask: _tasks.ActiveTask is not null,
                    hasActiveInkTool: _overlayProjector.HasActiveInkTool,
                    allowStopErrorSelfHeal: !batchContainedStopWithError || !stopErrorSelfHealUsedInTurn));
                if (batchContainedStopWithError && stopErrorSelfHealUsedInTurn && !batchSucceededRealObservingCommand)
                    shouldContinue = false;
                bool terminalAllowed = !shouldContinue && !isZeroActionIncomplete;

                bool shouldYieldBeforeTerminal = yieldedToSteeringInBatch;
                SingleTrackPlan.DirtyGoalSnapshot? dirtyBeforeTerminal = null;
                currentTurn.InputDemand = CommandInputScope.Passive;
                TryYieldToPhysicalInput(currentTurn);
                if (!shouldYieldBeforeTerminal && terminalAllowed)
                {
                    lock (_turnControlGate)
                    {
                        shouldYieldBeforeTerminal = currentTurn.YieldRequested || currentTurn.SteeringInbox.HasPending;
                        if (!shouldYieldBeforeTerminal)
                        {
                            // P1 #4: Atomically check dirty OR close _plan.FollowUpClosed inside _voiceCoordinator._gate!
                            dirtyBeforeTerminal = _voiceCoordinator.PeekDirtyGoalOrCloseFollowUp(
                                currentTurn.Epoch, allowDirty: !batchHadHangup && !IsVoiceMutedNow);
                            if (dirtyBeforeTerminal is null)
                                currentTurn.AcceptingSteering = false;
                        }
                    }
                }
                else if (!shouldYieldBeforeTerminal)
                {
                    shouldYieldBeforeTerminal = IsSteeringYieldRequested();
                }

                if (!shouldYieldBeforeTerminal && dirtyBeforeTerminal is { } terminalDirtyGoal)
                {
                    var (queued, failReport) = await PrepareSingleTrackDirtyGoalContinuationAsync(terminalDirtyGoal).ConfigureAwait(false);
                    if (failReport is not null)
                        return failReport;
                    if (queued)
                        continue;
                }

                if (shouldYieldBeforeTerminal)
                {
                    if (outcome.IsIncomplete)
                    {
                        // Codex R2 P1 #8 + R3 P1 #2: Drain in-flight liveOverlayChain & re-verify ownership BEFORE settling history!
                        await DrainLiveOverlaysBeforeIncompleteSettlementAsync().ConfigureAwait(false);
                        if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        if (streamedOverlayResults.Values.Any(static t => t.IsCompletedSuccessfully && t.Result.Ok))
                            stepHadPartialOrUnknownSideEffect = true;
                        bool stillZeroAction = effectiveCompletedCommandCount == 0 && !stepHadPartialOrUnknownSideEffect;
                        if (!stillZeroAction || !TryRollbackZeroActionIncompleteAndCaptureRetry(null, captureReplayPayload: false))
                            _ = CommitStepHistoryAndPicture();
                    }
                    await PrepareSteeringYieldContinuationAsync(parsedCommands, steeringYieldCommandIndex).ConfigureAwait(false);
                    continue;
                }

                if (isZeroActionIncomplete)
                {
                    // Codex R2 P1 #3 & #9: ALL zero-action incomplete branches (meta-only say/done/hangup AND
                    // failed/blocked command batches) share the bounded 2-retry no-progress counter and honor
                    // late-arriving steering atomically under _turnControlGate before stopping!
                    bool canRetryZeroActionBatch = step + 1 < maxSteps && ++consecutiveIncompleteProseSteps <= 2;

                    if (!anyFailed && !batchTruncated)
                    {
                        bool rolledBackMetaIncomplete = TryRollbackZeroActionIncompleteAndCaptureRetry(
                            "[INCOMPLETE_RESPONSE] Your previous response was truncated before completing. Continue from the current screen.");
                        if (!rolledBackMetaIncomplete)
                        {
                            if (!CommitStepHistoryAndPicture())
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        }

                        bool metaHeldFailed = false;
                        if (_desktop.HeldInputs.Count > 0)
                        {
                            await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);
                            lastKnownInputTick = _desktop.GetLastInputTick();
                            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                            metaHeldFailed = _desktop.HeldInputs.Count > 0;
                        }

                        if (!metaHeldFailed && canRetryZeroActionBatch)
                        {
                            if (liveSayEmittedInStep && IsCurrentTurn(currentTurn.Epoch, turnCt))
                                EmitSay(string.Empty);
                            FinalizeIncompleteNarration(turnContinuing: true);
                            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                            if (IsSteeringYieldRequested())
                            {
                                pendingRolledBackRetry = null;
                                consecutiveIncompleteProseSteps = 0;
                                await PrepareSteeringYieldContinuationAsync(parsedCommands, steeringYieldCommandIndex).ConfigureAwait(false);
                                continue;
                            }
                            if (!rolledBackMetaIncomplete)
                            {
                                nextUserText = "[INCOMPLETE_RESPONSE] Your previous response was truncated before completing. Continue from the current screen.";
                                nextImages = [];
                                nextImagesAccessRevision = null;
                                isContinuation = true;
                            }
                            continue;
                        }

                        pendingRolledBackRetry = null;
                        bool yieldBeforeMetaStop;
                        lock (_turnControlGate)
                        {
                            yieldBeforeMetaStop = !metaHeldFailed &&
                                                  (currentTurn.YieldRequested || currentTurn.SteeringInbox.HasPending);
                            if (!yieldBeforeMetaStop)
                                CloseTurnFollowUpWindowLocked(currentTurn);
                        }
                        if (yieldBeforeMetaStop)
                        {
                            FinalizeIncompleteNarration(turnContinuing: true);
                            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                            consecutiveIncompleteProseSteps = 0;
                            await PrepareSteeringYieldContinuationAsync(parsedCommands, steeringYieldCommandIndex).ConfigureAwait(false);
                            continue;
                        }

                        FinalizeIncompleteNarration(turnContinuing: false);
                        if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        string metaIncompleteNotice = metaHeldFailed
                            ? string.Empty
                            : ResponseSafetyHelper.IncompleteResponseNoticeZh;
                        if (!string.IsNullOrEmpty(metaIncompleteNotice))
                            EmitSay(metaIncompleteNotice);
                        else if (liveSayEmittedInStep)
                            EmitSay(string.Empty);
                        return CompleteTurn(
                            currentTurn,
                            completed: false,
                            budgetExhausted: false,
                            finalSay: metaIncompleteNotice,
                            stepsExecuted: stepsExecuted,
                            totalToolCalls: totalToolCalls,
                            stopReason: metaHeldFailed ? "held_input_release_failed" : "incomplete_response",
                            totalCaptureMs: totalCaptureMs,
                            firstTtfbMs: firstTtfbMs,
                            totalToolExecMs: totalToolExecMs,
                            turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                    }

                    // Codex R3 P1 #3: Release & verify HeldInputs at the common entry of failed/blocked zero-action
                    // incomplete BEFORE retrying so retries #1/#2 can NEVER run with stuck Ctrl/Alt/Shift keys!
                    bool failZeroHeldFailed = false;
                    if (_desktop.HeldInputs.Count > 0)
                    {
                        await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);
                        lastKnownInputTick = _desktop.GetLastInputTick();
                        if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        failZeroHeldFailed = _desktop.HeldInputs.Count > 0;
                    }

                    if (failZeroHeldFailed || (!canRetryZeroActionBatch && step + 1 < maxSteps))
                    {
                        _ = TryRollbackZeroActionIncompleteAndCaptureRetry(null, captureReplayPayload: false);
                        bool yieldBeforeFailedZeroStop;
                        lock (_turnControlGate)
                        {
                            yieldBeforeFailedZeroStop = !failZeroHeldFailed &&
                                                        (currentTurn.YieldRequested || currentTurn.SteeringInbox.HasPending);
                            if (!yieldBeforeFailedZeroStop)
                                CloseTurnFollowUpWindowLocked(currentTurn);
                        }
                        if (yieldBeforeFailedZeroStop)
                        {
                            FinalizeIncompleteNarration(turnContinuing: true);
                            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                            consecutiveIncompleteProseSteps = 0;
                            await PrepareSteeringYieldContinuationAsync(parsedCommands, steeringYieldCommandIndex).ConfigureAwait(false);
                            continue;
                        }
                        FinalizeIncompleteNarration(turnContinuing: false);
                        if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        string failedZeroNotice = failZeroHeldFailed
                            ? string.Empty
                            : ResponseSafetyHelper.IncompleteResponseNoticeZh;
                        if (!string.IsNullOrEmpty(failedZeroNotice))
                            EmitSay(failedZeroNotice);
                        else if (liveSayEmittedInStep)
                            EmitSay(string.Empty);
                        return CompleteTurn(
                            currentTurn,
                            completed: false,
                            budgetExhausted: false,
                            finalSay: failedZeroNotice,
                            stepsExecuted: stepsExecuted,
                            totalToolCalls: totalToolCalls,
                            stopReason: failZeroHeldFailed ? "held_input_release_failed" : "incomplete_response",
                            totalCaptureMs: totalCaptureMs,
                            firstTtfbMs: firstTtfbMs,
                            totalToolExecMs: totalToolExecMs,
                            turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                    }

                    rolledBackZeroActionBatch = TryRollbackZeroActionIncompleteAndCaptureRetry(null);
                    if (!rolledBackZeroActionBatch)
                    {
                        if (!CommitStepHistoryAndPicture())
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                    }
                }

                if (terminalAllowed)
                {
                    if (_desktop.HeldInputs.Count > 0)
                        await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);

                    string finalSay = batchSayLines.Count > 0
                        ? string.Join("\n", batchSayLines)
                        : string.Empty;

                    if (latestStepProse is not null)
                    {
                        EmitNarration(DesktopOverlayProjector.BuildProseNarrationEvent(
                            text: latestStepProse,
                            isStreaming: false,
                            hasFormalVisualAnswer: turnHasFormalVisualAnswer || !string.IsNullOrEmpty(finalSay),
                            isTurnContinuing: false,
                            activeFrame: activeFrame,
                            uncomposedBackdropJpeg: _captureCoordinator.LatestBackdropJpeg));
                    }

                    if (finalSay != lastEmittedSay)
                        EmitSay(finalSay);

                    _tasks.MarkFinishedIfStillActive(turnTaskId);
                    turnCompletedCleanly = true;

                    return CompleteTurn(
                        currentTurn,
                        completed: true,
                        budgetExhausted: false,
                        finalSay: finalSay,
                        stepsExecuted: stepsExecuted,
                        totalToolCalls: totalToolCalls,
                        stopReason: "completed",
                        totalCaptureMs: totalCaptureMs,
                        firstTtfbMs: firstTtfbMs,
                        totalToolExecMs: totalToolExecMs,
                        turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                }

                if (latestStepProse is not null)
                {
                    EmitNarration(DesktopOverlayProjector.BuildProseNarrationEvent(
                        text: latestStepProse,
                        isStreaming: false,
                        hasFormalVisualAnswer: turnHasFormalVisualAnswer,
                        isTurnContinuing: true,
                        activeFrame: activeFrame,
                        uncomposedBackdropJpeg: _captureCoordinator.LatestBackdropJpeg));
                }

                // Continuation required: suppress / clear any premature live say from this batch.
                if (liveSayEmittedInStep)
                    EmitSay(string.Empty);
                if (batchSayLines.Count > 0 || executedCommands.Any(static c => c.Action is DoneAction))
                    prematureCompletionSuppressed = true;

                // Out-of-queue held-input safety on batch failure / truncation (cb87e0a).
                if ((anyFailed || batchTruncated) && _desktop.HeldInputs.Count > 0)
                {
                    await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);
                    lastKnownInputTick = _desktop.GetLastInputTick();
                }

                // PR #127: Clear any prior finished command action title (e.g. "Running press...") immediately
                // on continuation / transition recheck dispatch before settle, capture, or waiting on remote response.
                UpdateSnapshot(s => s with
                {
                    State = AgentSessionState.Thinking,
                    StatusText = "Continuing...",
                    HeldInputs = _desktop.HeldInputs.ToArray()
                });

                // PR #170 + #173: Briefly hold continuation before settle/capture when active follow-up voice speech
                // is in flight after a foreground app switch, Search launch, or short opening-round prep step so the
                // arriving Final coalesces into ONE steering round with ONE fresh screenshot instead of a wasted round.
                if (step + 1 < maxSteps &&
                    transitionRecheck is null &&
                    !stopErrorSelfHeal &&
                    !requiresFreshObservation &&
                    TryReadScreenAccessRevision(out long holdScreenRev))
                {
                    bool switchedApp = observedForegroundAppSwitch ||
                        (batchInitialFrontmostPid > 0 &&
                         !_desktop.IsForegroundSelf &&
                         _desktop.ActiveExternalProcessId is > 0 and int livePid &&
                         livePid != batchInitialFrontmostPid);
                    await WaitForActiveFollowUpSpeechBeforeContinuationAsync(
                        currentTurn,
                        stepsExecuted,
                        executedCommands,
                        batchExternalOsActionsExecuted,
                        switchedApp,
                        abortedBatchOnError: anyFailed || batchTruncated,
                        hasErrorDiagnostics: lineResults.Any(static r => !r.Ok),
                        expectedScreenAccessRevision: holdScreenRev,
                        stepCt,
                        turnCt).ConfigureAwait(false);

                    if (!IsCurrentTurn(currentTurn.Epoch, turnCt) || IsTurnHardRevoked(currentTurn))
                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                    TryYieldToPhysicalInput(currentTurn);
                    if (IsSteeringYieldRequested())
                    {
                        await PrepareSteeringYieldContinuationAsync(parsedCommands, parsedCommands.Count).ConfigureAwait(false);
                        continue;
                    }
                    if (!IsVoiceMutedNow &&
                        _voiceCoordinator.PeekDirtyGoalForContinuation(currentTurn.Epoch) is { } coalescedDirty)
                    {
                        var (queued, failReport) = await PrepareSingleTrackDirtyGoalContinuationAsync(coalescedDirty, isMidTurnContinuation: true).ConfigureAwait(false);
                        if (failReport is not null)
                            return failReport;
                        if (queued)
                            continue;
                    }
                }

                // Drain any pending in-flight SingleTrackPlan dirty goal BEFORE ordinary post-action continuation
                // (e.g., right after #184 blocks an unconfirmed partial action and the confirmed/revised Final arrives!).
                if (!IsVoiceMutedNow &&
                    _voiceCoordinator.PeekDirtyGoalForContinuation(currentTurn.Epoch) is { } midTurnDirty)
                {
                    var (queued, failReport) = await PrepareSingleTrackDirtyGoalContinuationAsync(midTurnDirty, isMidTurnContinuation: true).ConfigureAwait(false);
                    if (failReport is not null)
                        return failReport;
                    if (queued)
                        continue;
                }

                // Wait for screen settle after desktop mutations and build continuation screenshots
                // (skipped when aborted on batch cap for fast continuation recovery, per macOS 00e911e;
                // uses sequence-aware 32x20 motion stabilization for rapid unmodified keyboard bursts, per PR #36).
                FrameAttachment? settledAttachment = null;
                long? settledAttachmentAccessRev = null;
                if ((needsPostActionSettle || requiresFreshObservation) && !abortedOnBatchCap && TryReadScreenAccessRevision(out long settleAccessRev, out CancellationToken settleRevokeCt))
                {
                    UpdateSnapshot(s => s with
                    {
                        State = AgentSessionState.Observing,
                        StatusText = "Observing screen...",
                        HeldInputs = _desktop.HeldInputs.ToArray()
                    });

                    var settleSw = Stopwatch.StartNew();
                    CapturedFrame settledFrame;
                    bool changed;
                    bool settled;

                    // PR #196: Configurable, interruptible post-Enter UI settle (default 350ms, 0 disables)
                    // after commit keys (`press enter`/`return`/`ctrl+enter`) where the actual final executed command
                    // succeeded, NOT followed by stop/sleep and NOT submitting a Windows Search/Start launcher query,
                    // linked to BOTH stepCt and screen-access revocation token so physical takeover & permission
                    // revocations interrupt immediately without falling into plain CaptureScreenAsync!
                    bool postEnterSettled = false;
                    bool postEnterScreenRevoked = false;
                    int postEnterSettleMs = (int)Math.Round(Math.Clamp(
                        double.IsFinite(_options.PostEnterSettleMs) ? _options.PostEnterSettleMs : SkydiveEnvConfig.DefaultPostEnterSettleMs,
                        0.0,
                        SkydiveEnvConfig.MaxPostEnterSettleMs));
                    if (!requiresFreshObservation &&
                        !reviewBoundary &&
                        !rejectedText &&
                        postEnterSettleMs > 0)
                    {
                        bool launcherVisibleNow = false;
                        if (!submittedLauncherCommitInBatch)
                        {
                            var (liveSearchActive, liveSearchSnap) = _desktop.CaptureSearchLauncherSnapshot();
                            launcherVisibleNow = liveSearchActive &&
                                SessionCaptureCoordinator.ClassifySearchOverlay(liveSearchSnap) is SearchOverlayState.QueryReady or SearchOverlayState.ResultReady;
                        }
                        if (AdaptiveWaitController.ShouldApplyPostEnterSettle(
                            executedCommands,
                            isLauncherContext: submittedLauncherCommitInBatch || launcherVisibleNow,
                            heldInputs: _desktop.HeldInputs,
                            lastCommandSucceeded: lastExecutedCommandSucceeded))
                        {
                            string commitKeyLabel = AdaptiveWaitController.ExtractCommitKeyLabel(executedCommands[^1].Action);
                            var postEnterSw = Stopwatch.StartNew();
                            CommandInputScope prevDemand = currentTurn.InputDemand;
                            currentTurn.InputDemand = CommandInputScope.MouseButton | CommandInputScope.Keyboard;
                            bool interrupted;
                            bool physicalConflictDuringSettle;
                            using var postEnterCts = CancellationTokenSource.CreateLinkedTokenSource(stepCt, settleRevokeCt);
                            try
                            {
                                bool preInterrupted =
                                    turnCt.IsCancellationRequested ||
                                    postEnterCts.Token.IsCancellationRequested ||
                                    !IsScreenAccessStillValid(settleAccessRev) ||
                                    !IsCurrentTurn(currentTurn.Epoch, turnCt) ||
                                    IsTurnHardRevoked(currentTurn) ||
                                    currentTurn.Permit.IsRevoked ||
                                    currentTurn.PhysicalInput?.Conflict(CommandInputScope.MouseButton | CommandInputScope.Keyboard) is not null ||
                                    _desktop.HasExternalInput;
                                bool completed = !preInterrupted &&
                                    await _waitController.SleepCheckingEpochAsync(postEnterSettleMs, currentTurn.Epoch, postEnterCts.Token).ConfigureAwait(false);
                                physicalConflictDuringSettle =
                                    currentTurn.PhysicalInput?.Conflict(CommandInputScope.MouseButton | CommandInputScope.Keyboard) is not null ||
                                    _desktop.HasExternalInput;
                                interrupted =
                                    preInterrupted ||
                                    !completed ||
                                    turnCt.IsCancellationRequested ||
                                    postEnterCts.Token.IsCancellationRequested ||
                                    !IsScreenAccessStillValid(settleAccessRev) ||
                                    !IsCurrentTurn(currentTurn.Epoch, turnCt) ||
                                    IsTurnHardRevoked(currentTurn) ||
                                    currentTurn.Permit.IsRevoked ||
                                    physicalConflictDuringSettle;
                            }
                            finally
                            {
                                currentTurn.InputDemand = prevDemand;
                                postEnterSw.Stop();
                            }

                            _telemetry.RecordEvent("capture.post_enter_settle", currentTurn.TurnId, new Dictionary<string, object?>
                            {
                                ["requested_ms"] = postEnterSettleMs,
                                ["actual_ms"] = (int)Math.Round(postEnterSw.Elapsed.TotalMilliseconds),
                                ["interrupted"] = interrupted,
                                ["key"] = commitKeyLabel
                            });

                            if (interrupted)
                            {
                                if (turnCt.IsCancellationRequested || !IsCurrentTurn(currentTurn.Epoch, turnCt) || IsTurnHardRevoked(currentTurn))
                                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                                if (!IsScreenAccessStillValid(settleAccessRev))
                                {
                                    postEnterScreenRevoked = true;
                                }
                                else if (IsSteeringYieldRequested())
                                {
                                    await PrepareSteeringYieldContinuationAsync(parsedCommands, parsedCommands.Count).ConfigureAwait(false);
                                    continue;
                                }
                                else if (physicalConflictDuringSettle)
                                {
                                    TryYieldToPhysicalInput(currentTurn);
                                    if (IsSteeringYieldRequested())
                                    {
                                        await PrepareSteeringYieldContinuationAsync(parsedCommands, parsedCommands.Count).ConfigureAwait(false);
                                        continue;
                                    }
                                    requiresFreshObservation = true;
                                }
                            }
                            else
                            {
                                postEnterSettled = true;
                            }
                        }
                    }

                    bool isRapidKeyboardBatch = !postEnterSettled && !postEnterScreenRevoked && AdaptiveWaitController.IsRapidKeyboardContinuation(
                        executedCommands, _wire, _desktop.HeldInputs);
                    MotionStabilizationOutcome? motion = null;
                    if (isRapidKeyboardBatch && !requiresFreshObservation)
                    {
                        motion = await _waitController.TryMotionStabilizedSettleAsync(
                            rapidBurstState.BatchBaselineThumb ?? activeFrame?.LumaThumbnail,
                            currentTurn.Epoch,
                            currentTurn.TurnId,
                            turnCt).ConfigureAwait(false);
                    }

                    if (postEnterScreenRevoked || !IsScreenAccessStillValid(settleAccessRev))
                    {
                        settledFrame = new CapturedFrame(0, DateTimeOffset.UtcNow, [], 0, 0, default, 0, 0, string.Empty, string.Empty);
                        changed = false;
                        settled = false;
                    }
                    else if (requiresFreshObservation)
                    {
                        using var freshCapCts = CancellationTokenSource.CreateLinkedTokenSource(turnCt, settleRevokeCt);
                        try
                        {
                            settledFrame = await _desktop
                                .CaptureAfterInputAsync(freshCapCts.Token)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (turnCt.IsCancellationRequested)
                        {
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        }
                        catch
                        {
                            settledFrame = new CapturedFrame(0, DateTimeOffset.UtcNow, [], 0, 0, default, 0, 0, string.Empty, string.Empty);
                        }
                        changed = true;
                        settled = true;
                    }
                    else if (postEnterSettled || reviewBoundary || rejectedText || motion is not null)
                    {
                        using var settleCapCts = CancellationTokenSource.CreateLinkedTokenSource(turnCt, settleRevokeCt);
                        try
                        {
                            settledFrame = await _desktop
                                .CaptureScreenAsync(highDetail: false, roiOnFullImage: null, settleCapCts.Token)
                                .ConfigureAwait(false);
                            changed = true;
                            settled = motion?.Reason != MotionStabilizationReason.Capped;
                        }
                        catch (OperationCanceledException) when (turnCt.IsCancellationRequested)
                        {
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        }
                        catch (OperationCanceledException) when (!IsScreenAccessStillValid(settleAccessRev))
                        {
                            settledFrame = new CapturedFrame(0, DateTimeOffset.UtcNow, [], 0, 0, default, 0, 0, string.Empty, string.Empty);
                            changed = false;
                            settled = false;
                        }
                    }
                    else if (activeFrame is not null)
                    {
                        try
                        {
                            (settledFrame, changed, settled) = await _desktop
                                .WaitForSettleAsync(activeFrame, _options.SettleMaxWaitMs, stepCt)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!turnCt.IsCancellationRequested && IsSteeringYieldRequested())
                        {
                            await PrepareSteeringYieldContinuationAsync(parsedCommands, parsedCommands.Count).ConfigureAwait(false);
                            continue;
                        }
                    }
                    else
                    {
                        settledFrame = await _desktop
                            .CaptureScreenAsync(highDetail: false, roiOnFullImage: null, turnCt)
                            .ConfigureAwait(false);
                        changed = true;
                        settled = true;
                    }

                    settleSw.Stop();
                    totalCaptureMs += settleSw.ElapsedMilliseconds;

                    if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                    if (!IsScreenAccessStillValid(settleAccessRev))
                    {
                        if (requiresFreshObservation || transitionRecheck is not null)
                        {
                            const string permMsg = "屏幕访问已关闭，已暂停验证。";
                            EmitSay(permMsg);
                            return CompleteTurn(
                                currentTurn,
                                completed: false,
                                budgetExhausted: false,
                                finalSay: permMsg,
                                stepsExecuted: stepsExecuted,
                                totalToolCalls: totalToolCalls,
                                stopReason: "capture_permission_revoked",
                                totalCaptureMs: totalCaptureMs,
                                firstTtfbMs: firstTtfbMs,
                                totalToolExecMs: totalToolExecMs,
                                turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                        }
                    }
                    else
                    {
                        if (requiresFreshObservation && (settledFrame.Jpeg is null || settledFrame.Jpeg.Length == 0))
                        {
                            const string failMsg = "无法获取操作后的新屏幕画面，已暂停后续输入。";
                            EmitSay(failMsg);
                            return CompleteTurn(
                                currentTurn,
                                completed: false,
                                budgetExhausted: false,
                                finalSay: failMsg,
                                stepsExecuted: stepsExecuted,
                                totalToolCalls: totalToolCalls,
                                stopReason: "fresh_capture_unavailable",
                                totalCaptureMs: totalCaptureMs,
                                firstTtfbMs: firstTtfbMs,
                                totalToolExecMs: totalToolExecMs,
                                turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                        }

                        // Atomic Issue #35 frame finalization + uncomposed backdrop preservation (#27).
                        activeFrame = FinalizeFrame(settledFrame);
                        SyncTransportPictureGeometryIfNeeded(activeFrame);
                        InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);

                        // Archive the clean (unannotated) frame.
                        int seq = _archive.RecordFrame(
                            activeFrame.Jpeg,
                            activeFrame.ImageWidth,
                            activeFrame.ImageHeight,
                            activeFrame.ActiveApp,
                            activeFrame.ActiveWindowTitle,
                            "post_action",
                            changed ? "changed" : "settled");

                        _telemetry.SaveFrame(currentTurn.TurnId, step + 1, "post_action", activeFrame.Jpeg);

                        _telemetry.RecordEvent("capture.settle", currentTurn.TurnId, new Dictionary<string, object?>
                        {
                            ["step"] = step + 1,
                            ["capture_ms"] = settleSw.ElapsedMilliseconds,
                            ["changed"] = changed,
                            ["settled"] = settled,
                            ["frame_seq"] = seq,
                            ["motion_stabilized"] = motion?.Reason == MotionStabilizationReason.StabilizedEarly
                        });

                        (double X, double Y)? captionClickPt = null;
                        if (lastPointerAction is { ActionName: "click" } clickRec)
                        {
                            if (clickRec.ScreenPixel is { } sp &&
                                SessionCaptureCoordinator.TryMapScreenPointToClampedPicturePx(sp, activeFrame, out int cx, out int cy))
                            {
                                captionClickPt = (cx, cy);
                            }
                            else if (clickRec.ScreenPixel is null)
                            {
                                captionClickPt = clickRec.ImagePoint;
                            }
                        }

                        settledAttachment = new FrameAttachment(
                            activeFrame.Jpeg,
                            activeFrame.ImageWidth,
                            activeFrame.ImageHeight,
                            BuildFrameCaption(activeFrame, seq, changed, settled, captionClickPt));
                        settledAttachmentAccessRev = settleAccessRev;
                        lastAttachedSourceFrame = activeFrame;
                        lastAttachedSleepSnapshot = SessionCaptureCoordinator.SleepScreenSnapshot.TryCreate(activeFrame);
                        if (requiresFreshObservation)
                        {
                            capturedFreshForStep = true;
                            requiresFreshObservation = false;
                        }
                    }
                }
                else if (explicitAttachments.Count > 0 && activeFrame is not null &&
                         (explicitAttachmentsAccessRev is not { } expRev || IsScreenAccessStillValid(expRev)))
                {
                    lastAttachedSourceFrame = activeFrame;
                    lastAttachedSleepSnapshot = SessionCaptureCoordinator.SleepScreenSnapshot.TryCreate(activeFrame);
                }

                List<FrameAttachment> continuationImages;
                long? continuationImagesAccessRev = null;
                if (transitionRecheck is not null || requiresFreshObservation || capturedFreshForStep)
                {
                    // PR #80 + PR #165 R1/R2 P0 #1: Re-check ScreenAccessEnabled & revision BEFORE and AFTER any fallback capture!
                    if (!TryReadScreenAccessRevision(out long recheckAccessRev))
                    {
                        const string permMsg = "屏幕访问已关闭，已暂停验证。";
                        EmitSay(permMsg);
                        return CompleteTurn(
                            currentTurn,
                            completed: false,
                            budgetExhausted: false,
                            finalSay: permMsg,
                            stepsExecuted: stepsExecuted,
                            totalToolCalls: totalToolCalls,
                            stopReason: "capture_permission_revoked",
                            totalCaptureMs: totalCaptureMs,
                            firstTtfbMs: firstTtfbMs,
                            totalToolExecMs: totalToolExecMs,
                            turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                    }
                    // PR #80: A pre-done screenshot (recall_screen / earlier sleep) may predate the wait or UI transition.
                    // Verify strictly against ONE fresh post-batch frame — reuse settledAttachment only if it was just captured
                    // at the end of this batch and its permission revision is still current!
                    continuationImages = new List<FrameAttachment>(1);
                    if (settledAttachment is not null && settledAttachment.Jpeg.Length > 0)
                    {
                        if (settledAttachmentAccessRev is not { } sRev || !IsScreenAccessStillValid(sRev))
                        {
                            const string permMsg = "屏幕访问已关闭，已暂停验证。";
                            EmitSay(permMsg);
                            return CompleteTurn(
                                currentTurn,
                                completed: false,
                                budgetExhausted: false,
                                finalSay: permMsg,
                                stepsExecuted: stepsExecuted,
                                totalToolCalls: totalToolCalls,
                                stopReason: "capture_permission_revoked",
                                totalCaptureMs: totalCaptureMs,
                                firstTtfbMs: firstTtfbMs,
                                totalToolExecMs: totalToolExecMs,
                                turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                        }
                        continuationImages.Add(settledAttachment);
                        continuationImagesAccessRev = sRev;
                    }
                    else
                    {
                        var recheckCapSw = Stopwatch.StartNew();
                        CapturedFrame freshRecheck;
                        try
                        {
                            freshRecheck = (requiresFreshObservation || capturedFreshForStep)
                                ? await _desktop.CaptureAfterInputAsync(turnCt).ConfigureAwait(false)
                                : await _desktop.CaptureScreenAsync(highDetail: false, roiOnFullImage: null, turnCt).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (turnCt.IsCancellationRequested)
                        {
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        }
                        catch
                        {
                            freshRecheck = new CapturedFrame(0, DateTimeOffset.UtcNow, [], 0, 0, default, 0, 0, string.Empty, string.Empty);
                        }
                        recheckCapSw.Stop();
                        totalCaptureMs += recheckCapSw.ElapsedMilliseconds;

                        if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                        if (!IsScreenAccessStillValid(recheckAccessRev))
                        {
                            const string permMsg = "屏幕访问已关闭，已暂停验证。";
                            EmitSay(permMsg);
                            return CompleteTurn(
                                currentTurn,
                                completed: false,
                                budgetExhausted: false,
                                finalSay: permMsg,
                                stepsExecuted: stepsExecuted,
                                totalToolCalls: totalToolCalls,
                                stopReason: "capture_permission_revoked",
                                totalCaptureMs: totalCaptureMs,
                                firstTtfbMs: firstTtfbMs,
                                totalToolExecMs: totalToolExecMs,
                                turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                        }

                        if (freshRecheck.Jpeg is null || freshRecheck.Jpeg.Length == 0)
                        {
                            const string failMsg = "无法获取操作后的屏幕画面，已暂停验证。";
                            EmitSay(failMsg);
                            return CompleteTurn(
                                currentTurn,
                                completed: false,
                                budgetExhausted: false,
                                finalSay: failMsg,
                                stepsExecuted: stepsExecuted,
                                totalToolCalls: totalToolCalls,
                                stopReason: "recheck_capture_unavailable",
                                totalCaptureMs: totalCaptureMs,
                                firstTtfbMs: firstTtfbMs,
                                totalToolExecMs: totalToolExecMs,
                                turnDoneMs: turnStopwatch.ElapsedMilliseconds);
                        }

                        activeFrame = FinalizeFrame(freshRecheck);
                        SyncTransportPictureGeometryIfNeeded(activeFrame);
                        InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);

                        int recheckSeq = _archive.RecordFrame(
                            activeFrame.Jpeg,
                            activeFrame.ImageWidth,
                            activeFrame.ImageHeight,
                            activeFrame.ActiveApp,
                            activeFrame.ActiveWindowTitle,
                            "recheck",
                            "fresh");
                        _telemetry.SaveFrame(currentTurn.TurnId, step + 1, "recheck", activeFrame.Jpeg);

                        continuationImages.Add(new FrameAttachment(
                            activeFrame.Jpeg,
                            activeFrame.ImageWidth,
                            activeFrame.ImageHeight,
                            BuildFrameCaption(activeFrame, recheckSeq, changed: true, settled: true, clickPoint: null)));
                        continuationImagesAccessRev = recheckAccessRev;
                        lastAttachedSourceFrame = activeFrame;
                        lastAttachedSleepSnapshot = SessionCaptureCoordinator.SleepScreenSnapshot.TryCreate(activeFrame);
                        if (requiresFreshObservation)
                        {
                            capturedFreshForStep = true;
                            requiresFreshObservation = false;
                        }
                    }
                }
                else
                {
                    if (settledAttachment is not null && (settledAttachmentAccessRev is not { } sRev || !IsScreenAccessStillValid(sRev)))
                        settledAttachment = null;
                    if (explicitAttachments.Count > 0 && (explicitAttachmentsAccessRev is not { } eRev || !IsScreenAccessStillValid(eRev)))
                    {
                        explicitAttachments.Clear();
                        sleepCapturedFrames.Clear();
                    }
                    if (recalledAttachments.Count > 0 && (recalledAttachmentsAccessRev is not { } rRev || !IsScreenAccessStillValid(rRev)))
                        recalledAttachments.Clear();

                    continuationImages = SessionCaptureCoordinator.SelectContinuationScreenshots(
                        recalledAttachments,
                        explicitAttachments,
                        settledAttachment,
                        Math.Max(1, _options.MaxContinuationScreenshots));
                    if (continuationImages.Count > 0)
                    {
                        if (settledAttachment is not null && continuationImages.Contains(settledAttachment))
                            continuationImagesAccessRev = settledAttachmentAccessRev;
                        else if (explicitAttachments.Count > 0 && continuationImages.Any(c => explicitAttachments.Contains(c)))
                            continuationImagesAccessRev = explicitAttachmentsAccessRev;
                        else if (recalledAttachments.Count > 0 && continuationImages.Any(c => recalledAttachments.Contains(c)))
                            continuationImagesAccessRev = recalledAttachmentsAccessRev;
                    }
                }

                // PR #62 + PR #122: Base sleep-dedup snapshot strictly on the ACTUAL final selected screenshot
                // (`settledAttachment` or last `explicitAttachments`;
                // `null` when only recalled archive frames were attached or when the final frame is zoomed).
                bool lastSelectedIsLiveFrame =
                    continuationImages.Count > 0 &&
                    ((settledAttachment is not null && ReferenceEquals(continuationImages[^1], settledAttachment)) ||
                     (explicitAttachments.Count > 0 && ReferenceEquals(continuationImages[^1], explicitAttachments[^1])) ||
                     transitionRecheck is not null ||
                     capturedFreshForStep);
                SessionCaptureCoordinator.SleepScreenSnapshot? currentScreenSnapshot =
                    lastSelectedIsLiveFrame ? lastAttachedSleepSnapshot : null;

                bool canOmitUnchangedSleepScreenshot =
                    transitionRecheck is null &&
                    !requiresFreshObservation &&
                    !capturedFreshForStep &&
                    executedCommands.Count > 0 &&
                    executedCommands.All(static c => c.Action is SleepAction) &&
                    !anyFailed &&
                    !batchTruncated &&
                    !abortedOnBatchCap &&
                    recalledAttachments.Count == 0 &&
                    settledAttachment is null &&
                    sleepCapturedFrames.Count > 0 &&
                    sleepCapturedFrames.Count == explicitAttachments.Count &&
                    continuationImages.Count == sleepCapturedFrames.Count;

                bool omittedUnchangedSleepScreenshot = false;
                if (canOmitUnchangedSleepScreenshot && lastSentScreenSnapshot is { } prevSnap)
                {
                    bool allSleepFramesUnchanged = true;
                    double maxObservedMad = 0.0;
                    foreach (var sf in sleepCapturedFrames)
                    {
                        if (SessionCaptureCoordinator.SleepScreenSnapshot.TryCreate(sf) is { } snap &&
                            prevSnap.TryUnchangedMaxBlockMad(snap) is { } mad)
                        {
                            if (mad > maxObservedMad)
                                maxObservedMad = mad;
                        }
                        else
                        {
                            allSleepFramesUnchanged = false;
                            break;
                        }
                    }

                    if (allSleepFramesUnchanged)
                    {
                        continuationImages.Clear();
                        omittedUnchangedSleepScreenshot = true;
                        _telemetry.RecordEvent("continuation.sleep_screenshot_deduped", currentTurn.TurnId, new Dictionary<string, object?>
                        {
                            ["sleep_commands"] = executedCommands.Count,
                            ["max_block_mad"] = Math.Round(maxObservedMad, 2, MidpointRounding.AwayFromZero)
                        });
                    }
                    else
                    {
                        lastSentScreenSnapshot = currentScreenSnapshot;
                    }
                }
                else
                {
                    lastSentScreenSnapshot = currentScreenSnapshot;
                }

                bool hasScreenshot = continuationImages.Count > 0;
                bool recalledOnly = hasScreenshot &&
                                    recalledAttachments.Count > 0 &&
                                    explicitAttachments.Count == 0 &&
                                    settledAttachment is null;
                string? screenshotCaption = hasScreenshot ? continuationImages[^1].Caption : null;

                string? lastPointerHint = hasScreenshot && !recalledOnly && lastPointerAction is { } lp
                    ? SessionCaptureCoordinator.FormatLastPointerHint(
                        lp.ActionName,
                        lp.ScreenPixel,
                        lp.ImagePoint,
                        lastAttachedSourceFrame ?? activeFrame)
                    : null;

                nextUserText = _wire.FormatWireResults(
                    lineResults,
                    hasScreenshot: hasScreenshot,
                    screenshotCaption: screenshotCaption,
                    screenshotCount: continuationImages.Count,
                    recalledOnly: recalledOnly,
                    heldInputs: _desktop.HeldInputs,
                    lastPointerHint: lastPointerHint);
                if (omittedUnchangedSleepScreenshot)
                    nextUserText += "\n[Screen unchanged after sleep]";
                if (keyboardFocusLoss is { } lossHint)
                    nextUserText += $"\n[Focus recovery required] {lossHint.RecoveryHint}";
                if (transitionRecheck is { } recheckKind)
                {
                    checkedTransitions.Add(recheckKind);
                    _telemetry.RecordEvent("turn.unverified_transition_recheck", currentTurn.TurnId, new Dictionary<string, object?>
                    {
                        ["step"] = round,
                        ["round"] = round,
                        ["call_id"] = callId,
                        ["reason"] = recheckKind == TransitionRecheckKind.SearchLauncherUnresolved
                            ? "search_unresolved"
                            : "trailing_soft_sleep",
                        ["recheck_index"] = checkedTransitions.Count
                    });
                    nextUserText += "\n[Transition recheck] You emitted `done` before observing the result. Verify the user's original goal against this new screenshot. " +
                                    "If complete, reply with `say` + `done`. Otherwise continue only the remaining steps without `done`. " +
                                    "Never repeat a send or submission; ask if its outcome is unclear.";
                }
                else if (stopErrorSelfHeal)
                {
                    stopErrorSelfHealUsedInTurn = true;
                    int errorCount = lineResults.Count(static r => !r.Ok);
                    _telemetry.RecordEvent("turn.stop_error_self_heal", currentTurn.TurnId, new Dictionary<string, object?>
                    {
                        ["step"] = round,
                        ["round"] = round,
                        ["call_id"] = callId,
                        ["error_count"] = errorCount
                    });
                    nextUserText += "\n[Self-heal after command errors] One or more commands failed before `done`. " +
                                    "Review the error diagnostics and current screen above, fix any missing or rejected commands, " +
                                    "and finish with `done` once complete.";
                }
                else if (prematureCompletionSuppressed)
                {
                    nextUserText += "\n[Notice: premature say/task.finish/done from your previous action turn was suppressed. Inspect the attached fresh screenshot carefully to verify the actual screen state; if the goal is not yet achieved, emit the next action commands, and only once verified emit say + task.finish + done.]";
                }

                // PR #96: Record structured continuation.input lineage event ONLY when another continuation round will execute
                // (never emit a dangling continuation.input when step == maxSteps - 1 exits to budget_exhausted!).
                if (step + 1 < maxSteps)
                {
                    int nextRound = round + 1;
                    string nextCallId = TelemetryLogger.FormatCallId(currentTurn.TurnId, nextRound);
                    string contTrigger = transitionRecheck is not null
                        ? "transition_recheck"
                        : (stopErrorSelfHeal ? "stop_error_self_heal" : "continuation");
                    _telemetry.RecordEvent("continuation.input", currentTurn.TurnId, new Dictionary<string, object?>
                    {
                        ["round"] = nextRound,
                        ["call_id"] = nextCallId,
                        ["trigger"] = contTrigger,
                        ["screenshot_count"] = continuationImages.Count,
                        ["screenshot_deduped"] = omittedUnchangedSleepScreenshot,
                        ["recalled_only"] = recalledOnly,
                        ["picture_w"] = activeFrame?.ImageWidth ?? 0,
                        ["picture_h"] = activeFrame?.ImageHeight ?? 0
                    });
                }

                nextImages = continuationImages;
                nextImagesAccessRevision = continuationImages.Count > 0 ? continuationImagesAccessRev : null;
                nextLivePictureTime = lastSelectedIsLiveFrame && hasScreenshot && continuationImages[^1].Jpeg.Length != 0
                    ? lastAttachedSourceFrame?.CapturedAtMonotonic : null;
                isContinuation = true;
                if (rolledBackZeroActionBatch && pendingRolledBackRetry is { } rolledBatchReplay)
                {
                    // Merge blocked/failed diagnostics & any fresh observation frame onto the exact rolled-back step payload!
                    IReadOnlyList<FrameAttachment> mergedImages = continuationImages.Count > 0
                        ? continuationImages
                        : rolledBatchReplay.Request.Images;
                    long? mergedAccessRev = continuationImages.Count > 0
                        ? nextImagesAccessRevision
                        : rolledBatchReplay.ImagesAccessRevision;
                    double? mergedLivePicTime = continuationImages.Count > 0
                        ? nextLivePictureTime
                        : rolledBatchReplay.LivePictureTime;
                    pendingRolledBackRetry = rolledBatchReplay with
                    {
                        Request = rolledBatchReplay.Request with
                        {
                            UserText = $"{rolledBatchReplay.BaseUserText}\n\n{nextUserText}",
                            Images = mergedImages
                        },
                        ImagesAccessRevision = mergedAccessRev,
                        LivePictureTime = mergedLivePicTime
                    };
                }

                // PR #120 Round-2 P1: Before exiting the step loop into budget exhaustion, atomically check
                // under _turnControlGate whether any steering was accepted during settle/capture on the last step!
                if (step + 1 >= maxSteps)
                {
                    lock (_turnControlGate)
                    {
                        if ((currentTurn.YieldRequested || currentTurn.SteeringInbox.HasPending) && maxSteps < int.MaxValue)
                        {
                            steeringContinuationPending = true;
                            maxSteps++;
                        }
                        else
                        {
                            CloseTurnFollowUpWindowLocked(currentTurn);
                        }
                    }
                }
                }
                finally
                {
                    lock (_turnControlGate)
                    {
                        if (ReferenceEquals(currentTurn.StepCts, stepCts))
                            currentTurn.StepCts = null;
                    }
                }
            }

            // Budget exhaustion (51883f5 + PR #120 Round-1 P1 #6): refuse new steering once entering
            // summary-only budget closure so late voice submits as a clean new turn instead of dropping!
            lock (_turnControlGate)
                CloseTurnFollowUpWindowLocked(currentTurn);

            if (!IsCurrentTurn(currentTurn.Epoch, turnCt) || IsTurnHardRevoked(currentTurn))
                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

            _telemetry.RecordEvent("turn.budget_exhausted", currentTurn.TurnId, new Dictionary<string, object?>
            {
                ["max_steps"] = maxSteps,
                ["tool_calls"] = totalToolCalls
            });

            if (_desktop.HeldInputs.Count > 0)
                await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);

            UpdateSnapshot(s => s with
            {
                State = AgentSessionState.Thinking,
                StatusText = "Step budget reached; summarizing...",
                HeldInputs = _desktop.HeldInputs.ToArray()
            });

            string summaryInstructions = _wire.BuildSystemPrompt(
                BuildEnabledTools(summaryOnly: true),
                activeFrame?.ImageWidth ?? 0,
                activeFrame?.ImageHeight ?? 0,
                visibleOverlaysSummary: null,
                memorySnapshot: null,
                userCustomInstructions: null,
                includeVoiceAdmissionRules: false,
                replyActionOrder: _replyActionOrder);

            // Codex R2 P2 #3: If the final step rolled back zero-action, carry its merged prompt & still-authorized
            // images into the budget summary so the model never loses the rolled-back user goal/context!
            string summaryContextText = nextUserText;
            IReadOnlyList<FrameAttachment> summaryImages = nextImages;
            long? summaryImagesAccessRev = nextImagesAccessRevision;
            IReadOnlyList<(long Epoch, long LedgerRevision)> summaryDeliveredEpochs = [];
            if (pendingRolledBackRetry is { } budgetRollbackPayload)
            {
                pendingRolledBackRetry = null;
                summaryContextText = budgetRollbackPayload.Request.UserText;
                summaryDeliveredEpochs = budgetRollbackPayload.DeliveredHistoricalEpochs ?? [];
                if (budgetRollbackPayload.Request.Images.Count > 0 &&
                    AreOutboundImagesAuthorized(budgetRollbackPayload.Request.Images, budgetRollbackPayload.ImagesAccessRevision))
                {
                    summaryImages = budgetRollbackPayload.Request.Images;
                    summaryImagesAccessRev = budgetRollbackPayload.ImagesAccessRevision;
                }
                else
                {
                    summaryImages = Array.Empty<FrameAttachment>();
                    summaryImagesAccessRev = null;
                }
            }

            string summaryUserPrompt =
                $"{summaryContextText}\n\n[BUDGET_EXHAUSTED] Maximum step budget ({maxSteps}) reached. Do NOT emit any desktop, screen, overlay, memory, or recall tools. Summarize what was done and what remains using only `say` and `done`.";

            var summaryRequest = new ModelTurnRequest(
                Instructions: summaryInstructions,
                UserText: summaryUserPrompt,
                Images: summaryImages,
                IsContinuation: true);

            if (!AreOutboundImagesAuthorized(summaryRequest.Images, summaryImagesAccessRev))
            {
                const string permMsg = "屏幕访问已关闭，已暂停验证。";
                EmitSay(permMsg);
                return CompleteTurn(
                    currentTurn,
                    completed: false,
                    budgetExhausted: false,
                    finalSay: permMsg,
                    stepsExecuted: stepsExecuted,
                    totalToolCalls: totalToolCalls,
                    stopReason: "capture_permission_revoked",
                    totalCaptureMs: totalCaptureMs,
                    firstTtfbMs: firstTtfbMs,
                    totalToolExecMs: totalToolExecMs,
                    turnDoneMs: turnStopwatch.ElapsedMilliseconds);
            }

            IWireStreamParser summaryParser = _wire.CreateStreamParser();
            var summarySayLines = new List<string>();
            int summaryNonSayCommands = 0;
            ulong? summaryGen = _model.ReserveResponseGeneration();
            using var summaryCts = CancellationTokenSource.CreateLinkedTokenSource(turnCt);
            CancellationToken summaryCt = summaryCts.Token;
            lock (_turnControlGate)
            {
                if (!ReferenceEquals(_activeTurn, currentTurn) ||
                    !IsCurrentTurn(currentTurn.Epoch, turnCt) ||
                    currentTurn.HardRevoked ||
                    currentTurn.Permit.IsRevoked)
                {
                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                }
                _activeResponseGeneration = summaryGen;
                currentTurn.StepCts = summaryCts;
            }
            ModelTurnOutcome summaryOutcome;
            try
            {
                summaryOutcome = await _model.StreamTurnAsync(
                    summaryRequest,
                    delta =>
                    {
                        if (!IsCurrentTurn(currentTurn.Epoch, summaryCt) || IsTurnHardRevoked(currentTurn))
                            return;

                        foreach (WireCommand cmd in summaryParser.Feed(delta))
                        {
                            if (cmd.Action is SayAction say)
                                summarySayLines.Add(say.Text);
                            else
                                summaryNonSayCommands++;
                        }
                    },
                    summaryGen,
                    summaryCt).ConfigureAwait(false);
            }
            finally
            {
                lock (_turnControlGate)
                {
                    if (ReferenceEquals(currentTurn.StepCts, summaryCts))
                        currentTurn.StepCts = null;
                }
            }

            if (!IsCurrentTurn(currentTurn.Epoch, turnCt) || IsTurnHardRevoked(currentTurn))
                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

            if (summaryOutcome.IsHardSafetyOrZeroUsageStop)
            {
                _ = summaryParser.DiscardIncompleteTrailingBuffer();
                ResponseOutcomeKind summaryHardKind = summaryOutcome.TerminalMetadata?.Outcome ?? ResponseOutcomeKind.Filtered;
                string summaryHardNotice = ResponseSafetyHelper.LocalizedNonCompletedNotice(summaryHardKind);
                string summaryHardStopReason = summaryOutcome.TerminalMetadata?.TelemetryStatus ?? summaryOutcome.Status;
                if (IsCurrentTurn(currentTurn.Epoch, turnCt))
                    EmitSay(summaryHardNotice);
                return CompleteTurn(
                    currentTurn,
                    completed: false,
                    budgetExhausted: true,
                    finalSay: summaryHardNotice,
                    stepsExecuted: stepsExecuted,
                    totalToolCalls: totalToolCalls,
                    stopReason: summaryHardStopReason,
                    totalCaptureMs: totalCaptureMs,
                    firstTtfbMs: firstTtfbMs,
                    totalToolExecMs: totalToolExecMs,
                    turnDoneMs: turnStopwatch.ElapsedMilliseconds,
                    hadHardRefusal: true);
            }

            if (summaryOutcome.CompletedCleanly)
            {
                if (summaryDeliveredEpochs.Count > 0 && (!summaryGen.HasValue || summaryOutcome.ResponseGeneration == summaryGen))
                    _lateReceiptRouter.ClearDeliveredEpochs(summaryDeliveredEpochs, LateReceiptTarget.ActiveEffectLedger);
                foreach (WireCommand cmd in summaryParser.Finish())
                {
                    if (cmd.Action is SayAction say)
                        summarySayLines.Add(say.Text);
                    else
                        summaryNonSayCommands++;
                }
            }
            else
            {
                // Codex R1 P2 #2: Roll back non-hard zero-action incomplete summary and never leak cached partial say on Failed/Cancelled/Incomplete!
                _ = summaryParser.DiscardIncompleteTrailingBuffer();
                if (summaryOutcome.IsIncomplete)
                    _ = _model.RollbackUncommittedZeroActionGeneration(summaryOutcome.ResponseGeneration ?? summaryGen);
                summarySayLines.Clear();
            }

            string budgetSummary = summaryOutcome.CompletedCleanly && summarySayLines.Count > 0
                ? string.Join("\n", summarySayLines)
                : (summaryOutcome.CompletedCleanly && summaryNonSayCommands == 0 && !string.IsNullOrWhiteSpace(summaryOutcome.FullText) && !LooksLikeToolOnlyOutput(summaryOutcome.FullText)
                    ? summaryOutcome.FullText.Trim()
                    : (summaryOutcome.IsIncomplete
                        ? ResponseSafetyHelper.IncompleteResponseNoticeZh
                        : $"Reached the maximum step budget ({maxSteps} steps) for this turn. Stopped safely without executing further actions."));

            if (IsCurrentTurn(currentTurn.Epoch, turnCt))
                EmitSay(budgetSummary);

            return CompleteTurn(
                currentTurn,
                completed: false,
                budgetExhausted: true,
                finalSay: budgetSummary,
                stepsExecuted: stepsExecuted,
                totalToolCalls: totalToolCalls,
                stopReason: "budget_exhausted",
                totalCaptureMs: totalCaptureMs,
                firstTtfbMs: firstTtfbMs,
                totalToolExecMs: totalToolExecMs,
                turnDoneMs: turnStopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (
            currentTurn.Cts.IsCancellationRequested ||
            currentTurn.Epoch != TurnEpoch ||
            IsTurnHardRevoked(currentTurn))
        {
            ResetStreamingPreviewState();
            _overlayProjector.CancelAllStreamingInkTextsSafe();
            _transcriptFeedback.Clear();
            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            ResetStreamingPreviewState();
            _overlayProjector.CancelAllStreamingInkTextsSafe();
            _transcriptFeedback.Clear();
            ResetTurnLatencyMilestones();
            RecordActiveTurnTrajectoryIfNonEmpty(interrupted: true);
            currentTurn.Permit.Revoke();
            lock (_turnControlGate)
            {
                _unactedVoiceBuffer.Clear();
                _focusDriftedDuringVoiceHold = false;
                _activeResponseGeneration = _model.ReserveResponseGeneration();
                AdvanceTurnEpoch();
            }
            _telemetry.RecordEvent("turn.error", currentTurn.TurnId, new Dictionary<string, object?>
            {
                ["error"] = ex.Message,
                ["step"] = stepsExecuted,
                ["turn_done_ms"] = turnStopwatch.ElapsedMilliseconds
            });

            if (currentTurn.Epoch == TurnEpoch || !_disposed)
            {
                UpdateSnapshot(s => s with
                {
                    State = AgentSessionState.Error,
                    StatusText = $"Error: {ex.Message}",
                    HeldInputs = _desktop.HeldInputs.ToArray()
                });
            }

            var errReport = new AgentTurnReport(
                TurnId: currentTurn.TurnId,
                Completed: false,
                Interrupted: false,
                BudgetExhausted: false,
                FinalSay: string.Empty,
                StepsExecuted: stepsExecuted,
                ToolCallsExecuted: totalToolCalls,
                StopReason: $"error:{ex.Message}",
                EffectiveUserInput: currentTurn.EffectiveUserInput,
                EffectiveUtteranceId: currentTurn.EffectiveUtteranceId);
            RaiseVoiceTurnCompletedOnce(currentTurn, errReport);
            return errReport;
        }
        finally
        {
            lock (_turnControlGate)
                CloseTurnFollowUpWindowLocked(currentTurn);
            currentTurn.Permit.Revoke();
            if (inputChanged is not null && currentTurn.PhysicalInput is { } input)
                input.Changed -= inputChanged;
            await currentTurn.PhysicalRelease.ConfigureAwait(false);
            // PR #91: Guaranteed pointer session dismissal, WH_MOUSE_LL teardown, and conditional OS cursor restoration
            // (ONLY on clean non-takeover completion; NEVER snaps back when user moved the mouse!).
            if (physicalMouseMonitorStarted || inputObservationStarted == true)
            {
                try { _desktop.StopPhysicalMouseMonitor(); } catch { }
            }
            if (cursorSession is not null && pointerTurnStarted)
            {
                CursorDismissReason dismissReason =
                    cursorSession.TakeoverTracker.IsTakenOver ? CursorDismissReason.PhysicalTakeover :
                    turnCompletedCleanly ? CursorDismissReason.TurnCompleted :
                    currentTurn.Cts.IsCancellationRequested ? CursorDismissReason.Cancelled :
                    CursorDismissReason.Interrupted;

                long newDismissEpoch = cursorSession.Dismiss(
                    dismissReason,
                    out DesktopPixel? pixelToRestore,
                    verifyCurrentCursorPixel: () => _desktop.TryGetLiveCursorPixel(out var px) ? px : null);
                _overlay.DismissCursorsForEpoch(newDismissEpoch);

                if (pixelToRestore is { } restorePx)
                {
                    try { _desktop.RestoreUserCursorPixel(restorePx); } catch { }
                }
            }

            try
            {
                // Out-of-queue held-input safety (cb87e0a) + active ink tool cleanup (PR #66 + PR #108):
                // ONLY seal/finish visual actions when this turn is still the active epoch so an exiting old turn
                // can NEVER cancel or clobber a newer epoch's open ink gesture!
                bool stillCurrentTurn;
                lock (_turnControlGate)
                {
                    stillCurrentTurn = ReferenceEquals(_activeTurn, currentTurn);
                    if (stillCurrentTurn)
                        _activeTurn = null;
                }
                if (stillCurrentTurn)
                    FinishTurnVisualActions(currentTurn, interrupted: true);

                if (lockAcquired)
                {
                    if (_desktop.HeldInputs.Count > 0)
                    {
                        await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);
                        string[] remainingHeld = _desktop.HeldInputs.ToArray();
                        try
                        {
                            UpdateSnapshotIf(
                                () => currentTurn.Epoch == TurnEpoch,
                                s => s with { HeldInputs = remainingHeld });
                        }
                        catch
                        {
                            // Best-effort HUD refresh in finally; never block cursor cleanup or turn lock release.
                        }
                    }
                    await SafeHideAgentCursorAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                currentTurn.Cts.Dispose();
                if (lockAcquired)
                    _turnExecutionLock.Release();
            }
        }
    }

    public sealed class EmergencyInterruptToken
    {
        internal EmergencyInterruptToken(
            bool hadActiveWork,
            long revokedEpoch,
            object? detachedTurn,
            Guid? promotedToCancel,
            ulong? cancelBarrierGeneration)
        {
            HadActiveWork = hadActiveWork;
            RevokedEpoch = revokedEpoch;
            DetachedTurn = detachedTurn;
            PromotedToCancel = promotedToCancel;
            CancelBarrierGeneration = cancelBarrierGeneration;
        }

        public bool HadActiveWork { get; }
        public long RevokedEpoch { get; }
        internal object? DetachedTurn { get; }
        internal Guid? PromotedToCancel { get; }
        internal ulong? CancelBarrierGeneration { get; }
    }

    /// <summary>
    /// Synchronously freezes busy state, detaches any active turn, records interrupted external actions and memory
    /// trajectory, revokes its ExecutionPermit, cancels its CTS, cancels in-flight speculative promotion, and advances
    /// TurnEpoch WITHOUT touching any UI Dispatcher (zero AB-BA deadlock, zero lost action summaries; PR #129 R3 P1 #5).
    /// </summary>
    public EmergencyInterruptToken BeginEmergencyInterruptSynchronously(string reason = "user_emergency_stop")
    {
        ClearAllPartialBrakes(markResolved: true);
        IReadOnlyList<string> retiredVoiceUids = _voiceCoordinator.RetireAllWorkAndReset(clearCompletedAnchor: false, clearAmbient: false);
        MarkUtterancesResolved(retiredVoiceUids);

        TurnRunState? active;
        List<TaskCompletionSource<bool>>? permitWaiters = null;
        CancellationTokenSource? stepCtsToCancel = null;
        ulong? cancelBarrierGeneration;
        bool hadActive;
        long newEpoch;

        lock (_turnControlGate)
        {
            hadActive = _activeTurn is not null || retiredVoiceUids.Count > 0;
            _unactedVoiceBuffer.Clear();

            active = _activeTurn;
            if (active is not null)
            {
                active.HardRevoked = true;
                active.AcceptingSteering = false;
                active.InterruptReason ??= reason;
                permitWaiters = active.Permit.RevokeDetachingWaiters();
                stepCtsToCancel = active.StepCts;
                _ = HandleInterruptedExternalActionsIfNeeded(active);
                _lateReceiptRouter.MigrateTargets(LateReceiptTarget.ActiveEffectLedger, LateReceiptTarget.RetainedPostStopLedger);
                _lateReceiptRouter.RegisterEpoch(active.Epoch, LateReceiptTarget.RetainedPostStopLedger, active.EffectLedger);
                RecordActiveTurnTrajectoryIfNonEmpty(interrupted: true);
                _activeTurn = null;
            }

            _focusDriftedDuringVoiceHold = false;
            cancelBarrierGeneration = _model.ReserveResponseGeneration();
            _activeResponseGeneration = cancelBarrierGeneration;
            newEpoch = AdvanceTurnEpoch();
        }

        ExecutionPermit.ResumeWaiters(permitWaiters);
        ReleaseVoiceHolds(discard: true);
        TryCancel(stepCtsToCancel);
        if (active is not null)
            TryCancel(active.Cts);

        return new EmergencyInterruptToken(hadActive, newEpoch, active, null, cancelBarrierGeneration);
    }

    public async Task CompleteEmergencyInterruptAsync(EmergencyInterruptToken token, string reason = "user_emergency_stop")
    {
        ArgumentNullException.ThrowIfNull(token);
        var active = token.DetachedTurn as TurnRunState;

        if (TurnEpoch == token.RevokedEpoch)
        {
            CancelSpeechStoppedWatchdog();
            ResetStreamingPreviewState();
            _overlayProjector.CancelAllStreamingInkTextsSafe();
            ResetTurnLatencyMilestones();
            ClearPendingVoiceTranscriptionHud(cancelAwaitingFinal: !token.HadActiveWork);
        }

        // PR #129 R4 P1 #5: Only cancel active ink tools / finish visual actions when TurnEpoch still equals
        // token.RevokedEpoch (or for the detached turn itself without cancelling a brand-new replacement turn's ink tools!).
        if (TurnEpoch == token.RevokedEpoch)
            FinishTurnVisualActions(active, interrupted: true);
        else if (active is not null)
        {
            lock (_visualProgressGate)
                active.VisualActionsFinished = true;
        }

        if (token.PromotedToCancel is { } promId)
            await _model.CancelPromotedSpeculativeResponseAsync(promId).ConfigureAwait(false);
        else
            _model.CancelInFlightTurn(token.CancelBarrierGeneration);

        if (TurnEpoch == token.RevokedEpoch)
        {
            if (_desktop.HeldInputs.Count > 0)
                await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);

            await SafeHideAgentCursorAsync().ConfigureAwait(false);

            // PR #129 R6 P1 #1/#6: Verify TurnEpoch lock-free (NEVER acquiring _turnControlGate inside _snapshotGate!)
            // and stamp monotonic SnapshotSequence inside _snapshotGate so out-of-order HUD delivery is rejected!
            AgentHudSnapshot? interruptedSnapshot = null;
            lock (_snapshotGate)
            {
                if (TurnEpoch == token.RevokedEpoch)
                {
                    _snapshot = _snapshot with
                    {
                        State = AgentSessionState.Interrupted,
                        StatusText = $"Interrupted ({reason})",
                        HeldInputs = _desktop.HeldInputs.ToArray(),
                        SnapshotSequence = Interlocked.Increment(ref _snapshotSequence)
                    };
                    interruptedSnapshot = _snapshot;
                }
            }

            if (interruptedSnapshot is not null)
            {
                _telemetry.RecordEvent("turn.interrupted", active?.TurnId ?? interruptedSnapshot.TurnId, new Dictionary<string, object?>
                {
                    ["reason"] = reason
                });
                SnapshotChanged?.Invoke(interruptedSnapshot);
            }
        }
    }

    public Task InterruptScopedAsync(string reason, long expectedTurnEpoch) =>
        InterruptInternalAsync(reason, discardSpeechHolds: true, expectedTurnEpoch: expectedTurnEpoch);

    public Task InterruptAsync(string reason = "user_stop") =>
        InterruptInternalAsync(reason, discardSpeechHolds: true);

    internal async Task InterruptInternalAsync(
        string reason,
        bool discardSpeechHolds,
        long? expectedTurnEpoch = null,
        bool preserveAnonymousPartialBrake = false)
    {
        TurnRunState? active;
        bool wasActive;
        List<TaskCompletionSource<bool>>? permitWaiters;
        TaskCompletionSource<bool>? holdWaiter;
        CancellationTokenSource? stepCtsToCancel;

        if (discardSpeechHolds)
        {
            ClearAllPartialBrakes(markResolved: true);
        }
        else if (!preserveAnonymousPartialBrake)
        {
            lock (_voiceStateGate)
                _hasAnonymousPartialBrake = false;
        }

        ulong? cancelBarrierGeneration;
        lock (_turnControlGate)
        {
            // PR #120 Round-1 P1 #4: Scoped async interrupts (partial brake / fail-closed hold) MUST NOT
            // tear down a newer replacement turn epoch!
            if (expectedTurnEpoch is { } expected && TurnEpoch != expected)
                return;

            _unactedVoiceBuffer.Clear();
            active = _activeTurn;
            wasActive = active is not null;
            if (active is not null)
            {
                active.HardRevoked = true;
                active.AcceptingSteering = false;
            }
            permitWaiters = active?.Permit.RevokeDetachingWaiters();
            holdWaiter = DetachContinuationHoldWaiterLocked(active, clearFollowUpUids: true);
            stepCtsToCancel = active?.StepCts;
            _ = HandleInterruptedExternalActionsIfNeeded(active);
            if (active is not null)
            {
                _lateReceiptRouter.MigrateTargets(LateReceiptTarget.ActiveEffectLedger, LateReceiptTarget.RetainedPostStopLedger);
                _lateReceiptRouter.RegisterEpoch(active.Epoch, LateReceiptTarget.RetainedPostStopLedger, active.EffectLedger);
                RecordActiveTurnTrajectoryIfNonEmpty(interrupted: true);
                active.InterruptReason ??= reason;
                _activeTurn = null;
            }
            _focusDriftedDuringVoiceHold = false;
            cancelBarrierGeneration = _model.ReserveResponseGeneration();
            _activeResponseGeneration = cancelBarrierGeneration;
            AdvanceTurnEpoch();
        }

        ExecutionPermit.ResumeWaiters(permitWaiters);
        holdWaiter?.TrySetResult(true);
        // PR #120: Keep surviving younger voiceHolds and their timers intact when discardSpeechHolds == false!
        if (discardSpeechHolds)
        {
            ReleaseVoiceHolds(discard: true);
            IReadOnlyList<string> retiredOnInterrupt = _voiceCoordinator.RetireAllWorkAndReset(clearCompletedAnchor: false, clearAmbient: false);
            MarkUtterancesResolved(retiredOnInterrupt);
        }

        CancelSpeechStoppedWatchdog();
        TryCancel(stepCtsToCancel);
        if (active is not null)
            TryCancel(active.Cts);
        ResetStreamingPreviewState();
        _overlayProjector.CancelAllStreamingInkTextsSafe();
        FinishTurnVisualActions(active, interrupted: true);
        ResetTurnLatencyMilestones();
        ClearPendingVoiceTranscriptionHud(cancelAwaitingFinal: discardSpeechHolds && !wasActive);

        _model.CancelInFlightTurn(cancelBarrierGeneration);

        if (_desktop.HeldInputs.Count > 0)
            await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);

        await SafeHideAgentCursorAsync().ConfigureAwait(false);

        _telemetry.RecordEvent("turn.interrupted", active?.TurnId ?? Snapshot.TurnId, new Dictionary<string, object?>
        {
            ["reason"] = reason
        });

        UpdateSnapshot(s => s with
        {
            State = AgentSessionState.Interrupted,
            StatusText = $"Interrupted ({reason})",
            HeldInputs = _desktop.HeldInputs.ToArray()
        });
    }

    /// <summary>
    /// Aborts any active turn immediately upon unrecoverable transport/response failure (PR #47 + #50 + #53):
    /// records interrupted trajectory, bumps turnEpoch, cancels active turn CTS + model request,
    /// cleans up streaming ink previews &amp; pending speculation, releases held inputs, and updates snapshot to Error.
    /// </summary>
    public async Task FailActiveTurnAsync(string message)
    {
        TurnRunState? active;
        bool wasActive;
        ulong? cancelBarrierGeneration;
        List<TaskCompletionSource<bool>>? permitWaiters;
        lock (_turnControlGate)
        {
            _unactedVoiceBuffer.Clear();
            active = _activeTurn;
            wasActive = active is not null;
            if (active is not null)
            {
                active.HardRevoked = true;
                active.AcceptingSteering = false;
            }
            permitWaiters = active?.Permit.RevokeDetachingWaiters();
            if (active is not null)
            {
                RecordActiveTurnTrajectoryIfNonEmpty(interrupted: true);
                active.InterruptReason ??= $"failed:{message}";
                _activeTurn = null;
            }
            cancelBarrierGeneration = _model.ReserveResponseGeneration();
            _activeResponseGeneration = cancelBarrierGeneration;
            AdvanceTurnEpoch();
        }
        ExecutionPermit.ResumeWaiters(permitWaiters);

        if (!wasActive)
        {
            IReadOnlyList<string> failedUids = _voiceCoordinator.RetireAllWorkAndReset(clearCompletedAnchor: false, clearAmbient: false);
            MarkUtterancesResolved(failedUids);
        }
        if (active is not null)
            TryCancel(active.Cts);
        ResetStreamingPreviewState();
        _overlayProjector.CancelAllStreamingInkTextsSafe();
        FinishTurnVisualActions(active, interrupted: true);
        ResetTurnLatencyMilestones();
        lock (_voiceStateGate)
        {
            if (!wasActive && _pendingAnonymousCancelledFinalCount > 0 && !_voiceUtteranceActive && !_awaitingVoiceUtteranceFinal)
                _pendingAnonymousCancelledFinalCount--;
        }
        ClearPendingVoiceTranscriptionHud(cancelAwaitingFinal: false);
        lock (_voiceStateGate)
        {
            _awaitingVoiceUtteranceFinal = false;
            _voiceUtteranceActive = false;
            _activeUtteranceId = null;
        }

        _model.CancelInFlightTurn(cancelBarrierGeneration);

        if (_desktop.HeldInputs.Count > 0)
            await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);

        await SafeHideAgentCursorAsync().ConfigureAwait(false);

        _telemetry.RecordEvent("turn.error", active?.TurnId ?? Snapshot.TurnId, new Dictionary<string, object?>
        {
            ["error"] = message
        });

        UpdateSnapshot(s => s with
        {
            State = AgentSessionState.Error,
            StatusText = $"Error: {message}",
            HeldInputs = _desktop.HeldInputs.ToArray()
        });
    }

    public void ResetSession(bool rotateCacheKey = false)
    {
        TurnRunState? active;
        TaskCompletionSource<bool>? resetHoldWaiter;
        lock (_turnControlGate)
        {
            _unactedVoiceBuffer.Clear();
            _activeTurnInputSource = null;
            _activeResponseGeneration = _model.ReserveResponseGeneration();
            AdvanceTurnEpoch();
            active = _activeTurn;
            resetHoldWaiter = DetachContinuationHoldWaiterLocked(active, clearFollowUpUids: true);
            if (active is not null)
            {
                active.HardRevoked = true;
                active.AcceptingSteering = false;
                active.InterruptReason ??= "session_reset";
                _activeTurn = null;
            }
        }
        resetHoldWaiter?.TrySetResult(true);

        _voiceCoordinator.Reset(clearCompletedAnchor: true);
        ResetStreamingPreviewState();
        _overlayProjector.CancelAllStreamingInkTextsSafe();
        _overlayProjector.ClearDesktopInkTextsSafe();
        _overlayProjector.CancelActiveInkToolsSafe();
        ClearVisualProgressState();
        ResetTurnLatencyMilestones();
        ResetCancelledUtteranceTracking();
        ResetVoiceAdmissionState(resetSessionClusters: true);
        lock (_voiceStateGate)
        {
            _awaitingVoiceUtteranceFinal = false;
            _voiceUtteranceActive = false;
            _transcriptBuffer = string.Empty;
        }
        _transcriptFeedback.Clear();

        if (active is not null)
        {
            active.Permit.Revoke();
            TryCancel(active.Cts);
        }
        ClearAllPartialBrakes(markResolved: false);
        ReleaseVoiceHolds(discard: true);

        lock (_turnControlGate)
        {
            _lastInterruptedActionSummary = null;
            _lateReceiptRouter.Clear();
            _holdFocusBaseline = null;
            _focusDriftedDuringVoiceHold = false;
        }
        lock (_memoryGate)
        {
            _pendingMemoryUpdateNotices.Clear();
            if (_memory is VFSMemoryStore vfs)
            {
                string refreshed = vfs.ReadLongTermMemorySnapshotSync();
                _frozenMemorySnapshot = string.IsNullOrWhiteSpace(refreshed) ? null : refreshed.Trim();
            }
        }
        ClearActiveTurnTrajectoryWithoutRecording();
        CancelMemoryConsolidation(clearBufferedTrajectories: true);

        _lastSyncedPictureWidth = 0;
        _lastSyncedPictureHeight = 0;
        _lastSyncedPointsPerPixel = null;
        _lastSyncedCursorSpeedPreset = null;

        _captureCoordinator.Reset();

        if (_desktop.HeldInputs.Count > 0)
            _ = SafeReleaseAllHeldInputsAsync();

        _ = SafeHideAgentCursorAsync();
        _overlayProjector.ResetInkBackground();
        _tasks.Clear();
        _model.ResetConversation(rotateCacheKey);

        _telemetry.RecordEvent("session.reset", Snapshot.TurnId);

        UpdateSnapshot(s => s with
        {
            State = AgentSessionState.Idle,
            StatusText = "Ready",
            LiveSayText = string.Empty,
            LiveTranscript = string.Empty,
            StepCount = 0,
            VoiceActive = false,
            HeldInputs = _desktop.HeldInputs.ToArray()
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _lateReceiptRouter.Clear();
        _routerRecentAmbientBuffer.Clear();
        _model.RateLimitRetryScheduled -= OnModelRateLimitRetryScheduled;
        _cloudDecision?.Dispose();
        ResetVoiceAdmissionState(resetSessionClusters: true);
        if (_ownsSpeakerTap)
            _speakerAudioTap.Dispose();
        if (_ownsDualRailClient)
            _dualRailClient.Dispose();
        _overlay.PersistentVisualMutated -= OnOverlayPersistentVisualMutated;
        // PR #45: shutdown / dispose must NOT spawn background consolidation.
        CancelMemoryConsolidation(clearBufferedTrajectories: false);
        TurnRunState? active;
        TaskCompletionSource<bool>? disposeHoldWaiter;
        lock (_turnControlGate)
        {
            _unactedVoiceBuffer.Clear();
            AdvanceTurnEpoch();
            active = _activeTurn;
            disposeHoldWaiter = DetachContinuationHoldWaiterLocked(active, clearFollowUpUids: true);
            if (active is not null)
            {
                active.InterruptReason ??= "disposed";
                _activeTurn = null;
            }
        }
        disposeHoldWaiter?.TrySetResult(true);
        CancellationTokenSource? screenCtsToDispose;
        lock (_snapshotGate)
        {
            screenCtsToDispose = _screenAccessCts;
            _screenAccessCts = new CancellationTokenSource();
        }
        TryCancel(screenCtsToDispose);

        if (active is not null)
        {
            active.Permit.Revoke();
            TryCancel(active.Cts);
        }
        ClearAllPartialBrakes(markResolved: false);
        ReleaseVoiceHolds(discard: true);
        CancelSpeechStoppedWatchdog();
        _voiceCoordinator.Dispose();
        _overlayProjector.StreamingInkTextDismissed -= HandleStreamingInkTextDismissed;
        _overlayProjector.CancelAllStreamingInkTextsSafe();
        _overlayProjector.ClearDesktopInkTextsSafe();
        _model.CancelPrewarmTasks();
        _model.CancelInFlightTurn();

        ClearPrefetchedFrame();
    }

    private ToolExecutionResult ExecuteTaskCommand(Func<string> action, string tool)
    {
        try
        {
            string taskId = action();
            return ToolExecutionResult.Success(JsonSerializer.Serialize(new
            {
                ok = true,
                tool,
                task_id = taskId,
                active_task = _tasks.FormatSummaryLine()
            }));
        }
        catch (AssistantException ex)
        {
            return ToolExecutionResult.Failure("task.invalid_id", ex.Message);
        }
    }

    private AgentTurnReport CompleteTurn(
        TurnRunState turn,
        bool completed,
        bool budgetExhausted,
        string finalSay,
        int stepsExecuted,
        int totalToolCalls,
        string stopReason,
        long totalCaptureMs,
        long firstTtfbMs,
        long totalToolExecMs,
        long turnDoneMs,
        bool hadHardRefusal = false)
    {
        // PR #120 Round-2 P0 #1 + Round-3 P1 + PR #179: Revoke ONLY `turn`'s own permit, verify turn ownership,
        // preserve newer active voice speech on non-completed ends (matching live utterance ID != turn's UID),
        // and acquire strictly in canonical lock order `_voiceStateGate -> _turnControlGate -> _memoryGate`!
        List<TaskCompletionSource<bool>>? completedPermitWaiters;
        TaskCompletionSource<bool>? completedHoldWaiter;
        bool stillOwner;
        bool preserveNewerActiveVoice = false;
        bool voiceSessionLive;
        bool voiceMutedLive;
        lock (_voiceStateGate)
        {
            voiceSessionLive = _voiceSessionActive;
            voiceMutedLive = _voiceMuted;
            lock (_turnControlGate)
            {
                if (!completed && _voiceSessionActive)
                {
                    bool newerIdleVoice = (_voiceUtteranceActive || _awaitingVoiceUtteranceFinal) &&
                        (string.IsNullOrEmpty(turn.EffectiveUtteranceId) ||
                         string.IsNullOrEmpty(_activeVoiceTelemetryUtteranceId ?? _activeUtteranceId) ||
                         !string.Equals(_activeVoiceTelemetryUtteranceId ?? _activeUtteranceId, turn.EffectiveUtteranceId, StringComparison.Ordinal));
                    bool newerBusyVoice = _pendingBargeIns.Keys.Any(k =>
                        string.IsNullOrEmpty(turn.EffectiveUtteranceId) ||
                        !string.Equals(k, turn.EffectiveUtteranceId, StringComparison.Ordinal));
                    preserveNewerActiveVoice = newerIdleVoice || newerBusyVoice;
                }
                CloseTurnFollowUpWindowLocked(turn);
                completedPermitWaiters = turn.Permit.RevokeDetachingWaiters();
                completedHoldWaiter = DetachContinuationHoldWaiterLocked(turn, clearFollowUpUids: !preserveNewerActiveVoice);
                stillOwner = ReferenceEquals(_activeTurn, turn);
                if (stillOwner)
                {
                    RecordActiveTurnTrajectoryIfNonEmpty(interrupted: false);
                    if (!preserveNewerActiveVoice)
                        _unactedVoiceBuffer.Clear();
                    _focusDriftedDuringVoiceHold = false;
                    _activeTurn = null;
                }
            }
        }
        ExecutionPermit.ResumeWaiters(completedPermitWaiters);
        completedHoldWaiter?.TrySetResult(true);
        if (stillOwner)
        {
            bool hasVisualProgress;
            lock (_visualProgressGate)
                hasVisualProgress = turn.VisualProgress.Count > 0;
            bool executedExternalOrVisual =
                turn.EffectLedger.ConfirmedCount > 0 ||
                turn.EffectLedger.HasExternalSideEffect ||
                hasVisualProgress;
            bool isHardRefusal = hadHardRefusal || stopReason is "filtered" or "refused" or "content_filter" or "refusal" or "hard_safety_stop" or "empty_output_stop";
            _voiceCoordinator.NotifyActiveTurnCompleted(executedExternalOrVisual, isHardRefusal, completedTurnEpoch: turn.Epoch);

            ResetStreamingPreviewState();
            _overlayProjector.CancelAllStreamingInkTextsSafe();
            FinishTurnVisualActions(turn, interrupted: !completed);
            ResetTurnLatencyMilestones();
            if (!preserveNewerActiveVoice)
                _transcriptFeedback.Clear();
            _ = _model.CompactAfterCompletedTurnAsync();
            _ = ScheduleMemoryConsolidationIfNeeded(isSessionEnding: false);
        }

        _telemetry.RecordEvent("turn.done", turn.TurnId, new Dictionary<string, object?>
        {
            ["completed"] = completed,
            ["interrupted"] = false,
            ["budget_exhausted"] = budgetExhausted,
            ["steps"] = stepsExecuted,
            ["tool_calls"] = totalToolCalls,
            ["final_say"] = finalSay,
            ["stop_reason"] = stopReason,
            ["capture_ms"] = totalCaptureMs,
            ["ttfb_ms"] = firstTtfbMs >= 0 ? firstTtfbMs : 0,
            ["tool_exec_ms"] = totalToolExecMs,
            ["turn_done_ms"] = turnDoneMs
        });

        if (turn.Epoch == TurnEpoch)
        {
            bool heldReleaseFailed = string.Equals(stopReason, "held_input_release_failed", StringComparison.Ordinal);
            string[] liveHeld = _desktop.HeldInputs.ToArray();
            bool keepListening = preserveNewerActiveVoice && voiceSessionLive;
            UpdateSnapshotIf(
                () => turn.Epoch == TurnEpoch,
                s => s with
                {
                    State = heldReleaseFailed
                        ? AgentSessionState.Error
                        : (keepListening ? AgentSessionState.Listening : AgentSessionState.Idle),
                    StatusText = heldReleaseFailed
                        ? "Error: Failed to release held input"
                        : keepListening
                            ? (voiceMutedLive ? "已静音" : "正在聆听…")
                            : (budgetExhausted ? "Step budget reached" : "Ready"),
                    LiveSayText = finalSay,
                    StepCount = stepsExecuted,
                    VoiceActive = keepListening,
                    HeldInputs = liveHeld
                });
        }

        var completedReport = new AgentTurnReport(
            TurnId: turn.TurnId,
            Completed: completed,
            Interrupted: false,
            BudgetExhausted: budgetExhausted,
            FinalSay: finalSay,
            StepsExecuted: stepsExecuted,
            ToolCallsExecuted: totalToolCalls,
            StopReason: stopReason,
            EffectiveUserInput: turn.EffectiveUserInput,
            EffectiveUtteranceId: turn.EffectiveUtteranceId);
        RaiseVoiceTurnCompletedOnce(turn, completedReport);
        return completedReport;
    }

    private AgentTurnReport BuildInterruptedReport(
        TurnRunState turn,
        int stepsExecuted,
        int totalToolCalls,
        long turnDoneMs)
    {
        string reason = turn.InterruptReason ?? "cancelled";

        CancellationTokenSource? expiredGateHoldTimer = null;
        lock (_turnControlGate)
        {
            // A hook, steering window expiry under PreflightSteeringBrakeUid, or caller can interrupt directly
            // without going through InterruptAsync: always retain executed EffectLedger and detach any gated hold!
            if (ReferenceEquals(_activeTurn, turn) && turn.Epoch == TurnEpoch)
            {
                HandleInterruptedExternalActionsIfNeeded(turn);
                _lateReceiptRouter.MigrateTargets(LateReceiptTarget.ActiveEffectLedger, LateReceiptTarget.RetainedPostStopLedger);
                _lateReceiptRouter.RegisterEpoch(turn.Epoch, LateReceiptTarget.RetainedPostStopLedger, turn.EffectLedger);
                if (turn.PreflightSteeringBrakeUid is { } gateUid)
                {
                    turn.PreflightSteeringBrakeUid = null;
                    RemovePendingBargeInLocked(gateUid, out expiredGateHoldTimer);
                }
            }
        }
        TryCancel(expiredGateHoldTimer);

        _telemetry.RecordEvent("turn.done", turn.TurnId, new Dictionary<string, object?>
        {
            ["completed"] = false,
            ["interrupted"] = true,
            ["budget_exhausted"] = false,
            ["steps"] = stepsExecuted,
            ["tool_calls"] = totalToolCalls,
            ["stop_reason"] = reason,
            ["turn_done_ms"] = turnDoneMs
        });

        if (turn.Epoch == TurnEpoch)
        {
            UpdateSnapshot(s => s with
            {
                State = AgentSessionState.Interrupted,
                StatusText = $"Interrupted ({reason})",
                VoiceActive = false,
                HeldInputs = _desktop.HeldInputs.ToArray()
            });
        }

        return new AgentTurnReport(
            TurnId: turn.TurnId,
            Completed: false,
            Interrupted: true,
            BudgetExhausted: false,
            FinalSay: string.Empty,
            StepsExecuted: stepsExecuted,
            ToolCallsExecuted: totalToolCalls,
            StopReason: reason,
            EffectiveUserInput: turn.EffectiveUserInput,
            EffectiveUtteranceId: turn.EffectiveUtteranceId);
    }

    private void OnModelRateLimitRetryScheduled(int attempt, int maxRetries, double delaySeconds)
    {
        if (_disposed || !HasActiveTurn)
            return;
        int waitSec = Math.Max(1, (int)Math.Ceiling(delaySeconds));
        UpdateSnapshot(s => s.State == AgentSessionState.Thinking
            ? s with { StatusText = $"模型限流，{waitSec}秒后重试 ({attempt}/{maxRetries})" }
            : s);
    }

    private bool IsCurrentTurn(long epoch, CancellationToken ct) =>
        !_disposed && !ct.IsCancellationRequested && epoch == TurnEpoch;

    private bool HasUnattributedInput(ref uint previous, uint current)
    {
        // GetLastInputInfo exposes only the latest tick. An intervening external event must win
        // even when followed by a HUD message or a tagged post in the same millisecond.
        if (_desktop.HasExternalInput)
            return true;
        if (current == previous)
            return false;
        if (_desktop.PhysicalInput?.IsClassified(current) != true && !_desktop.TryConsumeOwnUiInputTick(current))
            return true;
        previous = current;
        return false;
    }

    private long? BlockForPhysicalTakeover(TurnRunState turn, VirtualCursorSessionController? cursor = null)
    {
        lock (_turnControlGate)
        {
            if (!ReferenceEquals(_activeTurn, turn) || turn.Epoch != TurnEpoch)
                return null;
            turn.InterruptReason = "user.interrupted";
            turn.HardRevoked = true;
            turn.Permit.AddBlocker(ExecutionBlocker.PhysicalYield);
            return cursor?.Dismiss(CursorDismissReason.PhysicalTakeover, out _);
        }
    }

    private bool IsTurnHardRevoked(TurnRunState turn)
    {
        lock (_turnControlGate)
            return turn.HardRevoked || turn.Permit.IsRevoked;
    }

    private bool CommandForcesContinuation(WireCommand cmd) =>
        _wire.RequiresPostActionObservation(cmd.ToolName) || !_wire.IsOverlayTool(cmd.ToolName);

    /// <summary>
    /// Unverified transition kinds that trigger a dedicated fresh-frame recheck when the model emits <c>done</c>
    /// before observing the outcome (aligned 1:1 with macOS PR #80 <c>TransitionRecheck</c>, independent once-per-turn budgets).
    /// </summary>
    public enum TransitionRecheckKind
    {
        SearchLauncherUnresolved,
        TrailingSoftSleep
    }

    /// <summary>
    /// Pure PR #80 transition-recheck evaluator: returns a <see cref="TransitionRecheckKind"/> when a clean batch
    /// ended with an executed <c>done</c> (without a visual <c>say</c> reply and without an explicit cancel/stop user
    /// utterance) immediately after an unresolved Windows Search launch or a trailing soft <c>sleep</c> following
    /// external OS actions. Independent per-turn budgets guarantee each kind fires at most once per user turn.
    /// </summary>
    public static TransitionRecheckKind? EvaluateUnverifiedTransitionAtDone(
        IReadOnlyList<WireCommand> executedCommands,
        IReadOnlySet<TransitionRecheckKind> checkedTransitions,
        bool anyFailed,
        bool batchTruncated,
        bool hasSayReply,
        bool isExplicitCancelOrStopUtterance,
        Func<bool> isSearchLauncherVisible)
    {
        ArgumentNullException.ThrowIfNull(executedCommands);
        ArgumentNullException.ThrowIfNull(checkedTransitions);
        ArgumentNullException.ThrowIfNull(isSearchLauncherVisible);

        if (anyFailed || batchTruncated || hasSayReply || isExplicitCancelOrStopUtterance)
            return null;
        if (executedCommands.Count < 2 || executedCommands[^1].Action is not DoneAction done || done.IsHangup)
            return null;

        int preDoneCount = executedCommands.Count - 1;

        if (!checkedTransitions.Contains(TransitionRecheckKind.SearchLauncherUnresolved))
        {
            int lastLauncherIdx = -1;
            for (int i = preDoneCount - 1; i >= 0; i--)
            {
                if (SessionCaptureCoordinator.IsSearchLauncherHotkey(executedCommands[i].Action))
                {
                    lastLauncherIdx = i;
                    break;
                }
            }

            if (lastLauncherIdx >= 0)
            {
                bool submitted = false;
                for (int i = lastLauncherIdx + 1; i < preDoneCount; i++)
                {
                    if (SessionCaptureCoordinator.IsSubmitKeyPress(executedCommands[i].Action))
                    {
                        submitted = true;
                        break;
                    }
                }

                if (!submitted || isSearchLauncherVisible())
                    return TransitionRecheckKind.SearchLauncherUnresolved;
            }
        }

        if (!checkedTransitions.Contains(TransitionRecheckKind.TrailingSoftSleep) &&
            executedCommands[preDoneCount - 1].Action is SleepAction trailingSleep &&
            !trailingSleep.Hard)
        {
            for (int i = 0; i < preDoneCount; i++)
            {
                if (SessionCaptureCoordinator.IsExternalOsAction(executedCommands[i].Action))
                    return TransitionRecheckKind.TrailingSoftSleep;
            }
        }

        return null;
    }

    /// <summary>
    /// Pure, unit-testable post-response continuation decision implementing the canonical 8-level priority
    /// contract (aligned with macOS PR #66 <c>DesktopSession.shouldContinueAfterResponse</c> + anti-premature-stop):
    /// 1. Error recovery (<paramref name="anyFailed"/> or <paramref name="batchTruncated"/>) -&gt; <see langword="true"/>.
    /// 2. External OS action / observation (<see cref="IWireProtocol.RequiresPostActionObservation"/>) -&gt; <see langword="true"/>
    ///    (anti-premature-stop: even if <c>done</c>/<c>stop</c> appeared in the same batch).
    /// 3. Explicit termination (<see cref="DoneAction"/>: <c>done</c>/<c>stop</c>/<c>hangup</c>) -&gt; <see langword="false"/>.
    /// 4. Pure prose / memory-patch reply (0 non-prose/non-patch commands) -&gt; <see langword="false"/>.
    /// 5. <c>task.finish</c>: <see langword="true"/> when another queued task is now active, else <see langword="false"/>.
    /// 6. Unclosed interactive ink gesture (<paramref name="hasActiveInkTool"/> or unclosed <c>down</c>/<c>move</c>) -&gt; <see langword="true"/>.
    /// 7. <c>canvas close</c>-only cleanup -&gt; <see langword="false"/>.
    /// 8. Formal visual answer (<c>say</c>, <c>ink text1</c>, <c>label</c>, <c>platter</c>, <c>show_card</c>, <c>highlight</c>)
    ///    with no trailing non-terminal prep command -&gt; <see langword="false"/>; otherwise non-terminal prep/drawing/canvas
    ///    commands (<c>canvas open/clear/focus/move/resize/rename</c>, <c>clear*</c>, <c>task.activate</c>, <c>task.dismiss</c>,
    ///    ink strokes/bg/eraser/selection) without explicit <c>done</c>/<c>stop</c> -&gt; <see langword="true"/> even with prose.
    /// </summary>
    public static bool ShouldContinueAfterResponse(
        IReadOnlyList<WireCommand> executedCommands,
        IWireProtocol wire,
        bool anyFailed,
        bool batchTruncated,
        bool hasActiveTask = false,
        bool hasActiveInkTool = false,
        bool allowStopErrorSelfHeal = true)
    {
        ArgumentNullException.ThrowIfNull(executedCommands);
        ArgumentNullException.ThrowIfNull(wire);

        bool hasObservation = false;
        bool hasExplicitDone = false;
        bool hasExplicitHangup = false;
        bool hasTaskFinish = false;
        var substantive = new List<WireCommand>(executedCommands.Count);

        foreach (var cmd in executedCommands)
        {
            if (cmd.Action is DoneAction doneAction)
            {
                hasExplicitDone = true;
                if (doneAction.IsHangup)
                    hasExplicitHangup = true;
            }
            if (cmd.Action is not InvalidCommandAction && wire.RequiresPostActionObservation(cmd.ToolName))
                hasObservation = true;
            if (cmd.Action is TaskFinishAction)
                hasTaskFinish = true;
            if (cmd.Action is not (ProseNarrationAction or ApplyPatchAction or DoneAction))
                substantive.Add(cmd);
        }

        if (hasExplicitHangup)
            return false;
        if (hasObservation)
            return true;
        if (hasExplicitDone && (anyFailed || batchTruncated))
            return allowStopErrorSelfHeal;
        if (anyFailed || batchTruncated)
            return true;
        if (executedCommands.Any(static c => c.Action is InvalidCommandAction))
            return !hasExplicitDone || allowStopErrorSelfHeal;
        if (hasExplicitDone)
            return false;
        if (substantive.Count == 0)
            return false;
        if (hasTaskFinish)
            return hasActiveTask;
        if (hasActiveInkTool || HasUnclosedInkGesture(substantive))
            return true;
        if (substantive.All(static c => c.Action is CanvasAction ca &&
                                        string.Equals(ca.Operation, "close", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        int lastVisualIdx = -1;
        for (int i = substantive.Count - 1; i >= 0; i--)
        {
            if (IsTerminalVisualAnswerCommand(substantive[i]))
            {
                lastVisualIdx = i;
                break;
            }
        }

        if (lastVisualIdx >= 0)
        {
            for (int i = lastVisualIdx + 1; i < substantive.Count; i++)
            {
                if (IsNonTerminalPrepCommand(substantive[i]))
                    return true;
            }
            return false;
        }

        return true;
    }

    private static bool IsTerminalVisualAnswerCommand(WireCommand command) => command.Action switch
    {
        SayAction say => !string.IsNullOrWhiteSpace(say.Text),
        LabelAction lbl => !string.IsNullOrWhiteSpace(lbl.Text),
        ShowCardAction card => !string.IsNullOrWhiteSpace(card.Title) || !string.IsNullOrWhiteSpace(card.Body),
        PlatterAction => true,
        HighlightAction => true,
        _ => false
    };

    private static bool IsNonTerminalPrepCommand(WireCommand command) => command.Action switch
    {
        CanvasAction canvas => !string.Equals(canvas.Operation, "close", StringComparison.OrdinalIgnoreCase),
        ClearOverlayAction => true,
        ClearHighlightsAction => true,
        ClearCardsAction => true,
        ClearLabelsAction => true,
        TaskActivateAction => true,
        TaskDismissAction => true,
        InkBackgroundAction => true,
        InkSelectionAction => true,
        EraserAction => true,
        DrawShapeAction => true,
        _ => false
    };

    private static bool HasUnclosedInkGesture(IReadOnlyList<WireCommand> commands)
    {
        InkToolKind? openTool = null;
        DrawShapeAction? stroke = null;
        foreach (var cmd in commands)
        {
            if (cmd.Action is ClearOverlayAction clear &&
                (clear.ActiveDesktopOnly || string.Equals(clear.Scope, "all", StringComparison.OrdinalIgnoreCase) ||
                 (clear.TargetId is not null && stroke is not null &&
                  string.Equals(clear.TargetId, stroke.Id, StringComparison.OrdinalIgnoreCase) &&
                  string.Equals(clear.CanvasId, stroke.CanvasId, StringComparison.OrdinalIgnoreCase))))
            {
                openTool = null;
                stroke = null;
                continue;
            }

            if (cmd.Action is DrawShapeAction draw && draw.Gesture is { } drawGesture)
            {
                var tool = Enum.TryParse<InkToolKind>(draw.Kind, ignoreCase: true, out var parsed) ? parsed : InkToolKind.Pen;
                if (drawGesture == InkGestureKind.Down)
                    stroke = draw;
                if (drawGesture is InkGestureKind.Down or InkGestureKind.Move)
                    openTool = tool;
                else if (drawGesture == InkGestureKind.Up && openTool == tool)
                {
                    openTool = null;
                    stroke = null;
                }
            }
            else if (cmd.Action is EraserAction eraser && eraser.Gesture is { } eraserGesture)
            {
                if (eraserGesture is InkGestureKind.Down or InkGestureKind.Move)
                    openTool = InkToolKind.Eraser;
                else if (eraserGesture == InkGestureKind.Up && openTool == InkToolKind.Eraser)
                    openTool = null;
            }
            else if (cmd.Action is InkSelectionAction sel)
            {
                if (sel.Gesture is InkGestureKind.Down or InkGestureKind.Move)
                    openTool = InkToolKind.Selection;
                else if (sel.Gesture == InkGestureKind.Up && openTool == InkToolKind.Selection)
                    openTool = null;
            }
            else if (cmd.Action is InkBackgroundAction bg)
            {
                if (bg.Gesture == InkGestureKind.Down)
                    openTool = InkToolKind.Bg;
                else if (bg.Gesture == InkGestureKind.Up && openTool == InkToolKind.Bg)
                    openTool = null;
            }
        }
        return openTool.HasValue;
    }

    private IReadOnlyList<string> BuildEnabledTools(bool summaryOnly)
    {
        if (summaryOnly)
            return ["say", "done"];

        bool allowDesktop = DesktopControlEnabled && (!_options.RequireScreenAccessForDesktop || ScreenAccessEnabled);
        bool allowScreen = ScreenAccessEnabled;

        var list = new List<string>(_wire.SupportedToolNames.Count + 2);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string tool in _wire.SupportedToolNames)
        {
            if (tool is "confirm" or "confirm.cancel" && (!allowScreen || _desktop.ReviewHost is null))
                continue;
            if (DesktopControlToolNames.Contains(tool) && !allowDesktop)
                continue;
            if (ScreenCaptureToolNames.Contains(tool) && !allowScreen)
                continue;
            if (seen.Add(tool))
                list.Add(tool);
        }

        if (seen.Add("say"))
            list.Add("say");
        if (seen.Add("done"))
            list.Add("done");

        return list;
    }

    private ToolExecutionResult ExecuteReadMemory(ReadMemoryAction action)
    {
        try
        {
            string content = _memory.ReadMemory(action.FileName);
            return ToolExecutionResult.Success(JsonSerializer.Serialize(new
            {
                ok = true,
                file = action.FileName,
                content
            }));
        }
        catch (Exception ex)
        {
            return ToolExecutionResult.Failure("memory.error", ex.Message);
        }
    }

    private ToolExecutionResult ExecutePatchMemory(PatchMemoryAction action)
    {
        try
        {
            lock (_turnControlGate)
                _unactedVoiceBuffer.Clear();

            bool isLongTerm = string.Equals(action.FileName, "memory.md", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(action.FileName, "preferences.md", StringComparison.OrdinalIgnoreCase);
            string summary;
            if (isLongTerm && _memory is VFSMemoryStore vfsStore)
            {
                var targetFile = string.Equals(action.FileName, "memory.md", StringComparison.OrdinalIgnoreCase)
                    ? VfsVirtualFile.Memory
                    : VfsVirtualFile.Preferences;
                string normalizedMode = string.IsNullOrWhiteSpace(action.Mode)
                    ? "append"
                    : action.Mode.Trim().ToLowerInvariant();
                if (normalizedMode is not ("append" or "replace"))
                    throw new ArgumentException($"Unsupported memory patch mode '{action.Mode}'. Use 'append' or 'replace'.");

                // Converge long-term memory writes into a single atomic Transform + sanitization + entry cap gate
                // (fixes Gemini P1 #1 bypass AND implements Codex subtraction suggestion).
                var outcome = vfsStore.Transform(targetFile, before =>
                {
                    string sanitizedIncoming = ApplyPatchProcessor.SanitizeLongTermMemoryText(action.Content);
                    if (normalizedMode == "replace")
                        return ApplyPatchProcessor.CapLongTermMemoryEntries(sanitizedIncoming);

                    if (string.IsNullOrWhiteSpace(before))
                        return ApplyPatchProcessor.CapLongTermMemoryEntries(sanitizedIncoming);
                    if (string.IsNullOrWhiteSpace(sanitizedIncoming))
                        return before;

                    var merged = VFSMemoryStore.ParseEntries(before);
                    var seen = new HashSet<string>(merged.Select(VFSMemoryStore.NormalizedComparisonKey), StringComparer.Ordinal);
                    foreach (string entry in VFSMemoryStore.ParseEntries(sanitizedIncoming))
                    {
                        if (seen.Add(VFSMemoryStore.NormalizedComparisonKey(entry)))
                            merged.Add(entry);
                    }
                    string formatted = VFSMemoryStore.FormatEntries(merged, before);
                    return ApplyPatchProcessor.CapLongTermMemoryEntries(formatted);
                });

                lock (_memoryGate)
                {
                    _activeTurnAppliedAnyVfsPatch = true;
                    _activeTurnPatchSummariesCount++;
                    _activeTurnAppliedLongTermMemoryPatch = true;
                    unchecked { _memoryRevision++; }
                }

                var notices = ApplyPatchProcessor.DiffMemoryNotices(action.FileName.ToLowerInvariant(), outcome.Before, outcome.After);
                if (notices.Count > 0)
                    QueueMemoryUpdateNotices(notices);
                MemoryStoreMutated?.Invoke();
                summary = $"Updated '{targetFile.ToFileName()}' ({normalizedMode}, {System.Text.Encoding.UTF8.GetByteCount(outcome.After)} bytes).";
            }
            else
            {
                summary = _memory.PatchMemory(action.FileName, action.Content, action.Mode);
                lock (_memoryGate)
                {
                    _activeTurnAppliedAnyVfsPatch = true;
                    _activeTurnPatchSummariesCount++;
                }
            }

            return ToolExecutionResult.Success(JsonSerializer.Serialize(new
            {
                ok = true,
                file = action.FileName,
                mode = action.Mode,
                summary
            }));
        }
        catch (Exception ex)
        {
            return ToolExecutionResult.Failure("memory.error", ex.Message);
        }
    }

    private ToolExecutionResult ExecuteRecallScreen(
        RecallScreenAction action,
        List<FrameAttachment> recalledAttachments,
        ref long? recalledAttachmentsAccessRev)
    {
        try
        {
            string mode = (action.Mode ?? "list").Trim().ToLowerInvariant();
            if (mode == "list")
            {
                IReadOnlyList<ArchivedFrameInfo> list = _archive.QueryList(action.Filter);
                string[] lines = list.Select(static f => f.CatalogLine).ToArray();
                return ToolExecutionResult.Success(JsonSerializer.Serialize(new
                {
                    ok = true,
                    mode = "list",
                    count = lines.Length,
                    frames = lines
                }));
            }

            if (!TryReadScreenAccessRevision(out long recallAccessRev))
                return ToolExecutionResult.Failure("permission.denied", "Screen access is disabled.");

            IReadOnlyList<FrameAttachment> frames = _archive.RecallFrames(action);
            if (!IsScreenAccessStillValid(recallAccessRev))
                return ToolExecutionResult.Failure("permission.denied", "Screen access was revoked during recall.");

            if (frames.Count > 0)
            {
                if (recalledAttachmentsAccessRev is { } prevRecallRev && prevRecallRev != recallAccessRev)
                    recalledAttachments.Clear();
                recalledAttachments.AddRange(frames);
                recalledAttachmentsAccessRev = recallAccessRev;
            }

            return ToolExecutionResult.Success(
                JsonSerializer.Serialize(new
                {
                    ok = true,
                    mode,
                    count = frames.Count,
                    captions = frames.Select(static f => f.Caption).ToArray()
                }),
                recalledFrames: frames);
        }
        catch (Exception ex)
        {
            return ToolExecutionResult.Failure("recall.error", ex.Message);
        }
    }

    public void ClearPrefetchedFrame(bool preserveVisualWarmup = false) =>
        _captureCoordinator.InvalidatePrewarmedFrames(preserveVisualWarmup);

    internal int ComputeInterCommandPacingMs(WireAction current, WireAction next, IReadOnlyCollection<string>? heldInputs = null) =>
        _waitController.ComputeInterCommandPacingMs(current, next, heldInputs ?? _desktop.HeldInputs);

    internal async Task SleepCheckingEpochAsync(int delayMs, long epoch, CancellationToken ct)
    {
        bool completed = await _waitController.SleepCheckingEpochAsync(delayMs, epoch, ct).ConfigureAwait(false);
        if (!completed)
            throw new OperationCanceledException(ct);
    }

    internal static PixelRect? ComputeComposerPictureRect(PixelRect? composerDesktopRect, CapturedFrame? activeFrame)
    {
        if (composerDesktopRect is not { IsValid: true } comp ||
            activeFrame is null ||
            activeFrame.ImageWidth <= 0 ||
            activeFrame.ImageHeight <= 0 ||
            !activeFrame.DesktopBounds.IsValid)
        {
            return null;
        }

        var bounds = activeFrame.DesktopBounds;
        long ix1 = Math.Max((long)comp.Left, bounds.Left);
        long iy1 = Math.Max((long)comp.Top, bounds.Top);
        long ix2 = Math.Min(comp.Right, bounds.Right);
        long iy2 = Math.Min(comp.Bottom, bounds.Bottom);
        if (ix2 <= ix1 || iy2 <= iy1)
            return null;

        double sx = (double)activeFrame.ImageWidth / bounds.Width;
        double sy = (double)activeFrame.ImageHeight / bounds.Height;
        int px = Math.Clamp((int)Math.Floor((ix1 - bounds.Left) * sx), 0, activeFrame.ImageWidth - 1);
        int py = Math.Clamp((int)Math.Floor((iy1 - bounds.Top) * sy), 0, activeFrame.ImageHeight - 1);
        int px2 = Math.Clamp((int)Math.Ceiling((ix2 - bounds.Left) * sx), px + 1, activeFrame.ImageWidth);
        int py2 = Math.Clamp((int)Math.Ceiling((iy2 - bounds.Top) * sy), py + 1, activeFrame.ImageHeight);
        return new PixelRect(px, py, px2 - px, py2 - py);
    }

    private void CloseTurnFollowUpWindowLocked(TurnRunState turn)
    {
        turn.AcceptingSteering = false;
        _voiceCoordinator.CloseActiveTurnFollowUp(turn.Epoch);
    }

    private bool VerifyAndDowngradeUnconfirmedDirtyVoice(TurnRunState turn, long? expectedVoiceGeneration, CancellationToken turnCt)
    {
        lock (_voiceStateGate)
        lock (_turnControlGate)
        {
            if (!_voiceSessionActive || _voiceMuted ||
                (expectedVoiceGeneration.HasValue && _voiceSessionGeneration != expectedVoiceGeneration.Value) ||
                !ReferenceEquals(_activeTurn, turn) ||
                turn.HardRevoked ||
                turnCt.IsCancellationRequested)
            {
                return false;
            }
            turn.SpeechConfirmedForDispatchedGoal = false;
            return true;
        }
    }

    private sealed record RolledBackRetryStepPayload(
        ModelTurnRequest Request,
        string BaseUserText,
        long? ImagesAccessRevision,
        PhysicalYieldFence? Handoff,
        double? LivePictureTime,
        bool IsContinuation,
        IReadOnlyList<(long Epoch, long LedgerRevision)>? DeliveredHistoricalEpochs = null,
        bool RequiresAuthorizedImage = false,
        SingleTrackPlan.DirtyGoalSnapshot? DirtyGoalAck = null,
        long? DirtyGoalVoiceGeneration = null,
        bool DirtyGoalWasMidTurnContinuation = false,
        bool DirtyGoalPriorDispatchedConfirmed = true);

    private void EmitSay(string text)
    {
        UpdateSnapshot(s => s with { LiveSayText = text });
        SayUpdated?.Invoke(text);
    }

    private void EmitNarration(ProseNarrationEvent narration) =>
        NarrationUpdated?.Invoke(narration);

    private long _snapshotSequence;

    private void UpdateSnapshot(Func<AgentHudSnapshot, AgentHudSnapshot> transform)
    {
        AgentHudSnapshot next;
        lock (_snapshotGate)
        {
            next = transform(_snapshot) with { SnapshotSequence = Interlocked.Increment(ref _snapshotSequence) };
            _snapshot = next;
        }

        SnapshotChanged?.Invoke(next);
    }

    private void UpdateSnapshotIf(Func<bool> lockFreeStillValid, Func<AgentHudSnapshot, AgentHudSnapshot> transform)
    {
        AgentHudSnapshot? next = null;
        lock (_snapshotGate)
        {
            if (!lockFreeStillValid())
                return;
            next = transform(_snapshot) with { SnapshotSequence = Interlocked.Increment(ref _snapshotSequence) };
            _snapshot = next;
        }

        SnapshotChanged?.Invoke(next);
    }

    private async Task SafeReleaseAllHeldInputsAsync()
    {
        try
        {
            await _desktop.ReleaseAllHeldInputsAsync().ConfigureAwait(false);
        }
        catch
        {
            // Best-effort held-input cleanup.
        }
    }

    private async Task SafeShowAgentCursorAsync(TurnRunState turn, long dismissEpoch, DesktopPixel pixel,
        bool clickPulse, CapturedFrame? activeFrame, CancellationToken ct)
    {
        try
        {
            if (turn.PhysicalYield is not null || turn.PhysicalInput?.Current?.Scope is PhysicalInputScope.Pointer or PhysicalInputScope.Click ||
                _desktop.CursorSession?.TryShowCursor(turn.Epoch, dismissEpoch) == false)
                return;
            await _overlay.ShowAgentCursorAsync(pixel, clickPulse, activeFrame, dismissEpoch, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Best-effort visual cursor feedback.
        }
    }

    private async Task SafeHideAgentCursorAsync()
    {
        try
        {
            await _overlay.HideAgentCursorAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort visual cursor hide.
        }
    }

    private static bool TryComputeZoomRoi(
        ZoomAction zoom,
        CapturedFrame activeFrame,
        int knownFullWidth,
        int knownFullHeight,
        out PixelRect roi)
    {
        roi = default;
        int fullW = activeFrame.FullImageWidth > 0
            ? activeFrame.FullImageWidth
            : (activeFrame.IsZoomed && knownFullWidth > 0 ? knownFullWidth : activeFrame.EffectiveFullWidth);
        int fullH = activeFrame.FullImageHeight > 0
            ? activeFrame.FullImageHeight
            : (activeFrame.IsZoomed && knownFullHeight > 0 ? knownFullHeight : activeFrame.EffectiveFullHeight);
        if (fullW <= 0 || fullH <= 0)
            return false;

        if (!double.IsFinite(zoom.X1) || !double.IsFinite(zoom.Y1) ||
            !double.IsFinite(zoom.X2) || !double.IsFinite(zoom.Y2))
            return false;

        double x1 = Math.Min(zoom.X1, zoom.X2);
        double x2 = Math.Max(zoom.X1, zoom.X2);
        double y1 = Math.Min(zoom.Y1, zoom.Y2);
        double y2 = Math.Max(zoom.Y1, zoom.Y2);

        if (x1 >= 0 && y1 >= 0 && x2 <= 1.0 && y2 <= 1.0 &&
            (x1 < 1.0 || y1 < 1.0) && fullW > 1 && fullH > 1)
        {
            x1 *= fullW;
            x2 *= fullW;
            y1 *= fullH;
            y2 *= fullH;
        }

        x1 = Math.Clamp(x1, 0, fullW);
        x2 = Math.Clamp(x2, 0, fullW);
        y1 = Math.Clamp(y1, 0, fullH);
        y2 = Math.Clamp(y2, 0, fullH);

        if (x2 <= x1 || y2 <= y1)
            return false;

        return PixelRect.TryEnclose(x1, y1, x2, y2, out roi) && roi.IsValid;
    }

    private static bool IsDesktopAction(WireAction action) => action is
        MoveAction or ClickAction or HoldAction or ReleaseAction or
        TextAction or PressKeysAction or HotkeyAction or ScrollAction or
        OpenAppAction or OpenUrlAction or ListWindowsAction or FocusWindowAction or
        ReadClipboardAction or WriteClipboardAction or ConfirmAction;

    private static bool IsMutatingDesktopAction(WireAction action) => action is
        MoveAction or ClickAction or HoldAction or ReleaseAction or
        TextAction or PressKeysAction or HotkeyAction or ScrollAction or
        OpenAppAction or OpenUrlAction or FocusWindowAction;

    private static void InvalidateAnchor(
        ref DesktopPixel? anchoredPixel,
        ref (double X, double Y)? anchoredImagePoint,
        ref string? anchorApp,
        ref string? anchorWindowTitle)
    {
        anchoredPixel = null;
        anchoredImagePoint = null;
        anchorApp = null;
        anchorWindowTitle = null;
    }

    private static CapturedFrame CreateSyntheticEmptyFrame(IDesktopEnvironment desktop) =>
        new(
            FrameId: 0,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            Jpeg: Array.Empty<byte>(),
            ImageWidth: 0,
            ImageHeight: 0,
            DesktopBounds: new PixelRect(0, 0, 0, 0),
            MonitorHandle: 0,
            WindowHandle: 0,
            ActiveApp: desktop.ActiveAppName,
            ActiveWindowTitle: desktop.ActiveWindowTitle);

    private static string BuildInitialFrameCaption(CapturedFrame frame, int seq) =>
        $"[Screen #{seq} | {frame.ImageWidth}x{frame.ImageHeight} | {frame.ActiveApp} | {SafeTitle(frame.ActiveWindowTitle)}]";

    private static string BuildFrameCaption(
        CapturedFrame frame,
        int seq,
        bool changed,
        bool settled,
        (double X, double Y)? clickPoint)
    {
        string state = changed ? (settled ? "changed,settled" : "changed") : "unchanged";
        string clickSuffix = clickPoint is { } pt
            ? $" | click=({pt.X:0.#},{pt.Y:0.#})"
            : string.Empty;
        return $"[Screen #{seq} | {frame.ImageWidth}x{frame.ImageHeight} | {frame.ActiveApp} | {SafeTitle(frame.ActiveWindowTitle)} | {state}{clickSuffix}]";
    }

    private static string SafeTitle(string? title) =>
        string.IsNullOrWhiteSpace(title) ? "-" : title;

    private static string TruncateHint(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;
        string trimmed = input.Trim().Replace('\r', ' ').Replace('\n', ' ');
        return trimmed.Length <= 80 ? trimmed : trimmed[..80];
    }

    private static bool LooksLikeToolOnlyOutput(string fullText)
    {
        foreach (string rawLine in fullText.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
                continue;
            string firstToken = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0];
            if (!DesktopControlToolNames.Contains(firstToken) &&
                !ScreenCaptureToolNames.Contains(firstToken) &&
                !firstToken.Equals("done", StringComparison.OrdinalIgnoreCase) &&
                !firstToken.Equals("sleep", StringComparison.OrdinalIgnoreCase) &&
                !firstToken.Equals("recall_screen", StringComparison.OrdinalIgnoreCase) &&
                !firstToken.Equals("read_memory", StringComparison.OrdinalIgnoreCase) &&
                !firstToken.Equals("patch_memory", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static void TryCancel(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Turn already finished and disposed its CTS.
        }
    }
}
