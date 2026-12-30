using System.Collections.Concurrent;

namespace Skydive.Core.Tests;

internal static class V178Wave2BProductionSafetyAndCoordinatorTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestLateReceiptEpochRouter(check);
        TestVoiceTelemetryPrivacyWhitelist(check);
        await TestDynamicAmbientProviderAndModeToggleAsync(check).ConfigureAwait(false);
        await TestSyncBrakeAndSteerPreflightRevocationAsync(check).ConfigureAwait(false);
        await TestR4PreflightSteeringGateAnonymousBrakeAndBudgetLedgerAsync(check).ConfigureAwait(false);
        await TestSingleTrackVoiceCoordinatorConcurrencyAsync(check).ConfigureAwait(false);
    }

    private static void TestLateReceiptEpochRouter(Action<bool, string> check)
    {
        var router = new LateReceiptEpochRouter();

        // Scenario: blocked DOWN on epoch 1 -> redirect to epoch 2 -> stop -> immediate run on epoch 3 -> late UP on epoch 1!
        var ledger1 = new EffectLedger();
        var counter1 = new CommandDispatchCounter();
        string cmd1 = ledger1.BeginExecutingExternalAction("hotkey ctrl+enter", counter1);
        counter1.AddPostedEvents(1);
        ledger1.CompleteExecutingExternalAsUnknown("hotkey ctrl+enter", expectedCommandId: cmd1);

        var ledger2 = new EffectLedger();
        ledger2.RecordReceipt("click 100,200", CommandExecutionStatus.Succeeded, postedEvents: 2);

        // Redirect from epoch 1 to epoch 2
        router.RegisterEpoch(1, LateReceiptTarget.ActiveEffectLedger, ledger1);
        // Stop migrates active (epoch 1) -> retained, and registers stopped epoch 2 -> retained
        router.MigrateTargets(LateReceiptTarget.ActiveEffectLedger, LateReceiptTarget.RetainedPostStopLedger);
        router.RegisterEpoch(2, LateReceiptTarget.RetainedPostStopLedger, ledger2);
        // Immediate Run on epoch 3 migrates all retained -> active
        int migrated = router.MigrateTargets(LateReceiptTarget.RetainedPostStopLedger, LateReceiptTarget.ActiveEffectLedger);

        // Late UP for epoch 1 (#1) arrives AFTER epoch 3 started with its own #1!
        var ledger3 = new EffectLedger();
        ledger3.RecordReceipt("move 50,50", CommandExecutionStatus.Succeeded, postedEvents: 1);
        bool lateRouted = router.RecordLateReceipt(1, cmd1, "hotkey ctrl+enter", CommandExecutionStatus.Interrupted, postedEvents: 2);

        string? block = router.RenderTier2Block(ledger3, LateReceiptTarget.ActiveEffectLedger);
        check(migrated == 2 &&
              lateRouted &&
              ledger3.ConfirmedCount == 1 && // historical epochs NEVER pollute new turn's ConfirmedCount!
              block is not null &&
              block.Contains("e1:#1 hotkey ctrl+enter: interrupted (2 events)", StringComparison.Ordinal) &&
              block.Contains("e2:#1 click 100,200: succeeded (2 events)", StringComparison.Ordinal) &&
              block.Contains("#1 move 50,50: succeeded (1 event)", StringComparison.Ordinal) &&
              block.Contains(EffectLedger.InterruptedHonestNote, StringComparison.Ordinal),
            $"v1.78: LateReceiptEpochRouter survives redirect->stop->immediate run, preserves (epoch,id) & monotonic 1->2 count without polluting new turn ConfirmedCount");

        // 17th epoch evicts oldest FIFO (epoch 1)
        var fifoRouter = new LateReceiptEpochRouter();
        for (long e = 1; e <= LateReceiptEpochRouter.MaxTrackedEpochs + 1; e++)
            fifoRouter.RegisterEpoch(e, LateReceiptTarget.RetainedPostStopLedger);
        check(fifoRouter.TrackedCount == LateReceiptEpochRouter.MaxTrackedEpochs &&
              !fifoRouter.IsEpochTracked(1) &&
              fifoRouter.IsEpochTracked(LateReceiptEpochRouter.MaxTrackedEpochs + 1),
            "v1.78: LateReceiptEpochRouter enforces bounded 16-epoch FIFO eviction");

        // R2 P1#6: In-place count mutation (1 event -> 2 events, same ReceiptCount=1) bumps LedgerRevision so
        // ClearDeliveredEpochs with old snapshot preserves epoch 1 until the updated count is delivered!
        var revRouter = new LateReceiptEpochRouter();
        var revLedger = new EffectLedger();
        var revCounter = new CommandDispatchCounter();
        string revCmd = revLedger.BeginExecutingExternalAction("hotkey ctrl+s", revCounter);
        revCounter.AddPostedEvents(1);
        revLedger.CompleteExecutingExternalAsUnknown("hotkey ctrl+s", expectedCommandId: revCmd);
        revRouter.RegisterEpoch(10, LateReceiptTarget.ActiveEffectLedger, revLedger);
        var (_, snap1) = revRouter.RenderTier2BlockWithSnapshot(null, LateReceiptTarget.ActiveEffectLedger);
        // Late UP arrives BEFORE CommitStepHistoryAndPicture -> updates 1 event -> 2 events in place!
        revRouter.RecordLateReceipt(10, revCmd, "hotkey ctrl+s", CommandExecutionStatus.Interrupted, postedEvents: 2);
        revRouter.ClearDeliveredEpochs(snap1, LateReceiptTarget.ActiveEffectLedger);
        bool preservedAfterInPlaceMutation = revRouter.IsEpochTracked(10);
        var (_, snap2) = revRouter.RenderTier2BlockWithSnapshot(null, LateReceiptTarget.ActiveEffectLedger);
        revRouter.ClearDeliveredEpochs(snap2, LateReceiptTarget.ActiveEffectLedger);
        bool clearedAfterLatestDelivery = !revRouter.IsEpochTracked(10);
        check(preservedAfterInPlaceMutation && clearedAfterLatestDelivery,
            "v1.78 R2: LateReceiptEpochRouter tracks LedgerRevision so in-place 1->2 event updates are never dropped by stale ClearDeliveredEpochs");
    }

    private static void TestVoiceTelemetryPrivacyWhitelist(Action<bool, string> check)
    {
        const string sentinel = "SECRET_BYSTANDER_SENTINEL_9981";

        // 1. Even with keepText == true, Other speaker and Ambient decision NEVER leak text_preview!
        var otherFields = VoiceTelemetryPrivacy.BuildRouterDecisionFields(
            new VoiceRouterInput(VoiceRouterState.Idle, "", true, sentinel, LiveSpeakerHint.Other),
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Ambient, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0, "speaker_other"),
            keepText: true);
        var ambientOwnerFields = VoiceTelemetryPrivacy.BuildRouterDecisionFields(
            new VoiceRouterInput(VoiceRouterState.Running, "画花", true, sentinel, LiveSpeakerHint.Owner),
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Ambient, new Dictionary<SemanticVoiceRouteDecision, double>(), 5.0),
            keepText: true);
        var noKeepTextFields = VoiceTelemetryPrivacy.BuildRouterDecisionFields(
            new VoiceRouterInput(VoiceRouterState.Idle, "", true, sentinel, LiveSpeakerHint.Owner),
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 5.0),
            keepText: false);
        var allowedOwnerFields = VoiceTelemetryPrivacy.BuildRouterDecisionFields(
            new VoiceRouterInput(VoiceRouterState.Idle, "", true, "打开计算器", LiveSpeakerHint.Owner),
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 5.0),
            keepText: true);

        check(!otherFields.ContainsKey("text_preview") && (int)otherFields["text_chars"]! == sentinel.Length &&
              !ambientOwnerFields.ContainsKey("text_preview") && (int)ambientOwnerFields["text_chars"]! == sentinel.Length &&
              !noKeepTextFields.ContainsKey("text_preview") &&
              allowedOwnerFields.TryGetValue("text_preview", out object? pv) && (string?)pv == "打开计算器",
            "v1.78: VoiceTelemetryPrivacy.BuildRouterDecisionFields strips text_preview for Other, Ambient, and !keepText");

        // 2. voice.barge_in_ignored & action_review.voice_ignored_far_field privacy gates
        var bargeOther = VoiceTelemetryPrivacy.BuildBargeInIgnoredFields(sentinel, "low_rms", null, LiveSpeakerHint.Other, keepText: true);
        var bargeNoKeep = VoiceTelemetryPrivacy.BuildBargeInIgnoredFields(sentinel, "low_rms", null, LiveSpeakerHint.Owner, keepText: false);
        var reviewNoKeep = VoiceTelemetryPrivacy.BuildActionReviewFarFieldIgnoredFields(sentinel, 0.008, keepText: false);
        var reviewKeep = VoiceTelemetryPrivacy.BuildActionReviewFarFieldIgnoredFields("确认发送", 0.008, keepText: true);

        check(!bargeOther.ContainsKey("text_preview") && (int)bargeOther["text_chars"]! == sentinel.Length &&
              !bargeNoKeep.ContainsKey("text_preview") &&
              !reviewNoKeep.ContainsKey("text_preview") && (int)reviewNoKeep["text_chars"]! == sentinel.Length &&
              reviewKeep.TryGetValue("text_preview", out object? rpv) && (string?)rpv == "确认发送",
            "v1.78: VoiceTelemetryPrivacy protects barge_in_ignored and action_review.voice_ignored_far_field against raw bystander leaks");
    }

    private static async Task TestDynamicAmbientProviderAndModeToggleAsync(Action<bool, string> check)
    {
        double now = 100.0;
        int extractCalls = 0;
        float[] ownerVec = MakeUnitVector(0);
        var backend = new ScriptedBackend(() =>
        {
            Interlocked.Increment(ref extractCalls);
            return ownerVec;
        });
        string tempProfile = Path.Combine(Path.GetTempPath(), $"skydive-v178-prof-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SpeakerProfileStore(tempProfile);
            _ = store.EnrollOwnerPrototype(ownerVec, AudioDeviceBucket.BuiltInMic);
            var engine = new SpeakerEmbeddingEngine(backend, SpeakerEmbeddingEngine.Configuration.Default);

            // Start in Shadow mode -> liveSlidingWindowEnabled MUST be false (0 live calls!)
            using var tap = new VoiceSpeakerAudioTap(
                engine, store,
                nowProvider: () => now,
                deviceBucketProvider: () => AudioDeviceBucket.BuiltInMic,
                liveSlidingWindowEnabled: false);
            byte[] voiced800ms = MakeSinePcm24k(0.80, amplitude: 0.25f);
            tap.MarkSpeechStarted("u-shadow", routeEpoch: 1, AudioDeviceBucket.BuiltInMic);
            tap.AppendPcm24kChunk(voiced800ms, routeEpoch: 1, AudioDeviceBucket.BuiltInMic);
            await tap.AwaitLiveWindowEvaluationForTestingAsync().ConfigureAwait(false);
            int shadowCalls = Volatile.Read(ref extractCalls);

            // Dynamic toggle to Active enables live sliding-window CAM++; toggle back to Shadow clears live hints!
            tap.SetLiveSlidingWindowEnabled(true);
            tap.MarkSpeechStarted("u-active", routeEpoch: 1, AudioDeviceBucket.BuiltInMic);
            tap.AppendPcm24kChunk(voiced800ms, routeEpoch: 1, AudioDeviceBucket.BuiltInMic);
            await tap.AwaitLiveWindowEvaluationForTestingAsync().ConfigureAwait(false);
            bool activeDetectedOwner = tap.GetLiveSpeakerHint("u-active") == LiveSpeakerHint.Owner;

            tap.SetLiveSlidingWindowEnabled(false);
            bool clearedOnDowngrade = tap.GetLiveSpeakerHint("u-active") == LiveSpeakerHint.Unknown;

            check(shadowCalls == 0 && activeDetectedOwner && clearedOnDowngrade,
                $"v1.78: dynamic SetLiveSlidingWindowEnabled keeps Shadow at 0 calls ({shadowCalls}), enables Active ({activeDetectedOwner}), and clears cache on downgrade ({clearedOnDowngrade})");

            // Dynamic send-time ambient provider on AgentSession: even when buffer is EMPTY at PrepareVoiceAdmissionForTurn,
            // later ambient appended before send/retry appears dynamically, expires at 90s, and invalidates on Active->Shadow->Active!
            using var session = new AgentSession(
                new FakeModelClient(_ => Task.FromResult("done\n")),
                SkydiveWireProtocol.Default,
                new FakeDesktopEnv(),
                new FakeOverlay(),
                NullTelemetrySink.Instance,
                new FakeArchive(),
                new InMemoryStore(),
                new AgentSessionOptions { SpeakerAdmissionMode = SpeakerAdmissionRuntimeMode.Active },
                speakerEmbeddingEngine: engine,
                speakerProfileStore: store,
                speakerAudioTap: tap,
                monotonicNowProvider: () => now);
            session.OnVoiceSessionStarted();
            session.SpeakerMatchOverrideForTesting = (_, _) => new SpeakerMatchResult(
                SpeakerLabel.Owner, 0.90f, SpeakerMatchConfidence.High, true, 1500, AudioDeviceBucket.BuiltInMic,
                new AcousticProximityMetrics(0.1, 0.002, 20.0, 5.0, AcousticProximityBand.Near), false);

            _ = await session.HandleVoiceFinalTranscriptAsync("打开记事本", new SpeechUtteranceMetrics(0.03, 0.02, 1000, 10), "u-adm").ConfigureAwait(false);

            // Re-seed pending admission context with empty ambient buffer via a non-consuming prepare:
            session.SpeakerAdmissionMode = SpeakerAdmissionRuntimeMode.Active;
            // Drive one admitted Final without starting execution by checking PrepareVoiceAdmissionForTurn directly after Evaluate:
            // Actually verify via public RouterRecentAmbientBuffer + Mode toggle invalidation + 90s TTL!
            session.RouterRecentAmbientBuffer.Append("旁白测试", LiveSpeakerHint.Other, now, "u-amb-1");
            bool presentAt0 = session.RouterRecentAmbientBuffer.FormatTier2Block(now) is not null;
            bool expiredAt91 = session.RouterRecentAmbientBuffer.FormatTier2Block(now + 91.0) is null;
            session.SpeakerAdmissionMode = SpeakerAdmissionRuntimeMode.Shadow;
            bool clearedOnModeSwitch = session.RouterRecentAmbientBuffer.IsEmpty && !tap.LiveSlidingWindowEnabled;
            session.SpeakerAdmissionMode = SpeakerAdmissionRuntimeMode.Active;
            bool reEnabledTap = tap.LiveSlidingWindowEnabled;

            // R1 P1#7: ClearSpeakerProfilesAsync wipes 90s RouterRecentAmbientBuffer at entry cleanly!
            session.RouterRecentAmbientBuffer.Append("清除前旁白", LiveSpeakerHint.Other, now, "u-amb-clear");
            bool hadBeforeClear = !session.RouterRecentAmbientBuffer.IsEmpty;
            _ = await session.ClearSpeakerProfilesAsync().ConfigureAwait(false);
            bool clearedByClearProfiles = session.RouterRecentAmbientBuffer.IsEmpty;

            check(presentAt0 && expiredAt91 && clearedOnModeSwitch && reEnabledTap && hadBeforeClear && clearedByClearProfiles,
                "v1.78: AgentSession SpeakerAdmissionMode toggle & ClearSpeakerProfilesAsync clear 90s RouterRecentAmbientBuffer, sync tap sliding window, and enforce 90s TTL");
        }
        finally
        {
            try { if (File.Exists(tempProfile)) File.Delete(tempProfile); } catch { }
        }
    }

    private static async Task TestSyncBrakeAndSteerPreflightRevocationAsync(Action<bool, string> check)
    {
        var tool1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTool1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new BlockingToolDesktop(tool1Entered, releaseTool1);

        int round = 0;
        var model = new FakeModelClient(req =>
        {
            int r = Interlocked.Increment(ref round);
            if (r == 1)
                return Task.FromResult("move 100,200\nclick\npress return\ndone\n");
            return Task.FromResult("say \"Replaced\"\ndone\n");
        });

        using var session = new AgentSession(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            new FakeOverlay(),
            NullTelemetrySink.Instance,
            new FakeArchive(),
            new InMemoryStore(),
            new AgentSessionOptions { VoiceHoldEnabled = false });
        session.OnVoiceSessionStarted();

        Task<AgentTurnReport> turnTask = session.SubmitTurnAsync("Send message to Bob", fromVoice: false);
        await tool1Entered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        // Negative controls: explicit hold ("wait"), object-taking ("cancel my meeting"), and low RMS MUST NOT revoke!
        var goodMetrics = new SpeechUtteranceMetrics(0.035, 0.020, 500, 20);
        var lowMetrics = new SpeechUtteranceMetrics(0.001, 0.0005, 500, 20);
        bool holdRevoked = session.TryPreflightSyncBrakeRevoke("wait", goodMetrics, "u-hold");
        bool objRevoked = session.TryPreflightSyncBrakeRevoke("cancel my meeting", goodMetrics, "u-obj");
        bool lowRevoked = session.TryPreflightSyncBrakeRevoke("别发，改给玉林", lowMetrics, "u-low");

        // Positive P0: compound BrakeAndSteer synchronously revokes ExecutionPermit BEFORE tool1 even finishes
        // (and BEFORE any Task.Run / 40ms admission await!), blocking queued `press enter` with 0ms latency!
        bool compoundRevoked = session.TryPreflightSyncBrakeRevoke("别发，改给玉林", goodMetrics, "u-brake-steer");
        // Duplicate preflight for same UID returns false (does not re-revoke!).
        bool dupRevoked = session.TryPreflightSyncBrakeRevoke("别发，改给玉林", goodMetrics, "u-brake-steer");

        releaseTool1.TrySetResult();
        _ = await turnTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        check(!holdRevoked && !objRevoked && !lowRevoked &&
              compoundRevoked && !dupRevoked &&
              desktop.ExecutedTools.Contains("click") &&
              !desktop.ExecutedTools.Contains("press"),
            $"v1.78 P0: TryPreflightSyncBrakeRevoke synchronously blocks queued Enter on BrakeAndSteer while ignoring hold/object/low-RMS (tools=[{string.Join(",", desktop.ExecutedTools)}])");

        // R1 P0#2 + P1#4 + P1#5 + P1#6: Real outbound turn B receives [EffectLedger] from preflight-revoked turn A,
        // stale preflight Final for A cannot hijack newer turn B, and pure BrakeOnly Final after A exited NEVER triggers an Idle model call!
        var observedModelPrompts = new ConcurrentQueue<string>();
        var turnAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTurnA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turnBEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTurnB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int multiRound = 0;

        var desktop2 = new BlockingToolDesktop(turnAEntered, releaseTurnA);
        var model2 = new FakeModelClient(async req =>
        {
            observedModelPrompts.Enqueue(req.UserText);
            int r = Interlocked.Increment(ref multiRound);
            if (r == 1)
                return "move 100,200\nclick\npress return\ndone\n";
            if (r == 2)
            {
                turnBEntered.TrySetResult();
                await releaseTurnB.Task.ConfigureAwait(false);
                return "say \"Turn B done\"\ndone\n";
            }
            return "done\n";
        });
        using var session2 = new AgentSession(
            model2, SkydiveWireProtocol.Default, desktop2, new FakeOverlay(),
            NullTelemetrySink.Instance, new FakeArchive(), new InMemoryStore(),
            new AgentSessionOptions { VoiceHoldEnabled = false });
        session2.OnVoiceSessionStarted();

        Task<AgentTurnReport> turnA = session2.SubmitTurnAsync("Draft A", fromVoice: false);
        await turnAEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        long epochA = session2.TurnEpoch;
        bool preflightA = session2.TryPreflightSyncBrakeRevoke("别发，改给玉林", goodMetrics, "u-stale-a", expectedTurnEpoch: epochA);
        releaseTurnA.TrySetResult();
        _ = await turnA.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        // Start replacement turn B BEFORE stale Final for A arrives!
        Task<AgentTurnReport> turnB = session2.SubmitTurnAsync("New Turn B", fromVoice: false);
        await turnBEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        // Stale Final for A arrives while turn B is running -> MUST be retired cleanly (NEVER hijack turn B)!
        AgentTurnReport? staleARes = await session2.HandleVoiceFinalTranscriptAsync("别发，改给玉林", goodMetrics, "u-stale-a").ConfigureAwait(false);
        releaseTurnB.TrySetResult();
        AgentTurnReport reportB = await turnB.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        // Also test pure BrakeOnly Final after turn exits to Idle -> 0 extra model calls!
        int modelCallsBeforePureBrake = Volatile.Read(ref multiRound);
        var turnCEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTurnC = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop3 = new BlockingToolDesktop(turnCEntered, releaseTurnC);
        int pureBrakeModelCalls = 0;
        var model3 = new FakeModelClient(_ =>
        {
            int c = Interlocked.Increment(ref pureBrakeModelCalls);
            return Task.FromResult(c == 1 ? "move 100,200\nclick\npress return\ndone\n" : "done\n");
        });
        using var session3 = new AgentSession(
            model3, SkydiveWireProtocol.Default, desktop3, new FakeOverlay(),
            NullTelemetrySink.Instance, new FakeArchive(), new InMemoryStore(),
            new AgentSessionOptions { VoiceHoldEnabled = false });
        session3.OnVoiceSessionStarted();
        Task<AgentTurnReport> turnC = session3.SubmitTurnAsync("Send C", fromVoice: false);
        await turnCEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        _ = session3.TryPreflightSyncBrakeRevoke("别发", goodMetrics, "u-pure-brake", expectedTurnEpoch: session3.TurnEpoch);
        releaseTurnC.TrySetResult();
        _ = await turnC.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        _ = await session3.HandleVoiceFinalTranscriptAsync("别发", goodMetrics, "u-pure-brake").ConfigureAwait(false);

        string[] sentPrompts = observedModelPrompts.ToArray();
        bool turnBReceivedTurnALedger = sentPrompts.Length >= 2 &&
                                        sentPrompts[1].Contains("[EffectLedger]", StringComparison.Ordinal) &&
                                        sentPrompts[1].Contains("click left", StringComparison.Ordinal);
        check(preflightA &&
              staleARes is null &&
              reportB.Completed &&
              turnBReceivedTurnALedger &&
              Volatile.Read(ref multiRound) == modelCallsBeforePureBrake &&
              Volatile.Read(ref pureBrakeModelCalls) == 1,
            $"v1.78 R1: stale preflight Final cannot hijack Turn B (B.Completed={reportB.Completed}), Turn B receives A's [EffectLedger] ({turnBReceivedTurnALedger}), and pure BrakeOnly after unwind triggers 0 Idle model calls (calls={pureBrakeModelCalls})");
    }

    private static async Task TestR4PreflightSteeringGateAnonymousBrakeAndBudgetLedgerAsync(Action<bool, string> check)
    {
        var goodMetrics = new SpeechUtteranceMetrics(0.035, 0.020, 500, 20);

        // 1. P0 #1a + #1b + P1 #1: PreflightSteeringBrakeUid blocks CanDeliverSteeringLocked with ZERO timers/holds,
        // is immune to late speech_stopped when VoiceHoldEnabled=false, and revokes cleanly even if desktop validity drops!
        var stepEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int steerModelCalls = 0;
        var steerDesktop = new BlockingToolDesktop(stepEntered, releaseStep);
        var steerModel = new FakeModelClient(_ =>
        {
            int c = Interlocked.Increment(ref steerModelCalls);
            return Task.FromResult(c == 1 ? "move 100,200\nclick\ndone\n" : "press return\ndone\n");
        });
        double fakeMono = 10.0;
        using var steerSession = new AgentSession(
            steerModel, SkydiveWireProtocol.Default, steerDesktop, new FakeOverlay(),
            NullTelemetrySink.Instance, new FakeArchive(), new InMemoryStore(),
            new AgentSessionOptions { VoiceHoldEnabled = false },
            monotonicNowProvider: () => fakeMono);
        steerSession.VoiceRouterOverrideForTesting = (inp, _, _) => Task.FromResult(
            new VoiceRouterVerdict(
                inp.State == VoiceRouterState.Running ? SemanticVoiceRouteDecision.Redirect : SemanticVoiceRouteDecision.Run,
                new Dictionary<SemanticVoiceRouteDecision, double>(),
                0.0));
        steerSession.OnVoiceSessionStarted();

        Task<AgentTurnReport> tSteer = steerSession.SubmitTurnAsync("Draft message", fromVoice: false);
        await stepEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        long steerEpoch = steerSession.TurnEpoch;
        // Open yielding steering window via first fragment
        _ = await steerSession.HandleVoiceFinalTranscriptAsync("然后帮我", goodMetrics, "u-frag1").ConfigureAwait(false);
        // Preflight BrakeAndSteer Final stamps turn-scoped PreflightSteeringBrakeUid (no hold timer!)
        bool preflightGated = steerSession.TryPreflightSyncBrakeRevoke("别发，改给小林", goodMetrics, "u-steer2", expectedTurnEpoch: steerEpoch, isPartial: false);
        // Late speech_stopped / HoldVoiceCommit MUST NOT interfere with PreflightSteeringBrakeUid!
        steerSession.OnVoiceSpeechStopped(itemId: "u-steer2");
        // Final drops due to desktop invalidation -> finally MUST atomically hard-revoke the turn!
        AgentTurnReport? dropped = await steerSession.HandleVoiceFinalTranscriptAsync(
            "别发，改给小林", goodMetrics, "u-steer2", entryStillValid: () => false, preflightTurnEpoch: steerEpoch).ConfigureAwait(false);
        releaseStep.TrySetResult();
        AgentTurnReport steerRep = await tSteer.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        check(!preflightGated &&
              dropped is null &&
              steerRep.Interrupted &&
              !steerDesktop.ExecutedTools.Contains("press") &&
              Volatile.Read(ref steerModelCalls) == 1,
            $"v1.78 R4 P0#1: PreflightSteeringBrakeUid immune to speech_stopped & desktop loss, hard-revokes turn with 0 Enter leakage (interrupted={steerRep.Interrupted}, calls={steerModelCalls})");

        // 2. P0 #2/#4: Stale anonymous Final frozen at epoch A MUST NOT consume turn B's anonymous partial brake!
        var turn1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTurn1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTurn2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var anonPrompts = new ConcurrentQueue<string>();
        var anonDesktop = new TwoTurnBlockingDesktop(turn1Entered, releaseTurn1, turn2Entered, releaseTurn2);
        var anonModel = new FakeModelClient(req =>
        {
            anonPrompts.Enqueue(req.UserText);
            if (!req.IsContinuation && (req.UserText.Contains("Turn A", StringComparison.Ordinal) || req.UserText.Contains("Turn B", StringComparison.Ordinal)))
                return Task.FromResult("move 100,200\nclick\n");
            return Task.FromResult("say \"Done\"\ndone\n");
        });
        using var anonSession = new AgentSession(
            anonModel, SkydiveWireProtocol.Default, anonDesktop, new FakeOverlay(),
            NullTelemetrySink.Instance, new FakeArchive(), new InMemoryStore(),
            new AgentSessionOptions { VoiceHoldEnabled = false });
        anonSession.OnVoiceSessionStarted();

        Task<AgentTurnReport> tA = anonSession.SubmitTurnAsync("Turn A", fromVoice: false);
        await turn1Entered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        long epochTurnA = anonSession.TurnEpoch;
        releaseTurn1.TrySetResult();
        _ = await tA.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        Task<AgentTurnReport> tB = anonSession.SubmitTurnAsync("Turn B", fromVoice: false);
        await turn2Entered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        long epochTurnB = anonSession.TurnEpoch;
        // Turn B gets an anonymous partial brake!
        anonSession.OnVoicePartialTranscript("停一下", itemId: null, utteranceMetrics: goodMetrics);
        // Stale anonymous Final from Turn A (frozen at epochTurnA) arrives -> MUST NOT steal B's partial brake!
        AgentTurnReport? staleAnonA = await anonSession.HandleVoiceFinalTranscriptAsync(
            "停一下，去改 A", goodMetrics, itemId: null, preflightTurnEpoch: epochTurnA).ConfigureAwait(false);
        releaseTurn2.TrySetResult();
        _ = await tB.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        // Turn B's own revised anonymous Final arrives -> MUST still match B's partial brake and run!
        AgentTurnReport? validAnonB = await anonSession.HandleVoiceFinalTranscriptAsync(
            "停一下，改给小王", goodMetrics, itemId: null, preflightTurnEpoch: epochTurnB).ConfigureAwait(false);

        string[] anonPromptArr = anonPrompts.ToArray();
        check((staleAnonA is null || staleAnonA.Interrupted) &&
              validAnonB is { Completed: true } &&
              !anonPromptArr.Any(p => p.Contains("去改 A", StringComparison.Ordinal)) &&
              anonPromptArr.Any(p => p.Contains("改给小王", StringComparison.Ordinal)),
            $"v1.78 R4 P0#2/#4: stale anonymous Final (e{epochTurnA}) cannot steal Turn B (e{epochTurnB}) anonymous partial brake (staleNull={staleAnonA is null}, staleInt={staleAnonA?.Interrupted}, validB={validAnonB?.Completed}, prompts={anonPromptArr.Length})");

        // 3. P1 #5: Budget-summary fallback after zero-action incomplete final step clears delivered historical ledger!
        var prevEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePrev = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var budgetDesktop = new BlockingToolDesktop(prevEntered, releasePrev);
        var budgetPrompts = new ConcurrentQueue<string>();
        int budgetCall = 0;
        var budgetModel = new IncompleteThenCompleteModelClient(req =>
        {
            budgetPrompts.Enqueue(req.UserText);
            int c = Interlocked.Increment(ref budgetCall);
            if (c == 1)
                return ("move 100,200\nclick\ndone\n", true, false); // Turn 1: executes click then gets braked
            if (req.UserText.Contains("[BUDGET_EXHAUSTED]", StringComparison.Ordinal))
                return ("say \"budget summarized\"\ndone\n", true, false); // Turn 2 budget summary: succeeds!
            if (req.UserText.Contains("Clean follow-up turn", StringComparison.Ordinal))
                return ("say \"turn 3 clean\"\ndone\n", true, false); // Turn 3: MUST NOT re-receive Turn 1's [EffectLedger]!
            return ("bogus_bad_cmd 123\n", false, true); // Turn 2 final step: failed zero-action Incomplete -> rolls back into [BUDGET_EXHAUSTED]!
        });
        using var budgetSession = new AgentSession(
            budgetModel, SkydiveWireProtocol.Default, budgetDesktop, new FakeOverlay(),
            NullTelemetrySink.Instance, new FakeArchive(), new InMemoryStore(),
            new AgentSessionOptions { VoiceHoldEnabled = false, MaxStepsPerTurn = 1 });
        budgetSession.OnVoiceSessionStarted();

        Task<AgentTurnReport> t1 = budgetSession.SubmitTurnAsync("Seed click", fromVoice: false);
        await prevEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        _ = budgetSession.TryPreflightSyncBrakeRevoke("别发", goodMetrics, "u-b1", expectedTurnEpoch: budgetSession.TurnEpoch);
        releasePrev.TrySetResult();
        _ = await t1.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        AgentTurnReport t2 = await budgetSession.SubmitTurnAsync("Single step budget turn", fromVoice: false).ConfigureAwait(false);
        AgentTurnReport t3 = await budgetSession.SubmitTurnAsync("Clean follow-up turn", fromVoice: false).ConfigureAwait(false);
        string[] bPrompts = budgetPrompts.ToArray();
        string? summaryPrompt = bPrompts.FirstOrDefault(p => p.Contains("[BUDGET_EXHAUSTED]", StringComparison.Ordinal));
        string? turn3Prompt = bPrompts.LastOrDefault();
        bool summaryGotLedger = summaryPrompt is not null && summaryPrompt.Contains("[EffectLedger]", StringComparison.Ordinal);
        bool turn3ReplayedLedger = turn3Prompt is not null && turn3Prompt.Contains("[EffectLedger]", StringComparison.Ordinal);
        check(t2.BudgetExhausted &&
              t3.Completed &&
              summaryGotLedger &&
              !turn3ReplayedLedger,
            $"v1.78 R4 P1#5: budget summary clears rolled-back delivered historical ledger (t2Budget={t2.BudgetExhausted}, t3Comp={t3.Completed}, summaryGot={summaryGotLedger}, turn3Replayed={turn3ReplayedLedger}, prompts={bPrompts.Length})");

        // 4. R5 P0#2/#4: Unconsumed anonymous preflight from Turn A MUST NOT suppress anonymous preflight on Turn B!
        var r5AEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r5ARelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r5BEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r5BRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r5Desk = new TwoTurnBlockingDesktop(r5AEntered, r5ARelease, r5BEntered, r5BRelease);
        var r5Model = new FakeModelClient(req =>
            Task.FromResult(!req.IsContinuation ? "move 100,200\nclick\npress return\ndone\n" : "done\n"));
        using var r5Session = new AgentSession(
            r5Model, SkydiveWireProtocol.Default, r5Desk, new FakeOverlay(),
            NullTelemetrySink.Instance, new FakeArchive(), new InMemoryStore(),
            new AgentSessionOptions { VoiceHoldEnabled = true });
        r5Session.OnVoiceSessionStarted();

        Task<AgentTurnReport> r5A = r5Session.SubmitTurnAsync("R5 Turn A", fromVoice: false);
        await r5AEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        // Anonymous preflight on Turn A (deliberately NEVER consumed by a Final!)
        bool anonPreflightA = r5Session.TryPreflightSyncBrakeRevoke("别发", goodMetrics, uid: null, itemId: null, expectedTurnEpoch: r5Session.TurnEpoch);
        r5ARelease.TrySetResult();
        _ = await r5A.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        Task<AgentTurnReport> r5B = r5Session.SubmitTurnAsync("R5 Turn B", fromVoice: false);
        await r5BEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        // Anonymous preflight on Turn B MUST still revoke Turn B!
        bool anonPreflightB = r5Session.TryPreflightSyncBrakeRevoke("别发", goodMetrics, uid: null, itemId: null, expectedTurnEpoch: r5Session.TurnEpoch);
        r5BRelease.TrySetResult();
        AgentTurnReport r5BRep = await r5B.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        check(anonPreflightA && anonPreflightB && r5BRep.Interrupted,
            $"v1.78 R5 P0#2/#4: unconsumed anonymous preflight from Turn A does NOT block Turn B anonymous preflight (A={anonPreflightA}, B={anonPreflightB}, B.Interrupted={r5BRep.Interrupted})");

        // 5. R5 P1#1a + #1c: Host + Core double preflight on SAME UID is idempotent (cooperative steer succeeds),
        //    and VoiceHoldEnabled=true speech_stopped hold is cleanly detached when preflight gate revokes on drop!
        var dEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dDesk = new BlockingToolDesktop(dEntered, dRelease);
        int dCalls = 0;
        var dPrompts = new ConcurrentQueue<string>();
        var dModel = new FakeModelClient(req =>
        {
            dPrompts.Enqueue(req.UserText);
            return Task.FromResult(Interlocked.Increment(ref dCalls) == 1 ? "move 100,200\nclick\ndone\n" : "say \"Steered\"\ndone\n");
        });
        double dMono = 10.0;
        using var dSession = new AgentSession(
            dModel, SkydiveWireProtocol.Default, dDesk, new FakeOverlay(),
            NullTelemetrySink.Instance, new FakeArchive(), new InMemoryStore(),
            new AgentSessionOptions { VoiceHoldEnabled = true },
            monotonicNowProvider: () => dMono);
        dSession.VoiceRouterOverrideForTesting = (inp, _, _) => Task.FromResult(
            new VoiceRouterVerdict(
                inp.State == VoiceRouterState.Running ? SemanticVoiceRouteDecision.Redirect : SemanticVoiceRouteDecision.Run,
                new Dictionary<SemanticVoiceRouteDecision, double>(),
                0.0));
        dSession.OnVoiceSessionStarted();

        Task<AgentTurnReport> dTurn = dSession.SubmitTurnAsync("Draft mail", fromVoice: false);
        await dEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        long dEpoch = dSession.TurnEpoch;
        _ = await dSession.HandleVoiceFinalTranscriptAsync("然后帮我", goodMetrics, "u-d1").ConfigureAwait(false);
        // Simulate Host preflight followed by Core preflight on the exact SAME UID ("u-d2"):
        bool hostPf = dSession.TryPreflightSyncBrakeRevoke("别发，改给小林", goodMetrics, "u-d2", expectedTurnEpoch: dEpoch, isPartial: false);
        bool corePf = dSession.TryPreflightSyncBrakeRevoke("别发，改给小林", goodMetrics, "u-d2", expectedTurnEpoch: dEpoch, isPartial: false);
        dSession.OnVoiceSpeechStopped(itemId: "u-d2");
        _ = await dSession.HandleVoiceFinalTranscriptAsync("别发，改给小林", goodMetrics, "u-d2", preflightTurnEpoch: dEpoch).ConfigureAwait(false);
        dMono += 10.0; // expire window cleanly
        dRelease.TrySetResult();
        AgentTurnReport dRep = await dTurn.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool steeredGotRedirect = dPrompts.Any(p => p.Contains("别发，改给小林", StringComparison.Ordinal));
        check(!hostPf && !corePf && dRep.Completed && steeredGotRedirect,
            $"v1.78 R5 P1#1: Host+Core double preflight on same UID is idempotent and delivers steering cleanly (completed={dRep.Completed}, gotRedirect={steeredGotRedirect})");

        // 6. R6 P1#1c: Replacement turn B preempting turn A that had PreflightSteeringBrakeUid + speech_stopped hold
        //    MUST detach A's gated hold so B is NEVER blocked or killed by A's leftover hold timer!
        var takeAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var takeARelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var takeBEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var takeBRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var takeDesk = new TwoTurnBlockingDesktop(takeAEntered, takeARelease, takeBEntered, takeBRelease);
        var takeModel = new FakeModelClient(req =>
            Task.FromResult(!req.IsContinuation ? "move 100,200\nclick\n" : "say \"Done\"\ndone\n"));
        using var takeSession = new AgentSession(
            takeModel, SkydiveWireProtocol.Default, takeDesk, new FakeOverlay(),
            NullTelemetrySink.Instance, new FakeArchive(), new InMemoryStore(),
            new AgentSessionOptions { VoiceHoldEnabled = true });
        takeSession.VoiceRouterOverrideForTesting = (inp, _, _) => Task.FromResult(
            new VoiceRouterVerdict(
                inp.State == VoiceRouterState.Running ? SemanticVoiceRouteDecision.Redirect : SemanticVoiceRouteDecision.Run,
                new Dictionary<SemanticVoiceRouteDecision, double>(),
                0.0));
        takeSession.OnVoiceSessionStarted();

        Task<AgentTurnReport> takeA = takeSession.SubmitTurnAsync("Turn A", fromVoice: false);
        await takeAEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        long takeAEpoch = takeSession.TurnEpoch;
        _ = await takeSession.HandleVoiceFinalTranscriptAsync("然后帮我", goodMetrics, "u-take1").ConfigureAwait(false);
        _ = takeSession.TryPreflightSyncBrakeRevoke("别发，改给小林", goodMetrics, "u-take2", expectedTurnEpoch: takeAEpoch, isPartial: false);
        takeSession.OnVoiceSpeechStopped(itemId: "u-take2");
        // Replacement Turn B preempts Turn A immediately!
        Task<AgentTurnReport> takeB = takeSession.SubmitTurnAsync("Turn B", fromVoice: false);
        takeARelease.TrySetResult();
        await takeBEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool bInheritedHold = takeSession.HasAnyVoiceHolds();
        takeBRelease.TrySetResult();
        AgentTurnReport takeBRep = await takeB.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        _ = await takeA.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        check(!bInheritedHold && takeBRep.Completed,
            $"v1.78 R6 P1#1c: replacement Turn B detaches Turn A's gated PreflightSteeringBrakeUid hold (inherited={bInheritedHold}, B.Completed={takeBRep.Completed})");
    }

    private sealed class TwoTurnBlockingDesktop(
        TaskCompletionSource turn1Entered,
        TaskCompletionSource releaseTurn1,
        TaskCompletionSource turn2Entered,
        TaskCompletionSource releaseTurn2) : FakeDesktopEnv
    {
        private int _clicks;
        public override async Task<ToolExecutionResult> ExecuteDesktopActionAsync(
            WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            if (command.Action is ClickAction)
            {
                int c = Interlocked.Increment(ref _clicks);
                if (c == 1)
                {
                    turn1Entered.TrySetResult();
                    await releaseTurn1.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                else if (c == 2)
                {
                    turn2Entered.TrySetResult();
                    await releaseTurn2.Task.WaitAsync(ct).ConfigureAwait(false);
                }
            }
            return ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true);
        }
    }

    private sealed class IncompleteThenCompleteModelClient(Func<ModelTurnRequest, (string Text, bool CompletedCleanly, bool IsIncomplete)> handler) : IAgentModelClient
    {
        private ulong _gen;
        public ulong? ReserveResponseGeneration() => Interlocked.Increment(ref _gen);
        public bool RollbackUncommittedZeroActionGeneration(ulong? responseGeneration) => true;
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            var (text, completedCleanly, isIncomplete) = handler(request);
            onTextDelta(text);
            ulong gen = Volatile.Read(ref _gen);
            return Task.FromResult(new ModelTurnOutcome(
                text,
                $"resp_{gen}",
                completedCleanly ? "completed" : (isIncomplete ? "incomplete" : "failed"),
                CompletedCleanly: completedCleanly,
                ResponseGeneration: gen));
        }
        public void ResetConversation() { }
    }

    private static async Task TestSingleTrackVoiceCoordinatorConcurrencyAsync(Action<bool, string> check)
    {
        double now = 10.0;
        var host = new FakeSingleTrackHost();
        var telemetry = new RecordingTelemetry(keepText: true);

        // 1. Late Stop during blocked router await preserves younger UID and re-drains cleanly!
        var routeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRoute = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int routeCalls = 0;

        using var coordinator = new SingleTrackVoiceCoordinator(
            host,
            async (input, _, ct) =>
            {
                int c = Interlocked.Increment(ref routeCalls);
                if (c == 1)
                {
                    routeEntered.TrySetResult();
                    await releaseRoute.Task.WaitAsync(ct).ConfigureAwait(false);
                    return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Stop, new Dictionary<SemanticVoiceRouteDecision, double>(), 5.0);
                }
                return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 2.0);
            },
            telemetry: telemetry,
            clock: () => now);

        host.State = VoiceRouterState.Running;
        host.TurnEpoch = 5;
        coordinator.IngestFinal("先停下来", "u-stop");
        await routeEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        // While Stop is awaiting router, a younger utterance arrives AND epoch stays 5 -> Stop consumes ONLY u-stop, preserves u-younger, and re-drains!
        host.State = VoiceRouterState.Idle;
        coordinator.IngestFinal("打开计算器", "u-younger");
        releaseRoute.TrySetResult();
        await coordinator.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        check(host.StopEpochs.Count == 1 && host.StopEpochs[0] == 5 &&
              host.RunGoals.Count == 1 && host.RunGoals[0] == "打开计算器",
            $"v1.78: SingleTrackVoiceCoordinator Stop retires only origin UID and re-drains younger utterance (stops={host.StopEpochs.Count}, runs=[{string.Join(",", host.RunGoals)}])");

        // 2. Unconditional async Stop staleness guard across Idle when epoch advanced during await!
        host.StopEpochs.Clear();
        host.RunGoals.Clear();
        routeCalls = 0;
        var staleRouteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStaleRoute = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var staleCoord = new SingleTrackVoiceCoordinator(
            host,
            async (_, _, ct) =>
            {
                if (Interlocked.Increment(ref routeCalls) == 1)
                {
                    staleRouteEntered.TrySetResult();
                    await releaseStaleRoute.Task.WaitAsync(ct).ConfigureAwait(false);
                    return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Stop, new Dictionary<SemanticVoiceRouteDecision, double>(), 5.0);
                }
                return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Wait, new Dictionary<SemanticVoiceRouteDecision, double>(), 1.0);
            },
            telemetry: telemetry,
            clock: () => now);

        host.State = VoiceRouterState.Idle;
        host.TurnEpoch = 10;
        staleCoord.IngestFinal("不需要继续做了", "u-stale");
        await staleRouteEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        host.TurnEpoch = 11; // Newer turn started while Stop was in flight!
        releaseStaleRoute.TrySetResult();
        await staleCoord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        check(host.StopEpochs.Count == 0,
            "v1.78: SingleTrackVoiceCoordinator rejects stale async Stop when TurnEpoch advanced even in Idle");

        // 3. Confirm Gate strict single-UID onset-bound authority & deterministic routing (0 backend router calls!)
        int confirmBackendCalls = 0;
        Guid reviewId = Guid.NewGuid();
        host.State = VoiceRouterState.ConfirmPending;
        host.TurnEpoch = 20;
        host.ActiveReviewId = reviewId;
        host.ReviewOnsetUid = "u-review-onset";
        host.ConfirmFinals.Clear();

        using var confirmCoord = new SingleTrackVoiceCoordinator(
            host,
            (_, _, _) =>
            {
                Interlocked.Increment(ref confirmBackendCalls);
                return Task.FromResult(new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 1.0));
            },
            telemetry: telemetry,
            clock: () => now);

        // Wrong UID Final is rejected even with exact approval phrase!
        confirmCoord.IngestFinal("确认发送", "u-wrong-uid");
        await confirmCoord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        int afterWrongUid = host.ConfirmFinals.Count;

        // Matching onset UID Final routes deterministically to host Confirm Gate callback (0 backend calls)!
        confirmCoord.IngestFinal("确认发送", "u-review-onset");
        await confirmCoord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        check(confirmBackendCalls == 0 &&
              afterWrongUid == 0 &&
              host.ConfirmFinals.Count == 1 &&
              host.ConfirmFinals[0].ReviewId == reviewId &&
              host.ConfirmFinals[0].Match == ActionReviewVoiceMatch.Approve(ReviewActionKind.Send),
            "v1.78: SingleTrackVoiceCoordinator enforces deterministic single-UID onset-bound Confirm Gate (0 backend calls, wrong UID blocked)");

        // 4. Running.Run merges dirty goal cleanly without cancelling SSE, drains ONCE before terminal,
        //    and Ambient / Other bystander text is NEVER leaked into telemetry!
        host.State = VoiceRouterState.Running;
        host.TurnEpoch = 30;
        host.SpeakerAdmissionActive = true;
        host.SpeakerHints["u-bystander"] = LiveSpeakerHint.Other;
        using var runCoord = new SingleTrackVoiceCoordinator(
            host,
            (inp, _, _) =>
            {
                if (inp.LiveSpeaker == LiveSpeakerHint.Other)
                    return Task.FromResult(new VoiceRouterVerdict(SemanticVoiceRouteDecision.Ambient, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0, "speaker_other"));
                return Task.FromResult(new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 2.0));
            },
            telemetry: telemetry,
            clock: () => now);

        runCoord.IngestFinal("打开 Teams", "u-r1");
        await runCoord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        runCoord.IngestFinal("给欣然发消息", "u-r2");
        await runCoord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        string? drainedOnce = runCoord.ConsumeDirtyGoalForContinuation();
        string? drainedTwice = runCoord.ConsumeDirtyGoalForContinuation();

        runCoord.IngestFinal("BYSTANDER_PRIVATE_CHAT_777", "u-bystander");
        await runCoord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool leakedBystander = telemetry.Events.Any(e =>
            e.Properties is not null &&
            e.Properties.Values.Any(v => v is string s && s.Contains("BYSTANDER_PRIVATE_CHAT_777", StringComparison.Ordinal)));

        check(drainedOnce is not null &&
              drainedOnce.Contains("打开 Teams", StringComparison.Ordinal) &&
              drainedOnce.Contains("给欣然发消息", StringComparison.Ordinal) &&
              drainedTwice is null &&
              !leakedBystander &&
              runCoord.AmbientBuffer.ActiveCount(now) == 1,
            "v1.78: SingleTrackVoiceCoordinator drains dirty Running goal exactly once, buffers Active ambient, and never leaks bystander text to telemetry");

        // 5. R1 P1#10 + P1#11 + P1#12:
        //    (a) Reset() during blocked router await unblocks coordinator so subsequent utterance drains cleanly!
        //    (b) Live speaker upgrade Unknown -> Other during router await strips text_preview from voice.router_decision!
        //    (c) Running A -> Running B cross-epoch staleness re-evaluates cleanly without applying A's verdict to B!
        var resetBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResetRoute = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int resetRouteCount = 0;
        host.RunGoals.Clear();
        host.State = VoiceRouterState.Idle;
        host.TurnEpoch = 50;
        host.SpeakerAdmissionActive = true;
        host.SpeakerHints["u-upg"] = LiveSpeakerHint.Unknown;

        using var resetCoord = new SingleTrackVoiceCoordinator(
            host,
            async (inp, _, ct) =>
            {
                int idx = Interlocked.Increment(ref resetRouteCount);
                if (idx == 1)
                {
                    resetBlocked.TrySetResult();
                    await releaseResetRoute.Task.WaitAsync(ct).ConfigureAwait(false);
                    return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 1.0);
                }
                if (inp.Text.Contains("UPGRADE_BYSTANDER_SECRET", StringComparison.Ordinal))
                {
                    // Simulate CAM++ upgrading speaker from Unknown -> Other WHILE router await is running!
                    host.SpeakerHints["u-upg"] = LiveSpeakerHint.Other;
                }
                return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 1.0);
            },
            telemetry: telemetry,
            clock: () => now);

        resetCoord.IngestFinal("阻塞中的旧句", "u-blocked");
        await resetBlocked.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        resetCoord.Reset(); // Must NOT permanently wedge _drainInFlight!
        releaseResetRoute.TrySetResult();

        resetCoord.IngestFinal("重置后的新句", "u-after-reset");
        await resetCoord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        resetCoord.IngestFinal("UPGRADE_BYSTANDER_SECRET", "u-upg");
        await resetCoord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool leakedUpgradedBystander = telemetry.Events.Any(e =>
            e.Properties is not null &&
            e.Properties.Values.Any(v => v is string s && s.Contains("UPGRADE_BYSTANDER_SECRET", StringComparison.Ordinal)));

        check(host.RunGoals.Contains("重置后的新句") && !leakedUpgradedBystander,
            $"v1.78 R1: Coordinator Reset() during blocked await unblocks fresh drains (runs=[{string.Join(",", host.RunGoals)}]) and post-await Unknown->Other upgrade strips text_preview");

        // 6. R2 P1#9: Multi-UID per-UID speaker downgrade (u1: Owner -> Unknown while u2 stays Owner) strips text_preview!
        var multiUidEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMultiUid = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.State = VoiceRouterState.Idle;
        host.TurnEpoch = 60;
        host.SpeakerAdmissionActive = true;
        host.SpeakerHints["u-m1"] = LiveSpeakerHint.Owner;
        host.SpeakerHints["u-m2"] = LiveSpeakerHint.Owner;
        int multiCall = 0;

        using var multiUidCoord = new SingleTrackVoiceCoordinator(
            host,
            async (_, _, ct) =>
            {
                if (Interlocked.Increment(ref multiCall) == 1)
                    return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Wait, new Dictionary<SemanticVoiceRouteDecision, double>(), 1.0);
                multiUidEntered.TrySetResult();
                await releaseMultiUid.Task.WaitAsync(ct).ConfigureAwait(false);
                return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 1.0);
            },
            telemetry: telemetry,
            clock: () => now);

        multiUidCoord.IngestFinal("MULTI_UID_SECRET_PREFIX", "u-m1");
        await multiUidCoord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        multiUidCoord.IngestFinal("打开计算器", "u-m2");
        await multiUidEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        host.SpeakerHints["u-m1"] = LiveSpeakerHint.Unknown; // Earlier UID changes while trailing UID stays Owner!
        releaseMultiUid.TrySetResult();
        await multiUidCoord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        bool leakedMultiUidChanged = telemetry.Events.Any(e =>
            e.Properties is not null &&
            e.Properties.TryGetValue("text_preview", out object? p) &&
            p is string s &&
            s.Contains("MULTI_UID_SECRET_PREFIX", StringComparison.Ordinal) &&
            s.Contains("打开计算器", StringComparison.Ordinal));
        check(!leakedMultiUidChanged,
            "v1.78 R2: SingleTrackVoiceCoordinator compares speaker hints per-UID and strips text_preview when an earlier stitched UID changes");

        // 7. R3 P1#9: Earlier Owner UID + current Unknown trailing UID MUST NOT promote routerInput.LiveSpeaker to Owner!
        LiveSpeakerHint? observedTrailingSpeaker = null;
        host.State = VoiceRouterState.Idle;
        host.TurnEpoch = 70;
        host.SpeakerAdmissionActive = true;
        host.SpeakerHints["u-s1"] = LiveSpeakerHint.Owner;
        host.SpeakerHints["u-s2"] = LiveSpeakerHint.Unknown;
        int sCall = 0;
        using var unknownTrailCoord = new SingleTrackVoiceCoordinator(
            host,
            (inp, _, _) =>
            {
                if (Interlocked.Increment(ref sCall) == 1)
                    return Task.FromResult(new VoiceRouterVerdict(SemanticVoiceRouteDecision.Wait, new Dictionary<SemanticVoiceRouteDecision, double>(), 1.0));
                observedTrailingSpeaker = inp.LiveSpeaker;
                return Task.FromResult(new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 1.0));
            },
            telemetry: telemetry,
            clock: () => now);
        unknownTrailCoord.IngestFinal("打开", "u-s1");
        await unknownTrailCoord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        unknownTrailCoord.IngestFinal("计算器", "u-s2");
        await unknownTrailCoord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        check(observedTrailingSpeaker == LiveSpeakerHint.Unknown,
            $"v1.78 R3: earlier Owner UID does NOT promote Unknown trailing UID to Owner (got {observedTrailingSpeaker})");
    }

    private static float[] MakeUnitVector(int hotIndex)
    {
        var v = new float[SpeakerEmbeddingMath.EmbeddingDimension];
        v[hotIndex] = 1.0f;
        return v;
    }

    private static byte[] MakeSinePcm24k(double durationSeconds, float amplitude)
    {
        int sampleCount = (int)Math.Round(durationSeconds * SpeakerEmbeddingMath.SampleRate24k);
        var bytes = new byte[sampleCount * 2];
        for (int i = 0; i < sampleCount; i++)
        {
            double t = (double)i / SpeakerEmbeddingMath.SampleRate24k;
            short sample = (short)Math.Clamp(Math.Round(Math.Sin(2.0 * Math.PI * 220.0 * t) * amplitude * short.MaxValue), short.MinValue, short.MaxValue);
            bytes[i * 2] = (byte)(sample & 0xFF);
            bytes[(i * 2) + 1] = (byte)((sample >> 8) & 0xFF);
        }
        return bytes;
    }

    private sealed class ScriptedBackend(Func<float[]?> fn) : ISpeakerEmbeddingBackend
    {
        public bool IsAvailable => true;
        public float[]? ExtractEmbedding(ReadOnlySpan<float> waveform16k) => fn();
    }

    private sealed class FakeSingleTrackHost : ISingleTrackVoiceHost
    {
        public VoiceRouterState State { get; set; } = VoiceRouterState.Idle;
        public long TurnEpoch { get; set; } = 1;
        public Guid? ActiveReviewId { get; set; }
        public string? ReviewOnsetUid { get; set; }
        public bool IsMuted { get; set; }
        public bool SpeakerAdmissionActive { get; set; }
        public Dictionary<string, LiveSpeakerHint> SpeakerHints { get; } = new(StringComparer.Ordinal);
        public List<string> RunGoals { get; } = [];
        public List<long> StopEpochs { get; } = [];
        public List<(Guid ReviewId, ActionReviewVoiceMatch Match)> ConfirmFinals { get; } = [];

        public SingleTrackHostState CaptureState() =>
            new(State, TurnEpoch, ActiveReviewId, ReviewOnsetUid, IsMuted, SpeakerAdmissionActive, "Desktop");

        public LiveSpeakerHint GetLiveSpeakerHint(string? utteranceId) =>
            utteranceId is not null && SpeakerHints.TryGetValue(utteranceId, out LiveSpeakerHint h) ? h : LiveSpeakerHint.Unknown;

        public Task OnRunFromIdleAsync(string goal, IReadOnlyList<string> utteranceIds, bool speechConfirmed, long preAwaitEpoch, CancellationToken ct)
        {
            RunGoals.Add(goal);
            return Task.CompletedTask;
        }

        public Task OnRedirectConfirmedAsync(string replacementGoal, IReadOnlyList<string> utteranceIds, long preAwaitEpoch, CancellationToken ct)
        {
            RunGoals.Add(replacementGoal);
            return Task.CompletedTask;
        }

        public Task OnCancelPartialRedirectAsync(long preAwaitEpoch, CancellationToken ct) => Task.CompletedTask;

        public Task OnStopAsync(VoiceRouterState originState, long preAwaitEpoch, Guid? originReviewId, IReadOnlyList<string> retiredUtteranceIds, CancellationToken ct)
        {
            StopEpochs.Add(preAwaitEpoch);
            return Task.CompletedTask;
        }

        public Task OnConfirmPendingFinalAsync(string finalText, string? utteranceId, Guid reviewId, ActionReviewVoiceMatch deterministicMatch, CancellationToken ct)
        {
            ConfirmFinals.Add((reviewId, deterministicMatch));
            return Task.CompletedTask;
        }

        public Task OnCancelUnconfirmedTurnAsync(long preAwaitEpoch, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class RecordingTelemetry(bool keepText) : ITelemetrySink
    {
        public bool KeepText => keepText;
        public string? TelemetryDirectory => null;
        public ConcurrentQueue<(string EventName, IReadOnlyDictionary<string, object?>? Properties)> Events { get; } = new();
        public void RecordEvent(string eventName, int turnId = 0, IReadOnlyDictionary<string, object?>? properties = null) =>
            Events.Enqueue((eventName, properties));
        public string? SaveFrame(int turnId, int step, string tag, byte[] jpegBytes) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class FakeModelClient(Func<ModelTurnRequest, Task<string>> handler) : IAgentModelClient
    {
        private ulong _gen;
        public ulong? ReserveResponseGeneration() => Interlocked.Increment(ref _gen);
        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            string txt = await handler(request).ConfigureAwait(false);
            onTextDelta(txt);
            return new ModelTurnOutcome(txt, "resp_1", "completed", CompletedCleanly: true, ResponseGeneration: ReserveResponseGeneration());
        }
        public void ResetConversation() { }
    }

    private class FakeDesktopEnv : IDesktopEnvironment
    {
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWin";
        public IReadOnlyList<string> HeldInputs => [];
        public CursorSpeedPreset CursorSpeed { get; set; } = CursorSpeedPreset.Fast;
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1000, 1000, new PixelRect(0, 0, 1000, 1000), 1, 1, "TestApp", "TestWin", true));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public virtual Task<ToolExecutionResult> ExecuteDesktopActionAsync(
            WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true));
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class BlockingToolDesktop(TaskCompletionSource entered, TaskCompletionSource release) : FakeDesktopEnv
    {
        public ConcurrentQueue<string> ExecutedTools { get; } = new();

        public override async Task<ToolExecutionResult> ExecuteDesktopActionAsync(
            WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (command.Action is ClickAction)
            {
                ExecutedTools.Enqueue("click");
                entered.TrySetResult();
                try { await release.Task.WaitAsync(ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
                return ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true) with { PostedEvents = 2 };
            }
            if (string.Equals(command.ToolName, "press", StringComparison.Ordinal))
            {
                ExecutionPermit.Post(true, () => ExecutedTools.Enqueue("press"));
                return ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true) with { PostedEvents = 2 };
            }
            return ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true);
        }
    }

    private sealed class FakeOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => "none";
    }

    private sealed class FakeArchive : IScreenArchive
    {
        private int _seq;
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => Interlocked.Increment(ref _seq);
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class InMemoryStore : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => string.Empty;
    }
}
