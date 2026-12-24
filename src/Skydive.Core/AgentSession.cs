using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Skydive.Core;

public sealed class AgentSessionOptions
{
    /// <summary>Maximum LLM continuation turns per user request (default 60; 0 = unlimited, aligned with macOS 9d392ed).</summary>
    public int MaxStepsPerTurn { get; set; } = 60;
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
    /// <summary>Whether post-click screenshots annotate a red crosshair marker (default true, `SKYDIVE_POINTER_MARKER`).</summary>
    public bool PointerMarkerEnabled { get; set; } = SkydiveEnvConfig.ResolvePointerMarkerEnabled();
}

public sealed record AgentTurnReport(
    int TurnId,
    bool Completed,
    bool Interrupted,
    bool BudgetExhausted,
    string FinalSay,
    int StepsExecuted,
    int ToolCallsExecuted,
    string? StopReason);

public sealed class AgentSession : IDisposable
{
    private static readonly HashSet<string> DesktopControlToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "move", "click", "hold", "release", "text", "press_keys", "hotkey",
        "scroll", "open_app", "open_url", "list_windows", "focus_window",
        "read_clipboard", "write_clipboard"
    };

    private static readonly HashSet<string> ScreenCaptureToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "see_screen", "zoom"
    };

    private sealed class TurnRunState(long epoch, int turnId, CancellationTokenSource cts)
    {
        public long Epoch { get; } = epoch;
        public int TurnId { get; } = turnId;
        public CancellationTokenSource Cts { get; } = cts;
        public volatile string? InterruptReason;
    }

    private readonly IAgentModelClient _model;
    private readonly IWireProtocol _wire;
    private readonly IDesktopEnvironment _desktop;
    private readonly IOverlayPresenter _overlay;
    private readonly ITelemetrySink _telemetry;
    private readonly IScreenArchive _archive;
    private readonly IMemoryStore _memory;
    private readonly AgentSessionOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Stopwatch _sessionClock = Stopwatch.StartNew();
    private readonly TaskQueueState _tasks = new();
    private readonly TurnEpochCoordinator _epochCoordinator = new();
    private readonly AdaptiveWaitController _waitController;
    private readonly SessionCaptureCoordinator _captureCoordinator;
    private readonly DesktopOverlayProjector _overlayProjector;

    public TaskQueueState Tasks => _tasks;
    public AdaptiveWaitController WaitController => _waitController;
    public SessionCaptureCoordinator CaptureCoordinator => _captureCoordinator;
    public DesktopOverlayProjector OverlayProjector => _overlayProjector;

    private readonly object _turnControlGate = new();
    private readonly object _snapshotGate = new();
    private readonly object _externalActionGate = new();
    private readonly SemaphoreSlim _turnExecutionLock = new(1, 1);

    private TurnRunState? _activeTurn;
    private AgentHudSnapshot _snapshot;
    private int _turnCounter;
    private bool _screenAccessEnabled = true;
    private bool _desktopControlEnabled;
    private bool _disposed;
    private bool _activeTurnExecutedExternalAction;
    private readonly List<string> _activeTurnExternalActionDescriptions = [];
    private string? _lastInterruptedActionSummary;
    private int _lastSyncedPictureWidth;
    private int _lastSyncedPictureHeight;
    private double? _lastSyncedPointsPerPixel;

    public AgentSession(
        IAgentModelClient model,
        IWireProtocol wire,
        IDesktopEnvironment desktop,
        IOverlayPresenter overlay,
        ITelemetrySink telemetry,
        IScreenArchive archive,
        IMemoryStore memory,
        AgentSessionOptions? options = null,
        Func<byte[], int, int, double, double, byte[]>? crosshairAnnotator = null,
        Func<DateTimeOffset>? clock = null)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _wire = wire ?? throw new ArgumentNullException(nameof(wire));
        _desktop = desktop ?? throw new ArgumentNullException(nameof(desktop));
        _overlay = overlay ?? throw new ArgumentNullException(nameof(overlay));
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        _archive = archive ?? throw new ArgumentNullException(nameof(archive));
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _options = options ?? new AgentSessionOptions();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _waitController = new AdaptiveWaitController(_epochCoordinator, _desktop, _telemetry, _options);
        _captureCoordinator = new SessionCaptureCoordinator(_desktop, _overlay, _telemetry, _options, crosshairAnnotator, _clock);
        _overlayProjector = new DesktopOverlayProjector(_overlay);

        _desktopControlEnabled = _options.AllowDesktopControl;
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

    public CapturedFrame? LatestCapturedFrame => _captureCoordinator.LatestCapturedFrame;

    /// <summary>Uncomposed primary display JPEG preserved across crosshair/multi-display composition (Issue #27).</summary>
    public byte[]? LatestBackdropJpeg => _captureCoordinator.LatestBackdropJpeg;

    /// <summary>Active captured display handle published strictly after coordinate &amp; overlay sync (Issue #35).</summary>
    public nint ActiveCapturedDisplayHandle => _captureCoordinator.ActiveCapturedDisplayHandle;

    /// <summary>Single-use summary of external OS actions executed by an interrupted prior turn (Issue #29).</summary>
    internal string? LastInterruptedActionSummary { get { lock (_externalActionGate) return _lastInterruptedActionSummary; } }

    public bool ScreenAccessEnabled
    {
        get
        {
            lock (_snapshotGate)
                return _screenAccessEnabled;
        }
        set
        {
            lock (_snapshotGate)
            {
                if (_screenAccessEnabled == value)
                    return;
                _screenAccessEnabled = value;
            }

            if (!value)
                _captureCoordinator.InvalidatePrewarmedFrames();

            UpdateSnapshot(s => s with { ScreenAccessEnabled = value });
        }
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
                _desktopControlEnabled = value;
            }

            UpdateSnapshot(s => s with { DesktopControlEnabled = value });
        }
    }

    public long TurnEpoch => _epochCoordinator.CurrentEpoch;

    public bool HasActiveTurn
    {
        get
        {
            lock (_turnControlGate)
                return _activeTurn is not null;
        }
    }

    public Task PreFetchVoiceFrameAsync(CancellationToken ct = default) =>
        _captureCoordinator.PreFetchVoiceFrameAsync(Snapshot.TurnId, () => ScreenAccessEnabled, ct);

    /// <summary>
    /// Handles an empty final transcript (`completed("")`) cleanly (aligned with macOS 00e911e):
    /// logs `transcription.empty_completed`, clears stale prefetched voice frame, and restores HUD state when idle.
    /// </summary>
    public void HandleEmptyVoiceTranscript(int rawLength = 0, bool voiceActive = true)
    {
        bool hadActiveTurn;
        lock (_turnControlGate)
            hadActiveTurn = _activeTurn is not null;

        ClearPrefetchedFrame();
        _telemetry.RecordEvent("transcription.empty_completed", Snapshot.TurnId, new Dictionary<string, object?>
        {
            ["raw_length"] = rawLength,
            ["had_active_turn"] = hadActiveTurn
        });

        if (!hadActiveTurn)
        {
            UpdateSnapshot(s => s with
            {
                State = voiceActive ? AgentSessionState.Listening : AgentSessionState.Idle,
                StatusText = voiceActive ? "Listening" : "Ready",
                LiveTranscript = string.Empty,
                VoiceActive = voiceActive
            });
        }
    }

    private bool HandleInterruptedExternalActionsIfNeeded()
    {
        lock (_externalActionGate)
        {
            if (!_activeTurnExecutedExternalAction)
            {
                _activeTurnExternalActionDescriptions.Clear();
                return false;
            }

            _captureCoordinator.InvalidatePrewarmedFrames();
            int start = Math.Max(0, _activeTurnExternalActionDescriptions.Count - 5);
            if (start < _activeTurnExternalActionDescriptions.Count)
                _lastInterruptedActionSummary = string.Join(", ", _activeTurnExternalActionDescriptions.Skip(start));

            _activeTurnExecutedExternalAction = false;
            _activeTurnExternalActionDescriptions.Clear();
            return true;
        }
    }

    private string? ConsumeInterruptedActionSummary()
    {
        lock (_externalActionGate)
        {
            string? summary = _lastInterruptedActionSummary;
            _lastInterruptedActionSummary = null;
            return summary;
        }
    }

    private void ClearActiveTurnExternalActionState()
    {
        lock (_externalActionGate)
        {
            _activeTurnExecutedExternalAction = false;
            _activeTurnExternalActionDescriptions.Clear();
        }
    }

    private void SyncTransportPictureGeometryIfNeeded(CapturedFrame? frame)
    {
        if (frame is null || frame.ImageWidth <= 0 || frame.ImageHeight <= 0 || !frame.DesktopBounds.IsValid)
            return;

        int w = Math.Max(1, frame.ImageWidth);
        int h = Math.Max(1, frame.ImageHeight);
        double ppp = Math.Round((frame.DesktopBounds.Width / (double)w) * 100.0) / 100.0;
        if (_lastSyncedPictureWidth == w &&
            _lastSyncedPictureHeight == h &&
            _lastSyncedPointsPerPixel is { } prevPpp &&
            Math.Abs(prevPpp - ppp) < 0.01)
        {
            return;
        }

        _lastSyncedPictureWidth = w;
        _lastSyncedPictureHeight = h;
        _lastSyncedPointsPerPixel = ppp;
        _ = _model.SyncPictureGeometry(w, h, ppp, _desktop.CursorSpeed);
    }

    public async Task<AgentTurnReport> SubmitTurnAsync(
        string userInput,
        bool fromVoice,
        CancellationToken externalCt = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        userInput ??= string.Empty;

        var turnStopwatch = Stopwatch.StartNew();
        TurnRunState? previousTurn;
        TurnRunState currentTurn;
        bool invalidatedPrewarmedFrame = false;

        lock (_turnControlGate)
        {
            previousTurn = _activeTurn;
            if (previousTurn is not null)
            {
                previousTurn.InterruptReason ??= "new_turn";
                invalidatedPrewarmedFrame = HandleInterruptedExternalActionsIfNeeded();
            }

            long nextEpoch = _epochCoordinator.Advance();
            int nextTurnId = Interlocked.Increment(ref _turnCounter);
            var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            currentTurn = new TurnRunState(nextEpoch, nextTurnId, cts);
            _activeTurn = currentTurn;
        }

        if (previousTurn is not null)
        {
            TryCancel(previousTurn.Cts);
            _model.CancelInFlightTurn();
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

        try
        {
            await _turnExecutionLock.WaitAsync(currentTurn.Cts.Token).ConfigureAwait(false);
            lockAcquired = true;

            CancellationToken turnCt = currentTurn.Cts.Token;
            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

            // Auto-register user goal into the task queue; any interrupted prior active task becomes Queued.
            string turnTaskId = _tasks.EnqueueAndActivate(userInput);

            // PR #25: auto-clear stale desktop-scoped `ink text1` pills across all displays on every new turn
            // while preserving non-text strokes and canvas-scoped `ink text1` pills.
            _overlayProjector.ClearDesktopInkTextsSafe();

            var startFields = new Dictionary<string, object?>
            {
                ["user_input"] = userInput,
                ["task_id"] = turnTaskId,
                ["from_voice"] = fromVoice,
                ["epoch"] = currentTurn.Epoch,
                ["screen_access"] = ScreenAccessEnabled,
                ["desktop_control"] = DesktopControlEnabled
            };
            if (fromVoice)
            {
                string nowIso = _clock().ToString("O");
                startFields["speech_end"] = nowIso;
                startFields["stt_final"] = nowIso;
            }
            _telemetry.RecordEvent("turn.start", currentTurn.TurnId, startFields);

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

            // Capture initial frame (or reuse fresh non-stale prefetched voice frame, Issue #27 & #29).
            CapturedFrame? activeFrame = null;
            List<FrameAttachment> nextImages = [];
            if (ScreenAccessEnabled && _options.EnableAutoCaptureOnTurnStart)
            {
                var captureSw = Stopwatch.StartNew();
                bool reusedPrefetch = false;
                if (fromVoice && _captureCoordinator.TryConsumeFreshPrefetchedFrame(invalidatedPrewarmedFrame, out CapturedFrame? prefetched, out double ageMs))
                {
                    activeFrame = prefetched;
                    reusedPrefetch = true;
                    _telemetry.RecordEvent("capture.prefetch_reused", currentTurn.TurnId, new Dictionary<string, object?>
                    {
                        ["age_ms"] = Math.Round(ageMs, 1),
                        ["frame_id"] = activeFrame!.FrameId,
                        ["capture_ms"] = 0
                    });
                }
                else
                {
                    ClearPrefetchedFrame();
                    activeFrame = await _desktop.CaptureScreenAsync(highDetail: false, roiOnFullImage: null, turnCt).ConfigureAwait(false);
                }

                captureSw.Stop();
                if (!reusedPrefetch)
                    totalCaptureMs += captureSw.ElapsedMilliseconds;

                if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                // Atomic Issue #35 frame finalization: LatestFrame+Backdrop -> CoordinateSpace -> Overlay Display Sync -> DisplayHandle publish.
                activeFrame = _captureCoordinator.FinalizeCapturedFrame(activeFrame!);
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
                    ["frame_seq"] = seq,
                    ["width"] = activeFrame.ImageWidth,
                    ["height"] = activeFrame.ImageHeight,
                    ["app"] = activeFrame.ActiveApp,
                    ["window"] = activeFrame.ActiveWindowTitle
                });

                nextImages.Add(new FrameAttachment(
                    activeFrame.Jpeg,
                    activeFrame.ImageWidth,
                    activeFrame.ImageHeight,
                    BuildInitialFrameCaption(activeFrame, seq)));
            }
            else if (!fromVoice)
            {
                ClearPrefetchedFrame();
            }

            // Record baseline user-input tick after turn-start focus restore / capture.
            uint lastKnownInputTick = _desktop.GetLastInputTick();

            // Anchor state scoped to the active frame and active window.
            DesktopPixel? anchoredPixel = null;
            (double X, double Y)? anchoredImagePoint = null;
            string? anchorApp = null;
            string? anchorWindowTitle = null;

            string nextUserText = userInput;
            bool isContinuation = false;
            int maxSteps = _options.MaxStepsPerTurn <= 0 ? int.MaxValue : _options.MaxStepsPerTurn;
            int maxBatchCommands = _options.MaxCommandsPerBatch <= 0 ? int.MaxValue : _options.MaxCommandsPerBatch;
            int consecutiveParseErrorSteps = 0;
            double? lastModelRttSeconds = null;
            bool turnHasFormalVisualAnswer = false;
            string? pendingInterruptedSummary = ConsumeInterruptedActionSummary();

            for (int step = 0; step < maxSteps; step++)
            {
                if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                stepsExecuted = step + 1;
                UpdateSnapshot(s => s with
                {
                    State = AgentSessionState.Thinking,
                    StatusText = step == 0 ? "Thinking..." : $"Thinking (step {step + 1})...",
                    StepCount = step + 1,
                    HeldInputs = _desktop.HeldInputs.ToArray()
                });

                IReadOnlyList<string> enabledTools = BuildEnabledTools(summaryOnly: false);
                string instructions = _wire.BuildSystemPrompt(
                    enabledTools,
                    activeFrame?.ImageWidth ?? 0,
                    activeFrame?.ImageHeight ?? 0,
                    _overlayProjector.DescribeVisibleOverlays());

                string? focusedUiSummary = null;
                if (ScreenAccessEnabled)
                {
                    try { focusedUiSummary = await _desktop.InspectFocusedUiAsync(turnCt).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch { /* Best-effort UIA context; never block the turn. */ }
                }

                PixelRect? composerPictureRect = ComputeComposerPictureRect(_desktop.GetComposerExclusionRect(), activeFrame);
                string? stepInterruptedSummary = step == 0 ? pendingInterruptedSummary : null;
                pendingInterruptedSummary = null;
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
                    interruptedActionsSummary: stepInterruptedSummary);
                string framedUserText = string.IsNullOrWhiteSpace(turnHeader)
                    ? nextUserText
                    : $"{turnHeader}\n\n{nextUserText}";

                var request = new ModelTurnRequest(
                    Instructions: instructions,
                    UserText: framedUserText,
                    Images: nextImages,
                    IsContinuation: isContinuation);

                IWireStreamParser parser = _wire.CreateResilientStreamParser();
                var parsedCommands = new List<WireCommand>();
                var stepProseLines = new List<string>();
                string? latestStepProse = null;
                var liveSayBuilder = new StringBuilder();
                bool suppressLiveSay = false;
                bool liveSayEmittedInStep = false;
                string lastEmittedSay = string.Empty;

                // Live SSE streaming FIFO dispatch for pure overlay/drawing commands (e.g. pen/circle/label),
                // so drawing begins stroke-by-stroke the instant the first line arrives without waiting for response.completed.
                bool liveOverlayStreamingActive = true;
                Task liveOverlayChain = Task.CompletedTask;
                var streamedOverlayResults = new Dictionary<int, Task<ToolExecutionResult>>();

                var modelSw = Stopwatch.StartNew();
                long stepTtfbMs = -1;

                void ProcessStreamedCommands(IReadOnlyList<WireCommand> newlyParsed)
                {
                    foreach (WireCommand cmd in newlyParsed)
                    {
                        parsedCommands.Add(cmd);

                        if (cmd.Action is ProseNarrationAction prose)
                        {
                            string trimmedProse = prose.Text.Trim();
                            if (!string.IsNullOrEmpty(trimmedProse))
                            {
                                stepProseLines.Add(trimmedProse);
                                latestStepProse = trimmedProse;
                                EmitNarration(DesktopOverlayProjector.BuildProseNarrationEvent(
                                    text: trimmedProse,
                                    isStreaming: true,
                                    hasFormalVisualAnswer: turnHasFormalVisualAnswer,
                                    isTurnContinuing: true,
                                    activeFrame: activeFrame,
                                    uncomposedBackdropJpeg: _captureCoordinator.LatestBackdropJpeg));
                            }
                            continue;
                        }

                        if (cmd.Action is LabelAction { IsInkText: true } or PlatterAction)
                            turnHasFormalVisualAnswer = true;

                        if (liveOverlayStreamingActive && _wire.IsOverlayTool(cmd.ToolName))
                        {
                            WireCommand overlayCmd = cmd;
                            CapturedFrame? overlayFrame = activeFrame;
                            var tcs = new TaskCompletionSource<ToolExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                            streamedOverlayResults[overlayCmd.LineIndex] = tcs.Task;
                            Task previous = liveOverlayChain;
                            liveOverlayChain = Task.Run(async () =>
                            {
                                try
                                {
                                    await previous.ConfigureAwait(false);
                                    if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                                    {
                                        tcs.TrySetCanceled(turnCt);
                                        return;
                                    }
                                    var overlayRes = await _overlayProjector.ExecuteOverlaySafeAsync(overlayCmd, overlayFrame, turnCt).ConfigureAwait(false);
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
                            });
                        }
                        else if (cmd.Action is not (SayAction or DoneAction))
                        {
                            liveOverlayStreamingActive = false;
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
                        else if (cmd.Action is not DoneAction && CommandForcesContinuation(cmd))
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
                ModelTurnOutcome outcome = await _model.StreamTurnAsync(
                    request,
                    delta =>
                    {
                        if (stepTtfbMs < 0 && !string.IsNullOrEmpty(delta))
                        {
                            stepTtfbMs = modelSw.ElapsedMilliseconds;
                            if (firstTtfbMs < 0)
                                firstTtfbMs = stepTtfbMs;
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
                        }
                        catch (Exception parseEx)
                        {
                            _telemetry.RecordEvent("wire.parse_error", currentTurn.TurnId, new Dictionary<string, object?>
                            {
                                ["step"] = step + 1,
                                ["error"] = parseEx.Message,
                                ["raw_wire"] = stepRawWire.ToString()
                            });
                            throw;
                        }
                    },
                    turnCt).ConfigureAwait(false);

                modelSw.Stop();
                lastModelRttSeconds = modelSw.Elapsed.TotalSeconds;

                if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                    return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                IReadOnlyList<WireCommand> trailing;
                try
                {
                    trailing = parser.Finish();
                }
                catch (Exception parseEx)
                {
                    _telemetry.RecordEvent("wire.parse_error", currentTurn.TurnId, new Dictionary<string, object?>
                    {
                        ["step"] = step + 1,
                        ["error"] = parseEx.Message,
                        ["raw_wire"] = stepRawWire.ToString()
                    });
                    throw;
                }
                if (trailing.Count > 0)
                    ProcessStreamedCommands(trailing);

                _telemetry.RecordEvent("model.turn", currentTurn.TurnId, new Dictionary<string, object?>
                {
                    ["step"] = step + 1,
                    ["is_continuation"] = isContinuation,
                    ["ttfb_ms"] = stepTtfbMs >= 0 ? stepTtfbMs : modelSw.ElapsedMilliseconds,
                    ["model_ms"] = modelSw.ElapsedMilliseconds,
                    ["status"] = outcome.Status,
                    ["response_id"] = outcome.ResponseId,
                    ["images_count"] = nextImages.Count,
                    ["commands_parsed"] = parsedCommands.Count,
                    ["raw_wire"] = stepRawWire.ToString()
                });

                // Plain text / prose-only reply (zero non-prose Wire commands parsed).
                bool hasNonProseCommands = parsedCommands.Any(static c => c.Action is not ProseNarrationAction);
                if (!hasNonProseCommands)
                {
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

                // Execute parsed commands serially in FIFO order.
                var executedCommands = new List<WireCommand>(parsedCommands.Count);
                var lineResults = new List<WireLineResult>(parsedCommands.Count);
                var batchSayLines = new List<string>();
                var recalledAttachments = new List<FrameAttachment>();
                var explicitAttachments = new List<FrameAttachment>();
                bool anyFailed = false;
                bool batchTruncated = false;
                bool needsPostActionSettle = false;
                bool batchHasObservingCommand = parsedCommands.Any(c => _wire.RequiresPostActionObservation(c.ToolName));
                bool prematureCompletionSuppressed = false;
                bool abortedOnBatchCap = false;
                bool awaitingLauncherVerification = false;
                var rapidBurstState = new AdaptiveWaitController.RapidPressBurstBatchState();
                int batchCommandsRun = 0;
                (double X, double Y)? lastClickImagePoint = null;

                for (int i = 0; i < parsedCommands.Count; i++)
                {
                    if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                        return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

                    WireCommand cmd = parsedCommands[i];

                    if (cmd.Action is ProseNarrationAction)
                    {
                        executedCommands.Add(cmd);
                        continue;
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
                        if (awaitingLauncherVerification)
                            awaitingLauncherVerification = false;
                        executedCommands.Add(cmd);
                        continue;
                    }

                    // PR #32 Issue #29: Deterministic Windows Search (`hotkey search` / `win+s`) focus verification
                    // before firing trailing keyboard/text commands in the same batch.
                    if (awaitingLauncherVerification && SessionCaptureCoordinator.IsLauncherGuardedFollowUp(cmd.Action))
                    {
                        bool? launcherVisible = await _captureCoordinator
                            .VerifySearchLauncherVisibleAsync(_waitController, currentTurn.Epoch, turnCt)
                            .ConfigureAwait(false);
                        if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
                        awaitingLauncherVerification = false;
                        if (launcherVisible == false)
                        {
                            int skippedCount = parsedCommands.Count - i;
                            anyFailed = true;
                            batchTruncated = true;
                            _telemetry.RecordEvent("search_launcher.focus_verification_failed", currentTurn.TurnId, new Dictionary<string, object?>
                            {
                                ["step"] = step + 1,
                                ["aborted_command"] = cmd.ToolName,
                                ["skipped_commands"] = skippedCount
                            });
                            var launcherErr = ToolExecutionResult.Failure(
                                "launcher.focus_verification_failed",
                                SessionCaptureCoordinator.SearchLauncherVerificationFailureDiagnostic);
                            lineResults.Add(new WireLineResult(cmd.RawLine, cmd.ToolName, false, launcherErr.SummaryJson));
                            break;
                        }
                    }
                    else if (awaitingLauncherVerification &&
                             (cmd.Action is ClickAction ||
                              (cmd.Action is HotkeyAction otherHotkey && !SessionCaptureCoordinator.IsSearchLauncherHotkey(otherHotkey))))
                    {
                        awaitingLauncherVerification = false;
                    }

                    // PR #36: Guarded speculative micro-batch watchdog pre-step check for rapid unmodified `press` bursts (>= 3 steps).
                    var preAbort = _waitController.PrepareRapidPressPreStep(
                        rapidBurstState,
                        cmd,
                        parsedCommands,
                        i,
                        _desktop.HeldInputs);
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

                    if (cmd.Action is InvalidCommandAction invalidCmd)
                    {
                        _telemetry.RecordEvent("wire.parse_error", currentTurn.TurnId, new Dictionary<string, object?>
                        {
                            ["step"] = step + 1,
                            ["raw_line"] = cmd.RawLine,
                            ["error"] = invalidCmd.ErrorMessage,
                            ["hint"] = invalidCmd.UsageHint
                        });
                        result = ToolExecutionResult.Failure(
                            "wire.parse_error",
                            $"{invalidCmd.ErrorMessage} {invalidCmd.UsageHint}".Trim());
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
                        result = streamedOverlayResults.TryGetValue(cmd.LineIndex, out var preStarted)
                            ? await preStarted.ConfigureAwait(false)
                            : await _overlayProjector.ExecuteOverlaySafeAsync(cmd, activeFrame, turnCt).ConfigureAwait(false);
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
                        result = ExecuteRecallScreen(recall, recalledAttachments);
                    }
                    else if (cmd.Action is SeeScreenAction see)
                    {
                        if (!ScreenAccessEnabled)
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

                            activeFrame = _captureCoordinator.FinalizeCapturedFrame(captured);
                            SyncTransportPictureGeometryIfNeeded(activeFrame);
                            InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);
                            needsPostActionSettle = false;
                            lastClickImagePoint = null;

                            int seq = _archive.RecordFrame(
                                activeFrame.Jpeg,
                                activeFrame.ImageWidth,
                                activeFrame.ImageHeight,
                                activeFrame.ActiveApp,
                                activeFrame.ActiveWindowTitle,
                                "see_screen",
                                see.HighDetail ? "high_detail" : string.Empty);
                            _telemetry.SaveFrame(currentTurn.TurnId, step + 1, "see_screen", activeFrame.Jpeg);

                            explicitAttachments.Add(new FrameAttachment(
                                activeFrame.Jpeg,
                                activeFrame.ImageWidth,
                                activeFrame.ImageHeight,
                                $"[Screen capture #{seq} | {activeFrame.ActiveApp} | {SafeTitle(activeFrame.ActiveWindowTitle)}]"));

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
                    else if (cmd.Action is ZoomAction zoom)
                    {
                        if (!ScreenAccessEnabled)
                        {
                            result = ToolExecutionResult.Failure("permission.denied", "Screen access is disabled.");
                        }
                        else
                        {
                            if (activeFrame is null)
                            {
                                activeFrame = _captureCoordinator.FinalizeCapturedFrame(
                                    await _desktop.CaptureScreenAsync(highDetail: false, roiOnFullImage: null, turnCt).ConfigureAwait(false));
                            }

                            if (!TryComputeZoomRoi(zoom, activeFrame, _captureCoordinator.LastFullFrameWidth, _captureCoordinator.LastFullFrameHeight, out PixelRect roi))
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

                                activeFrame = _captureCoordinator.FinalizeCapturedFrame(zoomed);
                                InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);
                                needsPostActionSettle = false;
                                lastClickImagePoint = null;

                                int seq = _archive.RecordFrame(
                                    activeFrame.Jpeg,
                                    activeFrame.ImageWidth,
                                    activeFrame.ImageHeight,
                                    activeFrame.ActiveApp,
                                    activeFrame.ActiveWindowTitle,
                                    "zoom",
                                    $"{roi.Left},{roi.Top},{roi.Width}x{roi.Height}");
                                _telemetry.SaveFrame(currentTurn.TurnId, step + 1, "zoom", activeFrame.Jpeg);

                                explicitAttachments.Add(new FrameAttachment(
                                    activeFrame.Jpeg,
                                    activeFrame.ImageWidth,
                                    activeFrame.ImageHeight,
                                    $"[Zoom #{seq} roi=({roi.Left},{roi.Top},{roi.Width}x{roi.Height}) on {activeFrame.EffectiveFullWidth}x{activeFrame.EffectiveFullHeight}]"));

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
                    else if (cmd.Action is WaitAction wait)
                    {
                        totalToolCalls++;
                        int waitMs = Math.Clamp(wait.Milliseconds, 0, 30_000);
                        if (activeFrame is not null && ScreenAccessEnabled)
                        {
                            UpdateSnapshot(s => s with
                            {
                                State = AgentSessionState.Observing,
                                StatusText = $"Waiting {waitMs}ms..."
                            });

                            var waitSw = Stopwatch.StartNew();
                            var (settledFrame, changed, settled) = await _desktop.WaitForEarlyExitAsync(activeFrame, waitMs, turnCt).ConfigureAwait(false);
                            waitSw.Stop();
                            totalCaptureMs += waitSw.ElapsedMilliseconds;

                            activeFrame = _captureCoordinator.FinalizeCapturedFrame(settledFrame);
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
                                "wait",
                                changed ? "changed" : "unchanged");
                            _telemetry.SaveFrame(currentTurn.TurnId, step + 1, "wait", activeFrame.Jpeg);

                            explicitAttachments.Add(new FrameAttachment(
                                activeFrame.Jpeg,
                                activeFrame.ImageWidth,
                                activeFrame.ImageHeight,
                                BuildFrameCaption(activeFrame, seq, changed, settled, clickPoint: null)));

                            result = ToolExecutionResult.Success(
                                JsonSerializer.Serialize(new
                                {
                                    ok = true,
                                    waited_ms = waitMs,
                                    visual_change = changed,
                                    settled
                                }),
                                visualChange: changed,
                                explicitFrame: activeFrame);
                        }
                        else
                        {
                            if (waitMs > 0)
                                await SleepCheckingEpochAsync(waitMs, currentTurn.Epoch, turnCt).ConfigureAwait(false);

                            result = ToolExecutionResult.Success(JsonSerializer.Serialize(new
                            {
                                ok = true,
                                waited_ms = waitMs,
                                visual_change = false,
                                settled = true
                            }));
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
                            // Pre-action guard 3: User takeover detection via GetLastInputTick.
                            uint currentTick = _desktop.GetLastInputTick();
                            if (currentTick != lastKnownInputTick)
                            {
                                currentTurn.InterruptReason = "user.interrupted";
                                _telemetry.RecordEvent("turn.user_interrupted", currentTurn.TurnId, new Dictionary<string, object?>
                                {
                                    ["step"] = step + 1,
                                    ["tool"] = cmd.ToolName,
                                    ["previous_tick"] = lastKnownInputTick,
                                    ["current_tick"] = currentTick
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
                                InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);
                            }

                            CapturedFrame frameForAction = activeFrame ?? CreateSyntheticEmptyFrame(_desktop);
                            totalToolCalls++;

                            // PR #25: plain left-click dismisses hit desktop `ink text1` pill before/alongside click.
                            if (cmd.Action is ClickAction clickAct &&
                                string.Equals(clickAct.Button, "left", StringComparison.OrdinalIgnoreCase) &&
                                anchoredImagePoint is { } clickAnchorImg)
                            {
                                _overlayProjector.TryDismissDesktopInkTextAtSafe(clickAnchorImg.X, clickAnchorImg.Y, activeFrame);
                            }

                            // PR #32 Issue #29: track executed external OS actions & immediately invalidate prewarmed frames.
                            bool isExternalOsAction = SessionCaptureCoordinator.IsExternalOsAction(cmd.Action);
                            int? recordedExternalIdx = null;
                            if (isExternalOsAction)
                            {
                                lock (_externalActionGate)
                                {
                                    _activeTurnExecutedExternalAction = true;
                                    _activeTurnExternalActionDescriptions.Add(
                                        SessionCaptureCoordinator.FormatCompactExternalActionDescription(cmd.Action));
                                    recordedExternalIdx = _activeTurnExternalActionDescriptions.Count - 1;
                                }
                                _captureCoordinator.RecordExternalOsActionExecuted();
                            }

                            try
                            {
                                result = await _desktop.ExecuteDesktopActionAsync(
                                    cmd,
                                    frameForAction,
                                    anchoredPixel,
                                    anchoredImagePoint,
                                    turnCt).ConfigureAwait(false);
                            }
                            catch
                            {
                                if (recordedExternalIdx is { } failedIdx)
                                {
                                    lock (_externalActionGate)
                                    {
                                        if (failedIdx < _activeTurnExternalActionDescriptions.Count)
                                            _activeTurnExternalActionDescriptions.RemoveAt(failedIdx);
                                        if (_activeTurnExternalActionDescriptions.Count == 0)
                                            _activeTurnExecutedExternalAction = false;
                                    }
                                }
                                throw;
                            }

                            if (isExternalOsAction)
                            {
                                if (result.Ok)
                                {
                                    _captureCoordinator.RecordExternalOsActionExecuted();
                                }
                                else if (recordedExternalIdx is { } errIdx)
                                {
                                    lock (_externalActionGate)
                                    {
                                        if (errIdx < _activeTurnExternalActionDescriptions.Count)
                                            _activeTurnExternalActionDescriptions.RemoveAt(errIdx);
                                        if (_activeTurnExternalActionDescriptions.Count == 0)
                                            _activeTurnExecutedExternalAction = false;
                                    }
                                }
                            }

                            // Record tick immediately after our own action so injected input is not treated as user takeover.
                            lastKnownInputTick = _desktop.GetLastInputTick();

                            if (result.Ok)
                            {
                                if (cmd.Action is HotkeyAction executedHotkey && SessionCaptureCoordinator.IsSearchLauncherHotkey(executedHotkey))
                                    awaitingLauncherVerification = true;

                                if (cmd.Action is MoveAction)
                                {
                                    if (result.LandedPixel is { } movedPx)
                                    {
                                        anchoredPixel = movedPx;
                                        anchoredImagePoint = result.LandedImagePoint ?? anchoredImagePoint;
                                        anchorApp = preActionApp;
                                        anchorWindowTitle = preActionTitle;
                                        await SafeShowAgentCursorAsync(movedPx, clickPulse: false, activeFrame, turnCt).ConfigureAwait(false);
                                    }
                                }
                                else if (cmd.Action is ClickAction)
                                {
                                    DesktopPixel? clickPx = result.LandedPixel ?? anchoredPixel;
                                    (double X, double Y)? clickImg = result.LandedImagePoint ?? anchoredImagePoint;
                                    if (clickPx is { } px)
                                        await SafeShowAgentCursorAsync(px, clickPulse: true, activeFrame, turnCt).ConfigureAwait(false);
                                    if (clickImg is { } pt)
                                        lastClickImagePoint = pt;

                                    if (result.LandedPixel is { } updatedPx)
                                    {
                                        anchoredPixel = updatedPx;
                                        anchoredImagePoint = clickImg;
                                        anchorApp = _desktop.ActiveAppName;
                                        anchorWindowTitle = _desktop.ActiveWindowTitle;
                                    }
                                }
                                else if (cmd.Action is HoldAction)
                                {
                                    DesktopPixel? holdPx = result.LandedPixel ?? anchoredPixel;
                                    if (holdPx is { } px)
                                    {
                                        anchoredPixel = px;
                                        anchoredImagePoint = result.LandedImagePoint ?? anchoredImagePoint;
                                        anchorApp = _desktop.ActiveAppName;
                                        anchorWindowTitle = _desktop.ActiveWindowTitle;
                                        await SafeShowAgentCursorAsync(px, clickPulse: true, activeFrame, turnCt).ConfigureAwait(false);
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
                                    activeFrame = _captureCoordinator.FinalizeCapturedFrame(returnedFrame);
                                    SyncTransportPictureGeometryIfNeeded(activeFrame);
                                    InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);
                                    explicitAttachments.Add(new FrameAttachment(
                                        activeFrame.Jpeg,
                                        activeFrame.ImageWidth,
                                        activeFrame.ImageHeight,
                                        $"[Frame | {activeFrame.ActiveApp} | {SafeTitle(activeFrame.ActiveWindowTitle)}]"));
                                }

                                if (result.RecalledFrames is { Count: > 0 } extraRecalled)
                                    recalledAttachments.AddRange(extraRecalled);
                            }
                        }
                    }
                    else
                    {
                        result = ToolExecutionResult.Failure("tool.unsupported", $"Unsupported tool '{cmd.ToolName}'.");
                    }

                    toolSw.Stop();
                    totalToolExecMs += toolSw.ElapsedMilliseconds;

                    executedCommands.Add(cmd);
                    lineResults.Add(new WireLineResult(cmd.RawLine, cmd.ToolName, result.Ok, result.SummaryJson));

                    _telemetry.RecordEvent("tool.exec", currentTurn.TurnId, new Dictionary<string, object?>
                    {
                        ["step"] = step + 1,
                        ["tool"] = cmd.ToolName,
                        ["raw_line"] = cmd.RawLine,
                        ["ok"] = result.Ok,
                        ["code"] = result.Code,
                        ["summary"] = result.SummaryJson,
                        ["tool_exec_ms"] = toolSw.ElapsedMilliseconds,
                        ["mutates_desktop"] = result.MutatesDesktop
                    });

                    // Batch failure truncation: stop executing remaining commands in this batch.
                    if (!result.Ok)
                    {
                        anyFailed = true;
                        if (i + 1 < parsedCommands.Count)
                            batchTruncated = true;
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

                // Track consecutive pure parse-error self-correction retries (cap at 2 to prevent infinite syntax loops).
                bool onlyParseErrors = executedCommands.Count > 0 &&
                                       executedCommands.All(static c => c.Action is InvalidCommandAction or SayAction or DoneAction or ProseNarrationAction) &&
                                       executedCommands.Any(static c => c.Action is InvalidCommandAction);
                if (onlyParseErrors)
                {
                    if (++consecutiveParseErrorSteps > 2)
                    {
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

                // Anti-premature-stop rule (26dfda9).
                bool terminalAllowed = !anyFailed &&
                                       !batchTruncated &&
                                       _wire.IsTerminalDoneAllowedInBatch(executedCommands, anyFailed, batchTruncated);

                if (terminalAllowed)
                {
                    if (_desktop.HeldInputs.Count > 0)
                        await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);

                    string finalSay = batchSayLines.Count > 0
                        ? string.Join("\n", batchSayLines)
                        : string.Empty;

                    if (latestStepProse is not null && string.IsNullOrEmpty(finalSay))
                    {
                        EmitNarration(DesktopOverlayProjector.BuildProseNarrationEvent(
                            text: latestStepProse,
                            isStreaming: false,
                            hasFormalVisualAnswer: turnHasFormalVisualAnswer,
                            isTurnContinuing: false,
                            activeFrame: activeFrame,
                            uncomposedBackdropJpeg: _captureCoordinator.LatestBackdropJpeg));
                    }

                    if (finalSay != lastEmittedSay)
                        EmitSay(finalSay);

                    _tasks.MarkFinishedIfStillActive(turnTaskId);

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

                // Wait for screen settle after desktop mutations and build continuation screenshots
                // (skipped when aborted on batch cap for fast continuation recovery, per macOS 00e911e;
                // uses sequence-aware 32x20 motion stabilization for rapid unmodified keyboard bursts, per PR #36).
                FrameAttachment? settledAttachment = null;
                if (needsPostActionSettle && !abortedOnBatchCap && ScreenAccessEnabled)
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

                    bool isRapidKeyboardBatch = AdaptiveWaitController.IsRapidKeyboardContinuation(
                        executedCommands, _wire, _desktop.HeldInputs);
                    bool usedMotionStabilization = false;
                    if (isRapidKeyboardBatch)
                    {
                        usedMotionStabilization = await _waitController.TryMotionStabilizedSettleAsync(
                            rapidBurstState.BatchBaselineThumb,
                            currentTurn.Epoch,
                            currentTurn.TurnId,
                            turnCt).ConfigureAwait(false);
                    }

                    if (usedMotionStabilization)
                    {
                        settledFrame = await _desktop
                            .CaptureScreenAsync(highDetail: false, roiOnFullImage: null, turnCt)
                            .ConfigureAwait(false);
                        changed = true;
                        settled = true;
                    }
                    else if (activeFrame is not null)
                    {
                        (settledFrame, changed, settled) = await _desktop
                            .WaitForSettleAsync(activeFrame, _options.SettleMaxWaitMs, turnCt)
                            .ConfigureAwait(false);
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

                    // Atomic Issue #35 frame finalization + uncomposed backdrop preservation (#27).
                    activeFrame = _captureCoordinator.FinalizeCapturedFrame(settledFrame);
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

                    // Export continuation JPEG with optional red crosshair without mutating activeFrame.Jpeg or BackdropJpeg.
                    var (continuationJpeg, hasCrosshair) = _captureCoordinator.AnnotateCrosshairIfNeeded(
                        activeFrame, lastClickImagePoint, _options.PointerMarkerEnabled);

                    _telemetry.SaveFrame(
                        currentTurn.TurnId,
                        step + 1,
                        hasCrosshair ? "post_action_crosshair" : "post_action",
                        continuationJpeg);

                    _telemetry.RecordEvent("capture.settle", currentTurn.TurnId, new Dictionary<string, object?>
                    {
                        ["step"] = step + 1,
                        ["capture_ms"] = settleSw.ElapsedMilliseconds,
                        ["changed"] = changed,
                        ["settled"] = settled,
                        ["frame_seq"] = seq,
                        ["has_crosshair"] = hasCrosshair,
                        ["motion_stabilized"] = usedMotionStabilization
                    });

                    settledAttachment = new FrameAttachment(
                        continuationJpeg,
                        activeFrame.ImageWidth,
                        activeFrame.ImageHeight,
                        BuildFrameCaption(activeFrame, seq, changed, settled, lastClickImagePoint));
                    lastClickImagePoint = null;
                }
                else if (lastClickImagePoint is { } pendingClick &&
                         explicitAttachments.Count > 0 &&
                         _options.PointerMarkerEnabled &&
                         activeFrame is not null)
                {
                    FrameAttachment last = explicitAttachments[^1];
                    var synthetic = activeFrame with { Jpeg = last.Jpeg, ImageWidth = last.Width, ImageHeight = last.Height };
                    var (annotated, hasCrosshair) = _captureCoordinator.AnnotateCrosshairIfNeeded(synthetic, pendingClick, _options.PointerMarkerEnabled);
                    if (hasCrosshair)
                        explicitAttachments[^1] = last with { Jpeg = annotated };
                    lastClickImagePoint = null;
                }

                List<FrameAttachment> continuationImages = SessionCaptureCoordinator.SelectContinuationScreenshots(
                    recalledAttachments,
                    explicitAttachments,
                    settledAttachment,
                    Math.Max(1, _options.MaxContinuationScreenshots));

                bool hasScreenshot = continuationImages.Count > 0;
                bool recalledOnly = hasScreenshot &&
                                    recalledAttachments.Count > 0 &&
                                    explicitAttachments.Count == 0 &&
                                    settledAttachment is null;
                string? screenshotCaption = hasScreenshot ? continuationImages[^1].Caption : null;

                nextUserText = _wire.FormatWireResults(
                    lineResults,
                    hasScreenshot: hasScreenshot,
                    screenshotCaption: screenshotCaption,
                    screenshotCount: continuationImages.Count,
                    recalledOnly: recalledOnly,
                    heldInputs: _desktop.HeldInputs);
                if (prematureCompletionSuppressed)
                {
                    nextUserText += "\n[Notice: premature say/task.finish/done from your previous action turn was suppressed. Inspect the attached fresh screenshot carefully to verify the actual screen state; if the goal is not yet achieved, emit the next action commands, and only once verified emit say + task.finish + done.]";
                }
                nextImages = continuationImages;
                isContinuation = true;
            }

            // Budget exhaustion (51883f5): ONE final summary-only turn with 0 tools enabled (["say", "done"]).
            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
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
                _overlayProjector.DescribeVisibleOverlays());

            string summaryUserPrompt =
                $"{nextUserText}\n\n[BUDGET_EXHAUSTED] Maximum step budget ({maxSteps}) reached. Do NOT emit any desktop, screen, overlay, memory, or recall tools. Summarize what was done and what remains using only `say` and `done`.";

            var summaryRequest = new ModelTurnRequest(
                Instructions: summaryInstructions,
                UserText: summaryUserPrompt,
                Images: nextImages,
                IsContinuation: true);

            IWireStreamParser summaryParser = _wire.CreateStreamParser();
            var summarySayLines = new List<string>();
            int summaryNonSayCommands = 0;
            ModelTurnOutcome summaryOutcome = await _model.StreamTurnAsync(
                summaryRequest,
                delta =>
                {
                    if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                        return;

                    foreach (WireCommand cmd in summaryParser.Feed(delta))
                    {
                        if (cmd.Action is SayAction say)
                            summarySayLines.Add(say.Text);
                        else
                            summaryNonSayCommands++;
                    }
                },
                turnCt).ConfigureAwait(false);

            if (!IsCurrentTurn(currentTurn.Epoch, turnCt))
                return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);

            foreach (WireCommand cmd in summaryParser.Finish())
            {
                if (cmd.Action is SayAction say)
                    summarySayLines.Add(say.Text);
                else
                    summaryNonSayCommands++;
            }

            string budgetSummary = summarySayLines.Count > 0
                ? string.Join("\n", summarySayLines)
                : (summaryNonSayCommands == 0 && !string.IsNullOrWhiteSpace(summaryOutcome.FullText) && !LooksLikeToolOnlyOutput(summaryOutcome.FullText)
                    ? summaryOutcome.FullText.Trim()
                    : $"Reached the maximum step budget ({maxSteps} steps) for this turn. Stopped safely without executing further actions.");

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
        catch (OperationCanceledException) when (currentTurn.Cts.IsCancellationRequested || currentTurn.Epoch != TurnEpoch)
        {
            return BuildInterruptedReport(currentTurn, stepsExecuted, totalToolCalls, turnStopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            ClearActiveTurnExternalActionState();
            _telemetry.RecordEvent("turn.error", currentTurn.TurnId, new Dictionary<string, object?>
            {
                ["error"] = ex.Message,
                ["step"] = stepsExecuted,
                ["turn_done_ms"] = turnStopwatch.ElapsedMilliseconds
            });

            if (currentTurn.Epoch == TurnEpoch)
            {
                UpdateSnapshot(s => s with
                {
                    State = AgentSessionState.Error,
                    StatusText = $"Error: {ex.Message}",
                    HeldInputs = _desktop.HeldInputs.ToArray()
                });
            }

            return new AgentTurnReport(
                TurnId: currentTurn.TurnId,
                Completed: false,
                Interrupted: false,
                BudgetExhausted: false,
                FinalSay: string.Empty,
                StepsExecuted: stepsExecuted,
                ToolCallsExecuted: totalToolCalls,
                StopReason: $"error:{ex.Message}");
        }
        finally
        {
            // Out-of-queue held-input safety (cb87e0a): ALWAYS release held inputs on turn exit.
            if (lockAcquired)
            {
                if (_desktop.HeldInputs.Count > 0)
                    await SafeReleaseAllHeldInputsAsync().ConfigureAwait(false);
                await SafeHideAgentCursorAsync().ConfigureAwait(false);
            }

            lock (_turnControlGate)
            {
                if (ReferenceEquals(_activeTurn, currentTurn))
                    _activeTurn = null;
            }

            currentTurn.Cts.Dispose();

            if (lockAcquired)
                _turnExecutionLock.Release();
        }
    }

    public async Task InterruptAsync(string reason = "user_stop")
    {
        TurnRunState? active;
        lock (_turnControlGate)
        {
            _ = HandleInterruptedExternalActionsIfNeeded();
            _epochCoordinator.Advance();
            active = _activeTurn;
            if (active is not null)
            {
                active.InterruptReason ??= reason;
                _activeTurn = null;
            }
        }

        if (active is not null)
            TryCancel(active.Cts);
        _model.CancelInFlightTurn();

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

    public void ResetSession(bool rotateCacheKey = false)
    {
        TurnRunState? active;
        lock (_turnControlGate)
        {
            _epochCoordinator.Advance();
            active = _activeTurn;
            if (active is not null)
            {
                active.InterruptReason ??= "session_reset";
                _activeTurn = null;
            }
        }

        if (active is not null)
            TryCancel(active.Cts);

        lock (_externalActionGate)
        {
            _activeTurnExecutedExternalAction = false;
            _activeTurnExternalActionDescriptions.Clear();
            _lastInterruptedActionSummary = null;
        }
        _lastSyncedPictureWidth = 0;
        _lastSyncedPictureHeight = 0;
        _lastSyncedPointsPerPixel = null;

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
        TurnRunState? active;
        lock (_turnControlGate)
        {
            _epochCoordinator.Advance();
            active = _activeTurn;
            if (active is not null)
            {
                active.InterruptReason ??= "disposed";
                _activeTurn = null;
            }
        }

        if (active is not null)
            TryCancel(active.Cts);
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
        long turnDoneMs)
    {
        ClearActiveTurnExternalActionState();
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
            UpdateSnapshot(s => s with
            {
                State = AgentSessionState.Idle,
                StatusText = budgetExhausted ? "Step budget reached" : "Ready",
                LiveSayText = finalSay,
                StepCount = stepsExecuted,
                VoiceActive = false,
                HeldInputs = Array.Empty<string>()
            });
        }

        return new AgentTurnReport(
            TurnId: turn.TurnId,
            Completed: completed,
            Interrupted: false,
            BudgetExhausted: budgetExhausted,
            FinalSay: finalSay,
            StepsExecuted: stepsExecuted,
            ToolCallsExecuted: totalToolCalls,
            StopReason: stopReason);
    }

    private AgentTurnReport BuildInterruptedReport(
        TurnRunState turn,
        int stepsExecuted,
        int totalToolCalls,
        long turnDoneMs)
    {
        string reason = turn.InterruptReason ?? "cancelled";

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
            StopReason: reason);
    }

    private bool IsCurrentTurn(long epoch, CancellationToken ct) =>
        !_disposed && !ct.IsCancellationRequested && epoch == TurnEpoch;

    private bool CommandForcesContinuation(WireCommand cmd) =>
        _wire.RequiresPostActionObservation(cmd.ToolName) || !_wire.IsOverlayTool(cmd.ToolName);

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
            string summary = _memory.PatchMemory(action.FileName, action.Content, action.Mode);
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
        List<FrameAttachment> recalledAttachments)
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

            IReadOnlyList<FrameAttachment> frames = _archive.RecallFrames(action);
            if (frames.Count > 0)
                recalledAttachments.AddRange(frames);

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

    public void ClearPrefetchedFrame() => _captureCoordinator.InvalidatePrewarmedFrames();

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

    private void EmitSay(string text)
    {
        UpdateSnapshot(s => s with { LiveSayText = text });
        SayUpdated?.Invoke(text);
    }

    private void EmitNarration(ProseNarrationEvent narration) =>
        NarrationUpdated?.Invoke(narration);

    private void UpdateSnapshot(Func<AgentHudSnapshot, AgentHudSnapshot> transform)
    {
        AgentHudSnapshot next;
        lock (_snapshotGate)
        {
            next = transform(_snapshot);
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

    private async Task SafeShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CapturedFrame? activeFrame, CancellationToken ct)
    {
        try
        {
            await _overlay.ShowAgentCursorAsync(pixel, clickPulse, activeFrame, ct).ConfigureAwait(false);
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
        ReadClipboardAction or WriteClipboardAction;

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
                !firstToken.Equals("wait", StringComparison.OrdinalIgnoreCase) &&
                !firstToken.Equals("recall_screen", StringComparison.OrdinalIgnoreCase) &&
                !firstToken.Equals("read_memory", StringComparison.OrdinalIgnoreCase) &&
                !firstToken.Equals("patch_memory", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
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
