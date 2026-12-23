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
    /// <summary>Inter-command transition pacing (80ms after click/hotkey, 30ms between consecutive press/text).</summary>
    public bool EnableInterCommandPacing { get; set; } = true;
    public int ClickOrHotkeySettleMs { get; set; } = 80;
    public int KeystrokeSettleMs { get; set; } = 30;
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

    private sealed record PrefetchedFrame(CapturedFrame Frame, DateTimeOffset CapturedAtUtc);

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
    private readonly Func<byte[], int, int, double, double, byte[]>? _crosshairAnnotator;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Stopwatch _sessionClock = Stopwatch.StartNew();
    private readonly TaskQueueState _tasks = new();

    public TaskQueueState Tasks => _tasks;

    private readonly object _turnControlGate = new();
    private readonly object _snapshotGate = new();
    private readonly object _prefetchGate = new();
    private readonly SemaphoreSlim _turnExecutionLock = new(1, 1);

    private TurnRunState? _activeTurn;
    private PrefetchedFrame? _prefetchedFrame;
    private CapturedFrame? _latestCapturedFrame;
    private AgentHudSnapshot _snapshot;
    private long _turnEpoch;
    private int _turnCounter;
    private bool _screenAccessEnabled = true;
    private bool _desktopControlEnabled;
    private bool _disposed;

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
        _crosshairAnnotator = crosshairAnnotator;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);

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

    public CapturedFrame? LatestCapturedFrame => Volatile.Read(ref _latestCapturedFrame);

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
            {
                lock (_prefetchGate)
                    _prefetchedFrame = null;
            }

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

    public long TurnEpoch => Interlocked.Read(ref _turnEpoch);

    public bool HasActiveTurn
    {
        get
        {
            lock (_turnControlGate)
                return _activeTurn is not null;
        }
    }

    public async Task PreFetchVoiceFrameAsync(CancellationToken ct = default)
    {
        if (!ScreenAccessEnabled)
        {
            lock (_prefetchGate)
                _prefetchedFrame = null;
            return;
        }

        var sw = Stopwatch.StartNew();
        CapturedFrame frame = await _desktop.CaptureScreenAsync(highDetail: false, roiOnFullImage: null, ct).ConfigureAwait(false);
        sw.Stop();

        DateTimeOffset capturedAt = _clock();
        if (!ScreenAccessEnabled)
            return;

        lock (_prefetchGate)
            _prefetchedFrame = new PrefetchedFrame(frame, capturedAt);

        _telemetry.RecordEvent("voice.prefetch_frame", Snapshot.TurnId, new Dictionary<string, object?>
        {
            ["frame_id"] = frame.FrameId,
            ["width"] = frame.ImageWidth,
            ["height"] = frame.ImageHeight,
            ["app"] = frame.ActiveApp,
            ["capture_ms"] = sw.ElapsedMilliseconds
        });
    }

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

        lock (_turnControlGate)
        {
            previousTurn = _activeTurn;
            if (previousTurn is not null)
                previousTurn.InterruptReason ??= "new_turn";

            long nextEpoch = Interlocked.Increment(ref _turnEpoch);
            int nextTurnId = Interlocked.Increment(ref _turnCounter);
            var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            currentTurn = new TurnRunState(nextEpoch, nextTurnId, cts);
            _activeTurn = currentTurn;
        }

        if (previousTurn is not null)
        {
            TryCancel(previousTurn.Cts);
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
            try { _overlay.ClearDesktopInkTexts(); } catch { }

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

            // Capture initial frame (or reuse fresh prefetched voice frame).
            CapturedFrame? activeFrame = null;
            int lastFullFrameWidth = 0;
            int lastFullFrameHeight = 0;
            List<FrameAttachment> nextImages = [];
            if (ScreenAccessEnabled && _options.EnableAutoCaptureOnTurnStart)
            {
                var captureSw = Stopwatch.StartNew();
                bool reusedPrefetch = false;
                if (fromVoice && TryConsumeFreshPrefetchedFrame(out CapturedFrame? prefetched, out double ageMs))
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

                RecordFullFrameDimensions(activeFrame!, ref lastFullFrameWidth, ref lastFullFrameHeight);
                Volatile.Write(ref _latestCapturedFrame, activeFrame);

                int seq = _archive.RecordFrame(
                    activeFrame!.Jpeg,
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
                    _overlay.DescribeVisibleOverlays());

                string? focusedUiSummary = null;
                if (ScreenAccessEnabled)
                {
                    try { focusedUiSummary = await _desktop.InspectFocusedUiAsync(turnCt).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch { /* Best-effort UIA context; never block the turn. */ }
                }

                PixelRect? composerPictureRect = ComputeComposerPictureRect(_desktop.GetComposerExclusionRect(), activeFrame);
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
                    multiDisplaySummary: _desktop.DescribeMultiDisplayTopology());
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
                                EmitNarration(new ProseNarrationEvent(
                                    Text: trimmedProse,
                                    IsStreaming: true,
                                    HasFormalVisualAnswer: turnHasFormalVisualAnswer,
                                    IsTurnContinuing: true,
                                    BackdropFrame: activeFrame));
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
                                    var overlayRes = await ExecuteOverlaySafeAsync(overlayCmd, overlayFrame, turnCt).ConfigureAwait(false);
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
                        EmitNarration(new ProseNarrationEvent(
                            Text: plainText,
                            IsStreaming: false,
                            HasFormalVisualAnswer: turnHasFormalVisualAnswer,
                            IsTurnContinuing: false,
                            BackdropFrame: activeFrame));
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
                        executedCommands.Add(cmd);
                        continue;
                    }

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
                            : await ExecuteOverlaySafeAsync(cmd, activeFrame, turnCt).ConfigureAwait(false);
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

                            activeFrame = captured;
                            Volatile.Write(ref _latestCapturedFrame, captured);
                            RecordFullFrameDimensions(captured, ref lastFullFrameWidth, ref lastFullFrameHeight);
                            InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);
                            needsPostActionSettle = false;
                            lastClickImagePoint = null;

                            int seq = _archive.RecordFrame(
                                captured.Jpeg,
                                captured.ImageWidth,
                                captured.ImageHeight,
                                captured.ActiveApp,
                                captured.ActiveWindowTitle,
                                "see_screen",
                                see.HighDetail ? "high_detail" : string.Empty);
                            _telemetry.SaveFrame(currentTurn.TurnId, step + 1, "see_screen", captured.Jpeg);

                            explicitAttachments.Add(new FrameAttachment(
                                captured.Jpeg,
                                captured.ImageWidth,
                                captured.ImageHeight,
                                $"[Screen capture #{seq} | {captured.ActiveApp} | {SafeTitle(captured.ActiveWindowTitle)}]"));

                            result = ToolExecutionResult.Success(
                                JsonSerializer.Serialize(new
                                {
                                    ok = true,
                                    seq,
                                    width = captured.ImageWidth,
                                    height = captured.ImageHeight,
                                    app = captured.ActiveApp,
                                    window = captured.ActiveWindowTitle
                                }),
                                explicitFrame: captured);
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
                                activeFrame = await _desktop.CaptureScreenAsync(highDetail: false, roiOnFullImage: null, turnCt).ConfigureAwait(false);
                                RecordFullFrameDimensions(activeFrame, ref lastFullFrameWidth, ref lastFullFrameHeight);
                            }

                            if (!TryComputeZoomRoi(zoom, activeFrame, lastFullFrameWidth, lastFullFrameHeight, out PixelRect roi))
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

                                activeFrame = zoomed;
                                Volatile.Write(ref _latestCapturedFrame, zoomed);
                                InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);
                                needsPostActionSettle = false;
                                lastClickImagePoint = null;

                                int seq = _archive.RecordFrame(
                                    zoomed.Jpeg,
                                    zoomed.ImageWidth,
                                    zoomed.ImageHeight,
                                    zoomed.ActiveApp,
                                    zoomed.ActiveWindowTitle,
                                    "zoom",
                                    $"{roi.Left},{roi.Top},{roi.Width}x{roi.Height}");
                                _telemetry.SaveFrame(currentTurn.TurnId, step + 1, "zoom", zoomed.Jpeg);

                                explicitAttachments.Add(new FrameAttachment(
                                    zoomed.Jpeg,
                                    zoomed.ImageWidth,
                                    zoomed.ImageHeight,
                                    $"[Zoom #{seq} roi=({roi.Left},{roi.Top},{roi.Width}x{roi.Height}) on {zoomed.EffectiveFullWidth}x{zoomed.EffectiveFullHeight}]"));

                                result = ToolExecutionResult.Success(
                                    JsonSerializer.Serialize(new
                                    {
                                        ok = true,
                                        seq,
                                        roi = new { left = roi.Left, top = roi.Top, width = roi.Width, height = roi.Height },
                                        width = zoomed.ImageWidth,
                                        height = zoomed.ImageHeight
                                    }),
                                    explicitFrame: zoomed);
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

                            activeFrame = settledFrame;
                            Volatile.Write(ref _latestCapturedFrame, settledFrame);
                            RecordFullFrameDimensions(settledFrame, ref lastFullFrameWidth, ref lastFullFrameHeight);
                            if (changed)
                                InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);

                            needsPostActionSettle = false;

                            int seq = _archive.RecordFrame(
                                settledFrame.Jpeg,
                                settledFrame.ImageWidth,
                                settledFrame.ImageHeight,
                                settledFrame.ActiveApp,
                                settledFrame.ActiveWindowTitle,
                                "wait",
                                changed ? "changed" : "unchanged");
                            _telemetry.SaveFrame(currentTurn.TurnId, step + 1, "wait", settledFrame.Jpeg);

                            explicitAttachments.Add(new FrameAttachment(
                                settledFrame.Jpeg,
                                settledFrame.ImageWidth,
                                settledFrame.ImageHeight,
                                BuildFrameCaption(settledFrame, seq, changed, settled, clickPoint: null)));

                            result = ToolExecutionResult.Success(
                                JsonSerializer.Serialize(new
                                {
                                    ok = true,
                                    waited_ms = waitMs,
                                    visual_change = changed,
                                    settled
                                }),
                                visualChange: changed,
                                explicitFrame: settledFrame);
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
                                try
                                {
                                    _overlay.TryDismissDesktopInkTextAt(clickAnchorImg.X, clickAnchorImg.Y, activeFrame);
                                }
                                catch { }
                            }

                            result = await _desktop.ExecuteDesktopActionAsync(
                                cmd,
                                frameForAction,
                                anchoredPixel,
                                anchoredImagePoint,
                                turnCt).ConfigureAwait(false);

                            // Record tick immediately after our own action so injected input is not treated as user takeover.
                            lastKnownInputTick = _desktop.GetLastInputTick();

                            if (result.Ok)
                            {
                                if (cmd.Action is MoveAction)
                                {
                                    if (result.LandedPixel is { } movedPx)
                                    {
                                        anchoredPixel = movedPx;
                                        anchoredImagePoint = result.LandedImagePoint ?? anchoredImagePoint;
                                        anchorApp = preActionApp;
                                        anchorWindowTitle = preActionTitle;
                                        await SafeShowAgentCursorAsync(movedPx, clickPulse: false, turnCt).ConfigureAwait(false);
                                    }
                                }
                                else if (cmd.Action is ClickAction)
                                {
                                    DesktopPixel? clickPx = result.LandedPixel ?? anchoredPixel;
                                    (double X, double Y)? clickImg = result.LandedImagePoint ?? anchoredImagePoint;
                                    if (clickPx is { } px)
                                        await SafeShowAgentCursorAsync(px, clickPulse: true, turnCt).ConfigureAwait(false);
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
                                        await SafeShowAgentCursorAsync(px, clickPulse: true, turnCt).ConfigureAwait(false);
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
                                    activeFrame = returnedFrame;
                                    InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);
                                    explicitAttachments.Add(new FrameAttachment(
                                        returnedFrame.Jpeg,
                                        returnedFrame.ImageWidth,
                                        returnedFrame.ImageHeight,
                                        $"[Frame | {returnedFrame.ActiveApp} | {SafeTitle(returnedFrame.ActiveWindowTitle)}]"));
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

                    // Inter-command transition pacing (aligned with macOS 9d392ed & 00e911e):
                    // 80ms after click/hotkey, 30ms between consecutive press/text, 0ms for pointer chaining and waits.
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
                        EmitNarration(new ProseNarrationEvent(
                            Text: latestStepProse,
                            IsStreaming: false,
                            HasFormalVisualAnswer: turnHasFormalVisualAnswer,
                            IsTurnContinuing: false,
                            BackdropFrame: activeFrame));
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
                    EmitNarration(new ProseNarrationEvent(
                        Text: latestStepProse,
                        IsStreaming: false,
                        HasFormalVisualAnswer: turnHasFormalVisualAnswer,
                        IsTurnContinuing: true,
                        BackdropFrame: activeFrame));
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
                // (skipped when aborted on batch cap for fast continuation recovery, per macOS 00e911e).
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

                    if (activeFrame is not null)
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

                    activeFrame = settledFrame;
                    Volatile.Write(ref _latestCapturedFrame, settledFrame);
                    RecordFullFrameDimensions(settledFrame, ref lastFullFrameWidth, ref lastFullFrameHeight);
                    InvalidateAnchor(ref anchoredPixel, ref anchoredImagePoint, ref anchorApp, ref anchorWindowTitle);

                    // Archive the clean (unannotated) frame.
                    int seq = _archive.RecordFrame(
                        settledFrame.Jpeg,
                        settledFrame.ImageWidth,
                        settledFrame.ImageHeight,
                        settledFrame.ActiveApp,
                        settledFrame.ActiveWindowTitle,
                        "post_action",
                        changed ? "changed" : "settled");

                    // Export continuation JPEG with optional red crosshair without mutating settledFrame.Jpeg.
                    byte[] continuationJpeg = AnnotateCrosshairIfNeeded(settledFrame, lastClickImagePoint);
                    bool hasCrosshair = lastClickImagePoint is not null && _crosshairAnnotator is not null;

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
                        ["has_crosshair"] = hasCrosshair
                    });

                    settledAttachment = new FrameAttachment(
                        continuationJpeg,
                        settledFrame.ImageWidth,
                        settledFrame.ImageHeight,
                        BuildFrameCaption(settledFrame, seq, changed, settled, lastClickImagePoint));
                    lastClickImagePoint = null;
                }
                else if (lastClickImagePoint is { } pendingClick &&
                         explicitAttachments.Count > 0 &&
                         _crosshairAnnotator is not null)
                {
                    FrameAttachment last = explicitAttachments[^1];
                    byte[] annotated = _crosshairAnnotator(last.Jpeg, last.Width, last.Height, pendingClick.X, pendingClick.Y);
                    if (annotated is { Length: > 0 })
                        explicitAttachments[^1] = last with { Jpeg = annotated };
                    lastClickImagePoint = null;
                }

                List<FrameAttachment> continuationImages = SelectContinuationScreenshots(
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
                _overlay.DescribeVisibleOverlays());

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
            Interlocked.Increment(ref _turnEpoch);
            active = _activeTurn;
            if (active is not null)
            {
                active.InterruptReason ??= reason;
                _activeTurn = null;
            }
        }

        if (active is not null)
            TryCancel(active.Cts);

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

    public void ResetSession()
    {
        TurnRunState? active;
        lock (_turnControlGate)
        {
            Interlocked.Increment(ref _turnEpoch);
            active = _activeTurn;
            if (active is not null)
            {
                active.InterruptReason ??= "session_reset";
                _activeTurn = null;
            }
        }

        if (active is not null)
            TryCancel(active.Cts);

        ClearPrefetchedFrame();
        Volatile.Write(ref _latestCapturedFrame, null);

        if (_desktop.HeldInputs.Count > 0)
            _ = SafeReleaseAllHeldInputsAsync();

        _ = SafeHideAgentCursorAsync();
        _overlay.ResetInkBackground();
        _tasks.Clear();
        _model.ResetConversation();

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
            Interlocked.Increment(ref _turnEpoch);
            active = _activeTurn;
            if (active is not null)
            {
                active.InterruptReason ??= "disposed";
                _activeTurn = null;
            }
        }

        if (active is not null)
            TryCancel(active.Cts);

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

    private async Task<ToolExecutionResult> ExecuteOverlaySafeAsync(
        WireCommand cmd,
        CapturedFrame? activeFrame,
        CancellationToken ct)
    {
        try
        {
            return await _overlay.ApplyOverlayAsync(cmd, activeFrame, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolExecutionResult.Failure("overlay.error", ex.Message);
        }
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

    private byte[] AnnotateCrosshairIfNeeded(CapturedFrame frame, (double X, double Y)? clickPoint)
    {
        if (clickPoint is not { } pt || _crosshairAnnotator is null)
            return frame.Jpeg;

        byte[] annotated = _crosshairAnnotator(frame.Jpeg, frame.ImageWidth, frame.ImageHeight, pt.X, pt.Y);
        return annotated is { Length: > 0 } ? annotated : frame.Jpeg;
    }

    private static List<FrameAttachment> SelectContinuationScreenshots(
        List<FrameAttachment> recalled,
        List<FrameAttachment> explicitFrames,
        FrameAttachment? settledFrame,
        int maxCount)
    {
        var combined = new List<FrameAttachment>(recalled.Count + explicitFrames.Count + (settledFrame is null ? 0 : 1));
        combined.AddRange(recalled);
        combined.AddRange(explicitFrames);

        if (settledFrame is null)
        {
            if (combined.Count <= maxCount)
                return combined;
            return combined.Skip(combined.Count - maxCount).ToList();
        }

        if (combined.Count + 1 <= maxCount)
        {
            combined.Add(settledFrame);
            return combined;
        }

        int otherSlots = Math.Max(0, maxCount - 1);
        var selected = otherSlots == 0
            ? new List<FrameAttachment>(1)
            : combined.Skip(combined.Count - otherSlots).ToList();
        selected.Add(settledFrame);
        return selected;
    }

    private bool TryConsumeFreshPrefetchedFrame(out CapturedFrame? frame, out double ageMs)
    {
        frame = null;
        ageMs = double.PositiveInfinity;

        PrefetchedFrame? candidate;
        lock (_prefetchGate)
        {
            candidate = _prefetchedFrame;
            _prefetchedFrame = null;
        }

        if (candidate is null)
            return false;

        ageMs = (_clock() - candidate.CapturedAtUtc).TotalMilliseconds;
        if (ageMs < 0 || ageMs >= _options.PrefetchedFrameMaxAgeMs)
            return false;

        frame = candidate.Frame;
        return true;
    }

    public void ClearPrefetchedFrame()
    {
        lock (_prefetchGate)
            _prefetchedFrame = null;
    }

    internal int ComputeInterCommandPacingMs(WireAction current, WireAction next)
    {
        if (next is WaitAction or SayAction or DoneAction or TaskActivateAction or TaskDismissAction or TaskFinishAction)
            return 0;

        if (current is ClickAction or HotkeyAction)
            return Math.Max(0, _options.ClickOrHotkeySettleMs);

        if (current is PressKeysAction or TextAction && next is PressKeysAction or TextAction)
            return Math.Max(0, _options.KeystrokeSettleMs);

        return 0;
    }

    internal async Task SleepCheckingEpochAsync(int delayMs, long epoch, CancellationToken ct)
    {
        if (delayMs <= 0)
            return;

        const int sliceMs = 50;
        int remaining = delayMs;
        while (remaining > 0)
        {
            if (!IsCurrentTurn(epoch, ct))
                throw new OperationCanceledException(ct);
            int chunk = Math.Min(sliceMs, remaining);
            await Task.Delay(chunk, ct).ConfigureAwait(false);
            remaining -= chunk;
            if (!IsCurrentTurn(epoch, ct))
                throw new OperationCanceledException(ct);
        }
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

    private async Task SafeShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct)
    {
        try
        {
            await _overlay.ShowAgentCursorAsync(pixel, clickPulse, ct).ConfigureAwait(false);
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

    private static void RecordFullFrameDimensions(CapturedFrame frame, ref int fullWidth, ref int fullHeight)
    {
        if (frame.FullImageWidth > 0 && frame.FullImageHeight > 0)
        {
            fullWidth = frame.FullImageWidth;
            fullHeight = frame.FullImageHeight;
        }
        else if (!frame.IsZoomed && frame.ImageWidth > 0 && frame.ImageHeight > 0)
        {
            fullWidth = frame.ImageWidth;
            fullHeight = frame.ImageHeight;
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
