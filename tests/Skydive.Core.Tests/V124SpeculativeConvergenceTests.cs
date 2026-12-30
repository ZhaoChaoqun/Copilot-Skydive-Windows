using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Channels;
using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Regression suite for v1.24.0 (macOS PR #111: TTFT-4.1 speech_stopped single-shot convergence,
/// 9-case PartialASRStrictDiffKind &amp; dual-candidate strict Shadow, utterance-bound stopped partial,
/// SpeculativeUtteranceLedger entry-first dedup, SpeculativeAttemptState cross-thread dispatch race,
/// fail-closed onset prewarm drift invalidation, and two-phase atomic promotion confirmation/rollback).
/// </summary>
public static class V124SpeculativeConvergenceTests
{
    private static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xFF, 0xD9];
    private static readonly AzureConnection FakeConnection = new(_ => ValueTask.FromResult("test-bearer-token"));

    public static async Task RunAsync(Action<bool, string> check)
    {
        TestNineCaseStrictDiffKindAndEmptyNullReturn(check);
        await TestDualCandidateShadowAndUtteranceBoundStoppedPartialAsync(check);
        await TestEntryFirstDuplicateUtteranceDedupAndNegativeControlAsync(check);
        await TestSpeculativeAttemptStateCrossThreadDispatchRaceAsync(check);
        await TestFailClosedOnsetPrewarmInvalidationBeforeSkipAsync(check);
        await TestFragmentExpiryBeforeSpeculationAsync(check);
        await TestTwoPhasePromotionAbortRollbackAndPostConfirmNoRollbackAsync(check);
        await TestCancelInFlightTurnRestoresAwaitingRollbackAndBlocksCompactionAsync(check);
        await TestPostAwaitContextDriftAbortsPromotionAtomicallyAndFallsBackFreshAsync(check);
        await TestRound1P0ConfigChangeLiveFailureAndReplayBlockRegressionsAsync(check);
        await TestRound1P1FocusBounceCommitErrorAndAuthoritativeEmptyPartialAsync(check);
        await TestRound2LiveFailedOutcomeMuteAbortAndRetractedPartialSnapshotAsync(check);
        await TestPushToTalkBrakeDuringPromotionAsync(check);
    }

    private static void TestNineCaseStrictDiffKindAndEmptyNullReturn(Action<bool, string> check)
    {
        bool identical = PartialASRShadowEvaluator.ClassifyStrictDiff("打开设置", "打开设置") == PartialASRStrictDiffKind.Identical;
        bool outerWs = PartialASRShadowEvaluator.ClassifyStrictDiff("  打开设置 ", "打开设置") == PartialASRStrictDiffKind.OuterWhitespace;
        bool trailingPunct = PartialASRShadowEvaluator.ClassifyStrictDiff("打开设置", "打开设置。") == PartialASRStrictDiffKind.TrailingPunctuation;
        bool caseOnly = PartialASRShadowEvaluator.ClassifyStrictDiff("open Chrome", "open chrome") == PartialASRStrictDiffKind.CaseOnly;
        bool internalPunct = PartialASRShadowEvaluator.ClassifyStrictDiff("输入 A/B", "输入 A.B") == PartialASRStrictDiffKind.InternalPunctuation;
        bool internalWs = PartialASRShadowEvaluator.ClassifyStrictDiff("open  settings", "open settings") == PartialASRStrictDiffKind.InternalWhitespace;
        bool tailAppend = PartialASRShadowEvaluator.ClassifyStrictDiff("打开浏览器", "打开浏览器查天气") == PartialASRStrictDiffKind.TailAppend;
        bool tailDelete = PartialASRShadowEvaluator.ClassifyStrictDiff("打开浏览器查天气", "打开浏览器") == PartialASRStrictDiffKind.TailDelete;
        bool lexicalRewrite = PartialASRShadowEvaluator.ClassifyStrictDiff("open calc today", "close note tomorrow") == PartialASRStrictDiffKind.LexicalRewrite;
        bool emptyPartialNull = PartialASRShadowEvaluator.ClassifyStrictDiff("。。。", "打开设置") is null;
        bool emptyFinalNull = PartialASRShadowEvaluator.ClassifyStrictDiff("打开设置", "   ") is null;

        // Verify all 9 telemetry tags are distinct non-empty snake_case strings.
        var tags = Enum.GetValues<PartialASRStrictDiffKind>().Select(static k => k.ToTelemetryTag()).ToHashSet(StringComparer.Ordinal);
        bool allDistinctTags = tags.Count == 9 && tags.All(static t => !string.IsNullOrEmpty(t));

        check(identical && outerWs && trailingPunct && caseOnly && internalPunct && internalWs &&
              tailAppend && tailDelete && lexicalRewrite &&
              emptyPartialNull && emptyFinalNull && allDistinctTags,
            "v1.24 PR111: ClassifyStrictDiff covers all 9 structural diff kinds and returns null on empty strict keys");
    }

    private static async Task TestDualCandidateShadowAndUtteranceBoundStoppedPartialAsync(Action<bool, string> check)
    {
        var telemetry = new RecordingTelemetry();
        using var voice = new PersistentVoiceClient(
            HybridVadConfiguration.Default,
            AzureTurnDetectionMode.ServerVad,
            telemetry: telemetry,
            outboundSenderOverride: _ => { });

        await voice.ConnectDirectAsync();
        voice.HandleServerEventJson("""{"type":"session.updated"}""");

        // Utterance 1: intermediate changes from "打开计算" -> "打开计算器" before speech_stopped
        voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started"}""");
        voice.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_u1","intermediate":"打开计算"}""");
        voice.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_u1","intermediate":"打开计算器"}""");
        voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped","item_id":"item_u1"}""");

        string? stoppedU1 = voice.GetLastSpeechStoppedPartialTranscript("item_u1");
        string? wrongIdLookup = voice.GetLastSpeechStoppedPartialTranscript("item_nonexistent");

        voice.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_u1","transcript":"打开计算器。"}""");

        var shadowEvent = telemetry.Events.FirstOrDefault(e => e.Type == "voice.partial_shadow_eval");
        bool shadowOk = shadowEvent is not null &&
                        shadowEvent.Fields.TryGetValue("had_stopped_partial", out object? hadStopped) && hadStopped is true &&
                        shadowEvent.Fields.TryGetValue("stopped_strict_match", out object? stoppedStrict) && stoppedStrict is true &&
                        shadowEvent.Fields.TryGetValue("stopped_strict_diff_kind", out object? stoppedDiff) &&
                        string.Equals(stoppedDiff?.ToString(), "trailing_punctuation", StringComparison.Ordinal) &&
                        shadowEvent.Fields.TryGetValue("stopped_latest_partial_chars", out object? stoppedChars) &&
                        Convert.ToInt32(stoppedChars) == 5 &&
                        shadowEvent.Fields.TryGetValue("final_chars", out object? finalChars) &&
                        Convert.ToInt32(finalChars) == 6;

        check(stoppedU1 == "打开计算器" && wrongIdLookup is null && shadowOk,
            "v1.24 PR111: PersistentVoiceClient binds stopped partial per utterance_id and emits dual-candidate strict Shadow fields");
    }

    private static async Task TestEntryFirstDuplicateUtteranceDedupAndNegativeControlAsync(Action<bool, string> check)
    {
        int httpCalls = 0;
        var handler = new StubHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return StaticSse("r_dup", "say \"ok\"\ndone\n");
        });

        using var terra = new TerraResponsesClient(FakeConnection, handler);
        var telemetry = new RecordingTelemetry();
        var desktop = new TestDesktop { ExternalPid = 42, ExternalHwnd = 5001, DisplayHandle = 101 };
        using var session = CreateSession(terra, desktop, telemetry);

        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u_dup");
        var metrics = new SpeechUtteranceMetrics(0.06, 0.03, 350, 15);

        // Multiple stable partials MUST NEVER launch speculative inference!
        session.OnVoiceStablePartialTranscript("打开计算器", metrics, "u_dup");
        session.OnVoiceStablePartialTranscript("打开计算器现在", metrics, "u_dup");
        await Task.Delay(35);
        bool zeroOnStablePartials = Volatile.Read(ref httpCalls) == 0;

        // First speech_stopped launches single-shot speculation.
        session.OnVoiceSpeechStopped(metrics, "u_dup", "打开计算器现在");
        await WaitUntilAsync(() => Volatile.Read(ref httpCalls) == 1);

        // Duplicate speech_stopped for SAME utterance MUST skip at entry with duplicate_utterance and NOT launch a 2nd HTTP call!
        session.OnVoiceSpeechStopped(metrics, "u_dup", "打开计算器现在");
        await Task.Delay(35);

        var dupSkip = telemetry.Events.FirstOrDefault(e =>
            e.Type == "speculative.skipped" &&
            string.Equals(e.Fields["reason"]?.ToString(), "duplicate_utterance", StringComparison.Ordinal));

        check(zeroOnStablePartials &&
              Volatile.Read(ref httpCalls) == 1 &&
              dupSkip is not null &&
              string.Equals(dupSkip.Fields["utterance_id"]?.ToString(), "u_dup", StringComparison.Ordinal) &&
              string.Equals(dupSkip.Fields["trigger_source"]?.ToString(), "speech_stopped", StringComparison.Ordinal) &&
              dupSkip.Fields["request_dispatched"] is false,
            "v1.24 PR111: stable partials never launch speculation and duplicate OnVoiceSpeechStopped skips cleanly at entry with duplicate_utterance");
    }

    private static async Task TestSpeculativeAttemptStateCrossThreadDispatchRaceAsync(Action<bool, string> check)
    {
        // Unit check on SpeculativeAttemptState atomic transitions
        var s1 = new SpeculativeAttemptState();
        bool cancelledBeforeDispatch = !s1.CancelAndQueryDispatched() && !s1.TryMarkDispatched() && !s1.WasDispatched;

        var s2 = new SpeculativeAttemptState();
        bool dispatchedThenCancelled = s2.TryMarkDispatched() && s2.CancelAndQueryDispatched() && s2.WasDispatched && s2.IsCancelled;

        // End-to-end: cancelling while capture is still in-flight (pre-dispatch) MUST NOT increment mismatch streak!
        // Uses deterministic captureEntered signal so FirstCaptureGate stays blocked until Final cancels capture!
        var captureEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captureGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int httpCalls = 0;
        var handler = new StubHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return StaticSse("r_fb", "say \"fb\"\ndone\n");
        });

        using var terra = new TerraResponsesClient(FakeConnection, handler);
        var telemetry = new RecordingTelemetry();
        var desktop = new TestDesktop
        {
            ExternalPid = 42,
            ExternalHwnd = 5002,
            DisplayHandle = 101,
            FirstCaptureEntered = captureEntered,
            FirstCaptureGate = captureGate
        };
        using var session = CreateSession(terra, desktop, telemetry);

        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u_race");
        var metrics = new SpeechUtteranceMetrics(0.06, 0.03, 350, 15);
        session.OnVoiceSpeechStopped(metrics, "u_race", "打开计算器");
        await captureEntered.Task.WaitAsync(TimeSpan.FromSeconds(2)); // Deterministically blocked BEFORE HTTP dispatch!

        try
        {
            // Mismatched Final arrives while speculative request is GUARANTEED pre-dispatch!
            _ = await session.HandleVoiceFinalTranscriptAsync("打开记事本", metrics, "u_race");
        }
        finally
        {
            captureGate.TrySetResult();
        }

        var missEvent = telemetry.Events.FirstOrDefault(e => e.Type == "speculative.outcome" && e.Fields["hit"] is false);
        bool preDispatchZeroPenalty =
            session.SpeculativeMismatchStreakForTesting == 0 &&
            missEvent is not null &&
            missEvent.Fields["request_dispatched"] is false &&
            Volatile.Read(ref httpCalls) == 1; // Only the formal fallback request was dispatched!

        check(cancelledBeforeDispatch && dispatchedThenCancelled && preDispatchZeroPenalty,
            "v1.24 PR111: SpeculativeAttemptState prevents pre-dispatch HTTP leaks and suppresses mismatch strikes when request_dispatched == false");
    }

    private static async Task TestFragmentExpiryBeforeSpeculationAsync(Action<bool, string> check)
    {
        var start = DateTimeOffset.UtcNow;
        var now = start;
        var metrics = new SpeechUtteranceMetrics(0.06, 0.03, 350, 15);
        using var model = new TerraResponsesClient(FakeConnection, new StubHandler((_, _) => StaticSse("fresh", "done\n")));
        var telemetry = new RecordingTelemetry();
        using var session = CreateSession(model, new TestDesktop(), telemetry, () => now);
        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("first");
        session.OnVoiceSpeechStopped(itemId: "first");
        session.OnVoiceSpeechStarted("second");
        await session.HandleVoiceFinalTranscriptAsync("private earlier clause", metrics, "first");
        now = start.AddSeconds(10);
        session.OnVoicePartialTranscript("a continued clause", "second", metrics, identityVerified: true);
        now = start.AddSeconds(20);
        session.OnVoiceSpeechStarted("third");
        session.OnVoicePartialTranscript("unbound", "third", metrics, identityVerified: false);
        bool stillLive = session.HasDeferredPreemptedVoiceFragmentsForTesting && session.UnactedVoiceFragmentCount == 1;
        now = start.AddSeconds(26);
        session.OnVoiceSpeechStopped(metrics, "third", "Show calendar");
        var evictions = telemetry.Events.Where(e => e.Type == "voice.unacted_fragment_evicted").ToArray();
        check(stillLive && session.HasPendingSpeculativeTurnForTesting &&
              !session.HasDeferredPreemptedVoiceFragmentsForTesting && session.UnactedVoiceFragmentCount == 0 &&
              evictions.Length == 1 && Equals(evictions[0].Fields["reason"], "ttl_expired") &&
              Equals(evictions[0].Fields["oldest_age_ms"], 26000.0) &&
              !System.Text.Json.JsonSerializer.Serialize(evictions).Contains("private earlier clause"),
            "Only admitted partials extend speech; raw VAD and unbound text cannot block later speculation or leak expired text");
    }

    private static async Task TestFailClosedOnsetPrewarmInvalidationBeforeSkipAsync(Action<bool, string> check)
    {
        var handler = new StubHandler((_, _) => StaticSse("r_fresh", "say \"fresh\"\ndone\n"));
        using var terra = new TerraResponsesClient(FakeConnection, handler);
        var telemetry = new RecordingTelemetry();
        var desktop = new TestDesktop { ExternalPid = 100, ExternalHwnd = 0, DisplayHandle = 101 }; // HWND == 0 (unverifiable -> fail-closed!)
        using var session = CreateSession(terra, desktop, telemetry);

        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u_zero");
        await session.PreFetchVoiceFrameAsync();
        int capturesAfterPrefetch = desktop.CaptureCount;

        // Even when display_transition skips speculation, unverifiable HWND==0 onset frame MUST be invalidated BEFORE skip!
        desktop.IsInUnstableDisplayTransition = true;
        session.OnVoiceSpeechStopped(new SpeechUtteranceMetrics(0.06, 0.03, 300, 12), "u_zero", "打开设置");
        desktop.IsInUnstableDisplayTransition = false;

        _ = await session.HandleVoiceFinalTranscriptAsync("打开设置", itemId: "u_zero");
        bool invalidatedZeroHwnd = desktop.CaptureCount > capturesAfterPrefetch &&
                                   !telemetry.Events.Any(e => e.Type == "capture.prefetch_reused");

        // Also verify mid-capture focus drift during PreFetchVoiceFrameAsync discards the prefetched frame!
        var driftDesktop = new TestDesktop { ExternalPid = 100, ExternalHwnd = 7001, DisplayHandle = 101 };
        driftDesktop.OnCaptureStarted = () => driftDesktop.ExternalHwnd = 7002; // focus drifts mid-capture!
        using var driftSession = CreateSession(terra, driftDesktop, new RecordingTelemetry());
        driftSession.OnVoiceSessionStarted();
        driftSession.OnVoiceSpeechStarted("u_drift");
        await driftSession.PreFetchVoiceFrameAsync();
        int driftCapturesBeforeFinal = driftDesktop.CaptureCount;
        _ = await driftSession.HandleVoiceFinalTranscriptAsync("测试漂移", itemId: "u_drift");
        bool midCaptureDriftDiscarded = driftDesktop.CaptureCount > driftCapturesBeforeFinal;

        check(invalidatedZeroHwnd && midCaptureDriftDiscarded,
            "v1.24 PR111: fail-closed prewarm rejects HWND==0 before skip checks and discards frames whose focus drifted mid-capture");
    }

    private static async Task TestTwoPhasePromotionAbortRollbackAndPostConfirmNoRollbackAsync(Action<bool, string> check)
    {
        // Part A: Pre-completed speculative turn triggering watermark compaction -> AbortSpeculativePromotionAsync
        // atomically restores exact pre-promote ItemCount & PreviousResponseId!
        var handler = new StubHandler((_, _) => StaticSse("r_spec_done", "say \"spec\"\ndone\n", inputTokens: 100, outputTokens: 20));
        var telemetry = new RecordingTelemetry();
        using var terra = new TerraResponsesClient(
            FakeConnection,
            handler,
            new TerraClientOptions(ItemHighWatermark: 4, ItemTargetAfterPrune: 2),
            telemetry: telemetry);

        terra.Window.AppendUserTurn("u0");
        terra.Window.CommitAssistantTurn("a0", "resp_0");
        terra.Window.AppendUserTurn("u1");
        terra.Window.CommitAssistantTurn("a1", "resp_1");
        int countBefore = terra.Window.ItemCount;
        string? prevBefore = terra.Window.PreviousResponseId;

        Guid? specId = await terra.StartSpeculativeResponseAsync(new ModelTurnRequest("inst", "spec turn", []));
        await Task.Delay(50);
        var prom = await terra.PromoteSpeculativeResponseAsync(specId!.Value);
        bool promotedOk = prom.Promoted && prom.Snapshot is { IsCompleted: true };

        // Wrong ID MUST NOT abort!
        await terra.AbortSpeculativePromotionAsync(Guid.NewGuid(), prom.Snapshot!.ResponseGeneration);
        bool wrongIdDidNotRollback = terra.Window.PreviousResponseId == "r_spec_done";

        // Exact ID aborts & restores pre-promote window + PreviousResponseId + logs promoted:false usage!
        await terra.AbortSpeculativePromotionAsync(specId.Value, prom.Snapshot.ResponseGeneration);
        bool exactAbortRestored = terra.Window.ItemCount == countBefore &&
                                  terra.Window.PreviousResponseId == prevBefore &&
                                  telemetry.Events.Any(e => e.Type == "terra.usage" && e.Fields["speculative"] is true && e.Fields["promoted"] is false);

        // Part B: Once TryConfirmPromotedSpeculativeAdoption runs, late AbortSpeculativePromotionAsync MUST be a strict no-op!
        Guid? specId2 = await terra.StartSpeculativeResponseAsync(new ModelTurnRequest("inst", "spec turn 2", []));
        await Task.Delay(50);
        var prom2 = await terra.PromoteSpeculativeResponseAsync(specId2!.Value);
        bool confirmed2 = terra.TryConfirmPromotedSpeculativeAdoption(prom2.Snapshot!.ResponseGeneration!.Value);
        string? prevAfterConfirm = terra.Window.PreviousResponseId;
        int countAfterConfirm = terra.Window.ItemCount;

        await terra.AbortSpeculativePromotionAsync(specId2.Value, prom2.Snapshot.ResponseGeneration);
        bool postConfirmNoRollback = confirmed2 &&
                                     terra.Window.PreviousResponseId == prevAfterConfirm &&
                                     terra.Window.ItemCount == countAfterConfirm &&
                                     telemetry.Events.Any(e => e.Type == "terra.usage" && e.Fields["speculative"] is true && e.Fields["promoted"] is true);

        check(promotedOk && wrongIdDidNotRollback && exactAbortRestored && postConfirmNoRollback,
            "v1.24 PR111: two-phase promotion verifies exact ID on abort rollback, logs usage accurately, and never rolls back after confirmation");
    }

    private static async Task TestCancelInFlightTurnRestoresAwaitingRollbackAndBlocksCompactionAsync(Action<bool, string> check)
    {
        var handler = new StubHandler((_, _) => StaticSse("r_await", "say \"ok\"\ndone\n"));
        using var terra = new TerraResponsesClient(FakeConnection, handler);

        // Seed 6 images so CompactAfterCompletedTurnAsync would otherwise trigger!
        var fakeImg = new FrameAttachment(FakeJpeg, 640, 360, "cap");
        for (int i = 0; i < 6; i++)
        {
            terra.Window.AppendUserTurn($"turn {i}", [fakeImg]);
            terra.Window.CommitAssistantTurn($"ans {i}", $"resp_{i}");
        }
        int itemsBefore = terra.Window.ItemCount;
        int imagesBefore = terra.Window.ImageCount;
        string? prevBefore = terra.Window.PreviousResponseId;

        Guid? specId = await terra.StartSpeculativeResponseAsync(new ModelTurnRequest("inst", "spec await", []));
        await Task.Delay(50);
        var prom = await terra.PromoteSpeculativeResponseAsync(specId!.Value);

        // While awaiting adoption, CompactAfterCompletedTurnAsync MUST block (do NOT prune images)!
        await terra.CompactAfterCompletedTurnAsync();
        bool compactionBlocked = terra.Window.ImageCount == imagesBefore;

        // Generic CancelInFlightTurn MUST atomically restore the unconfirmed awaiting-adoption turn!
        terra.CancelInFlightTurn();
        bool restoredByGenericCancel = terra.Window.ItemCount == itemsBefore &&
                                       terra.Window.PreviousResponseId == prevBefore;

        check(prom.Promoted && compactionBlocked && restoredByGenericCancel,
            "v1.24 PR111: unconfirmed awaiting-adoption promotion blocks compaction and restores cleanly on generic CancelInFlightTurn");
    }

    private static async Task TestPostAwaitContextDriftAbortsPromotionAtomicallyAndFallsBackFreshAsync(Action<bool, string> check)
    {
        int httpCalls = 0;
        var handler = new StubHandler((_, _) =>
        {
            int n = Interlocked.Increment(ref httpCalls);
            return n == 1
                ? StaticSse("r_spec_drifted", "say \"stale window\"\ndone\n")
                : StaticSse("r_fresh_fb", "say \"fresh window\"\ndone\n");
        });

        using var terra = new TerraResponsesClient(FakeConnection, handler);
        var telemetry = new RecordingTelemetry();
        var desktop = new TestDesktop { ExternalPid = 100, ExternalHwnd = 8001, DisplayHandle = 101 };
        var hookModel = new PromoteMutatingWrapper(terra, () => desktop.ExternalHwnd = 8002); // drift window DURING PromoteSpeculativeResponseAsync!
        using var session = CreateSession(hookModel, desktop, telemetry);

        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u_post_drift");
        var metrics = new SpeechUtteranceMetrics(0.06, 0.03, 350, 15);
        session.OnVoiceSpeechStopped(metrics, "u_post_drift", "打开设置");
        await WaitUntilAsync(() => Volatile.Read(ref httpCalls) == 1);
        await Task.Delay(40);

        int capturesBeforeFinal = desktop.CaptureCount;
        var report = await session.HandleVoiceFinalTranscriptAsync("打开设置", metrics, "u_post_drift");

        var missEvent = telemetry.Events.FirstOrDefault(e => e.Type == "speculative.outcome" && e.Fields["hit"] is false);
        check(report is { Completed: true, FinalSay: "fresh window" } &&
              Volatile.Read(ref httpCalls) == 2 &&
              terra.Window.ItemCount == 2 &&
              terra.Window.PreviousResponseId == "r_fresh_fb" &&
              desktop.CaptureCount > capturesBeforeFinal &&
              hookModel.AbortCalled &&
              !hookModel.ConfirmCalled &&
              missEvent is not null &&
              string.Equals(missEvent.Fields["reason"]?.ToString(), "window_changed", StringComparison.Ordinal) &&
              missEvent.Fields["request_dispatched"] is true,
            "v1.24 PR111: post-await context drift during promotion atomically aborts & restores window, logs request_dispatched=true, and falls back fresh");
    }

    private static async Task TestRound1P0ConfigChangeLiveFailureAndReplayBlockRegressionsAsync(Action<bool, string> check)
    {
        // P0 #1: SyncPictureGeometryCheckingChange / SetReasoningEffort while awaiting adoption MUST restore pre-promote window BEFORE version bump!
        var handler1 = new StubHandler((_, _) => StaticSse("r_spec_cfg", "say \"cfg\"\ndone\n"));
        using var terra1 = new TerraResponsesClient(FakeConnection, handler1);
        terra1.Window.AppendUserTurn("u0");
        terra1.Window.CommitAssistantTurn("a0", "resp_base");
        int baseItems = terra1.Window.ItemCount;

        Guid? id1 = await terra1.StartSpeculativeResponseAsync(new ModelTurnRequest("inst", "spec cfg", []));
        await Task.Delay(40);
        var prom1 = await terra1.PromoteSpeculativeResponseAsync(id1!.Value);
        terra1.SetReasoningEffort("high"); // Previously bumped version BEFORE DetachUnpromotedSpeculativeLocked!
        bool cfgRestored = prom1.Promoted &&
                           terra1.Window.ItemCount == baseItems &&
                           !terra1.TryConfirmPromotedSpeculativeAdoption(prom1.Snapshot!.ResponseGeneration!.Value);

        // P1 #2: CancelPromotedSpeculativeResponseAsync while awaiting adoption MUST restore window AND unblock CompactAfterCompletedTurnAsync!
        var handler2 = new StubHandler((_, _) => StaticSse("r_spec_cancel", "say \"c\"\ndone\n"));
        using var terra2 = new TerraResponsesClient(FakeConnection, handler2);
        var fakeImg = new FrameAttachment(FakeJpeg, 640, 360, "cap");
        for (int i = 0; i < 6; i++)
        {
            terra2.Window.AppendUserTurn($"u{i}", [fakeImg]);
            terra2.Window.CommitAssistantTurn($"a{i}", $"resp_{i}");
        }
        int baseItems2 = terra2.Window.ItemCount;
        string? basePrev2 = terra2.Window.PreviousResponseId;

        Guid? id2 = await terra2.StartSpeculativeResponseAsync(new ModelTurnRequest("inst", "spec cancel", []));
        await Task.Delay(40);
        var prom2 = await terra2.PromoteSpeculativeResponseAsync(id2!.Value);
        await terra2.CancelPromotedSpeculativeResponseAsync(id2.Value);
        bool cancelAwaitingRestored = prom2.Promoted &&
                                      terra2.Window.ItemCount == baseItems2 &&
                                      terra2.Window.PreviousResponseId == basePrev2;

        // P1 #1: Concurrent CancelInFlightTurn right before adoption causes TryConfirmPromotedSpeculativeAdoption == false -> NEVER replays commands!
        var handler3 = new StubHandler((_, _) => StaticSse("r_spec_replay", "move 100,100\nsay \"should not replay\"\ndone\n"));
        using var terra3 = new TerraResponsesClient(FakeConnection, handler3);
        var desktop3 = new TestDesktop { ExternalPid = 100, ExternalHwnd = 9101, DisplayHandle = 101 };
        var interruptModel = new PromoteMutatingWrapper(terra3, () => terra3.CancelInFlightTurn());
        var tel3 = new RecordingTelemetry();
        using var session3 = CreateSession(interruptModel, desktop3, tel3);
        session3.OnVoiceSessionStarted();
        session3.OnVoiceSpeechStarted("u_int");
        var m = new SpeechUtteranceMetrics(0.06, 0.03, 350, 15);
        session3.OnVoiceSpeechStopped(m, "u_int", "打开设置");
        await Task.Delay(50);
        var rep3 = await session3.HandleVoiceFinalTranscriptAsync("打开设置", m, "u_int");
        bool replayBlocked = rep3 is { Interrupted: true, TurnId: 0 } &&
                             desktop3.ExecutedTools.Count == 0 &&
                             !tel3.Events.Any(e => e.Type == "speculative.outcome" && e.Fields["hit"] is true);

        check(cfgRestored && cancelAwaitingRestored && replayBlocked,
            "v1.24 Round-1 P0/P1: config change & CancelPromoted restore awaiting rollback cleanly, and concurrent interrupt blocks rolled-back command replay");
    }

    private static async Task TestRound1P1FocusBounceCommitErrorAndAuthoritativeEmptyPartialAsync(Action<bool, string> check)
    {
        // P1 #3: A->B->A focus bounce (frame captured Window B while live returned to Window A) is rejected centrally by TryConsumeFreshPrefetchedFrame!
        var handler = new StubHandler((_, _) => StaticSse("r_ok", "say \"ok\"\ndone\n"));
        using var terra = new TerraResponsesClient(FakeConnection, handler);
        var desktop = new TestDesktop { ExternalPid = 100, ExternalHwnd = 4001, DisplayHandle = 101, OverrideFrameHwnd = 4002 };
        using var session = CreateSession(terra, desktop, new RecordingTelemetry());
        session.OnVoiceSessionStarted();
        await session.PreFetchVoiceFrameAsync(); // Frame carries HWND 4002 != onset 4001 -> rejected!
        int capturesAfterPrefetch = desktop.CaptureCount;
        _ = await session.SubmitTurnAsync("check bounce", fromVoice: true);
        bool bounceRejected = desktop.CaptureCount > capturesAfterPrefetch;

        // P1 #3b: Post-speechStopped focus switch before Final is rejected at TryConsumeFreshPrefetchedFrame even with SpeculativePartialAsrEnabled=false!
        var desktop2 = new TestDesktop { ExternalPid = 100, ExternalHwnd = 4010, DisplayHandle = 101 };
        using var nonSpecSession = new AgentSession(
            terra, SkydiveWireProtocol.Default, desktop2, new NullOverlay(), new RecordingTelemetry(), new NullArchive(), new NullMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false, SpeculativePartialAsrEnabled = false });
        nonSpecSession.OnVoiceSessionStarted();
        await nonSpecSession.PreFetchVoiceFrameAsync();
        int capBeforeSwitch = desktop2.CaptureCount;
        desktop2.ExternalHwnd = 4011; // Switch window before Final!
        _ = await nonSpecSession.SubmitTurnAsync("after switch", fromVoice: true);
        bool nonSpecSwitchRejected = desktop2.CaptureCount > capBeforeSwitch;

        // P1 #6: Authoritative empty string "" at OnVoiceSpeechStopped MUST NOT fall back to stale _transcriptBuffer!
        int specHttpCalls = 0;
        var countingHandler = new StubHandler((_, _) =>
        {
            Interlocked.Increment(ref specHttpCalls);
            return StaticSse("r_never", "done\n");
        });
        using var terraCount = new TerraResponsesClient(FakeConnection, countingHandler);
        var desktop3 = new TestDesktop { ExternalPid = 100, ExternalHwnd = 4020, DisplayHandle = 101 };
        using var session3 = CreateSession(terraCount, desktop3, new RecordingTelemetry());
        session3.OnVoiceSessionStarted();
        session3.OnVoiceSpeechStarted("u_empty_auth");
        session3.OnVoicePartialTranscript("旧的草稿文本", "u_empty_auth");
        session3.OnVoiceSpeechStopped(new SpeechUtteranceMetrics(0.06, 0.03, 300, 12), "u_empty_auth", authoritativePartial: "");
        await Task.Delay(35);
        bool emptyAuthoritativeNoLaunch = Volatile.Read(ref specHttpCalls) == 0;

        // P1 #4/#5: PeekUtteranceIdForItem(null, allowFallbackToActive: false) stays null (never hijacks speaking Utterance B)!
        using var voice = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ServerVad, outboundSenderOverride: _ => { });
        await voice.ConnectDirectAsync();
        voice.HandleServerEventJson("""{"type":"session.updated"}""");
        voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started"}""");
        bool errorNullStaysNull = voice.PeekUtteranceIdForItem(null, allowFallbackToActive: false) is null;

        check(bounceRejected && nonSpecSwitchRejected && emptyAuthoritativeNoLaunch && errorNullStaysNull,
            "v1.24 Round-1 P1: A->B->A bounce & non-spec switch fail closed, authoritative empty partial skips speculation, and error peek never hijacks active utterance");
    }

    private static async Task TestRound2LiveFailedOutcomeMuteAbortAndRetractedPartialSnapshotAsync(Action<bool, string> check)
    {
        // Round-2 P1 #3: Live SSE response.failed while Phase.AwaitingAdoption MUST atomically abort & restore pre-promote window + PreviousResponseId!
        var liveChannel = Channel.CreateUnbounded<string>();
        var liveHandler = new StubHandler((_, ct) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new SimpleChannelSseStream(liveChannel.Reader, ct))
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") }
                }
            });
        using var terraLive = new TerraResponsesClient(FakeConnection, liveHandler);
        terraLive.Window.AppendUserTurn("u0");
        terraLive.Window.CommitAssistantTurn("a0", "resp_chain_keep");
        int baseItems = terraLive.Window.ItemCount;

        Guid? specId = await terraLive.StartSpeculativeResponseAsync(new ModelTurnRequest("inst", "live fail", []));
        liveChannel.Writer.TryWrite("""{"type":"response.created","response":{"id":"r_live_fail"}}""");
        await Task.Delay(35);
        var prom = await terraLive.PromoteSpeculativeResponseAsync(specId!.Value);

        // Emit non-rate-limit terminal response.failed while STILL AwaitingAdoption!
        liveChannel.Writer.TryWrite("""{"type":"response.failed","response":{"id":"r_live_fail","status":"failed","error":{"message":"server_error"}}}""");
        liveChannel.Writer.Complete();
        await Task.Delay(40);

        bool liveFailRestoredChain = prom.Promoted &&
                                     terraLive.Window.ItemCount == baseItems &&
                                     terraLive.Window.PreviousResponseId == "resp_chain_keep" &&
                                     !terraLive.TryConfirmPromotedSpeculativeAdoption(prom.Snapshot!.ResponseGeneration!.Value);

        // Round-2 P1 #2 (Claude P1 #1): Mute occurring right before SubmitTurnCoreAsync adoption MUST abort Terra AwaitingAdoption!
        var muteHandler = new StubHandler((_, _) => StaticSse("r_mute", "say \"never\"\ndone\n"));
        using var terraMute = new TerraResponsesClient(FakeConnection, muteHandler);
        terraMute.Window.AppendUserTurn("u0");
        terraMute.Window.CommitAssistantTurn("a0", "resp_before_mute");
        int itemsBeforeMute = terraMute.Window.ItemCount;

        var desktopMute = new TestDesktop { ExternalPid = 100, ExternalHwnd = 9501, DisplayHandle = 101 };
        AgentSession? muteSessionRef = null;
        var muteWrapper = new PromoteMutatingWrapper(terraMute, () => muteSessionRef!.OnVoiceMutedChanged(true));
        using var muteSession = CreateSession(muteWrapper, desktopMute, new RecordingTelemetry());
        muteSessionRef = muteSession;

        muteSession.OnVoiceSessionStarted();
        muteSession.OnVoiceSpeechStarted("u_mute");
        var metrics = new SpeechUtteranceMetrics(0.06, 0.03, 350, 15);
        muteSession.OnVoiceSpeechStopped(metrics, "u_mute", "打开计算器");
        await Task.Delay(45);
        var muteReport = await muteSession.HandleVoiceFinalTranscriptAsync("打开计算器", metrics, "u_mute");
        bool muteAbortedCleanly = muteReport is null &&
                                  terraMute.Window.ItemCount == itemsBeforeMute &&
                                  terraMute.Window.PreviousResponseId == "resp_before_mute";

        // Round-2 P2 #1: Retracting intermediate text to whitespace after a stable partial MUST yield authoritative "" (NOT resurrect old stable text)!
        double now = 10.0;
        using var voice = new PersistentVoiceClient(
            HybridVadConfiguration.Default,
            AzureTurnDetectionMode.ServerVad,
            nowProvider: () => now,
            outboundSenderOverride: _ => { });
        await voice.ConnectDirectAsync();
        voice.HandleServerEventJson("""{"type":"session.updated"}""");
        voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started"}""");
        voice.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_ret","intermediate":"打开设置"}""");
        now += 0.250; // allow stability
        voice.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_ret","intermediate":"   "}""");
        voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped","item_id":"item_ret"}""");
        var (_, stoppedPartial) = voice.GetLastSpeechStoppedContext();
        bool retractedSnapshotEmpty = stoppedPartial == string.Empty;

        check(liveFailRestoredChain && muteAbortedCleanly && retractedSnapshotEmpty,
            "v1.24 Round-2 P1/P2: live SSE response.failed restores awaiting rollback+chain, mute aborts unconfirmed promotion, and retracted partial stays authoritative empty");
    }

    private sealed class SimpleChannelSseStream(ChannelReader<string> reader, CancellationToken ct) : Stream
    {
        private byte[] _buf = [];
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask().GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken);
            if (_pos < _buf.Length)
            {
                int n = Math.Min(buffer.Length, _buf.Length - _pos);
                _buf.AsMemory(_pos, n).CopyTo(buffer);
                _pos += n;
                return n;
            }
            if (!await reader.WaitToReadAsync(linked.Token).ConfigureAwait(false))
                return 0;
            if (!reader.TryRead(out string? ev))
                return 0;
            _buf = Encoding.UTF8.GetBytes($"data: {ev}\n\n");
            _pos = 0;
            int take = Math.Min(buffer.Length, _buf.Length);
            _buf.AsMemory(0, take).CopyTo(buffer);
            _pos = take;
            return take;
        }
    }

    // MARK: - Helpers

    private static async Task TestPushToTalkBrakeDuringPromotionAsync(Action<bool, string> check)
    {
        int requests = 0;
        using var terra = new TerraResponsesClient(FakeConnection, new StubHandler((_, _) =>
            Interlocked.Increment(ref requests) == 1 ? StaticSse("ptt_1", "press return\n") : StaticSse("ptt_2", "done\n")));
        var desktop = new TestDesktop();
        AgentSession? owner = null;
        var model = new PromoteMutatingWrapper(terra, () => owner!.OnVoiceSpeechStarted("stop"));
        using var session = CreateSession(model, desktop, new RecordingTelemetry(), pushToTalk: true, voiceHoldEnabled: true);
        owner = session;
        var near = new SpeechUtteranceMetrics(0.06, 0.03, 350, 15);
        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("request", true);
        session.OnVoicePartialTranscript("发送这封邮件", "request", near, identityVerified: true);
        session.OnVoiceSpeechStopped(near, "request", "发送这封邮件");
        await WaitUntilAsync(() => Volatile.Read(ref requests) == 1);
        var work = session.HandleVoiceFinalTranscriptAsync("发送这封邮件", near, "request");
        await WaitUntilAsync(() => session.ActiveExecutionPermitForTesting?.IsHeld == true || work.IsCompleted);
        bool blocked = model.ConfirmCalled && session.ActiveVoiceHoldCount == 1;
        await session.HandleVoiceFinalTranscriptAsync("别发", near, "stop");
        var result = await work.WaitAsync(TimeSpan.FromSeconds(3));
        check(blocked && result is { Interrupted: true } && desktop.ExecutedTools.Count == 0,
            $"A PTT brake starting during promotion stops only its adopted turn before Return (held={blocked}, actions={desktop.ExecutedTools.Count})");

        using var secondTerra = new TerraResponsesClient(FakeConnection, new StubHandler((_, _) => StaticSse("ptt_done", "done\n")));
        AgentSession? secondOwner = null;
        var natural = new PromoteMutatingWrapper(secondTerra, () => secondOwner!.OnVoiceSpeechStarted("next", true));
        using var next = CreateSession(natural, new TestDesktop(), new RecordingTelemetry(), pushToTalk: true);
        secondOwner = next;
        next.OnVoiceSessionStarted();
        next.OnVoiceSpeechStarted("question", true);
        next.OnVoicePartialTranscript("打开日历", "question", near, identityVerified: true);
        next.OnVoiceSpeechStopped(near, "question", "打开日历");
        await WaitUntilAsync(() => next.HasPendingSpeculativeTurnForTesting);
        var done = await next.HandleVoiceFinalTranscriptAsync("打开日历", near, "question");
        var followUp = await next.HandleVoiceFinalTranscriptAsync("查看明天的日程", near, "next");
        check(natural.ConfirmCalled && done is { Completed: true } && followUp is { Completed: true } &&
              next.ActiveVoiceHoldCount == 0, "Held speech beginning during promotion survives natural completion of that exact turn");
    }

    private static AgentSession CreateSession(
        IAgentModelClient model,
        IDesktopEnvironment desktop,
        ITelemetrySink telemetry,
        Func<DateTimeOffset>? clock = null,
        bool pushToTalk = false,
        bool voiceHoldEnabled = false) =>
        new(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            new NullOverlay(),
            telemetry,
            new NullArchive(),
            new NullMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                PushToTalkEnabled = pushToTalk,
                VoiceHoldEnabled = voiceHoldEnabled,
                SpeculativePartialAsrEnabled = true,
                VadMinUtterancePeakRms = 0.015
            }, clock: clock);

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }

    private static HttpResponseMessage StaticSse(string id, string wireText, int inputTokens = 50, int outputTokens = 10)
    {
        string delta = System.Text.Json.JsonSerializer.Serialize(new { type = "response.output_text.delta", delta = wireText });
        string sse =
            $"data: {{\"type\":\"response.created\",\"response\":{{\"id\":\"{id}\"}}}}\n\n" +
            $"data: {delta}\n\n" +
            $"data: {{\"type\":\"response.completed\",\"response\":{{\"id\":\"{id}\",\"status\":\"completed\",\"usage\":{{\"input_tokens\":{inputTokens},\"output_tokens\":{outputTokens}}}}}}}\n\n" +
            "data: [DONE]\n\n";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request, cancellationToken));
    }

    private sealed class PromoteMutatingWrapper(TerraResponsesClient inner, Action onPromote) : IAgentModelClient
    {
        public bool AbortCalled { get; private set; }
        public bool ConfirmCalled { get; private set; }
        public bool SupportsSpeculativeResponses => inner.SupportsSpeculativeResponses;
        public string? SpeculativeSkipReason => inner.SpeculativeSkipReason;
        public ulong? ReserveResponseGeneration() => inner.ReserveResponseGeneration();
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onDelta, CancellationToken ct) =>
            inner.StreamTurnAsync(request, onDelta, ct);
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onDelta, ulong? responseGeneration, CancellationToken ct) =>
            inner.StreamTurnAsync(request, onDelta, responseGeneration, ct);
        public Task<Guid?> StartSpeculativeResponseAsync(ModelTurnRequest request, CancellationToken ct = default) =>
            inner.StartSpeculativeResponseAsync(request, ct);
        public Task<Guid?> StartSpeculativeResponseAsync(ModelTurnRequest request, string? utteranceId, SpeculativeAttemptState? attempt, CancellationToken ct = default) =>
            inner.StartSpeculativeResponseAsync(request, utteranceId, attempt, ct);
        public async Task<SpeculativePromotionResult> PromoteSpeculativeResponseAsync(Guid id, CancellationToken ct = default)
        {
            var res = await inner.PromoteSpeculativeResponseAsync(id, ct).ConfigureAwait(false);
            onPromote();
            return res;
        }
        public bool TryConfirmPromotedSpeculativeAdoption(ulong responseGeneration)
        {
            ConfirmCalled = true;
            return inner.TryConfirmPromotedSpeculativeAdoption(responseGeneration);
        }
        public Task AbortSpeculativePromotionAsync(Guid id, ulong? responseGeneration = null)
        {
            AbortCalled = true;
            return inner.AbortSpeculativePromotionAsync(id, responseGeneration);
        }
        public Task DiscardSpeculativeResponseAsync(Guid id) => inner.DiscardSpeculativeResponseAsync(id);
        public Task CancelPromotedSpeculativeResponseAsync(Guid id) => inner.CancelPromotedSpeculativeResponseAsync(id);
        public Task<ModelTurnOutcome> AwaitPromotedSpeculativeResponseAsync(Guid id, Action<string> onDelta, ulong? responseGeneration, CancellationToken ct = default) =>
            inner.AwaitPromotedSpeculativeResponseAsync(id, onDelta, responseGeneration, ct);
        public void CancelInFlightTurn() => inner.CancelInFlightTurn();
        public void ResetConversation() => inner.ResetConversation();
        public void ResetConversation(bool rotateCacheKey) => inner.ResetConversation(rotateCacheKey);
        public int? SyncPictureGeometry(int w, int h, double ppp, CursorSpeedPreset speed) => inner.SyncPictureGeometry(w, h, ppp, speed);
        public bool MatchesSyncedPictureGeometry(int w, int h, double ppp, CursorSpeedPreset speed) => inner.MatchesSyncedPictureGeometry(w, h, ppp, speed);
    }

    private sealed class RecordingTelemetry : ITelemetrySink
    {
        public sealed record Entry(string Type, int TurnId, Dictionary<string, object?> Fields);
        public ConcurrentQueue<Entry> Events { get; } = new();
        public string? TelemetryDirectory => null;
        public void RecordEvent(string eventType, int turnId, IReadOnlyDictionary<string, object?>? fields = null) =>
            Events.Enqueue(new Entry(eventType, turnId, fields is null ? [] : new Dictionary<string, object?>(fields)));
        public string? SaveFrame(int turnId, int step, string tag, byte[] jpegBytes) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class TestDesktop : IDesktopEnvironment
    {
        public int ExternalPid { get; set; } = 100;
        public nint ExternalHwnd { get; set; } = 2001;
        public nint? OverrideFrameHwnd { get; set; }
        public nint DisplayHandle { get; set; } = 101;
        public bool IsInUnstableDisplayTransition { get; set; }
        public TaskCompletionSource? FirstCaptureEntered { get; set; }
        public TaskCompletionSource? FirstCaptureGate { get; set; }
        public Action? OnCaptureStarted { get; set; }
        public int CaptureCount { get; private set; }
        public List<string> ExecutedTools { get; } = [];
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "MainWindow";
        public int ActiveExternalProcessId => ExternalPid;
        public nint ActiveExternalWindowHandle => ExternalHwnd;
        public nint ActiveDisplayHandle => DisplayHandle;
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public async Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct)
        {
            CaptureCount++;
            OnCaptureStarted?.Invoke();
            if (CaptureCount == 1)
            {
                FirstCaptureEntered?.TrySetResult();
                if (FirstCaptureGate is { } gate)
                    await gate.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            return new CapturedFrame(CaptureCount, DateTimeOffset.UtcNow, FakeJpeg, 1280, 720, new PixelRect(0, 0, 1920, 1080), DisplayHandle, OverrideFrameHwnd ?? ExternalHwnd, "TestApp", "MainWindow");
        }
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            ExecutedTools.Add(command.ToolName);
            return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", mutatesDesktop: true));
        }
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class NullOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class NullArchive : IScreenArchive
    {
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => 1;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class NullMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => "ok";
    }
}
