using System.Collections.Concurrent;

namespace Skydive.Core.Tests;

internal static class V163VoiceHoldDecouplingTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestEnvConfigVoiceHoldDefaultFalse(check);
        await TestDefaultOffDoesNotFreezeCommitAndDoubleEscapeResolvesPendingAsync(check);
        await TestVoiceFaultPreservesActiveTurnAndMemoryTrajectoryWhenNoHoldAsync(check);
        await TestContinuationCoalesceHoldAndTimeoutRetainsPendingForLateSteeringAsync(check);
        await TestDiscardTimeoutAndTranscriptionErrorRetirePendingWithoutRevokingTurnAsync(check);
        await TestCrossTurnIsolationAndPartialBrakeRevisedFinalAsync(check);
        await TestPushToTalkPromotionTransferAndUnheldBrakeWithoutHoldAsync(check);
        await TestOptInVoiceHoldEnabledRestoresCommitBarrierAsync(check);
    }

    private static void TestEnvConfigVoiceHoldDefaultFalse(Action<bool, string> check)
    {
        bool unsetDefaultFalse = !SkydiveEnvConfig.ResolveVoiceHoldEnabled(_ => null);
        bool explicitTrue = SkydiveEnvConfig.ResolveVoiceHoldEnabled(k => k == SkydiveEnvConfig.VoiceHoldEnabledEnvVar ? "1" : null) &&
                            SkydiveEnvConfig.ResolveVoiceHoldEnabled(k => k == SkydiveEnvConfig.VoiceHoldEnabledEnvVar ? "true" : null);
        bool explicitFalse = !SkydiveEnvConfig.ResolveVoiceHoldEnabled(k => k == SkydiveEnvConfig.VoiceHoldEnabledEnvVar ? "0" : null) &&
                             !SkydiveEnvConfig.ResolveVoiceHoldEnabled(k => k == SkydiveEnvConfig.VoiceHoldEnabledEnvVar ? "false" : null);
        bool optionsDefaultFalse = !new AgentSessionOptions().VoiceHoldEnabled;

        check(unsetDefaultFalse && explicitTrue && explicitFalse && optionsDefaultFalse,
            "v1.63 #150: SKYDIVE_VOICE_HOLD_ENABLED defaults to false and honors explicit opt-in/opt-out");
    }

    private static async Task TestDefaultOffDoesNotFreezeCommitAndDoubleEscapeResolvesPendingAsync(Action<bool, string> check)
    {
        // 1. Default VoiceHoldEnabled=false: background speech during active turn records _pendingBargeIns
        //    WITHOUT blocking commit-risk `press return`!
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new StubDesktop();
        var model = new ScriptedModel(
            async (_, ct) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return "press return\n";
            },
            (_, _) => Task.FromResult("done\n"));

        using var session = CreateSession(model, desktop, voiceHoldEnabled: false);
        session.OnVoiceSessionStarted();
        Task<AgentTurnReport> turnTask = session.SubmitTurnAsync("Submit immediately", fromVoice: false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        session.OnVoiceSpeechStarted("uBgNoise");
        bool trackedWithoutHold = session.PendingBargeInCountForTesting == 1 &&
                                  session.ActiveVoiceHoldCount == 0 &&
                                  session.ActiveExecutionPermitForTesting?.IsHeld == false;
        release.TrySetResult();
        AgentTurnReport report = await turnTask.WaitAsync(TimeSpan.FromSeconds(3));
        bool executedImmediately = report.Completed && desktop.ExecutedTools.Contains("press");

        // 2. InterruptAsync (Double-Escape) still atomically marks pending barge-in UIDs Resolved
        //    so a late Final for "uBgNoise" can NEVER execute after Double-Escape!
        await session.InterruptAsync("double_escape");
        bool clearedAfterInterrupt = session.PendingBargeInCountForTesting == 0 && session.ActiveVoiceHoldCount == 0;
        AgentTurnReport? staleAfterInterrupt = await session.HandleVoiceFinalTranscriptAsync("打开计算器", null, "uBgNoise");

        check(trackedWithoutHold && executedImmediately && clearedAfterInterrupt && staleAfterInterrupt is null,
            "v1.63 #150: Default VoiceHoldEnabled=false never freezes commit-risk actions and still resolves pending UIDs on InterruptAsync");
    }

    private static async Task TestVoiceFaultPreservesActiveTurnAndMemoryTrajectoryWhenNoHoldAsync(Action<bool, string> check)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new StubDesktop();
        var model = new ScriptedModel(
            async (_, ct) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return "move 100,100\nclick\nsay \"All done\"\ndone\n";
            });

        using var session = CreateSession(model, desktop, voiceHoldEnabled: false);
        session.OnVoiceSessionStarted();
        Task<AgentTurnReport> turnTask = session.SubmitTurnAsync("Keep executing through ASR drop", fromVoice: false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        session.OnVoiceSpeechStarted("uFaultPending");
        // Voice transport faults + DesktopAgentHost stops voice session while active turn is running
        session.OnVoiceFaulted("socket_reset");
        session.OnVoiceSessionStopped(triggerConsolidation: false);

        bool stillRunningAfterFault = session.HasActiveTurn &&
                                      session.PendingBargeInCountForTesting == 0 &&
                                      session.ActiveVoiceHoldCount == 0;
        release.TrySetResult();
        AgentTurnReport report = await turnTask.WaitAsync(TimeSpan.FromSeconds(3));

        // Verify CompleteTurn recorded a single non-interrupted trajectory (OnVoiceSessionStopped did NOT wipe or mark interrupted!)
        bool trajectoryIntact = session.UnconsolidatedTrajectories.Count == 1 &&
                                !session.UnconsolidatedTrajectories[0].Interrupted &&
                                session.UnconsolidatedTrajectories[0].UserPrompt == "Keep executing through ASR drop";
        // Late Final for uFaultPending must remain terminally resolved
        session.OnVoiceSessionStarted();
        AgentTurnReport? lateFaultFinal = await session.HandleVoiceFinalTranscriptAsync("旧语音", null, "uFaultPending");

        check(stillRunningAfterFault && report.Completed && !report.Interrupted &&
              desktop.ExecutedTools.Contains("click") && trajectoryIntact && lateFaultFinal is null,
            "v1.63 #150: Without active hold, OnVoiceFaulted + OnVoiceSessionStopped preserves active turn and its non-interrupted memory trajectory");
    }

    private static async Task TestContinuationCoalesceHoldAndTimeoutRetainsPendingForLateSteeringAsync(Action<bool, string> check)
    {
        // Verify #170 continuation-boundary speech coalescing STILL waits when VoiceHoldEnabled=false,
        // and after timeout expires the hold, leaves the UID in _pendingBargeIns so a late Final still steers!
        var step1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var step1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var step2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var step2Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedPrompts = new ConcurrentQueue<string>();
        var desktop = new StubDesktop();
        var model = new ScriptedModel(
            async (_, ct) =>
            {
                step1Entered.TrySetResult();
                await step1Release.Task.WaitAsync(ct);
                return "move 50,50\nclick\n";
            },
            async (req, ct) =>
            {
                observedPrompts.Enqueue(req.UserText);
                step2Entered.TrySetResult();
                await step2Release.Task.WaitAsync(ct);
                return "move 60,60\nclick\n";
            },
            (req, _) =>
            {
                observedPrompts.Enqueue(req.UserText);
                return Task.FromResult("say \"Steered\"\ndone\n");
            });

        var telemetry = new RecordingTelemetry();
        using var session = CreateSession(model, desktop, telemetry: telemetry, voiceHoldEnabled: false);
        session.ContinuationSpeechHoldTimeoutMsForTesting = 80;
        session.OnVoiceSessionStarted();

        Task<AgentTurnReport> turnTask = session.SubmitTurnAsync("Multi-step work", fromVoice: false);
        await step1Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Follow-up speech starts while step 1 is active -> #170 holds continuation boundary up to 80ms even with VoiceHoldEnabled=false!
        session.OnVoiceSpeechStarted("uFollowUp");
        step1Release.TrySetResult();
        await step2Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        bool holdTimedOutEvent = telemetry.Events.Any(e =>
            e.Name == "continuation.speech_coalesce_hold_ended" &&
            e.Fields.TryGetValue("outcome", out var o) &&
            string.Equals(o?.ToString(), "timeout", StringComparison.Ordinal));
        // UID must STILL remain in _pendingBargeIns after continuation timeout so late Final steers cleanly!
        bool pendingRetainedAfterTimeout = session.PendingBargeInCountForTesting == 1 && session.ActiveVoiceHoldCount == 0;

        await session.HandleVoiceFinalTranscriptAsync("改成点第二个按钮", new SpeechUtteranceMetrics(0.06, 0.03, 450, 20), "uFollowUp");
        step2Release.TrySetResult();
        AgentTurnReport report = await turnTask.WaitAsync(TimeSpan.FromSeconds(3));

        check(holdTimedOutEvent && pendingRetainedAfterTimeout && report.Completed &&
              session.PendingBargeInCountForTesting == 0 &&
              observedPrompts.ToArray().Any(p => p.Contains("改成点第二个按钮", StringComparison.Ordinal)),
            "v1.63 #150: #170 continuation speech coalescing works with VoiceHoldEnabled=false and retains pending UID after timeout for late steering");
    }

    private static async Task TestDiscardTimeoutAndTranscriptionErrorRetirePendingWithoutRevokingTurnAsync(Action<bool, string> check)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new StubDesktop();
        var model = new ScriptedModel(
            async (_, ct) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return "press return\n";
            },
            (_, _) => Task.FromResult("done\n"));

        using var session = CreateSession(model, desktop, voiceHoldEnabled: false);
        session.OnVoiceSessionStarted();
        Task<AgentTurnReport> turnTask = session.SubmitTurnAsync("Resilient turn", fromVoice: false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // 1. Failure discard (ServerError) without real hold retires uDisc without revoking turn
        session.OnVoiceSpeechStarted("uDisc");
        session.OnVoiceSpeechDiscarded("uDisc", SpeechDiscardReason.ServerError);
        // 2. ASR commit timeout without real hold retires uTmo without revoking turn
        session.OnVoiceSpeechStarted("uTmo");
        session.OnVoiceAsrCommitTimedOut("uTmo");
        // 3. Correlated transcription error retires uErr (and consumes PartialBrake), while anonymous error preserves uLive!
        session.OnVoiceSpeechStarted("uErr");
        session.OnVoiceSpeechStarted("uLive");
        session.OnVoiceTranscriptionError("transient_error", "uErr");
        session.OnVoiceTranscriptionError("anonymous_error", null);

        bool uLivePreserved = session.PendingBargeInCountForTesting == 1 && session.HasActiveTurn;
        session.OnVoiceSpeechDiscarded("uLive", SpeechDiscardReason.ShortBurst);
        bool allRetired = session.PendingBargeInCountForTesting == 0 && session.HasActiveTurn;

        release.TrySetResult();
        AgentTurnReport report = await turnTask.WaitAsync(TimeSpan.FromSeconds(3));
        // Late Finals for retired UIDs must all be rejected
        var late1 = await session.HandleVoiceFinalTranscriptAsync("旧句1", null, "uDisc");
        var late2 = await session.HandleVoiceFinalTranscriptAsync("旧句2", null, "uTmo");
        var late3 = await session.HandleVoiceFinalTranscriptAsync("旧句3", null, "uErr");

        check(uLivePreserved && allRetired && report.Completed &&
              desktop.ExecutedTools.Contains("press") &&
              late1 is null && late2 is null && late3 is null,
            "v1.63 #150: Discard/ASR timeout/transcription error retire pending UIDs without revoking turn when VoiceHoldEnabled=false, and anonymous error preserves unrelated UIDs");
    }

    private static async Task TestCrossTurnIsolationAndPartialBrakeRevisedFinalAsync(Action<bool, string> check)
    {
        // 1. Cross-turn isolation: an orphan pending UID from Turn 1 MUST NOT stall an unrelated independent Turn 2!
        var t1Enter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var t1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new StubDesktop();
        var telemetry = new RecordingTelemetry();
        var model = new ScriptedModel(
            async (_, ct) => { t1Enter.TrySetResult(); await t1Release.Task.WaitAsync(ct); return "done\n"; },
            (_, _) => Task.FromResult("move 10,10\nclick\n"),
            (_, _) => Task.FromResult("done\n"));

        using var session = CreateSession(model, desktop, telemetry: telemetry, voiceHoldEnabled: false);
        session.ContinuationSpeechHoldTimeoutMsForTesting = 500;
        session.OnVoiceSessionStarted();

        Task<AgentTurnReport> t1 = session.SubmitTurnAsync("Turn 1", fromVoice: false);
        await t1Enter.Task.WaitAsync(TimeSpan.FromSeconds(2));
        session.OnVoiceSpeechStarted("uOrphanFromT1");
        t1Release.TrySetResult();
        _ = await t1.WaitAsync(TimeSpan.FromSeconds(3));

        // Independent Turn 2 runs a multi-step sequence: uOrphanFromT1 must NOT trigger a continuation hold on Turn 2!
        AgentTurnReport t2 = await session.SubmitTurnAsync("Independent Turn 2", fromVoice: false).WaitAsync(TimeSpan.FromSeconds(3));
        bool noCrossTurnStall = t2.Completed &&
                                !telemetry.Events.Any(e => e.Name == "continuation.speech_coalesce_hold_ended");

        // 2. Partial fast-brake removes pending WITHOUT marking resolved so revised compound Final still runs!
        var bEnter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bPrompts = new ConcurrentQueue<string>();
        var brakeModel = new ScriptedModel(
            async (_, ct) => { bEnter.TrySetResult(); await Task.Delay(5000, ct); return "press return\n"; },
            (req, _) => { bPrompts.Enqueue(req.UserText); return Task.FromResult("say \"OK\"\ndone\n"); });
        using var brakeSession = CreateSession(brakeModel, new StubDesktop(), voiceHoldEnabled: false);
        brakeSession.OnVoiceSessionStarted();
        Task<AgentTurnReport> bTurn = brakeSession.SubmitTurnAsync("Old task", fromVoice: false);
        await bEnter.Task.WaitAsync(TimeSpan.FromSeconds(2));

        brakeSession.OnVoiceSpeechStarted("uFastBrake");
        brakeSession.OnVoicePartialTranscript("别发", "uFastBrake", new SpeechUtteranceMetrics(0.05, 0.03, 220, 11));
        bool pendingClearedOnBrake = brakeSession.PendingBargeInCountForTesting == 0;
        AgentTurnReport? revised = await brakeSession.HandleVoiceFinalTranscriptAsync(
            "别发，改为保存草稿", new SpeechUtteranceMetrics(0.06, 0.03, 500, 20), "uFastBrake");
        _ = await bTurn.WaitAsync(TimeSpan.FromSeconds(3));

        check(noCrossTurnStall && pendingClearedOnBrake &&
              revised is { Completed: true } &&
              bPrompts.ToArray().Any(p => p.Contains("改为保存草稿", StringComparison.Ordinal)),
            "v1.63 #150: Orphan pending UID never stalls independent next turn, and partial fast-brake preserves revised compound Final");
    }

    private static async Task TestPushToTalkPromotionTransferAndUnheldBrakeWithoutHoldAsync(Action<bool, string> check)
    {
        // With VoiceHoldEnabled=false in Push-to-Talk mode, unheld speech during an active turn
        // STILL tracks in _pendingBargeIns (for urgent brake & Double-Escape) without entering continuation hold!
        var enter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new StubDesktop();
        var model = new ScriptedModel(
            async (_, ct) => { enter.TrySetResult(); await Task.Delay(5000, ct); return "press return\n"; });

        using var session = CreateSession(model, desktop, pushToTalk: true, voiceHoldEnabled: false);
        session.OnVoiceSessionStarted();
        Task<AgentTurnReport> activeTurn = session.SubmitTurnAsync("PTT active turn", fromVoice: false);
        await enter.Task.WaitAsync(TimeSpan.FromSeconds(2));

        session.OnVoiceSpeechStarted("uUnheldBrake", pushToTalkHeld: false);
        bool trackedUnheldNoHold = session.PendingBargeInCountForTesting == 1 && session.ActiveVoiceHoldCount == 0;
        // Unheld urgent brake stops the turn immediately even without VoiceHoldEnabled!
        _ = await session.HandleVoiceFinalTranscriptAsync("别发", new SpeechUtteranceMetrics(0.06, 0.03, 300, 15), "uUnheldBrake");
        AgentTurnReport stopped = await activeTurn.WaitAsync(TimeSpan.FromSeconds(3));

        check(trackedUnheldNoHold && stopped.Interrupted && desktop.ExecutedTools.Count == 0 &&
              session.PendingBargeInCountForTesting == 0,
            "v1.63 #150: Push-to-Talk unheld urgent brake works with VoiceHoldEnabled=false without creating a commit hold");
    }

    private static async Task TestOptInVoiceHoldEnabledRestoresCommitBarrierAsync(Action<bool, string> check)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new StubDesktop();
        var model = new ScriptedModel(
            async (_, ct) => { entered.TrySetResult(); await release.Task.WaitAsync(ct); return "press return\n"; },
            (_, _) => Task.FromResult("done\n"));

        using var session = CreateSession(model, desktop, voiceHoldEnabled: true);
        session.OnVoiceSessionStarted();
        Task<AgentTurnReport> turnTask = session.SubmitTurnAsync("Opt-in hold turn", fromVoice: false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        session.OnVoiceSpeechStarted("uOptIn");
        release.TrySetResult();
        await Task.Delay(50);
        bool blockedWhileHeld = session.ActiveVoiceHoldCount == 1 &&
                                session.PendingBargeInCountForTesting == 1 &&
                                desktop.ExecutedTools.Count == 0;

        session.OnVoiceSpeechDiscarded("uOptIn", SpeechDiscardReason.ShortBurst);
        AgentTurnReport report = await turnTask.WaitAsync(TimeSpan.FromSeconds(3));

        check(blockedWhileHeld && report.Completed && desktop.ExecutedTools.Contains("press") &&
              session.ActiveVoiceHoldCount == 0 && session.PendingBargeInCountForTesting == 0,
            "v1.63 #150: Opt-in VoiceHoldEnabled=true preserves strict commit-risk barrier and benign release");
    }

    private static AgentSession CreateSession(
        IAgentModelClient model,
        IDesktopEnvironment desktop,
        ITelemetrySink? telemetry = null,
        bool pushToTalk = false,
        bool voiceHoldEnabled = false) =>
        new(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            new StubOverlay(),
            telemetry ?? NullTelemetrySink.Instance,
            new StubArchive(),
            new StubMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                SpeculativePartialAsrEnabled = false,
                PushToTalkEnabled = pushToTalk,
                VoiceHoldEnabled = voiceHoldEnabled
            });

    private sealed class RecordingTelemetry : ITelemetrySink
    {
        public ConcurrentQueue<(string Name, Dictionary<string, object?> Fields)> Events { get; } = new();
        private int _uid;
        public string? TelemetryDirectory => null;
        public string AllocateUtteranceId() => $"u{Interlocked.Increment(ref _uid):000}";
        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;
        public string? GenerateHtmlReport() => null;
        public void RecordEvent(string eventName, int turnId, IReadOnlyDictionary<string, object?>? fields = null) =>
            Events.Enqueue((eventName, fields is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(fields)));
    }

    private sealed class ScriptedModel(params Func<ModelTurnRequest, CancellationToken, Task<string>>[] steps) : IAgentModelClient
    {
        private int _index;
        public void ResetConversation() { }
        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            int idx = Interlocked.Increment(ref _index) - 1;
            string wire = idx < steps.Length ? await steps[idx](request, ct).ConfigureAwait(false) : "done\n";
            onTextDelta(wire);
            return new ModelTurnOutcome(wire, null, "completed", true, null, (ulong)(idx + 1));
        }
    }

    private sealed class StubDesktop : IDesktopEnvironment
    {
        public LiveFocusIdentity CurrentFocus { get; set; } = new(101, 1001, 1);
        public ConcurrentQueue<string> ExecutedTools { get; } = new();
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWin";
        public IReadOnlyList<string> HeldInputs => [];
        public bool TryCaptureLiveFocus(out LiveFocusIdentity focus) { focus = CurrentFocus with { KeyboardControl = null }; return focus.IsValid; }
        public bool TryCaptureKeyboardFocus(out LiveFocusIdentity focus) { focus = CurrentFocus; return focus.IsValid; }
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1280, 720, new PixelRect(0, 0, 1280, 720), 1, 10, "TestApp", "TestWin"));
        public async Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            (await CaptureScreenAsync(false, null, ct), false, true);
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            ExecutedTools.Enqueue(command.ToolName);
            return Task.FromResult(ToolExecutionResult.Success("ok"));
        }
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class StubOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) => Task.FromResult(ToolExecutionResult.Success("ok"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class StubArchive : IScreenArchive
    {
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => 1;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class StubMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => string.Empty;
    }
}
