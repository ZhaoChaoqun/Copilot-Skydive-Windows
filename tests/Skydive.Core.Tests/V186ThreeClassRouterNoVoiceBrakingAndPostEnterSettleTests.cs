using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;

namespace Skydive.Core.Tests;

internal static class V186ThreeClassRouterNoVoiceBrakingAndPostEnterSettleTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestSingleTrackPlanInitialSpeechConfirmedCjkWhitespaceAndRemoveUnconfirmed(check);
        await TestLocalFallbackDelegationThroughCloudDecisionSidecarAsync(check).ConfigureAwait(false);
        await TestConfirmGateVoiceCancelCorrectionAndOnsetMismatchAsync(check).ConfigureAwait(false);
        await TestIgnoredBargeInRemovesOnlyUnconfirmedPartialSegmentAsync(check).ConfigureAwait(false);
        TestPostEnterSettleConfigAndCommitKeyRules(check);
        await TestPostEnterSettleLiveSessionInterruptAndLauncherExemptionAsync(check).ConfigureAwait(false);
    }

    private static void TestSingleTrackPlanInitialSpeechConfirmedCjkWhitespaceAndRemoveUnconfirmed(Action<bool, string> check)
    {
        // 1. initialSpeechConfirmed: dropping sole unconfirmed segment on an unconfirmed turn MUST NOT flip SpeechConfirmed -> true!
        var unconfPlan = new SingleTrackPlan();
        unconfPlan.Begin("打开 Teams", turnEpoch: 1, speechConfirmed: false, ["u1"]);
        bool beforeRemove = !unconfPlan.SpeechConfirmed;
        bool removed = unconfPlan.RemoveUnconfirmedSegment("u1");
        bool staysUnconfirmedWhenEmpty = !unconfPlan.SpeechConfirmed;

        // Confirmed segment MUST NOT be removed by RemoveUnconfirmedSegment!
        var confPlan = new SingleTrackPlan();
        confPlan.Begin("打开 Teams", turnEpoch: 2, speechConfirmed: true, ["u2"]);
        bool confirmedUntouched = !confPlan.RemoveUnconfirmedSegment("u2") &&
                                  confPlan.SpeechConfirmed &&
                                  confPlan.ActiveGoal == "打开 Teams";

        check(beforeRemove && removed && staysUnconfirmedWhenEmpty && confirmedUntouched,
            $"v1.86 #196: SingleTrackPlan initialSpeechConfirmed blocks vacuous true on sole unconfirmed drop ({staysUnconfirmedWhenEmpty}) and protects confirmed segments ({confirmedUntouched})");

        // 2. IsTrivialCjkWhitespaceEquivalent: single CJK-adjacent ASCII space only; preserves Finals, case, punctuation, non-CJK, and multi-spaces!
        check(SingleTrackPlan.IsTrivialCjkWhitespaceEquivalent("打开 Teams", "打开Teams") &&
              SingleTrackPlan.IsTrivialCjkWhitespaceEquivalent("给 Alice 发消息", "给Alice发消息") &&
              !SingleTrackPlan.IsTrivialCjkWhitespaceEquivalent("打开  Teams", "打开Teams") &&
              !SingleTrackPlan.IsTrivialCjkWhitespaceEquivalent("输入 A  B", "输入 A B") &&
              !SingleTrackPlan.IsTrivialCjkWhitespaceEquivalent("open app", "openapp") &&
              !SingleTrackPlan.IsTrivialCjkWhitespaceEquivalent("Type ABC", "Type abc") &&
              !SingleTrackPlan.IsTrivialCjkWhitespaceEquivalent("Send 1.5", "Send 1,5"),
            "v1.86 #196: IsTrivialCjkWhitespaceEquivalent collapses only single CJK-adjacent ASCII spaces and preserves multi-space/case/punctuation/ASCII");

        // 3. Unconfirmed partial -> partial CJK whitespace jitter is ignored (NOT dirty),
        //    whereas authoritative Final ALWAYS preserves literal text (becomes dirty)!
        var plan = new SingleTrackPlan();
        plan.Begin("打开 Teams", turnEpoch: 3, speechConfirmed: false, ["u3"]);
        plan.ApplyInFlightRun("打开Teams", speechConfirmed: false, ["u3"]);
        bool partialJitterSuppressed = !plan.IsDirty && plan.ActiveGoal == "打开 Teams" && !plan.SpeechConfirmed;

        plan.ApplyInFlightRun("打开Teams", speechConfirmed: true, ["u3"]);
        bool finalLiteralPreserved = plan.IsDirty && plan.ActiveGoal == "打开Teams" && plan.SpeechConfirmed;

        check(partialJitterSuppressed && finalLiteralPreserved,
            $"v1.86 #196: SingleTrackPlan suppresses unconfirmed partial CJK jitter ({partialJitterSuppressed}) while preserving authoritative Final literals ({finalLiteralPreserved})");
    }

    private static async Task TestLocalFallbackDelegationThroughCloudDecisionSidecarAsync(Action<bool, string> check)
    {
        // When local sidecar returns 503 in Active mode, CloudDecisionSidecar strips "fallback:" and delegates to
        // 3-class DeterministicFallbackRoute: partials -> Wait, confirmed Finals -> Run, Other -> Chat, Overlap -> Wait!
        using var handler = new DelegateHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var localPredictor = new LocalDecisionSidecar(new Uri("http://127.0.0.1:8088/"), handler);
        var dummyConn = new AzureConnection(_ => ValueTask.FromResult("tok"), _ => null);

        using CloudDecisionSidecar? sidecar = CloudDecisionSidecar.Create(
            dummyConn,
            NullTelemetrySink.Instance,
            () => "Notepad",
            key => key switch
            {
                "SKYDIVE_DECISION_BACKEND" => "local",
                "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                "SKYDIVE_DECISION_LOCAL_URL" => "http://127.0.0.1:8088",
                _ => null
            },
            localPredictor: localPredictor);

        check(sidecar is not null && sidecar.IsActive, "v1.86 #196: Active local CloudDecisionSidecar created");
        if (sidecar is null)
            return;

        VoiceRouterVerdict partialFallback = await sidecar.RouteAsync(
            new VoiceRouterInput("打开计算器"), VoiceRouterState.Idle, speechConfirmed: false).ConfigureAwait(false);
        VoiceRouterVerdict finalFallback = await sidecar.RouteAsync(
            new VoiceRouterInput("打开计算器"), VoiceRouterState.Idle, speechConfirmed: true).ConfigureAwait(false);
        VoiceRouterVerdict runningFinalFallback = await sidecar.RouteAsync(
            new VoiceRouterInput("停！别发了！"), VoiceRouterState.Running, speechConfirmed: true).ConfigureAwait(false);
        VoiceRouterVerdict otherShortCircuit = await sidecar.RouteAsync(
            new VoiceRouterInput("打开计算器", LiveSpeakerHint.Other), VoiceRouterState.Idle, speechConfirmed: true).ConfigureAwait(false);
        VoiceRouterVerdict overlapShortCircuit = await sidecar.RouteAsync(
            new VoiceRouterInput("打开计算器", LiveSpeakerHint.Overlap), VoiceRouterState.Idle, speechConfirmed: true).ConfigureAwait(false);

        check(partialFallback.Decision == SemanticVoiceRouteDecision.Wait &&
              partialFallback.ShortCircuitedReason == "fallback:local_server_unreachable" &&
              finalFallback.Decision == SemanticVoiceRouteDecision.Run &&
              finalFallback.ShortCircuitedReason == "fallback:local_server_unreachable" &&
              runningFinalFallback.Decision == SemanticVoiceRouteDecision.Run &&
              otherShortCircuit.Decision == SemanticVoiceRouteDecision.Chat &&
              otherShortCircuit.ShortCircuitedReason == "speaker_other" &&
              overlapShortCircuit.Decision == SemanticVoiceRouteDecision.Wait &&
              overlapShortCircuit.ShortCircuitedReason == "speaker_overlap",
            $"v1.86 #196: Active local fallback delegates cleanly to 3-class DeterministicFallbackRoute without double fallback prefix (partial={partialFallback.ShortCircuitedReason}, final={finalFallback.ShortCircuitedReason})");
    }

    private static async Task TestConfirmGateVoiceCancelCorrectionAndOnsetMismatchAsync(Action<bool, string> check)
    {
        var near = new SpeechUtteranceMetrics(0.08, 0.04, 500, 25);

        // 1. Stale onsetReviewId mismatch on Confirm Gate cancel (Review A replaced by Review B) ->
        //    emits action_review.voice_cancel_rejected_onset_mismatch and does NOT cancel Review B!
        {
            var telemetry = new CapturingTelemetry();
            var host = new SimpleReviewHost();
            var desktop = new V186Desktop { ReviewHost = host };
            var model = new ScriptedTurnModel(
                (_, _) => Task.FromResult("confirm 15000 20,20\n"),
                (_, _) => Task.FromResult("confirm 15000 20,20\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, telemetry);
            session.OnVoiceSessionStarted();

            Task<AgentTurnReport> turn = session.SubmitTurnAsync("Send email", fromVoice: false);
            ActionReviewPrompt revA = await WaitForReviewAsync(session).ConfigureAwait(false);
            // Speech uA starts during Review A -> bound to revA.Id
            session.OnVoiceSpeechStarted("uA");
            // UI approves Review A -> turn moves to Review B!
            host.Respond!(revA.Id, true);
            ActionReviewPrompt revB = await WaitForReviewAsync(session, excludeId: revA.Id).ConfigureAwait(false);

            // Unconfirmed partial "取消" on Review B MUST NOT dismiss Review B!
            session.OnVoiceSpeechStarted("uB_partial");
            session.OnVoicePartialTranscript("取消", "uB_partial", near);
            bool partialDidNotDismiss = session.VisibleReviewForTesting?.Id == revB.Id;

            // Stale Final for uA ("别发了") arrives while Review B is active -> onsetReviewId == revA.Id != revB.Id -> REJECTED!
            _ = await session.HandleVoiceFinalTranscriptAsync("别发了", near, "uA").ConfigureAwait(false);
            bool reviewBStillVisible = session.VisibleReviewForTesting?.Id == revB.Id;
            bool loggedMismatch = telemetry.Events.Any(e => e.Name == "action_review.voice_cancel_rejected_onset_mismatch");

            // Now valid voice Final spoken during Review B ("改成发给王五") cleanly invalidates Review B and feeds LLM!
            session.OnVoiceSpeechStarted("uB_corr");
            _ = await session.HandleVoiceFinalTranscriptAsync("改成发给王五", near, "uB_corr").ConfigureAwait(false);
            AgentTurnReport rep = await turn.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            ModelTurnRequest? round3 = model.Requests.Count >= 3 ? model.Requests[2] : null;
            bool correctionFedToLlm =
                rep.Completed &&
                round3 is not null &&
                round3.UserText.Contains("[Action review] status=invalidated", StringComparison.Ordinal) &&
                round3.UserText.Contains("改成发给王五", StringComparison.Ordinal);

            check(partialDidNotDismiss && reviewBStillVisible && loggedMismatch && correctionFedToLlm,
                $"v1.86 #196: Confirm Gate rejects partial cancel ({partialDidNotDismiss}), rejects stale Review-A cancel ({reviewBStillVisible}/{loggedMismatch}), and feeds voice correction to LLM ({correctionFedToLlm})");
        }

        // 2. Valid voice Final cancel on Confirm Gate cleanly cancels Review WITHOUT aborting turn and feeds `[Action review] status=cancelled_by_user` + text to LLM!
        {
            var host = new SimpleReviewHost();
            var desktop = new V186Desktop { ReviewHost = host };
            var model = new ScriptedTurnModel(
                (_, _) => Task.FromResult("confirm 15000 20,20\nclick\npress return\n"),
                (_, _) => Task.FromResult("say \"Understood, not sent\"\ndone\n"));
            using var session = CreateSession(model, desktop);
            session.OnVoiceSessionStarted();

            Task<AgentTurnReport> turn = session.SubmitTurnAsync("Send message", fromVoice: false);
            _ = await WaitForReviewAsync(session).ConfigureAwait(false);
            session.OnVoiceSpeechStarted("uCancel");
            _ = await session.HandleVoiceFinalTranscriptAsync("别发了", near, "uCancel").ConfigureAwait(false);

            AgentTurnReport rep = await turn.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            ModelTurnRequest? round2 = model.Requests.Count >= 2 ? model.Requests[1] : null;
            bool cancelFedCleanly =
                rep.Completed &&
                desktop.ExecutedTools.IsEmpty &&
                round2 is not null &&
                round2.UserText.Contains("[Action review] status=cancelled_by_user", StringComparison.Ordinal) &&
                round2.UserText.Contains("别发了", StringComparison.Ordinal);

            check(cancelFedCleanly,
                $"v1.86 #196: Confirm Gate voice Final cancel truncates trailing commands ({desktop.ExecutedTools.Count}) and feeds [Action review] status=cancelled_by_user + text to LLM ({cancelFedCleanly})");
        }

        // 3. Codex R1 P1#3 + P1#4 + P1#6:
        //    (a) HideAsync crossing review deadline after voice cancel still reports status=cancelled_by_user (NEVER Elapsed);
        //    (b) Voice turned on MID text-turn still delivers [Updated goal] on Confirm correction;
        //    (c) Focus drift during HideAsync after voice cancel fails closed (Interrupted)!
        {
            // (a) + (b): Text turn starts WITHOUT voice -> Confirm appears -> OnVoiceSessionStarted() mid-turn ->
            //            voice cancel arrives BEFORE 60ms deadline -> HideAsync waits 90ms crossing deadline ->
            //            still reports status=cancelled_by_user AND delivers [Updated goal]!
            var hideDelayHost = new DelayHideReviewHost(hideDelayMs: 90);
            var desktop = new V186Desktop { ReviewHost = hideDelayHost };
            var model = new ScriptedTurnModel(
                (_, _) => Task.FromResult("confirm 60 20,20\n"),
                (_, _) => Task.FromResult("say \"Cancelled cleanly\"\ndone\n"));
            using var session = CreateSession(model, desktop);
            // Notice: voice is NOT started before SubmitTurnAsync (text turn)!
            Task<AgentTurnReport> turn = session.SubmitTurnAsync("Text-origin send email", fromVoice: false);
            _ = await WaitForReviewAsync(session).ConfigureAwait(false);
            session.OnVoiceSessionStarted(); // Voice enabled mid-text-turn!
            session.OnVoiceSpeechStarted("uMidVoiceCancel");
            _ = await session.HandleVoiceFinalTranscriptAsync("别发了", near, "uMidVoiceCancel").ConfigureAwait(false);
            AgentTurnReport rep = await turn.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            ModelTurnRequest? round2 = model.Requests.Count >= 2 ? model.Requests[1] : null;
            bool cancelSurvivedHideDeadlineAndMidTurnVoice =
                rep.Completed &&
                round2 is not null &&
                round2.UserText.Contains("[Action review] status=cancelled_by_user", StringComparison.Ordinal) &&
                !round2.UserText.Contains("status=elapsed", StringComparison.Ordinal) &&
                round2.UserText.Contains("别发了", StringComparison.Ordinal);

            // (c): Focus drift during HideAsync after voice cancel MUST fail closed (Interrupted, 0 round-2 calls)!
            var driftHideGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var driftHideEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var driftHost = new DelayHideReviewHost(hideDelayMs: 0, onHideEntered: driftHideEntered, hideGate: driftHideGate);
            var driftDesktop = new V186Desktop { ReviewHost = driftHost };
            var driftModel = new ScriptedTurnModel(
                (_, _) => Task.FromResult("confirm 15000 20,20\n"),
                (_, _) => Task.FromResult("done\n"));
            using var driftSession = CreateSession(driftModel, driftDesktop);
            driftSession.OnVoiceSessionStarted();
            Task<AgentTurnReport> driftTurn = driftSession.SubmitTurnAsync("Drift cancel", fromVoice: false);
            _ = await WaitForReviewAsync(driftSession).ConfigureAwait(false);
            driftSession.OnVoiceSpeechStarted("uDriftCancel");
            _ = await driftSession.HandleVoiceFinalTranscriptAsync("别发了", near, "uDriftCancel").ConfigureAwait(false);
            await driftHideEntered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            driftDesktop.CurrentFocus = new LiveFocusIdentity(999, 9999, 1); // Focus drifted during HideAsync!
            driftHideGate.TrySetResult();
            AgentTurnReport driftRep = await driftTurn.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            bool focusDriftFailedClosed = driftRep.Interrupted && driftModel.Requests.Count == 1;

            // (d) Codex R1 P1#5: MeetingAssist + Active confirms bound Owner cancel while rejecting high-conf Other!
            var policy = new VoiceAdmissionPolicy();
            var ownerMatch = new SpeakerMatchResult(SpeakerLabel.Owner, 0.90f, SpeakerMatchConfidence.High, true, 1200, AudioDeviceBucket.BuiltInMic,
                new AcousticProximityMetrics(0.1, 0.002, 20, 5, AcousticProximityBand.Near), false);
            var otherMatch = new SpeakerMatchResult(SpeakerLabel.Other(1), 0.15f, SpeakerMatchConfidence.High, true, 1200, AudioDeviceBucket.BuiltInMic,
                new AcousticProximityMetrics(0.1, 0.002, 20, 5, AcousticProximityBand.Near), false);
            var ownerBoundMeetingCancel = policy.EvaluateAddressee("别发了", ownerMatch, [], VoiceInteractionMode.MeetingAssist, true, 100.0, confirmPendingActive: true);
            var otherBoundMeetingCancel = policy.EvaluateAddressee("别发了", otherMatch, [], VoiceInteractionMode.MeetingAssist, true, 100.0, confirmPendingActive: true);
            var unheldPttBoundCancel = policy.EvaluateAddressee("别发了", ownerMatch, [], VoiceInteractionMode.PushToTalk, true, 100.0, isPushToTalkActive: false, confirmPendingActive: true);
            bool meetingConfirmOk =
                ownerBoundMeetingCancel.Kind == VoiceAdmissionDecisionKind.Admit &&
                otherBoundMeetingCancel.Kind == VoiceAdmissionDecisionKind.IgnoreAmbient &&
                unheldPttBoundCancel.Kind == VoiceAdmissionDecisionKind.IgnoreAmbient;

            check(cancelSurvivedHideDeadlineAndMidTurnVoice && focusDriftFailedClosed && meetingConfirmOk,
                $"v1.86 R1 P1#3/#4/#5/#6: hide-deadline cancel+mid-turn voice ({cancelSurvivedHideDeadlineAndMidTurnVoice}), focus-drift fail-closed ({focusDriftFailedClosed}), MeetingAssist bound confirm ({meetingConfirmOk})");

            // (e) Codex R2 P1#2/#4: Voice mute during HideAsync after voice correction MUST fail closed (Interrupted, 0 round-2 calls)!
            var muteHideGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var muteHideEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var muteHost = new DelayHideReviewHost(hideDelayMs: 0, onHideEntered: muteHideEntered, hideGate: muteHideGate);
            var muteDesktop = new V186Desktop { ReviewHost = muteHost };
            var muteModel = new ScriptedTurnModel(
                (_, _) => Task.FromResult("confirm 15000 20,20\n"),
                (_, _) => Task.FromResult("done\n"));
            using var muteSession = CreateSession(muteModel, muteDesktop);
            muteSession.OnVoiceSessionStarted();
            Task<AgentTurnReport> muteTurn = muteSession.SubmitTurnAsync("Mute during hide", fromVoice: false);
            _ = await WaitForReviewAsync(muteSession).ConfigureAwait(false);
            muteSession.OnVoiceSpeechStarted("uMuteHide");
            _ = await muteSession.HandleVoiceFinalTranscriptAsync("改成发给李四", near, "uMuteHide").ConfigureAwait(false);
            await muteHideEntered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            muteSession.OnVoiceMutedChanged(true);
            muteHideGate.TrySetResult();
            AgentTurnReport muteRep = await muteTurn.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            check(muteRep.Interrupted && muteModel.Requests.Count == 1,
                $"v1.86 R2 P1#2/#4: muting voice during HideAsync fails closed instead of continuing with wiped plan (interrupted={muteRep.Interrupted}, calls={muteModel.Requests.Count})");

            // (f) Codex R4 P1#5: Per-UID ConfirmOnlyReviewId pruning drops expired confirm-only Final A BEFORE
            //     calling the router while preserving ordinary Final B that arrived after the review closed!
            Guid expiredRevId = Guid.NewGuid();
            var coordHost = new ConfirmOnlyFakeHost { State = VoiceRouterState.ConfirmPending, TurnEpoch = 1, ActiveReviewId = expiredRevId };
            var routeEnter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var routeRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var routedTexts = new ConcurrentQueue<string>();
            int callN = 0;
            using var coord = new SingleTrackVoiceCoordinator(
                coordHost,
                async (inp, _, _, _, ct) =>
                {
                    routedTexts.Enqueue(inp.Text);
                    if (Interlocked.Increment(ref callN) == 1)
                    {
                        routeEnter.TrySetResult();
                        await routeRelease.Task.WaitAsync(ct).ConfigureAwait(false);
                        return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Wait, new Dictionary<SemanticVoiceRouteDecision, double>(), 1.0);
                    }
                    return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 1.0);
                });

            // Block drain in Idle first, then enqueue confirm-only Final A while ConfirmPending, then close review and enqueue normal Final B!
            coordHost.State = VoiceRouterState.Idle;
            coord.IngestPartial("等", "u0");
            await routeEnter.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            coordHost.State = VoiceRouterState.ConfirmPending;
            coord.IngestFinal("普通闲聊A", "uConfirmOnlyA", trigger: new VoiceRouteTriggerContext("uConfirmOnlyA", OnsetReviewId: expiredRevId, IsAuthoritativeFinal: true, ConfirmOnlyReviewId: expiredRevId));
            // Confirm card closes -> state returns to Idle, normal Final B arrives!
            coordHost.State = VoiceRouterState.Idle;
            coordHost.ActiveReviewId = null;
            coord.IngestFinal("打开计算器B", "uNormalB", trigger: new VoiceRouteTriggerContext("uNormalB", IsAuthoritativeFinal: true));
            routeRelease.TrySetResult();
            await coord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

            bool prunedAOnlyBeforeRouter =
                !routedTexts.Any(t => t.Contains("普通闲聊A", StringComparison.Ordinal)) &&
                coordHost.RunGoals.Count == 1 &&
                !coordHost.RunGoals[0].Contains("普通闲聊A", StringComparison.Ordinal) &&
                coordHost.RunGoals[0].Contains("打开计算器B", StringComparison.Ordinal) &&
                coordHost.DiscardedUids.Contains("uConfirmOnlyA", StringComparer.Ordinal);
            check(prunedAOnlyBeforeRouter,
                $"v1.86 R4/R5 P1#5: expired ConfirmOnlyReviewId Final A is pruned per-UID before routing, releases voice hold via OnStaleTriggerDiscarded, and preserves normal Final B (routed=[{string.Join("|", routedTexts)}], discarded=[{string.Join("|", coordHost.DiscardedUids)}])");

            // R5 P1#5 part 1 & 2:
            // (a) Rejected-at-ingest ConfirmOnlyReviewId Final releases voice hold via OnStaleTriggerDiscarded;
            // (b) A stale preHost=Running snapshot must NOT prune a brand-new Review's concurrent confirm-only Final!
            coordHost.DiscardedUids.Clear();
            coordHost.State = VoiceRouterState.Running;
            coordHost.ActiveReviewId = null;
            Guid staleRev = Guid.NewGuid();
            coord.IngestFinal("别点", "uRejectedAtIngest",
                trigger: new VoiceRouteTriggerContext("uRejectedAtIngest", OnsetReviewId: staleRev, IsAuthoritativeFinal: true, ConfirmOnlyReviewId: staleRev));
            check(coordHost.DiscardedUids.Contains("uRejectedAtIngest", StringComparer.Ordinal),
                "v1.86 R5 P1#5: rejected-at-ingest ConfirmOnlyReviewId Final calls OnStaleTriggerDiscarded to release voice hold");

            Guid newRevId = Guid.NewGuid();
            int captureHookFired = 0;
            var r5Done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var r5Host = new ConfirmOnlyFakeHost
            {
                State = VoiceRouterState.Running,
                ActiveReviewId = null,
                OnConfirmPendingVoiceRunHook = (txt, revId) =>
                {
                    if (revId == newRevId && txt.Contains("取消新卡片", StringComparison.Ordinal))
                        r5Done.TrySetResult(true);
                }
            };
            using var r5Coord = new SingleTrackVoiceCoordinator(
                r5Host,
                (input, _, _, _, _) => Task.FromResult(new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 1.0)));
            r5Host.OnCaptureStateHook = () =>
            {
                // On the drain loop's first preHost capture (after partial seeded feed), return Running,
                // then concurrently open newRevId and ingest a legitimate confirm-only cancel Final BEFORE drain locks _gate!
                if (Interlocked.Increment(ref captureHookFired) == 2)
                {
                    var staleSnapshot = new SingleTrackHostState(VoiceRouterState.Running, 1, null, null, false, false, "TestApp");
                    r5Host.State = VoiceRouterState.ConfirmPending;
                    r5Host.ActiveReviewId = newRevId;
                    r5Host.ReviewOnsetUtteranceId = "uNewRevCancel";
                    r5Coord.IngestFinal("取消新卡片", "uNewRevCancel",
                        trigger: new VoiceRouteTriggerContext("uNewRevCancel", OnsetReviewId: newRevId, IsAuthoritativeFinal: true, ConfirmOnlyReviewId: newRevId));
                    return staleSnapshot;
                }
                return null;
            };
            r5Coord.IngestPartial("背景部分", "uBgPartial");
            bool r5Completed = await r5Done.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await r5Coord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            check(r5Completed &&
                  r5Host.ConfirmFinals.Any(f => f.ReviewId == newRevId && f.Text.Contains("取消新卡片", StringComparison.Ordinal)) &&
                  !r5Host.DiscardedUids.Contains("uNewRevCancel", StringComparer.Ordinal),
                $"v1.86 R5 P1#5: stale preHost=Running snapshot never prunes concurrent new Review confirm-only cancel Final (confirmFinals={r5Host.ConfirmFinals.Count}, discarded=[{string.Join("|", r5Host.DiscardedUids)}])");

            // R6 P1: While routing is blocked, Final B overwriting unsettled confirm-only Final A on the same
            // ConfirmPending card immediately releases Final A's voice hold via OnStaleTriggerDiscarded!
            Guid sameRev = Guid.NewGuid();
            var r6Enter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var r6Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var r6Host = new ConfirmOnlyFakeHost { State = VoiceRouterState.Idle, TurnEpoch = 1 };
            using var r6Coord = new SingleTrackVoiceCoordinator(
                r6Host,
                async (_, _, _, _, ct) =>
                {
                    r6Enter.TrySetResult();
                    await r6Release.Task.WaitAsync(ct).ConfigureAwait(false);
                    return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Wait, new Dictionary<SemanticVoiceRouteDecision, double>(), 1.0);
                });
            r6Coord.IngestPartial("等待中", "uWait0");
            await r6Enter.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            r6Host.State = VoiceRouterState.ConfirmPending;
            r6Host.ActiveReviewId = sameRev;
            r6Host.ReviewOnsetUtteranceId = "uConfirmOverwriteB";
            r6Coord.IngestFinal("先别点A", "uConfirmOverwriteA",
                trigger: new VoiceRouteTriggerContext("uConfirmOverwriteA", OnsetReviewId: sameRev, IsAuthoritativeFinal: true, ConfirmOnlyReviewId: sameRev));
            r6Coord.IngestFinal("改用取消B", "uConfirmOverwriteB",
                trigger: new VoiceRouteTriggerContext("uConfirmOverwriteB", OnsetReviewId: sameRev, IsAuthoritativeFinal: true, ConfirmOnlyReviewId: sameRev));
            bool overwriteDispatchedHoldRelease = r6Host.DiscardedUids.Contains("uConfirmOverwriteA", StringComparer.Ordinal);
            r6Release.TrySetResult();
            await r6Coord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            check(overwriteDispatchedHoldRelease &&
                  !r6Host.DiscardedUids.Contains("uConfirmOverwriteB", StringComparer.Ordinal) &&
                  r6Host.ConfirmFinals.Any(f => f.ReviewId == sameRev && f.UtteranceId == "uConfirmOverwriteB"),
                $"v1.86 R6 P1: Final B overwriting unsettled confirm-only Final A releases A's voice hold and delivers B (discarded=[{string.Join("|", r6Host.DiscardedUids)}], confirmFinals={r6Host.ConfirmFinals.Count})");
        }
    }

    private static async Task TestIgnoredBargeInRemovesOnlyUnconfirmedPartialSegmentAsync(Action<bool, string> check)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ScriptedTurnModel(
            async (_, ct) => { entered.TrySetResult(); await release.Task.WaitAsync(ct); return "say \"ok\"\ndone\n"; });
        var telemetry = new CapturingTelemetry();
        using var session = CreateSession(model, new V186Desktop(), telemetry);
        session.VoiceRouterOverrideForTesting = (_, _, _) => Task.FromResult(
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0));
        session.OnVoiceSessionStarted();

        Task<AgentTurnReport> turn = session.SubmitTurnAsync("打开画图", fromVoice: false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

        // Unconfirmed partial for uNoise enters SingleTrackPlan as a dirty segment while turn is running,
        // then its Final is a low-RMS filler ("嗯") ignored by voice.barge_in_ignored -> MUST remove ONLY uNoise!
        var near = new SpeechUtteranceMetrics(0.05, 0.03, 400, 20);
        var filler = new SpeechUtteranceMetrics(0.025, 0.015, 250, 12);
        session.OnVoiceSpeechStarted("uNoise");
        session.OnVoicePartialTranscript("嗯那个", "uNoise", near, identityVerified: true);
        await session.VoiceCoordinatorForTesting.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        bool hadNoiseSegment = session.VoiceCoordinatorForTesting.ActivePlanGoal.Contains("嗯那个", StringComparison.Ordinal);

        _ = await session.HandleVoiceFinalTranscriptAsync("嗯", filler, "uNoise").ConfigureAwait(false);
        bool removedOnlyNoise =
            !session.VoiceCoordinatorForTesting.ActivePlanGoal.Contains("嗯那个", StringComparison.Ordinal) &&
            session.VoiceCoordinatorForTesting.ActivePlanGoal.Contains("打开画图", StringComparison.Ordinal) &&
            telemetry.Events.Any(e => e.Name == "voice.barge_in_ignored");

        release.TrySetResult();
        _ = await turn.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        check(hadNoiseSegment && removedOnlyNoise,
            $"v1.86 #196: voice.barge_in_ignored calls RemoveUnconfirmedSegment for ignored UID only (had={hadNoiseSegment}, cleaned={removedOnlyNoise})");
    }

    private static void TestPostEnterSettleConfigAndCommitKeyRules(Action<bool, string> check)
    {
        // 1. Env parsing rules: default 350, 0 disables, clamped to 2000, negative/NaN/Infinity/invalid -> 350.
        check(SkydiveEnvConfig.ParsePostEnterSettleMs(null) == 350.0 &&
              SkydiveEnvConfig.ParsePostEnterSettleMs("") == 350.0 &&
              SkydiveEnvConfig.ParsePostEnterSettleMs("0") == 0.0 &&
              SkydiveEnvConfig.ParsePostEnterSettleMs("450") == 450.0 &&
              SkydiveEnvConfig.ParsePostEnterSettleMs("9999") == 2000.0 &&
              SkydiveEnvConfig.ParsePostEnterSettleMs("-10") == 350.0 &&
              SkydiveEnvConfig.ParsePostEnterSettleMs("NaN") == 350.0 &&
              SkydiveEnvConfig.ParsePostEnterSettleMs("Infinity") == 350.0 &&
              SkydiveEnvConfig.ParsePostEnterSettleMs("abc") == 350.0,
            "v1.86 #196: SKYDIVE_POST_ENTER_SETTLE_MS defaults to 350ms, disables at 0, clamps to 2000ms, and rejects invalid/negative values");

        // 2. Commit key & batch eligibility rules.
        static WireCommand Cmd(string line) => SkydiveWireProtocol.ParseLine(line, 1);
        check(AdaptiveWaitController.IsPostEnterSettleCommitKey("enter") &&
              AdaptiveWaitController.IsPostEnterSettleCommitKey("return") &&
              AdaptiveWaitController.IsPostEnterSettleCommitKey("kp_enter") &&
              AdaptiveWaitController.IsPostEnterSettleCommitKey("keypad_enter") &&
              AdaptiveWaitController.IsPostEnterSettleCommitKey("ctrl+enter") &&
              AdaptiveWaitController.IsPostEnterSettleCommitKey("cmd+return") &&
              !AdaptiveWaitController.IsPostEnterSettleCommitKey("shift+enter") &&
              !AdaptiveWaitController.IsPostEnterSettleCommitKey("alt+enter") &&
              !AdaptiveWaitController.IsPostEnterSettleCommitKey("space"),
            "v1.86 #196: IsPostEnterSettleCommitKey matches Enter/Return/Keypad/Ctrl+Enter/Cmd+Enter and excludes Shift+Enter/Alt+Enter");

        check(AdaptiveWaitController.ShouldApplyPostEnterSettle([Cmd("text \"hi\""), Cmd("press enter")]) &&
              AdaptiveWaitController.ShouldApplyPostEnterSettle([Cmd("hotkey ctrl+enter")]) &&
              !AdaptiveWaitController.ShouldApplyPostEnterSettle([Cmd("press enter")], heldInputs: ["shift"]) &&
              !AdaptiveWaitController.ShouldApplyPostEnterSettle([Cmd("press enter"), Cmd("done")]) &&
              !AdaptiveWaitController.ShouldApplyPostEnterSettle([Cmd("press enter"), Cmd("sleep 500")]) &&
              !AdaptiveWaitController.ShouldApplyPostEnterSettle([Cmd("press enter")], isLauncherContext: true) &&
              !AdaptiveWaitController.ShouldApplyPostEnterSettle([Cmd("press enter")], lastCommandSucceeded: false) &&
              !AdaptiveWaitController.ShouldApplyPostEnterSettle([Cmd("hotkey win+s"), Cmd("text \"calc\""), Cmd("press return")]),
            "v1.86 #196: ShouldApplyPostEnterSettle skips held Shift, trailing done/sleep, failed last command, launcher context, and Windows Search hotkey batches");
    }

    private static async Task TestPostEnterSettleLiveSessionInterruptAndLauncherExemptionAsync(Action<bool, string> check)
    {
        // 1. Live `press enter` triggers capture.post_enter_settle AND skips WaitForSettleAsync (zero double-wait!).
        {
            var telemetry = new CapturingTelemetry();
            var desktop = new V186Desktop();
            var model = new ScriptedTurnModel(
                (_, _) => Task.FromResult("text \"hello\"\npress enter\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, telemetry, postEnterSettleMs: 90);
            AgentTurnReport rep = await session.SubmitTurnAsync("Send hi", fromVoice: false).ConfigureAwait(false);
            var settleEvent = telemetry.Events.FirstOrDefault(e => e.Name == "capture.post_enter_settle");
            bool firedWithoutDoubleWait =
                rep.Completed &&
                settleEvent.Name == "capture.post_enter_settle" &&
                Equals(settleEvent.Fields["requested_ms"], 90) &&
                Equals(settleEvent.Fields["interrupted"], false) &&
                Equals(settleEvent.Fields["key"], "enter") &&
                desktop.WaitForSettleCalls == 0;
            check(firedWithoutDoubleWait,
                $"v1.86 #196: post-Enter settle emits capture.post_enter_settle and skips WaitForSettleAsync (waitForSettle={desktop.WaitForSettleCalls})");
        }

        // 2. PostEnterSettleMs = 0 disables post-Enter settle cleanly.
        {
            var telemetry = new CapturingTelemetry();
            var desktop = new V186Desktop();
            var model = new ScriptedTurnModel(
                (_, _) => Task.FromResult("press enter\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, telemetry, postEnterSettleMs: 0);
            AgentTurnReport rep = await session.SubmitTurnAsync("No settle", fromVoice: false).ConfigureAwait(false);
            check(rep.Completed && !telemetry.Events.Any(e => e.Name == "capture.post_enter_settle"),
                "v1.86 #196: PostEnterSettleMs=0 disables capture.post_enter_settle");
        }

        // 3. InterruptAsync during long post-Enter settle wakes immediately (< 600ms out of 1500ms) with interrupted=true!
        {
            var telemetry = new CapturingTelemetry();
            var pressExecuted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var desktop = new V186Desktop
            {
                OnExecute = cmd => { if (cmd.Action is PressKeysAction) pressExecuted.TrySetResult(); }
            };
            var model = new ScriptedTurnModel(
                (_, _) => Task.FromResult("press enter\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, telemetry, postEnterSettleMs: 1500);
            Task<AgentTurnReport> turn = session.SubmitTurnAsync("Interruptible settle", fromVoice: false);
            await pressExecuted.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            await Task.Delay(40).ConfigureAwait(false);
            await session.InterruptAsync("test_interrupt_post_enter").ConfigureAwait(false);
            AgentTurnReport rep = await turn.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            var settleEvent = telemetry.Events.FirstOrDefault(e => e.Name == "capture.post_enter_settle");
            bool wokeFast =
                rep.Interrupted &&
                settleEvent.Name == "capture.post_enter_settle" &&
                Equals(settleEvent.Fields["interrupted"], true) &&
                settleEvent.Fields["actual_ms"] is int actualMs &&
                actualMs < 900;
            check(wokeFast,
                $"v1.86 #196: post-Enter settle interrupts immediately on epoch advance/stop (interrupted={rep.Interrupted}, actual_ms={settleEvent.Fields?["actual_ms"]})");
        }

        // 4. Codex R1 P1#8: Screen-access revocation during post-Enter settle wakes immediately AND skips CaptureScreenAsync!
        {
            var telemetry = new CapturingTelemetry();
            var pressExecuted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var desktop = new V186Desktop
            {
                OnExecute = cmd => { if (cmd.Action is PressKeysAction) pressExecuted.TrySetResult(); }
            };
            var model = new ScriptedTurnModel(
                (_, _) => Task.FromResult("press enter\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, telemetry, postEnterSettleMs: 1500);
            Task<AgentTurnReport> turn = session.SubmitTurnAsync("Revoke screen during settle", fromVoice: false);
            await pressExecuted.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            int capturesBeforeRevoke = desktop.CaptureScreenCalls;
            await Task.Delay(40).ConfigureAwait(false);
            session.ScreenAccessEnabled = false;
            AgentTurnReport rep = await turn.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            var settleEvent = telemetry.Events.FirstOrDefault(e => e.Name == "capture.post_enter_settle");
            bool revokedNoCapture =
                settleEvent.Name == "capture.post_enter_settle" &&
                Equals(settleEvent.Fields["interrupted"], true) &&
                settleEvent.Fields["actual_ms"] is int actualMs &&
                actualMs < 900 &&
                desktop.CaptureScreenCalls == capturesBeforeRevoke;
            check(revokedNoCapture,
                $"v1.86 R1 P1#8: screen-access revocation interrupts post-Enter settle immediately and skips CaptureScreenAsync (captures={desktop.CaptureScreenCalls}/{capturesBeforeRevoke}, actual_ms={settleEvent.Fields?["actual_ms"]})");
        }
    }

    private static AgentSession CreateSession(
        IAgentModelClient model,
        IDesktopEnvironment desktop,
        ITelemetrySink? telemetry = null,
        double postEnterSettleMs = 0) =>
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
                VoiceHoldEnabled = false,
                ContinuationSpeechHoldMs = 0,
                PostEnterSettleMs = postEnterSettleMs
            });

    private static async Task<ActionReviewPrompt> WaitForReviewAsync(AgentSession session, Guid? excludeId = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 3000)
        {
            if (session.VisibleReviewForTesting is { } p && (!excludeId.HasValue || p.Id != excludeId.Value))
                return p;
            await Task.Delay(10).ConfigureAwait(false);
        }
        throw new TimeoutException("Expected visible ActionReview prompt did not appear within 3000ms.");
    }

    private sealed class CapturingTelemetry : ITelemetrySink
    {
        private readonly ConcurrentQueue<(string Name, Dictionary<string, object?> Fields)> _events = new();
        public (string Name, Dictionary<string, object?> Fields)[] Events => _events.ToArray();
        public string? TelemetryDirectory => null;
        public bool KeepText => true;
        public void RecordEvent(string eventType, int turn, IReadOnlyDictionary<string, object?>? fields = null) =>
            _events.Enqueue((eventType, fields is null ? [] : new Dictionary<string, object?>(fields)));
        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }

    private sealed class SimpleReviewHost : IActionReviewHost
    {
        public Action<Guid, bool>? Respond { get; private set; }
        public Task<ActionReviewTarget?> InspectAsync(WireAction action, CapturedFrame frame, DesktopPixel? anchor, LiveFocusIdentity focus, CancellationToken ct) =>
            Task.FromResult<ActionReviewTarget?>(new ActionReviewTarget(ReviewActionKind.Pacing, new DesktopPixel(20, 20), focus, "TestApp"));
        public Task<bool> ShowAsync(ActionReviewPrompt prompt, Action<Guid, bool> respond, CancellationToken ct)
        {
            Respond = respond;
            return Task.FromResult(true);
        }
        public Task HideAsync(Guid id) => Task.CompletedTask;
    }

    private sealed class DelayHideReviewHost(
        int hideDelayMs,
        TaskCompletionSource? onHideEntered = null,
        TaskCompletionSource? hideGate = null) : IActionReviewHost
    {
        public Action<Guid, bool>? Respond { get; private set; }
        public Task<ActionReviewTarget?> InspectAsync(WireAction action, CapturedFrame frame, DesktopPixel? anchor, LiveFocusIdentity focus, CancellationToken ct) =>
            Task.FromResult<ActionReviewTarget?>(new ActionReviewTarget(ReviewActionKind.Pacing, new DesktopPixel(20, 20), focus, "TestApp"));
        public Task<bool> ShowAsync(ActionReviewPrompt prompt, Action<Guid, bool> respond, CancellationToken ct)
        {
            Respond = respond;
            return Task.FromResult(true);
        }
        public async Task HideAsync(Guid id)
        {
            onHideEntered?.TrySetResult();
            if (hideGate is not null)
                await hideGate.Task.ConfigureAwait(false);
            if (hideDelayMs > 0)
                await Task.Delay(hideDelayMs).ConfigureAwait(false);
        }
    }

    private sealed class ScriptedTurnModel(params Func<ModelTurnRequest, CancellationToken, Task<string>>[] turns) : IAgentModelClient
    {
        private int _index;
        private ulong _gen;
        public List<ModelTurnRequest> Requests { get; } = [];
        public ulong? ReserveResponseGeneration() => Interlocked.Increment(ref _gen);
        public void ResetConversation() { }
        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            Requests.Add(request);
            int idx = Interlocked.Increment(ref _index) - 1;
            string reply = idx < turns.Length
                ? await turns[idx](request, ct).ConfigureAwait(false)
                : "done\n";
            onTextDelta(reply);
            return new ModelTurnOutcome(reply, $"resp_{idx + 1}", "completed", CompletedCleanly: true, ResponseGeneration: Volatile.Read(ref _gen));
        }
    }

    private sealed class V186Desktop : IDesktopEnvironment
    {
        private static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xFF, 0xD9];
        private int _frameId;
        public ConcurrentQueue<string> ExecutedTools { get; } = new();
        public int WaitForSettleCalls { get; private set; }
        public int CaptureScreenCalls => Volatile.Read(ref _frameId);
        public Action<WireCommand>? OnExecute { get; set; }
        public IActionReviewHost? ReviewHost { get; set; }
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWindow";
        public IReadOnlyList<string> HeldInputs => [];
        public CursorSpeedPreset CursorSpeed { get; set; } = CursorSpeedPreset.Fast;
        public bool HasExternalInput => false;
        public bool IsForegroundSelf => false;
        public int ActiveExternalProcessId => 42;
        public LiveFocusIdentity CurrentFocus { get; set; } = new(101, 1001, 1);
        public bool TryCaptureLiveFocus(out LiveFocusIdentity focus) { focus = CurrentFocus with { KeyboardControl = null }; return focus.IsValid; }
        public bool TryCaptureKeyboardFocus(out LiveFocusIdentity focus) { focus = CurrentFocus; return focus.IsValid; }
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct)
        {
            int id = Interlocked.Increment(ref _frameId);
            return Task.FromResult(new CapturedFrame(id, DateTimeOffset.UtcNow, FakeJpeg, 1000, 600,
                new PixelRect(0, 0, 1000, 600), 1, 1001, "TestApp", "TestWindow", true));
        }
        public async Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct)
        {
            WaitForSettleCalls++;
            CapturedFrame frame = await CaptureScreenAsync(false, null, ct).ConfigureAwait(false);
            return (frame, true, true);
        }
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            ExecutedTools.Enqueue(command.ToolName);
            OnExecute?.Invoke(command);
            return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true));
        }
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
        public Task<string> InspectFocusedUiAsync(CancellationToken ct) => Task.FromResult("Focused");
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
    }

    private sealed class StubOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{}"));
        public Task ShowAgentCursorAsync(DesktopPixel position, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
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

    private sealed class ConfirmOnlyFakeHost : ISingleTrackVoiceHost
    {
        public VoiceRouterState State { get; set; } = VoiceRouterState.Idle;
        public long TurnEpoch { get; set; } = 1;
        public Guid? ActiveReviewId { get; set; }
        public string? ReviewOnsetUtteranceId { get; set; }
        public List<string> RunGoals { get; } = [];
        public List<string> DiscardedUids { get; } = [];
        public List<(string Text, string? UtteranceId, Guid ReviewId)> ConfirmFinals { get; } = [];
        public Action<string, Guid>? OnConfirmPendingVoiceRunHook { get; set; }
        public void OnStaleTriggerDiscarded(IReadOnlyList<string> utteranceIds, VoiceRouteTriggerContext? trigger)
        {
            foreach (string uid in utteranceIds)
                if (!string.IsNullOrEmpty(uid))
                    DiscardedUids.Add(uid);
        }
        public Func<SingleTrackHostState?>? OnCaptureStateHook { get; set; }
        public SingleTrackHostState CaptureState() =>
            OnCaptureStateHook?.Invoke() ?? new(State, TurnEpoch, ActiveReviewId, ReviewOnsetUtteranceId, false, false, "TestApp");
        public LiveSpeakerHint GetLiveSpeakerHint(string? utteranceId) => LiveSpeakerHint.Unknown;
        public Task OnRunFromIdleAsync(string goal, IReadOnlyList<string> utteranceIds, bool speechConfirmed, long preAwaitEpoch, CancellationToken ct)
        {
            RunGoals.Add(goal);
            return Task.CompletedTask;
        }
        public Task OnRedirectConfirmedAsync(string replacementGoal, IReadOnlyList<string> utteranceIds, long preAwaitEpoch, CancellationToken ct) => Task.CompletedTask;
        public Task OnCancelPartialRedirectAsync(long preAwaitEpoch, CancellationToken ct) => Task.CompletedTask;
        public Task OnStopAsync(VoiceRouterState originState, long preAwaitEpoch, Guid? originReviewId, IReadOnlyList<string> retiredUtteranceIds, CancellationToken ct) => Task.CompletedTask;
        public Task<Task<AgentTurnReport?>?> OnConfirmPendingVoiceRunAsync(
            string finalText,
            IReadOnlyList<string> utteranceIds,
            IReadOnlyList<SingleTrackPlan.GoalSegment> segments,
            long preAwaitEpoch,
            Guid reviewId,
            ActionReviewVoiceMatch deterministicMatch,
            VoiceRouteTriggerContext? trigger,
            CancellationToken ct)
        {
            string? uid = utteranceIds.Count > 0 ? utteranceIds[0] : null;
            ConfirmFinals.Add((finalText, uid, reviewId));
            OnConfirmPendingVoiceRunHook?.Invoke(finalText, reviewId);
            return Task.FromResult<Task<AgentTurnReport?>?>(null);
        }
        public Task OnConfirmPendingFinalAsync(string finalText, string? utteranceId, Guid reviewId, ActionReviewVoiceMatch deterministicMatch, CancellationToken ct) => Task.CompletedTask;
        public Task OnCancelUnconfirmedTurnAsync(long preAwaitEpoch, CancellationToken ct) => Task.CompletedTask;
    }
}
