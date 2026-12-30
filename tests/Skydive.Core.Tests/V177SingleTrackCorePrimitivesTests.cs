using System.Net;
using System.Text;

namespace Skydive.Core.Tests;

internal static class V177SingleTrackCorePrimitivesTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestVoiceBrakeClassifierAndReviewMatcher(check);
        TestEffectLedgerNormalizationAndTier2Block(check);
        TestTranscriptFeedAndSingleTrackPlan(check);
        await TestCloudDecisionSidecarUnifiedRouterBridgeAsync(check).ConfigureAwait(false);
        TestRouterRecentAmbientBufferUtteranceDedup(check);
        await TestSlidingWindowAudioTapAndHasAnyPrototypesAsync(check).ConfigureAwait(false);
    }

    private static void TestVoiceBrakeClassifierAndReviewMatcher(Action<bool, string> check)
    {
        check(VoiceBrakeClassifier.ClassifyBrakeIntent("停").Kind == VoiceBrakeIntentKind.BrakeOnly,
            "v1.77: VoiceBrakeClassifier classifies standalone 停 as BrakeOnly");
        check(VoiceBrakeClassifier.ClassifyBrakeIntent("停！别发了！").Kind == VoiceBrakeIntentKind.BrakeOnly,
            "v1.77: VoiceBrakeClassifier classifies 停！别发了！ as BrakeOnly");
        check(VoiceBrakeClassifier.ClassifyBrakeIntent("stop right now").Kind == VoiceBrakeIntentKind.BrakeOnly,
            "v1.77: VoiceBrakeClassifier classifies stop right now as BrakeOnly");
        check(VoiceBrakeClassifier.ClassifyBrakeIntent("cancel, don't do it").Kind == VoiceBrakeIntentKind.BrakeOnly,
            "v1.77: VoiceBrakeClassifier classifies cancel, don't do it as BrakeOnly");

        VoiceBrakeIntent zhCompound = VoiceBrakeClassifier.ClassifyBrakeIntent("别发，改成明天下午再发");
        check(zhCompound.Kind == VoiceBrakeIntentKind.BrakeAndSteer && zhCompound.CorrectionText == "改成明天下午再发",
            $"v1.77: VoiceBrakeClassifier preserves ZH compound correction text (got {zhCompound.Kind}/'{zhCompound.CorrectionText}')");

        VoiceBrakeIntent zhRedirect = VoiceBrakeClassifier.ClassifyBrakeIntent("不对，别开 Teams 了，开 Slack");
        check(zhRedirect.Kind == VoiceBrakeIntentKind.BrakeAndSteer && zhRedirect.CorrectionText == "别开 Teams 了，开 Slack",
            $"v1.77: VoiceBrakeClassifier classifies 不对，别开 Teams 了，开 Slack as BrakeAndSteer (got {zhRedirect.Kind}/'{zhRedirect.CorrectionText}')");

        VoiceBrakeIntent enCompound = VoiceBrakeClassifier.ClassifyBrakeIntent("no, open Slack instead");
        check(enCompound.Kind == VoiceBrakeIntentKind.BrakeAndSteer && enCompound.CorrectionText == "open Slack instead",
            $"v1.77: VoiceBrakeClassifier classifies EN compound redirect with separator (got {enCompound.Kind}/'{enCompound.CorrectionText}')");

        check(VoiceBrakeClassifier.ClassifyBrakeIntent("cancel my meeting").Kind == VoiceBrakeIntentKind.None,
            "v1.77: VoiceBrakeClassifier treats object-taking 'cancel my meeting' as None");
        check(VoiceBrakeClassifier.ClassifyBrakeIntent("取消订单流程").Kind == VoiceBrakeIntentKind.None,
            "v1.77: VoiceBrakeClassifier treats object-taking '取消订单流程' as None");
        check(VoiceBrakeClassifier.ClassifyBrakeIntent("不要太快").Kind == VoiceBrakeIntentKind.None,
            "v1.77: VoiceBrakeClassifier treats pacing '不要太快' as None");
        check(VoiceBrakeClassifier.ClassifyBrakeIntent("wait").Kind == VoiceBrakeIntentKind.None &&
              VoiceBrakeClassifier.ClassifyBrakeIntent("hold on").Kind == VoiceBrakeIntentKind.None &&
              VoiceBrakeClassifier.ClassifyBrakeIntent("等一下").Kind == VoiceBrakeIntentKind.None,
            "v1.77 R1: VoiceBrakeClassifier excludes explicit hold phrases (wait / hold on / 等一下) from emergency brakes");

        // Pure ActionReviewVoiceMatcher parity
        check(ActionReviewVoiceMatcher.ShouldCancelOnPartial("停") &&
              ActionReviewVoiceMatcher.ShouldCancelOnPartial("cancel") &&
              !ActionReviewVoiceMatcher.ShouldCancelOnPartial("等一下") &&
              !ActionReviewVoiceMatcher.ShouldCancelOnPartial("确认发送"),
            "v1.77: ActionReviewVoiceMatcher.ShouldCancelOnPartial cancels only pure brakes, never holds or approvals");

        ActionReviewVoiceMatch sendApprove = ActionReviewVoiceMatcher.EvaluateFinalTranscript("确认发送");
        ActionReviewVoiceMatch deleteApprove = ActionReviewVoiceMatcher.EvaluateFinalTranscript("confirm delete");
        ActionReviewVoiceMatch submitApprove = ActionReviewVoiceMatcher.EvaluateFinalTranscript("确认提交");
        ActionReviewVoiceMatch pacingApprove = ActionReviewVoiceMatcher.EvaluateFinalTranscript("go ahead");
        ActionReviewVoiceMatch cancelFinal = ActionReviewVoiceMatcher.EvaluateFinalTranscript("别发了");
        ActionReviewVoiceMatch correctionFinal = ActionReviewVoiceMatcher.EvaluateFinalTranscript("打开计算器");
        check(sendApprove == ActionReviewVoiceMatch.Approve(ReviewActionKind.Send) &&
              deleteApprove == ActionReviewVoiceMatch.Approve(ReviewActionKind.Delete) &&
              submitApprove == ActionReviewVoiceMatch.Approve(ReviewActionKind.Submit) &&
              pacingApprove == ActionReviewVoiceMatch.Approve(ReviewActionKind.Pacing) &&
              cancelFinal == ActionReviewVoiceMatch.Cancel &&
              correctionFinal == ActionReviewVoiceMatch.None,
            "v1.77: ActionReviewVoiceMatcher.EvaluateFinalTranscript maps Send/Delete/Submit/Pacing/Cancel/None accurately");
    }

    private static void TestEffectLedgerNormalizationAndTier2Block(Action<bool, string> check)
    {
        // 1. Failed receipt with 0 events stays Failed (does NOT set HasExternalSideEffect).
        var cleanFailLedger = new EffectLedger();
        cleanFailLedger.RecordReceipt("press_key return", CommandExecutionStatus.Failed, postedEvents: 0, deliveredUtf16Units: 0, detail: "pre_alloc_failed");
        check(cleanFailLedger.Receipts.Count == 1 &&
              cleanFailLedger.Receipts[0].Status == CommandExecutionStatus.Failed &&
              !cleanFailLedger.HasExternalSideEffect,
            "v1.77: EffectLedger keeps zero-event Failed receipt as Failed without tripping HasExternalSideEffect");

        // 2. Failed receipt with >0 postedEvents or >0 UTF-16 units normalizes to Interrupted.
        var partialFailLedger = new EffectLedger();
        partialFailLedger.RecordReceipt("type_text", CommandExecutionStatus.Failed, postedEvents: 0, deliveredUtf16Units: 5, detail: "mid_chunk_error");
        check(partialFailLedger.Receipts.Count == 1 &&
              partialFailLedger.Receipts[0].Status == CommandExecutionStatus.Interrupted &&
              partialFailLedger.HasExternalSideEffect &&
              !partialFailLedger.HasConfirmedExternalExecution,
            "v1.77: EffectLedger normalizes Failed receipt with delivered UTF-16 units to Interrupted");

        // 3. CompleteExecutingExternalAsFailed snapshots active CommandDispatchCounter BEFORE clearing it!
        var execFailLedger = new EffectLedger();
        var counter = new CommandDispatchCounter();
        string cmdId = execFailLedger.BeginExecutingExternalAction("hotkey ctrl+s", counter);
        counter.AddPostedEvents(3);
        bool settled = execFailLedger.CompleteExecutingExternalAsFailed("hotkey ctrl+s", detail: "send_failed", expectedCommandId: cmdId);
        check(settled &&
              execFailLedger.Receipts.Count == 1 &&
              execFailLedger.Receipts[0].Status == CommandExecutionStatus.Interrupted &&
              execFailLedger.Receipts[0].PostedEvents == 3 &&
              execFailLedger.HasExternalSideEffect &&
              !execFailLedger.HasConfirmedExternalExecution,
            "v1.77: CompleteExecutingExternalAsFailed preserves counter events before clearing and normalizes to Interrupted");

        // R1 P2#4: Late command A failure arriving AFTER command B starts must NOT steal or clear command B's counter!
        var overlapLedger = new EffectLedger();
        var counterA = new CommandDispatchCounter();
        string cmdA = overlapLedger.BeginExecutingExternalAction("click 10,10", counterA);
        counterA.AddPostedEvents(1);
        overlapLedger.CompleteExecutingExternalAsUnknown("click 10,10", expectedCommandId: cmdA);
        var counterB = new CommandDispatchCounter();
        string cmdB = overlapLedger.BeginExecutingExternalAction("type_text hello", counterB);
        counterB.AddDeliveredUtf16Units(5);
        bool lateA = overlapLedger.CompleteExecutingExternalAsFailed("click 10,10", detail: "late_err", expectedCommandId: cmdA);
        bool doneB = overlapLedger.CompleteExecutingExternalAsExecuted("type_text hello", expectedCommandId: cmdB);
        check(!lateA && doneB &&
              overlapLedger.Receipts.Count == 2 &&
              overlapLedger.Receipts[0].CommandId == cmdA && overlapLedger.Receipts[0].PostedEvents == 1 &&
              overlapLedger.Receipts[1].CommandId == cmdB && overlapLedger.Receipts[1].Status == CommandExecutionStatus.Succeeded &&
              overlapLedger.Receipts[1].DeliveredUtf16Units == 5,
            "v1.77 R1: late command A failure after command B starts merges into A without stealing or clearing B's counter");

        // 4. RenderTier2CommandLedgerBlock appends ContinuationLedgerNote once without duplicating InterruptedHonestNote.
        var emptyLedger = new EffectLedger();
        check(emptyLedger.RenderTier2CommandLedgerBlock() is null,
            "v1.77: RenderTier2CommandLedgerBlock returns null when ledger is empty");

        var okLedger = new EffectLedger();
        okLedger.RecordReceipt("click 100,200", CommandExecutionStatus.Succeeded, postedEvents: 2);
        string? okBlock = okLedger.RenderTier2CommandLedgerBlock();
        check(okBlock is not null &&
              okBlock.StartsWith("[EffectLedger]\n", StringComparison.Ordinal) &&
              okBlock.Contains(EffectLedger.ContinuationLedgerNote, StringComparison.Ordinal) &&
              !okBlock.Contains(EffectLedger.InterruptedHonestNote, StringComparison.Ordinal),
            $"v1.77: RenderTier2CommandLedgerBlock appends ContinuationLedgerNote for succeeded ledger (got: {okBlock})");

        string? interruptedBlock = execFailLedger.RenderTier2CommandLedgerBlock();
        int noteOccurrences = interruptedBlock is null
            ? 0
            : interruptedBlock.Split(EffectLedger.ContinuationLedgerNote, StringSplitOptions.None).Length - 1;
        check(interruptedBlock is not null &&
              interruptedBlock.Contains(EffectLedger.InterruptedHonestNote, StringComparison.Ordinal) &&
              noteOccurrences == 1,
            $"v1.77: RenderTier2CommandLedgerBlock does not duplicate ContinuationLedgerNote when InterruptedHonestNote is present (occurrences={noteOccurrences})");
    }

    private static void TestTranscriptFeedAndSingleTrackPlan(Action<bool, string> check)
    {
        var feed = new TranscriptFeed(ttlSeconds: 12.0, maxSegments: 4);

        // Partial -> Final -> late older Final with active younger partial
        feed.IngestPartial("打开 Teams", "u1", now: 10.0);
        ulong revAfterU1Partial = feed.Revision;
        check(!feed.SpeechConfirmed && feed.Text == "打开 Teams" && revAfterU1Partial == 1,
            "v1.77: TranscriptFeed IngestPartial keeps SpeechConfirmed=false and bumps Revision");

        feed.IngestPartial("给欣然", "u2", now: 11.0);
        feed.IngestFinal("打开 Teams", "u1", now: 11.2, activeNewerUtteranceId: "u2");
        check(!feed.SpeechConfirmed &&
              feed.ActiveUtteranceId == "u2" &&
              feed.LivePartialText == "给欣然" &&
              feed.CommittedSegments.Count == 1 &&
              feed.CommittedSegments[0].UtteranceId == "u1",
            "v1.77: TranscriptFeed preserves younger active partial when older Final commits");

        // ConsumeMatching removes ONLY u1 while keeping younger u2 intact!
        feed.ConsumeMatching(new HashSet<string>(StringComparer.Ordinal) { "u1" });
        check(feed.CommittedSegments.Count == 0 &&
              feed.ActiveUtteranceId == "u2" &&
              feed.LivePartialText == "给欣然" &&
              !feed.SpeechConfirmed,
            "v1.77: TranscriptFeed.ConsumeMatching retires origin UID while preserving younger utterance");

        // Empty Final clears matching partial and bumps Revision.
        ulong revBeforeEmpty = feed.Revision;
        feed.IngestFinal("   ", "u2", now: 11.5);
        check(feed.IsEmpty && feed.Revision > revBeforeEmpty,
            "v1.77: TranscriptFeed empty Final clears matching partial and bumps Revision");

        // singleUtteranceOnly (Confirm Gate anti-stitching): distinct UIDs NEVER combine!
        feed.IngestFinal("确认", "u3", now: 20.0, singleUtteranceOnly: true);
        feed.IngestPartial("发送", "u4", now: 20.5, singleUtteranceOnly: true);
        check(feed.CommittedSegments.Count == 0 &&
              feed.Text == "发送" &&
              feed.ActiveUtteranceId == "u4" &&
              !feed.SpeechConfirmed,
            "v1.77: TranscriptFeed singleUtteranceOnly clears prior UID so separate utterances never stitch");

        // 12s TTL expiry & maxSegments=4 FIFO cap.
        feed.Clear();
        for (int i = 1; i <= 5; i++)
            feed.IngestFinal($"段{i}", $"s{i}", now: 30.0 + i);
        check(feed.CommittedSegments.Count == 4 && feed.CommittedSegments[0].UtteranceId == "s2",
            "v1.77: TranscriptFeed caps committed segments FIFO at maxSegments=4");
        feed.PruneExpired(now: 35.0 + 12.1);
        check(feed.IsEmpty, "v1.77: TranscriptFeed PruneExpired evicts stale segments past 12s TTL");

        // SingleTrackPlan: UID-segmented storage, all-segment confirmation, lossless literal comparison, A->B->A clean reset!
        var plan = new SingleTrackPlan();
        plan.Begin("打开 Teams", turnEpoch: 1, speechConfirmed: true, ["u1"]);
        check(plan.IsActive && plan.SpeechConfirmed && !plan.IsDirty,
            "v1.77: SingleTrackPlan Begin establishes clean active plan");

        bool dirtyAfterPartial = plan.ApplyInFlightRun("给欣然", speechConfirmed: false, ["u2"]);
        check(dirtyAfterPartial &&
              !plan.SpeechConfirmed &&
              plan.Segments.Count == 2 &&
              plan.Segments[0].Text == "打开 Teams" &&
              plan.Segments[1].Text == "给欣然",
            "v1.77: SingleTrackPlan appends new UID segment without overwriting u1 and drops SpeechConfirmed to false");

        plan.ApplyInFlightRun("给欣然发消息", speechConfirmed: true, ["u2"]);
        check(plan.SpeechConfirmed &&
              plan.Segments.Count == 2 &&
              plan.Segments[0].Text == "打开 Teams" &&
              plan.Segments[1].Text == "给欣然发消息",
            "v1.77: SingleTrackPlan updates only u2 on Final and restores SpeechConfirmed=true when all segments confirmed");

        string? drained = plan.ConsumeDirtyForDrain();
        check(drained is not null && drained.Contains("打开 Teams", StringComparison.Ordinal) && drained.Contains("给欣然发消息", StringComparison.Ordinal) && !plan.IsDirty,
            "v1.77: SingleTrackPlan ConsumeDirtyForDrain returns complete rendered ActiveGoal and clears IsDirty");

        // Lossless literal comparison: ABC != abc, 1.5 != 1,5; A -> B -> A auto-clears IsDirty!
        var litPlan = new SingleTrackPlan();
        litPlan.Begin("Type ABC", turnEpoch: 2, speechConfirmed: false, ["u10"]);
        bool caseDirty = litPlan.ApplyInFlightRun("Type abc", speechConfirmed: false, ["u10"]);
        bool revertedDirty = litPlan.ApplyInFlightRun("Type ABC", speechConfirmed: true, ["u10"]);
        check(caseDirty && !revertedDirty && !litPlan.IsDirty,
            "v1.77: SingleTrackPlan preserves exact case sensitivity and resets IsDirty=false on A -> B -> A");

        var punctPlan = new SingleTrackPlan();
        punctPlan.Begin("Send 1.5", turnEpoch: 3, speechConfirmed: false, ["u11"]);
        bool punctDirty = punctPlan.ApplyInFlightRun("Send 1,5", speechConfirmed: true, ["u11"]);
        check(punctDirty, "v1.77: SingleTrackPlan treats internal punctuation change 1.5 -> 1,5 as dirty");

        // ShouldSuppressCompletedFinal: executed exact literal suppressed; zero-action & case revision NEVER suppressed!
        var execPlan = new SingleTrackPlan();
        execPlan.Begin("Type ABC", turnEpoch: 4, speechConfirmed: false, ["u12"]);
        execPlan.Complete(executedExternalOrVisual: true, hadHardRefusal: false, now: 100.0);
        check(execPlan.ShouldSuppressCompletedFinal("Type ABC", ["u12"], now: 101.0) &&
              !execPlan.ShouldSuppressCompletedFinal("Type abc", ["u12"], now: 101.0) &&
              !execPlan.ShouldSuppressCompletedFinal("Type ABC", ["u99"], now: 101.0),
            "v1.77: ShouldSuppressCompletedFinal suppresses only exact literal executed Final for matching UID");

        var zeroActionPlan = new SingleTrackPlan();
        zeroActionPlan.Begin("打开计算器", turnEpoch: 5, speechConfirmed: false, ["u13"]);
        zeroActionPlan.Complete(executedExternalOrVisual: false, hadHardRefusal: false, now: 100.0);
        check(!zeroActionPlan.ShouldSuppressCompletedFinal("打开计算器", ["u13"], now: 101.0),
            "v1.77: ShouldSuppressCompletedFinal NEVER suppresses zero-action non-refusal turn");

        var refusedPlan = new SingleTrackPlan();
        refusedPlan.Begin("blocked text", turnEpoch: 6, speechConfirmed: false, ["u14"]);
        refusedPlan.Complete(executedExternalOrVisual: false, hadHardRefusal: true, now: 100.0);
        check(refusedPlan.ShouldSuppressCompletedFinal("blocked text", ["u14"], now: 101.0),
            "v1.77: ShouldSuppressCompletedFinal suppresses duplicate Final for hard-refused UID");

        // R1 P1#3 + P2#1/#2/#3 regressions:
        // (a) Late Final A with textless younger B clears A's stale partial and preserves SpeechConfirmed=false in both Feed and Plan,
        //     and an unrelated Final C does NOT clear pending B until B itself confirms!
        var raceFeed = new TranscriptFeed();
        raceFeed.IngestPartial("打开", "uA", now: 50.0);
        raceFeed.IngestFinal("打开 Teams", "uA", now: 50.5, activeNewerUtteranceId: "uB");
        var racePlan = new SingleTrackPlan();
        racePlan.Begin(raceFeed.Text, turnEpoch: 7, speechConfirmed: raceFeed.SpeechConfirmed, raceFeed.UtteranceIds, raceFeed.GoalSegments);
        racePlan.ApplyInFlightRun("顺便最小化窗口", speechConfirmed: true, ["uC"]);
        bool stillUnconfirmedAfterC = !racePlan.SpeechConfirmed;
        racePlan.ApplyInFlightRun("给欣然发消息", speechConfirmed: true, ["uB"]);
        bool confirmedAfterB = racePlan.SpeechConfirmed;
        check(raceFeed.LivePartialText.Length == 0 &&
              raceFeed.ActiveUtteranceId == "uB" &&
              !raceFeed.SpeechConfirmed &&
              stillUnconfirmedAfterC &&
              confirmedAfterB,
            "v1.77 R1/R2: textless pending uB stays unconfirmed across unrelated uC Final and confirms only when uB confirms");

        // (d) Multi-UID full revision changing leading prefix cleanly replaces without stale prefix;
        //     anonymous first dispatch followed by dirty uDirty does NOT absorb uDirty into hard-refusal anchor!
        var revPlan = new SingleTrackPlan();
        revPlan.Begin("打开 Teams", turnEpoch: 9, speechConfirmed: true, ["m1"]);
        revPlan.ApplyInFlightRun("给欣然", speechConfirmed: true, ["m2"]);
        revPlan.ApplyInFlightRun("改为打开 Slack 给欣然", speechConfirmed: true, ["m1", "m2"]);
        bool cleanMultiRev = revPlan.ActiveGoal == "改为打开 Slack 给欣然";

        // R3 P1: Multi-UID named revision MUST NOT wipe an existing unconfirmed anonymous segment!
        var anonGuardPlan = new SingleTrackPlan();
        anonGuardPlan.Begin("发邮件", turnEpoch: 11, speechConfirmed: true, ["a1"]);
        anonGuardPlan.ApplyInFlightRun("先别发", speechConfirmed: false, []);
        anonGuardPlan.ApplyInFlightRun("给 Bob 发邮件", speechConfirmed: true, ["a1", "c1"]);
        bool anonKeptUnconfirmed = !anonGuardPlan.SpeechConfirmed &&
                                   anonGuardPlan.Segments.Any(static s => s.UtteranceId is null && !s.IsCompositeNamed && s.Text == "先别发" && !s.SpeechConfirmed);

        // R4 P1: Composite multi-UID Begin(["A","B"]) without per-UID segments IS replaced cleanly when ["A","B"] Final arrives!
        var compositePlan = new SingleTrackPlan();
        compositePlan.Begin("打开 Teams", turnEpoch: 12, speechConfirmed: false, ["A", "B"]);
        compositePlan.ApplyInFlightRun("打开 Slack", speechConfirmed: true, ["A", "B"]);
        bool compositeReplacedAndConfirmed = compositePlan.ActiveGoal == "打开 Slack" && compositePlan.SpeechConfirmed;

        // R5 P1: Composite multi-UID Begin(["A","B"]) replaced cleanly by explicit per-UID segments [A:"打开", B:"Slack"] while preserving any anonymous segment!
        var compositeSegPlan = new SingleTrackPlan();
        compositeSegPlan.Begin("打开 Teams", turnEpoch: 13, speechConfirmed: false, ["A", "B"]);
        compositeSegPlan.ApplyInFlightRun(
            "打开 Slack",
            speechConfirmed: true,
            ["A", "B"],
            [
                new SingleTrackPlan.GoalSegment("A", "打开", speechConfirmed: true),
                new SingleTrackPlan.GoalSegment("B", "Slack", speechConfirmed: true)
            ]);
        bool compositePerSegReplaced = compositeSegPlan.ActiveGoal == PersistentVoiceClient.JoinContinuationSegments(["打开", "Slack"]) &&
                                       compositeSegPlan.SpeechConfirmed &&
                                       compositeSegPlan.Segments.Count == 2;

        // R6 P1: Composite multi-UID replaced IN PLACE by per-UID [A:"打开", B:"Slack"] while preserving a trailing
        // true anonymous unconfirmed segment ("打开") in exact chronological order with SpeechConfirmed == false!
        var compositeWithAnonPlan = new SingleTrackPlan();
        compositeWithAnonPlan.Begin("打开 Teams", turnEpoch: 14, speechConfirmed: false, ["A", "B"]);
        compositeWithAnonPlan.ApplyInFlightRun("打开", speechConfirmed: false, [], [new SingleTrackPlan.GoalSegment(null, "打开", speechConfirmed: false)]);
        compositeWithAnonPlan.ApplyInFlightRun(
            "打开 Slack",
            speechConfirmed: true,
            ["A", "B"],
            [
                new SingleTrackPlan.GoalSegment("A", "打开", speechConfirmed: true),
                new SingleTrackPlan.GoalSegment("B", "Slack", speechConfirmed: true)
            ]);
        bool compositeInPlacePreservesAnonOrder =
            !compositeWithAnonPlan.SpeechConfirmed &&
            compositeWithAnonPlan.Segments.Count == 3 &&
            compositeWithAnonPlan.Segments[0].UtteranceId == "A" &&
            compositeWithAnonPlan.Segments[1].UtteranceId == "B" &&
            compositeWithAnonPlan.Segments[2].UtteranceId is null &&
            !compositeWithAnonPlan.Segments[2].IsCompositeNamed &&
            !compositeWithAnonPlan.Segments[2].SpeechConfirmed;

        // R7 P1: Expanding composite ["A","B"] in place also removes any previously appended standalone partial
        // for B so no duplicate UID or stale unconfirmed partial survives!
        var compositeDupBPlan = new SingleTrackPlan();
        compositeDupBPlan.Begin("打开 Teams", turnEpoch: 15, speechConfirmed: false, ["A", "B"]);
        compositeDupBPlan.ApplyInFlightRun("Sla", speechConfirmed: false, ["B"]);
        compositeDupBPlan.ApplyInFlightRun(
            "打开 Slack",
            speechConfirmed: true,
            ["A", "B"],
            [
                new SingleTrackPlan.GoalSegment("A", "打开", speechConfirmed: true),
                new SingleTrackPlan.GoalSegment("B", "Slack", speechConfirmed: true)
            ]);
        bool compositeNoDupB =
            compositeDupBPlan.SpeechConfirmed &&
            compositeDupBPlan.Segments.Count == 2 &&
            compositeDupBPlan.Segments[0].UtteranceId == "A" &&
            compositeDupBPlan.Segments[1].UtteranceId == "B" &&
            compositeDupBPlan.Segments[1].Text == "Slack";

        var anonFreezePlan = new SingleTrackPlan();
        anonFreezePlan.Begin("匿名首句", turnEpoch: 10, speechConfirmed: true, []);
        anonFreezePlan.ApplyInFlightRun("后续追问", speechConfirmed: true, ["uNotDispatched"]);
        anonFreezePlan.Complete(executedExternalOrVisual: false, hadHardRefusal: true, now: 250.0);
        bool anonAnchorClean = !anonFreezePlan.ShouldSuppressCompletedFinal("后续追问", ["uNotDispatched"], now: 251.0);
        check(cleanMultiRev && anonKeptUnconfirmed && compositeReplacedAndConfirmed && compositePerSegReplaced && compositeInPlacePreservesAnonOrder && compositeNoDupB && anonAnchorClean,
            "v1.77 R2-R7: multi-UID revision replaces prefix, composite & in-place per-UID segments cleanly without duplicate UIDs, preserves true anonymous order/unconfirmed state, and freezes anonymous dispatch snapshot");

        // (b) Same-text-different-UID bumps Revision; ClearPartial restores committed segment UID & SpeechConfirmed=true;
        //     ConsumeMatching(empty) is a no-op and ConsumeMatching(uid) preserves anonymous segments!
        var uidFeed = new TranscriptFeed();
        uidFeed.IngestFinal("匿名先导", null, now: 60.0);
        uidFeed.IngestFinal("保留段", "uKeep", now: 60.2);
        uidFeed.IngestPartial("相同文本", "uP1", now: 60.5);
        ulong revP1 = uidFeed.Revision;
        uidFeed.IngestPartial("相同文本", "uP2", now: 60.6);
        ulong revP2 = uidFeed.Revision;
        uidFeed.ClearPartial("uP2");
        bool afterClearOk = uidFeed.ActiveUtteranceId == "uKeep" && uidFeed.SpeechConfirmed;
        uidFeed.ConsumeMatching(new HashSet<string>(StringComparer.Ordinal));
        bool emptyNoOpOk = uidFeed.CommittedSegments.Count == 2;
        uidFeed.ConsumeMatching(new HashSet<string>(StringComparer.Ordinal) { "uKeep" });
        bool anonPreservedOk = uidFeed.CommittedSegments.Count == 1 && uidFeed.CommittedSegments[0].Text == "匿名先导";
        check(revP2 > revP1 && afterClearOk && emptyNoOpOk && anonPreservedOk,
            "v1.77 R1: same-text UID change bumps Revision, ClearPartial restores committed identity, ConsumeMatching preserves empty no-op & anonymous segments");

        // (c) SingleTrackPlan Complete freezes only dispatched UIDs (un-dispatched dirty follow-up uDirty is NOT suppressed)!
        var freezePlan = new SingleTrackPlan();
        freezePlan.Begin("打开计算器", turnEpoch: 8, speechConfirmed: true, ["uDispatched"]);
        freezePlan.ApplyInFlightRun("算一下 1+1", speechConfirmed: true, ["uDirty"]);
        freezePlan.Complete(executedExternalOrVisual: true, hadHardRefusal: false, now: 200.0);
        check(freezePlan.ShouldSuppressCompletedFinal("打开计算器", ["uDispatched"], now: 201.0) &&
              !freezePlan.ShouldSuppressCompletedFinal("打开计算器", ["uDirty"], now: 201.0),
            "v1.77 R1: SingleTrackPlan.Complete freezes anchor strictly to dispatched UIDs (excludes un-dispatched dirty UID)");
    }

    private static async Task TestCloudDecisionSidecarUnifiedRouterBridgeAsync(Action<bool, string> check)
    {
        // 1. Static DeterministicFallbackRoute (works even when CloudDecisionSidecar == null).
        VoiceRouterVerdict confirmPartialCancel = CloudDecisionSidecar.DeterministicFallbackRoute(
            new VoiceRouterInput(VoiceRouterState.ConfirmPending, "发消息", false, "停"));
        VoiceRouterVerdict confirmPartialApproveBlocked = CloudDecisionSidecar.DeterministicFallbackRoute(
            new VoiceRouterInput(VoiceRouterState.ConfirmPending, "发消息", false, "确认发送"));
        VoiceRouterVerdict confirmFinalApprove = CloudDecisionSidecar.DeterministicFallbackRoute(
            new VoiceRouterInput(VoiceRouterState.ConfirmPending, "发消息", true, "确认发送"));
        VoiceRouterVerdict confirmFinalOverlap = CloudDecisionSidecar.DeterministicFallbackRoute(
            new VoiceRouterInput(VoiceRouterState.ConfirmPending, "发消息", true, "确认发送", LiveSpeakerHint.Overlap));
        VoiceRouterVerdict runningOrdinaryFinal = CloudDecisionSidecar.DeterministicFallbackRoute(
            new VoiceRouterInput(VoiceRouterState.Running, "画一朵花", true, "再打开计算器"));
        VoiceRouterVerdict runningCompoundRedirect = CloudDecisionSidecar.DeterministicFallbackRoute(
            new VoiceRouterInput(VoiceRouterState.Running, "发消息", true, "别发，改成明天下午再发"));
        VoiceRouterVerdict idleCompoundRun = CloudDecisionSidecar.DeterministicFallbackRoute(
            new VoiceRouterInput(VoiceRouterState.Idle, "", true, "别发，改成明天下午再发"));
        VoiceRouterVerdict idleHoldWait = CloudDecisionSidecar.DeterministicFallbackRoute(
            new VoiceRouterInput(VoiceRouterState.Idle, "", true, "稍等一下"));
        VoiceRouterVerdict idleEnWaitHold = CloudDecisionSidecar.DeterministicFallbackRoute(
            new VoiceRouterInput(VoiceRouterState.Idle, "", true, "wait"));
        VoiceRouterVerdict runningEnWaitHold = CloudDecisionSidecar.DeterministicFallbackRoute(
            new VoiceRouterInput(VoiceRouterState.Running, "画一朵花", true, "wait"));
        VoiceRouterVerdict runningHoldOn = CloudDecisionSidecar.DeterministicFallbackRoute(
            new VoiceRouterInput(VoiceRouterState.Running, "画一朵花", true, "hold on"));

        check(confirmPartialCancel.Decision == SemanticVoiceRouteDecision.Stop &&
              confirmPartialApproveBlocked.Decision == SemanticVoiceRouteDecision.Wait &&
              confirmFinalApprove.Decision == SemanticVoiceRouteDecision.Run &&
              confirmFinalOverlap.Decision == SemanticVoiceRouteDecision.Wait &&
              runningOrdinaryFinal.Decision == SemanticVoiceRouteDecision.Run &&
              runningCompoundRedirect.Decision == SemanticVoiceRouteDecision.Redirect &&
              idleCompoundRun.Decision == SemanticVoiceRouteDecision.Run &&
              idleHoldWait.Decision == SemanticVoiceRouteDecision.Wait &&
              idleEnWaitHold.Decision == SemanticVoiceRouteDecision.Wait && idleEnWaitHold.ShortCircuitedReason == "fallback:explicit_hold" &&
              runningEnWaitHold.Decision == SemanticVoiceRouteDecision.Wait && runningEnWaitHold.ShortCircuitedReason == "fallback:explicit_hold" &&
              runningHoldOn.Decision == SemanticVoiceRouteDecision.Wait && runningHoldOn.ShortCircuitedReason == "fallback:explicit_hold",
            "v1.77: DeterministicFallbackRoute enforces ConfirmPending, non-preemptive Running.Run, compound Redirect/Run, Overlap, and ZH/EN Hold (wait/hold on)");

        // 2. Shadow mode NEVER calls cloud HTTP (strictly DeterministicFallbackRoute).
        int shadowHttpCalls = 0;
        using var shadowHandler = new DelegateHandler((_, _) =>
        {
            Interlocked.Increment(ref shadowHttpCalls);
            return Task.FromResult(JsonOk("{\"answers\":{\"can_start_now\":{\"noul\":0.99},\"is_cancel_or_correction\":{\"noul\":0.01}}}"));
        });
        double shadowNow = 1000.0;
        var dummyConn = new AzureConnection(_ => ValueTask.FromResult("test-token"), _ => null);
        ITelemetrySink telemetry = NullTelemetrySink.Instance;
        using CloudDecisionSidecar? shadowSidecar = CloudDecisionSidecar.Create(
            dummyConn, telemetry, () => "Notepad",
            key => key switch
            {
                "SKYDIVE_DECISION_BACKEND" => "cloud",
                "SKYDIVE_CLOUD_DECISION_MODE" => "shadow",
                "SKYDIVE_DECISION_DEPLOYMENT" => "decision-v1",
                "SKYDIVE_DECISION_ENDPOINT" => "https://unit-test-res.services.ai.azure.com",
                "SKYDIVE_DECISION_API_KEY" => "test-key",
                _ => null
            },
            handler: shadowHandler,
            nowMs: () => shadowNow);
        check(shadowSidecar is not null && !shadowSidecar.IsActive, "v1.77: shadow CloudDecisionSidecar created cleanly");
        if (shadowSidecar is not null)
        {
            VoiceRouterVerdict shadowVerdict = await shadowSidecar.RouteAsync(
                new VoiceRouterInput(VoiceRouterState.Idle, "", false, "打开计算器")).ConfigureAwait(false);
            check(shadowHttpCalls == 0 && shadowVerdict.Decision == SemanticVoiceRouteDecision.Wait && shadowVerdict.IsFallback,
                $"v1.77: shadow mode RouteAsync makes 0 HTTP calls and stays on DeterministicFallbackRoute (calls={shadowHttpCalls})");
        }

        // 3. Active Cloud RouteViaCloudSystemOneAsync: partial cadence, Final cadence bypass,
        //    Idle-only anti-drop vs Running low-start Ambient, and physical single-flight across logical timeout!
        double cloudNow = 5000.0;
        int cloudCalls = 0;
        double nextStart = 0.20;
        double nextCancel = 0.02;
        TaskCompletionSource? blockNextCall = null;
        TaskCompletionSource? callEntered = null;

        using var cloudHandler = new DelegateHandler(async (_, ct) =>
        {
            Interlocked.Increment(ref cloudCalls);
            if (blockNextCall is { } gate)
            {
                callEntered?.TrySetResult();
                await gate.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            return JsonOk($"{{\"answers\":{{\"can_start_now\":{{\"noul\":{nextStart:0.###}}},\"is_cancel_or_correction\":{{\"noul\":{nextCancel:0.###}}}}}}}");
        });

        using CloudDecisionSidecar? activeCloud = CloudDecisionSidecar.Create(
            dummyConn, telemetry, () => "Chrome",
            key => key switch
            {
                "SKYDIVE_DECISION_BACKEND" => "cloud",
                "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                "SKYDIVE_DECISION_DEPLOYMENT" => "decision-v1",
                "SKYDIVE_DECISION_ENDPOINT" => "https://unit-test-res.services.ai.azure.com",
                "SKYDIVE_DECISION_API_KEY" => "test-key",
                "SKYDIVE_DECISION_CADENCE_MS" => "400",
                "SKYDIVE_DECISION_TIMEOUT_MS" => "100",
                _ => null
            },
            handler: cloudHandler,
            nowMs: () => cloudNow);

        check(activeCloud is not null && activeCloud.IsActive, "v1.77: active cloud sidecar created");
        if (activeCloud is not null)
        {
            // Running low-start Final -> Ambient (NO anti-drop in Running!)
            VoiceRouterVerdict runningAmbient = await activeCloud.RouteAsync(
                new VoiceRouterInput(VoiceRouterState.Running, "画一朵花", SpeechConfirmed: true, Text: "这网速今天好慢")).ConfigureAwait(false);
            check(runningAmbient.Decision == SemanticVoiceRouteDecision.Ambient &&
                  runningAmbient.ShortCircuitedReason == "cloud_running_low_start_ambient",
                $"v1.77: active cloud maps low-start Running Final to Ambient (got {runningAmbient.Decision}/{runningAmbient.ShortCircuitedReason})");

            // Partial within 400ms cadence -> Wait("cloud_cadence_throttle") with NO extra HTTP call.
            cloudNow += 100.0;
            int callsBeforeThrottled = cloudCalls;
            VoiceRouterVerdict throttledPartial = await activeCloud.RouteAsync(
                new VoiceRouterInput(VoiceRouterState.Idle, "", SpeechConfirmed: false, Text: "打开计算器")).ConfigureAwait(false);
            check(throttledPartial.Decision == SemanticVoiceRouteDecision.Wait &&
                  throttledPartial.ShortCircuitedReason == "cloud_cadence_throttle" &&
                  cloudCalls == callsBeforeThrottled,
                "v1.77: active cloud throttles streaming partial inside cadence window");

            // Final bypasses cadence & Idle low-start Final promotes via final_anti_drop_convergence!
            VoiceRouterVerdict idleFinalBypass = await activeCloud.RouteAsync(
                new VoiceRouterInput(VoiceRouterState.Idle, "", SpeechConfirmed: true, Text: "打开计算器")).ConfigureAwait(false);
            check(idleFinalBypass.Decision == SemanticVoiceRouteDecision.Run &&
                  idleFinalBypass.ShortCircuitedReason == "final_anti_drop_convergence" &&
                  cloudCalls == callsBeforeThrottled + 1,
                "v1.77: active cloud Final bypasses cadence and applies Idle-only final_anti_drop_convergence");

            // Logical timeout keeps physical flight reserved until shielded HTTP completes!
            cloudNow += 1000.0;
            blockNextCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            callEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            VoiceRouterVerdict timedOut = await activeCloud.RouteAsync(
                new VoiceRouterInput(VoiceRouterState.Running, "画一朵花", SpeechConfirmed: true, Text: "换个蓝色")).ConfigureAwait(false);
            await callEntered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

            // While physical flight is STILL blocked, a concurrent Final gets fallback:cloud_in_flight (0 extra POSTs)!
            int callsWhileBlocked = cloudCalls;
            VoiceRouterVerdict inFlightReject = await activeCloud.RouteAsync(
                new VoiceRouterInput(VoiceRouterState.Idle, "", SpeechConfirmed: true, Text: "打开画图")).ConfigureAwait(false);
            check(timedOut.ShortCircuitedReason == "fallback:cloud_timeout" &&
                  inFlightReject.ShortCircuitedReason == "fallback:cloud_in_flight" &&
                  cloudCalls == callsWhileBlocked,
                "v1.77: logical timeout preserves physical single-flight reservation until shielded HTTP completes");

            // Unblock physical flight -> next call succeeds cleanly!
            nextStart = 0.95;
            nextCancel = 0.01;
            blockNextCall.TrySetResult();
            blockNextCall = null;
            await Task.Delay(50).ConfigureAwait(false);
            cloudNow += 1000.0;
            VoiceRouterVerdict recovered = await activeCloud.RouteAsync(
                new VoiceRouterInput(VoiceRouterState.Idle, "", SpeechConfirmed: false, Text: "打开画图")).ConfigureAwait(false);
            check(recovered.Decision == SemanticVoiceRouteDecision.Run && !recovered.IsFallback,
                "v1.77: physical single-flight releases cleanly after shielded HTTP drains");

            // R1 P1#2: Cancel triggered during _foreground() lookup BEFORE POST makes ZERO HTTP calls and returns Wait(cancelled), never Run!
            using var prePostCancelCts = new CancellationTokenSource();
            int prePostHttpCalls = 0;
            using var prePostHandler = new DelegateHandler((_, _) =>
            {
                Interlocked.Increment(ref prePostHttpCalls);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            });
            using CloudDecisionSidecar? prePostSidecar = CloudDecisionSidecar.Create(
                dummyConn, telemetry,
                () =>
                {
                    prePostCancelCts.Cancel();
                    return "Chrome";
                },
                key => key switch
                {
                    "SKYDIVE_DECISION_BACKEND" => "cloud",
                    "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                    "SKYDIVE_DECISION_DEPLOYMENT" => "decision-v1",
                    "SKYDIVE_DECISION_ENDPOINT" => "https://unit-test-res.services.ai.azure.com",
                    "SKYDIVE_DECISION_API_KEY" => "test-key",
                    _ => null
                },
                handler: prePostHandler,
                nowMs: () => cloudNow);
            VoiceRouterVerdict prePostVerdict = await prePostSidecar!.RouteAsync(
                new VoiceRouterInput(VoiceRouterState.Idle, "", SpeechConfirmed: true, Text: "打开画图"),
                frontmostApp: "",
                ct: prePostCancelCts.Token).ConfigureAwait(false);
            check(prePostHttpCalls == 0 &&
                  prePostVerdict.Decision == SemanticVoiceRouteDecision.Wait &&
                  prePostVerdict.ShortCircuitedReason == "cancelled",
                $"v1.77 R1: cancellation before POST skips upload (calls={prePostHttpCalls}) and returns Wait(cancelled) instead of Run");

            // R1 P2#5: Old pump sample queued while RouteViaCloudSystemOneAsync holds physical flight is preserved & event-woken on release!
            int pumpProposals = 0;
            activeCloud.PlanSuggested += _ => Interlocked.Increment(ref pumpProposals);
            cloudNow += 2000.0;
            nextStart = 0.95;
            nextCancel = 0.01;
            blockNextCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            callEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<VoiceRouterVerdict> routeHolder = activeCloud.RouteAsync(
                new VoiceRouterInput(VoiceRouterState.Idle, "", SpeechConfirmed: true, Text: "打开记事本"));
            await callEntered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

            activeCloud.Start("u-pump", preempted: false);
            cloudNow += 1500.0;
            activeCloud.Partial("u-pump", "打开画图画一朵花");
            await Task.Delay(30).ConfigureAwait(false);
            blockNextCall.TrySetResult();
            blockNextCall = null;
            _ = await routeHolder.ConfigureAwait(false);
            await activeCloud.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            check(Volatile.Read(ref pumpProposals) == 1,
                $"v1.77 R1: legacy pump sample deferred during RouteAsync flight is preserved and woken on flight release (proposals={pumpProposals})");
        }
    }

    private static void TestRouterRecentAmbientBufferUtteranceDedup(Action<bool, string> check)
    {
        var buf = new RouterRecentAmbientBuffer();
        buf.Append("今天天气", LiveSpeakerHint.Other, now: 100.0, utteranceId: "u1");
        buf.Append("今天天气真不错", LiveSpeakerHint.Other, now: 100.5, utteranceId: "u1");
        buf.Append("别管我", LiveSpeakerHint.Unknown, now: 101.0, utteranceId: "u2");
        buf.Append("匿名旁白", LiveSpeakerHint.Other, now: 102.0);

        IReadOnlyList<RouterRecentAmbientBuffer.Entry> snap = buf.Snapshot(now: 102.0);
        check(snap.Count == 3 &&
              snap[0].UtteranceId == "u1" && snap[0].Text == "今天天气真不错" && Math.Abs(snap[0].CapturedAt - 100.5) < 1e-6 &&
              snap[1].UtteranceId == "u2" &&
              snap[2].UtteranceId is null && snap[2].Text == "匿名旁白",
            "v1.77: RouterRecentAmbientBuffer deduplicates partial->final revisions by UtteranceId in place");
    }

    private static async Task TestSlidingWindowAudioTapAndHasAnyPrototypesAsync(Action<bool, string> check)
    {
        string tempProfile = Path.Combine(Path.GetTempPath(), $"skydive-v177-profile-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SpeakerProfileStore(tempProfile);
            check(!store.HasAnyPrototypes, "v1.77: SpeakerProfileStore.HasAnyPrototypes is false when empty");

            float[] ownerVec = MakeUnitVector(0);
            float[] otherVec = MakeUnitVector(1);
            int extractCalls = 0;
            Func<float[]?> extractor = () =>
            {
                Interlocked.Increment(ref extractCalls);
                return ownerVec;
            };
            var backend = new ScriptedBackend(() => extractor());
            var engine = new SpeakerEmbeddingEngine(backend, SpeakerEmbeddingEngine.Configuration.Default);

            byte[] voiced800ms = MakeSinePcm24k(0.80, amplitude: 0.25f);
            double now = 10.0;

            // 1. Default tap (liveSlidingWindowEnabled == false) makes ZERO live calls even with enrolled prototypes!
            _ = store.EnrollOwnerPrototype(ownerVec, AudioDeviceBucket.BuiltInMic);
            check(store.HasAnyPrototypes, "v1.77: SpeakerProfileStore.HasAnyPrototypes becomes true after enrollment");

            using (var defaultTap = new VoiceSpeakerAudioTap(
                engine, store, nowProvider: () => now,
                deviceBucketProvider: () => AudioDeviceBucket.BuiltInMic))
            {
                defaultTap.MarkSpeechStarted("u-default", routeEpoch: 1, AudioDeviceBucket.BuiltInMic);
                defaultTap.AppendPcm24kChunk(voiced800ms, routeEpoch: 1, AudioDeviceBucket.BuiltInMic);
                await defaultTap.AwaitLiveWindowEvaluationForTestingAsync().ConfigureAwait(false);
                check(extractCalls == 0 && defaultTap.GetLiveSpeakerHint("u-default") == LiveSpeakerHint.Unknown,
                    $"v1.77: default VoiceSpeakerAudioTap keeps sliding-window CAM++ disabled until opt-in (calls={extractCalls})");
            }

            // 2. Opt-in tap with NO prototypes uses zero-copy fast path (0 calls).
            _ = store.ClearProfiles(AudioDeviceBucket.BuiltInMic);
            check(!store.HasAnyPrototypes, "v1.77: HasAnyPrototypes returns false after ClearProfiles");

            using (var uncalibratedTap = new VoiceSpeakerAudioTap(
                engine, store, nowProvider: () => now,
                deviceBucketProvider: () => AudioDeviceBucket.BuiltInMic,
                liveSlidingWindowEnabled: true))
            {
                uncalibratedTap.MarkSpeechStarted("u-empty", routeEpoch: 1, AudioDeviceBucket.BuiltInMic);
                uncalibratedTap.AppendPcm24kChunk(voiced800ms, routeEpoch: 1, AudioDeviceBucket.BuiltInMic);
                await uncalibratedTap.AwaitLiveWindowEvaluationForTestingAsync().ConfigureAwait(false);
                check(extractCalls == 0,
                    $"v1.77: opt-in sliding-window tap skips copy & inference when !HasAnyPrototypes (calls={extractCalls})");
            }

            // 3. Opt-in tap with enrolled owner updates GetLiveSpeakerHint for active UID only,
            //    and MarkSpeechStopped cancels / blocks queued pre-Stop PCM from launching stale live evals!
            _ = store.EnrollOwnerPrototype(ownerVec, AudioDeviceBucket.BuiltInMic);
            using (var liveTap = new VoiceSpeakerAudioTap(
                engine, store, nowProvider: () => now,
                deviceBucketProvider: () => AudioDeviceBucket.BuiltInMic,
                liveSlidingWindowEnabled: true,
                liveWindowMinDurationMs: 600.0,
                liveWindowRefreshIntervalSeconds: 0.5))
            {
                liveTap.MarkSpeechStarted("u-live-1", routeEpoch: 1, AudioDeviceBucket.BuiltInMic);
                liveTap.AppendPcm24kChunk(voiced800ms, routeEpoch: 1, AudioDeviceBucket.BuiltInMic);
                await liveTap.AwaitLiveWindowEvaluationForTestingAsync().ConfigureAwait(false);

                check(liveTap.GetLiveSpeakerHint("u-live-1") == LiveSpeakerHint.Owner &&
                      liveTap.GetLiveSpeakerHint("u-other-uid") == LiveSpeakerHint.Unknown,
                    $"v1.77: opt-in sliding-window tap produces Owner hint strictly scoped to active UID (u1={liveTap.GetLiveSpeakerHint("u-live-1")})");

                // Finalized Other evaluation overrides earlier live hint cleanly.
                now += 1.0;
                extractor = () =>
                {
                    Interlocked.Increment(ref extractCalls);
                    return otherVec;
                };
                byte[] voiced400ms = MakeSinePcm24k(0.40, amplitude: 0.25f);
                liveTap.AppendPcm24kChunk(voiced400ms, routeEpoch: 1, AudioDeviceBucket.BuiltInMic);
                liveTap.MarkSpeechStopped("u-live-1", voicedDurationMs: 1200);
                VoiceSpeakerUtteranceEvaluation? finalEval = await liveTap.GetEvaluationAsync("u-live-1", maxWaitMs: 2000).ConfigureAwait(false);
                check(finalEval is not null &&
                      liveTap.GetLiveSpeakerHint("u-live-1") == LiveSpeakerHint.Other,
                    $"v1.77: finalized Other evaluation takes precedence in GetLiveSpeakerHint (hint={liveTap.GetLiveSpeakerHint("u-live-1")})");

                // R1 P1#4 + P2#6: Mid-utterance route change invalidates stale Owner live hint immediately,
                // finalized cross-route Unknown never falls back to live cache, and ClearProfiles invalidates cached hints!
                now += 2.0;
                extractor = () =>
                {
                    Interlocked.Increment(ref extractCalls);
                    return ownerVec;
                };
                liveTap.MarkSpeechStarted("u-cross", routeEpoch: 1, AudioDeviceBucket.BuiltInMic);
                liveTap.AppendPcm24kChunk(voiced800ms, routeEpoch: 1, AudioDeviceBucket.BuiltInMic);
                await liveTap.AwaitLiveWindowEvaluationForTestingAsync().ConfigureAwait(false);
                bool wasOwnerBeforeSwitch = liveTap.GetLiveSpeakerHint("u-cross") == LiveSpeakerHint.Owner;

                liveTap.AppendPcm24kChunk(voiced400ms, routeEpoch: 2, AudioDeviceBucket.BluetoothHfp);
                await liveTap.AwaitLiveWindowEvaluationForTestingAsync().ConfigureAwait(false);
                bool clearedOnSwitch = liveTap.GetLiveSpeakerHint("u-cross") == LiveSpeakerHint.Unknown;

                liveTap.MarkSpeechStopped("u-cross", voicedDurationMs: 1200);
                _ = await liveTap.GetEvaluationAsync("u-cross", maxWaitMs: 2000).ConfigureAwait(false);
                bool staysUnknownAfterFinal = liveTap.GetLiveSpeakerHint("u-cross") == LiveSpeakerHint.Unknown;

                // R2 P1#3: Publishing Final Unknown atomically removes pre-Final live Owner hint so evicting
                // the 8-entry Final cache (9 subsequent utterances) NEVER resurrects the stale live Owner hint!
                now += 2.0;
                extractor = () =>
                {
                    Interlocked.Increment(ref extractCalls);
                    return ownerVec;
                };
                liveTap.MarkSpeechStarted("u-evict", routeEpoch: 1, AudioDeviceBucket.BuiltInMic);
                liveTap.AppendPcm24kChunk(voiced800ms, routeEpoch: 1, AudioDeviceBucket.BuiltInMic);
                await liveTap.AwaitLiveWindowEvaluationForTestingAsync().ConfigureAwait(false);
                bool liveOwnerBeforeFinal = liveTap.GetLiveSpeakerHint("u-evict") == LiveSpeakerHint.Owner;

                // Stop with null embedding on Final -> finalized Unknown, removing u-evict from live cache.
                extractor = () =>
                {
                    Interlocked.Increment(ref extractCalls);
                    return null;
                };
                liveTap.MarkSpeechStopped("u-evict", voicedDurationMs: 800);
                _ = await liveTap.GetEvaluationAsync("u-evict", maxWaitMs: 2000).ConfigureAwait(false);

                // Push 9 more finalized utterances to evict u-evict from the 8-entry _completedByUtteranceId cache!
                for (int k = 0; k < 9; k++)
                {
                    string fillerUid = $"u-fill-{k}";
                    liveTap.MarkSpeechStarted(fillerUid, routeEpoch: 1, AudioDeviceBucket.BuiltInMic);
                    liveTap.MarkSpeechStopped(fillerUid, voicedDurationMs: 500);
                    _ = await liveTap.GetEvaluationAsync(fillerUid, maxWaitMs: 2000).ConfigureAwait(false);
                }
                bool neverResurrectedAfterEviction = liveTap.GetLiveSpeakerHint("u-evict") == LiveSpeakerHint.Unknown;

                // ClearProfiles bumps ProfileGeneration -> cached hints immediately return Unknown!
                _ = store.ClearProfiles(AudioDeviceBucket.BuiltInMic);
                bool invalidatedByClearProfiles = liveTap.GetLiveSpeakerHint("u-live-1") == LiveSpeakerHint.Unknown;

                check(wasOwnerBeforeSwitch && clearedOnSwitch && staysUnknownAfterFinal &&
                      liveOwnerBeforeFinal && neverResurrectedAfterEviction && invalidatedByClearProfiles,
                    $"v1.77 R1/R2: cross-route clears stale hint ({wasOwnerBeforeSwitch}/{clearedOnSwitch}/{staysUnknownAfterFinal}), Final eviction never resurrects live hint ({liveOwnerBeforeFinal}/{neverResurrectedAfterEviction}), ClearProfiles invalidates ({invalidatedByClearProfiles})");
            }
        }
        finally
        {
            try { if (File.Exists(tempProfile)) File.Delete(tempProfile); } catch { }
        }
    }

    private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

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

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }

    private sealed class ScriptedBackend(Func<float[]?> fn) : ISpeakerEmbeddingBackend
    {
        public bool IsAvailable => true;
        public float[]? ExtractEmbedding(ReadOnlySpan<float> waveform16k) => fn();
    }
}
