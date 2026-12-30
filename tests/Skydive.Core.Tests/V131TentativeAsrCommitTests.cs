using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;

namespace Skydive.Core.Tests;

/// <summary>
/// Comprehensive verification &amp; 10x50 (500-trial) paired latency/jitter gate for v1.31.0 (macOS PR #125):
/// - SKYDIVE_SMART_TURN_TENTATIVE_COMMIT_MS env parsing &amp; strict open-interval window (probe &lt; tentative &lt; max)
/// - HybridVoiceActivityDetector 800ms tentative commit, bounded continuation guard pre-roll, Branch A promotion
///   (Smart-Turn flip, max_silence, ForceEndTurn without duplicate commit), and Branch B voiced resumption
/// - JoinContinuationSegments (CJK/Kana/punctuation vs Latin spaces) &amp; MergeUtteranceMetrics
/// - All PR #125 P1 / R2 / R3 concurrency &amp; ownership invariants (PromotingAfterNoiseClear, generation+token send-failure
///   rollback, unacknowledged muted commit ACK &amp; Final quarantine + CommitSequence preservation of older promoted A,
///   out-of-order multi-hop Finals, fail-closed timeout/error, ClearAudioBuffer active-only scope)
/// - StreamingPartialTranscriptBuffer cross-segment itemId reset
/// - Real live RunAsync + IVoiceSocketAdapter Smart-Turn tentative commit + continuation merge
/// - End-to-end AgentSession with SpeculativePartialAsr = true (zero premature dispatch, pre-arrived Final skips speculation)
/// - Deterministic 10x50 (500-trial) paired latency/jitter gate (tentativeMs=800 vs real tentativeMs=0 control).
/// </summary>
internal static class V131TentativeAsrCommitTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestEnvConfigAndVadStateMachine(check);
        TestJoinContinuationSegmentsAndMergeMetrics(check);
        TestStreamingPartialBufferItemIdSwitch(check);
        await TestLiveDecisionIdentityAsync(check);
        await TestBranchAPreArrivedFinalPromotionAndTelemetryAsync(check);
        await TestBranchBMultiHopContinuationAndOutOfOrderFinalsAsync(check);
        await TestP1_1ContinuationNoiseClearPromotesWithoutDroppingSegment1Async(check);
        await TestP1_2LateSendFailureScopedByGenerationAndTokenAsync(check);
        await TestP1_3AndR2_5CommitSequenceProtectsOlderPromotedAAndBlocksMutedBAsync(check);
        await TestP1_5ClearAudioBufferPreservesPromotedChainsAndCancelsActiveCaptureAsync(check);
        await TestFailClosedTimeoutAndServerErrorOnTentativeAndContinuationAsync(check);
        await TestLiveRunAsyncWebSocketWithSmartTurnPredictorAsync(check);
        await TestInterruptedCaptureAsync(check);
        await TestTimeoutDuringCaptureAsync(check, capped: false);
        await TestTimeoutDuringCaptureAsync(check, capped: true);
        await TestEndToEndAgentSessionWithSpeculativePartialAsrAsync(check);
        await TestPaired10x50LatencyJitterGateAsync(check);
        await TestRound1ConcurrencyAndOwnershipRegressionsAsync(check);
    }

    private static byte[] MakePcm(int durationMs, double amplitudeNorm)
    {
        int samples = 24 * durationMs;
        byte[] bytes = new byte[samples * 2];
        double amp = Math.Clamp(amplitudeNorm, 0.0, 0.95) * 32767.0;
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(amp * Math.Sin(2.0 * Math.PI * 440.0 * i / 24000.0));
            bytes[i * 2] = (byte)(s & 0xFF);
            bytes[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return bytes;
    }

    private static void TestEnvConfigAndVadStateMachine(Action<bool, string> check)
    {
        // 1. Env parsing
        bool envOk =
            SkydiveEnvConfig.DefaultSmartTurnTentativeCommitMs == 800 &&
            SkydiveEnvConfig.ResolveSmartTurnTentativeCommitMs(_ => null) == 800 &&
            SkydiveEnvConfig.ResolveSmartTurnTentativeCommitMs(_ => "0") == 0 &&
            SkydiveEnvConfig.ResolveSmartTurnTentativeCommitMs(_ => "off") == 0 &&
            SkydiveEnvConfig.ResolveSmartTurnTentativeCommitMs(_ => "false") == 0 &&
            SkydiveEnvConfig.ResolveSmartTurnTentativeCommitMs(_ => "none") == 0 &&
            SkydiveEnvConfig.ResolveSmartTurnTentativeCommitMs(_ => "disabled") == 0 &&
            SkydiveEnvConfig.ResolveSmartTurnTentativeCommitMs(_ => "900") == 900 &&
            SkydiveEnvConfig.ResolveSmartTurnTentativeCommitMs(_ => "-50") == 800 &&
            SkydiveEnvConfig.ResolveSmartTurnTentativeCommitMs(_ => "bad") == 800;

        // Explicit 0 in baseConfig must NOT be overwritten by env; strict open interval probe < tentative < max
        var disabledCfg = HybridVadConfiguration.ResolveWithEnvironment(
            new HybridVadConfiguration { SmartTurnTentativeCommitMs = 0 },
            _ => "900");
        var edgeLowCfg = new HybridVadConfiguration { SmartTurnProbeSilenceMs = 480, SmartTurnTentativeCommitMs = 480, SmartTurnMaxSilenceMs = 1200 };
        var edgeHighCfg = new HybridVadConfiguration { SmartTurnProbeSilenceMs = 480, SmartTurnTentativeCommitMs = 1200, SmartTurnMaxSilenceMs = 1200 };
        var validCfg = new HybridVadConfiguration { SmartTurnProbeSilenceMs = 480, SmartTurnTentativeCommitMs = 800, SmartTurnMaxSilenceMs = 1200 };

        check(envOk &&
              disabledCfg.SmartTurnTentativeCommitMs == 0 && !disabledCfg.HasTentativeCommit &&
              !edgeLowCfg.HasTentativeCommit && !edgeHighCfg.HasTentativeCommit && validCfg.HasTentativeCommit,
            "v1.31 PR#125: SKYDIVE_SMART_TURN_TENTATIVE_COMMIT_MS env parsing & strict open interval (probe < tentative < max)");

        // 2. HybridVAD Branch A (800ms tentative -> guard silence held in pre-roll -> 1200ms promote with ZERO duplicate chunks/commit)
        var holdPred = new ConstantPredictor(0.15f);
        var vadA = new HybridVoiceActivityDetector(
            new HybridVadConfiguration
            {
                SpeechStartThreshold = 0.015,
                SpeechStopThreshold = 0.008,
                MinOnsetFrames = 1,
                MinSpeechMs = 120,
                MinUtterancePeakRms = 0.015,
                EarlySmartTurnMinSilenceMs = 380,
                SmartTurnProbeSilenceMs = 480,
                SmartTurnTentativeCommitMs = 800,
                SmartTurnMaxSilenceMs = 1200,
                PreRollChunks = 3
            },
            predictor: holdPred);
        byte[] speech40 = MakePcm(40, 0.12);
        byte[] silence40 = new byte[speech40.Length];

        for (int i = 0; i < 6; i++) _ = vadA.Process(speech40); // 240ms speech
        int tentativeTriggers = 0;
        int guardChunksSent = 0;
        HybridVadDecision? promoDecision = null;
        for (int i = 0; i < 30; i++) // 30 * 40ms = 1200ms silence
        {
            var d = vadA.Process(silence40);
            if (d.ShouldTentativeCommit)
                tentativeTriggers++;
            else if (vadA.IsTentativeCommitActive)
                guardChunksSent += d.ChunksToSend.Count;
            if (d.DidPromoteTentativeCommit)
            {
                promoDecision = d;
                break;
            }
        }
        check(tentativeTriggers == 1 && guardChunksSent == 0 &&
              promoDecision is { DidEndSpeech: true, ShouldCommit: true, DidPromoteTentativeCommit: true } &&
              promoDecision.ChunksToSend.Count == 0 && !vadA.IsTentativeCommitActive,
            "v1.31 PR#125: HybridVAD triggers tentative commit at 800ms, buffers guard silence locally, and promotes at 1200ms without re-sending");

        // 3. HybridVAD Branch B (800ms tentative -> voiced resumption at 960ms flushes bounded guard pre-roll & resets segment RMS)
        var vadB = new HybridVoiceActivityDetector(
            new HybridVadConfiguration
            {
                SpeechStartThreshold = 0.015,
                SpeechStopThreshold = 0.008,
                MinOnsetFrames = 1,
                MinSpeechMs = 120,
                MinUtterancePeakRms = 0.015,
                EarlySmartTurnMinSilenceMs = 380,
                SmartTurnProbeSilenceMs = 480,
                SmartTurnTentativeCommitMs = 800,
                SmartTurnMaxSilenceMs = 1200,
                PreRollChunks = 3
            },
            predictor: holdPred);
        for (int i = 0; i < 6; i++) _ = vadB.Process(speech40); // 240ms speech
        for (int i = 0; i < 24; i++) _ = vadB.Process(silence40); // 960ms silence -> tentative active at 800ms, 4 guard frames buffered (clamped to 3!)
        bool wasTentativeBeforeResume = vadB.IsTentativeCommitActive;
        var resumeDecision = vadB.Process(MakePcm(40, 0.05));
        check(wasTentativeBeforeResume &&
              !vadB.IsTentativeCommitActive &&
              resumeDecision.DidContinueAfterTentativeCommit &&
              resumeDecision.TentativeResumePauseMs is >= 959.0 and <= 961.0 &&
              resumeDecision.ChunksToSend.Count == 4 && // 3 pre-roll + 1 live speech frame
              vadB.CurrentUtteranceMetrics?.SpeechDurationMs is >= 39.0 and <= 41.0,
            "v1.31 PR#125: HybridVAD Branch B resumption flushes bounded guard pre-roll and resets segment speech duration & RMS");

        var forcedNoise = vadB.ForceEndTurn();
        check(forcedNoise.ShouldClearBuffer && forcedNoise.PreservedTentativeEndpointLatencyMs is >= 999 and <= 1001,
            "Forced noise discard measures from the original speech end through 960 ms of silence and a 40 ms burst");

        // 4. ForceEndTurn while tentative active promotes cleanly without short-speech discard
        var vadF = new HybridVoiceActivityDetector(
            new HybridVadConfiguration
            {
                SpeechStartThreshold = 0.015,
                SpeechStopThreshold = 0.008,
                MinOnsetFrames = 1,
                MinSpeechMs = 120,
                SmartTurnProbeSilenceMs = 480,
                SmartTurnTentativeCommitMs = 800,
                SmartTurnMaxSilenceMs = 1200
            },
            predictor: holdPred);
        for (int i = 0; i < 5; i++) _ = vadF.Process(speech40);
        for (int i = 0; i < 21; i++) _ = vadF.Process(silence40);
        var forced = vadF.ForceEndTurn();
        check(forced is { DidEndSpeech: true, ShouldCommit: true, DidPromoteTentativeCommit: true, ShouldClearBuffer: false },
            "v1.31 PR#125: HybridVAD ForceEndTurn promotes active tentative commit without duplicate commit");
    }

    private static void TestJoinContinuationSegmentsAndMergeMetrics(Action<bool, string> check)
    {
        bool joinOk =
            PersistentVoiceClient.JoinContinuationSegments(["打开", "计算器"]) == "打开计算器" &&
            PersistentVoiceClient.JoinContinuationSegments(["open", "calculator"]) == "open calculator" &&
            PersistentVoiceClient.JoinContinuationSegments(["打开", "Chrome", "浏览器"]) == "打开Chrome浏览器" &&
            PersistentVoiceClient.JoinContinuationSegments(["hello", ",", "world", "!"]) == "hello, world!" &&
            PersistentVoiceClient.JoinContinuationSegments(["  ", "first", "", "second  "]) == "first second" &&
            PersistentVoiceClient.JoinContinuationSegments([]) == "";

        var merged = PersistentVoiceClient.MergeUtteranceMetrics([
            new SpeechUtteranceMetrics(0.08, 0.04, 400, 10),
            new SpeechUtteranceMetrics(0.12, 0.06, 600, 30)
        ]);
        bool metricsOk = merged is not null &&
                         Math.Abs(merged.PeakRms - 0.12) < 1e-6 &&
                         Math.Abs(merged.SpeechDurationMs - 1000.0) < 1e-6 &&
                         merged.FrameCount == 40 &&
                         Math.Abs(merged.MeanRms - 0.055) < 1e-6;

        check(joinOk && metricsOk,
            "v1.31 PR#125: JoinContinuationSegments (CJK/Latin/punctuation) & MergeUtteranceMetrics combine accurately");
    }

    private static void TestStreamingPartialBufferItemIdSwitch(Action<bool, string> check)
    {
        var tracker = new VoicePartialTranscriptTracker();
        tracker.OnSpeechStarted();
        string p1 = tracker.OnDelta("打开", "item_seg1");
        string p2 = tracker.OnDelta("计算器", "item_seg2"); // segment switch resets buffer!
        check(p1 == "打开" && p2 == "计算器",
            "v1.31 PR#125: StreamingPartialTranscriptTracker resets segment buffer on non-empty itemId switch");
    }

    private static async Task TestBranchAPreArrivedFinalPromotionAndTelemetryAsync(Action<bool, string> check)
    {
        double now = 10.0;
        var sentTypes = new List<string>();
        var eventOrder = new List<string>();
        var telemetry = new CapturingSink();
        string? stoppedPartialObserved = null;
        string? finalTranscript = null;

        using var client = CreateDirectClient(
            predictor: new ConstantPredictor(0.10f),
            sentTypes,
            telemetry,
            () => now);
        client.SpeechStoppedWithContext += (_, partial, _, _, _) =>
        {
            stoppedPartialObserved = partial;
            eventOrder.Add("speech_stopped");
        };
        client.CompletedTranscriptReceived += (_, text, _) =>
        {
            finalTranscript = text;
            eventOrder.Add("completed");
        };

        byte[] speech40 = MakePcm(40, 0.12);
        byte[] silence40 = new byte[speech40.Length];

        // 240ms speech
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        // 800ms silence -> triggers tentative commit!
        for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }

        int commitsAt800 = sentTypes.Count(static t => t == "input_audio_buffer.commit");
        bool noSpeechStoppedYet = eventOrder.Count == 0 && client.IsVadTentativeCommitActiveForTesting;

        // Cloud ASR finishes at 960ms (BEFORE 1200ms promotion!) -> must be buffered inside chain, NOT emitted prematurely!
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_tent1"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_tent1","transcript":"帮我打开记事本"}""");
        bool bufferedBeforePromotion = eventOrder.Count == 0 && finalTranscript is null;

        // Remaining 400ms silence -> promotes at 1200ms without sending a duplicate commit;
        // emits SpeechStoppedWithContext(partial="") STRICTLY BEFORE Completed("帮我打开记事本")!
        for (int i = 0; i < 10; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }

        int commitsAt1200 = sentTypes.Count(static t => t == "input_audio_buffer.commit");
        bool hasTelemetry =
            telemetry.Count("smart_turn.tentative_commit") == 1 &&
            telemetry.Count("smart_turn.tentative_promoted") == 1;

        check(commitsAt800 == 1 &&
              commitsAt1200 == 1 &&
              noSpeechStoppedYet &&
              bufferedBeforePromotion &&
              stoppedPartialObserved == string.Empty &&
              finalTranscript == "帮我打开记事本" &&
              eventOrder.SequenceEqual(["speech_stopped", "completed"]) &&
              !client.HasActiveContinuationStateForTesting &&
              hasTelemetry,
            "v1.31 PR#125 Branch A: Pre-arrived tentative Final buffers until promotion, skips duplicate commit, emits SpeechStopped('') strictly before Completed");
    }

    private static async Task TestLiveDecisionIdentityAsync(Action<bool, string> check)
    {
        double now = 0;
        using var hybrid = CreateDirectClient(new ConstantPredictor(0.1f), [], new CapturingSink(), () => now);
        string? started = null;
        string? bound = null;
        hybrid.SpeechStarted += uid => started = uid;
        hybrid.DeltaWithMetricsReceived += (_, item, _) => hybrid.TryResolveBoundUtteranceId(item, out bound);
        for (int i = 0; i < 6; ++i)
        {
            await hybrid.AppendAudioPcm16Async(MakePcm(40, 0.12));
            now += 0.04;
        }
        hybrid.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"item-h","delta":"read"}""");
        bool recognized = started is not null && bound == started && !hybrid.TryResolveBoundUtteranceId(null, out _);
        hybrid.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"different","delta":"other"}""");
        check(recognized && bound is null, "A hybrid partial binds to the live onset before speech stop, not an anonymous or switched item");

        using var server = new PersistentVoiceClient(vadConfiguration: new HybridVadConfiguration(),
            turnDetectionMode: AzureTurnDetectionMode.ServerVad, outboundSenderOverride: _ => { });
        await server.ConnectDirectAsync();
        server.HandleServerEventJson("""{"type":"session.updated"}""");
        server.SpeechStarted += uid => started = uid;
        server.IntermediateHypothesisWithMetricsReceived += (_, item, _) => server.TryResolveBoundUtteranceId(item, out bound);
        server.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started","item_id":"server-a"}""");
        server.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"server-a","intermediate":"find"}""");
        bool first = bound == started && bound is not null;
        server.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped","item_id":"server-a"}""");
        server.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started","item_id":"server-b"}""");
        server.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"server-b","intermediate":"new"}""");
        check(first && !server.TryResolveBoundUtteranceId("server-b", out _) && !server.TryResolveBoundUtteranceId("server-a", out _),
            "Server VAD binds its explicit onset but never treats an unverified item during an earlier pending commit as live");
    }

    private static async Task TestBranchBMultiHopContinuationAndOutOfOrderFinalsAsync(Action<bool, string> check)
    {
        double now = 50.0;
        var sentTypes = new List<string>();
        var telemetry = new CapturingSink();
        var finals = new List<string>();
        var stopCount = 0;

        using var client = CreateDirectClient(
            predictor: new ConstantPredictor(0.10f),
            sentTypes,
            telemetry,
            () => now);
        client.SpeechStoppedWithContext += (_, _, _, _, _) => stopCount++;
        SpeechUtteranceMetrics? mergedMetrics = null;
        client.CompletedTranscriptReceived += (_, text, metrics) => { finals.Add(text); mergedMetrics = metrics; };

        byte[] speech40 = MakePcm(40, 0.12);
        byte[] silence40 = new byte[speech40.Length];

        // Segment 1 (240ms speech + 800ms silence -> tentative commit #1)
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_seg1"}""");

        // User pauses 120ms more (total 920ms < 1200ms), then resumes speaking Segment 2!
        for (int i = 0; i < 3; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        // Segment 2 finishes via 1200ms silence (tentative commit #2 at 800ms + promote at 1200ms)
        for (int i = 0; i < 30; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_seg2"}""");

        // Out-of-order completion: seg2 arrives BEFORE seg1! Must hold until seg1 arrives and merge in chronological order!
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_seg2","transcript":"calcu\ufffdlator"}""");
        bool waitedForSeg1 = finals.Count == 0 && stopCount == 1;
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_seg1","transcript":"open"}""");

        check(waitedForSeg1 &&
              sentTypes.Count(static t => t == "input_audio_buffer.commit") == 2 &&
              telemetry.Count("smart_turn.tentative_continued") == 1 &&
              finals.Count == 1 &&
              finals[0] == "open calculator" &&
              !client.HasActiveContinuationStateForTesting,
            "v1.31 PR#125 Branch B: Multi-hop continuation with out-of-order Finals merges chronologically into single terminal Completed");
        check(mergedMetrics?.TranscriptRepaired == true,
            "A repaired ASR segment retains its untrusted-approval flag even when an earlier clean Final arrives last");
    }

    private static async Task TestP1_1ContinuationNoiseClearPromotesWithoutDroppingSegment1Async(Action<bool, string> check)
    {
        double now = 100.0;
        var sentTypes = new List<string>();
        var order = new List<string>();
        var discards = new List<SpeechDiscardReason>();
        string? finalText = null;
        PersistentVoiceClient? clientRef = null;
        bool injectedMidClear = false;

        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration
            {
                SpeechStartThreshold = 0.015,
                SpeechStopThreshold = 0.008,
                MinOnsetFrames = 1,
                MinSpeechMs = 160,
                MinUtterancePeakRms = 0.015,
                SilenceDurationMs = 120,
                EarlySmartTurnMinSilenceMs = 380,
                SmartTurnProbeSilenceMs = 480,
                SmartTurnTentativeCommitMs = 800,
                SmartTurnMaxSilenceMs = 1200
            },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            turnPredictor: new ConstantPredictor(0.10f),
            outboundSenderOverride: json =>
            {
                using var doc = JsonDocument.Parse(json);
                string t = doc.RootElement.GetProperty("type").GetString() ?? "";
                sentTypes.Add(t);
                // Simulate segment-1 Final arriving RIGHT DURING `input_audio_buffer.clear` of the noise burst!
                if (t == "input_audio_buffer.clear" && !injectedMidClear)
                {
                    injectedMidClear = true;
                    clientRef!.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_nc1","transcript":"打开天气"}""");
                }
            },
            nowProvider: () => now);
        clientRef = client;
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        client.SpeechDiscarded += (_, r) => discards.Add(r);
        double? latency = null;
        client.SpeechStoppedWithContext += (_, _, elapsed, _, _) => { latency = elapsed; order.Add("speech_stopped"); };
        client.CompletedTranscriptReceived += (_, text, _) => { finalText = text; order.Add("completed"); };

        byte[] speech40 = MakePcm(40, 0.12);
        byte[] silence40 = new byte[speech40.Length];

        // Segment 1 valid speech (240ms) + 800ms silence -> tentative commit
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_nc1"}""");

        // Short 40ms noise burst (< 160ms minSpeechMs) during guard window + 160ms silence -> ShouldClearBuffer!
        await client.AppendAudioPcm16Async(speech40); now += 0.04;
        for (int i = 0; i < 4; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }

        check(injectedMidClear &&
              discards.Count == 0 &&
              finalText == "打开天气" &&
              order.SequenceEqual(["speech_stopped", "completed"]) &&
              !client.HasActiveContinuationStateForTesting,
            "v1.31 PR#125 P1#1: Continuation noise-clear promotes segment 1 cleanly with zero discard and preserves SpeechStopped -> Completed order even when Final arrives mid-clear");
        check(latency is >= 959 and <= 961,
            "Promotion counts the previous 800 ms guard, 40 ms noise and 120 ms silence instead of reporting just the noise wait");
    }

    private static async Task TestP1_2LateSendFailureScopedByGenerationAndTokenAsync(Action<bool, string> check)
    {
        double now = 150.0;
        var discards = new List<SpeechDiscardReason>();
        int commitSendCount = 0;
        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration
            {
                SpeechStartThreshold = 0.015,
                SpeechStopThreshold = 0.008,
                MinOnsetFrames = 1,
                MinSpeechMs = 120,
                MinUtterancePeakRms = 0.015,
                EarlySmartTurnMinSilenceMs = 380,
                SmartTurnProbeSilenceMs = 480,
                SmartTurnTentativeCommitMs = 800,
                SmartTurnMaxSilenceMs = 1200
            },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            turnPredictor: new ConstantPredictor(0.10f),
            outboundSenderOverride: json =>
            {
                if (json.Contains("input_audio_buffer.commit", StringComparison.Ordinal))
                {
                    if (Interlocked.Increment(ref commitSendCount) == 1)
                        throw new InvalidOperationException("simulated tentative send failure");
                }
            },
            nowProvider: () => now);
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        client.SpeechDiscarded += (_, r) => discards.Add(r);

        byte[] speech40 = MakePcm(40, 0.12);
        byte[] silence40 = new byte[speech40.Length];
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }

        // #148: Immediate tail speech after A's tentative commit send failure is suppressed until real silence,
        // and the uncommitted override buffer stays fenced dirty until explicitly cleared before B!
        for (int i = 0; i < 4; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 30; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        bool suppressedTailSentZeroCommits = Volatile.Read(ref commitSendCount) == 1 && client.IsDirectBufferDirtyForTesting;
        await client.ClearAudioBufferAsync();

        // Next utterance B starts cleanly after real silence + explicit buffer clear!
        string? bFinal = null;
        client.CompletedTranscriptReceived += (_, text, _) => bFinal = text;
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 30; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        bool bActuallyCommitted = Volatile.Read(ref commitSendCount) == 2;
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_b1"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_b1","transcript":"第二句成功"}""");

        check(discards.Count == 1 && discards[0] == SpeechDiscardReason.CommitFailed &&
              suppressedTailSentZeroCommits && bActuallyCommitted && bFinal == "第二句成功",
            "v1.31 PR#125 P1#2: Tentative commit send failure emits single CommitFailed, suppresses interrupted tail until real silence, and lets younger utterance B commit cleanly");
    }

    private static async Task TestP1_3AndR2_5CommitSequenceProtectsOlderPromotedAAndBlocksMutedBAsync(Action<bool, string> check)
    {
        double now = 200.0;
        var sentTypes = new List<string>();
        var finals = new List<string>();
        using var client = CreateDirectClient(new ConstantPredictor(0.10f), sentTypes, new CapturingSink(), () => now);
        client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);

        byte[] speech40 = MakePcm(40, 0.12);
        byte[] silence40 = new byte[speech40.Length];

        // 1. Utterance A: promoted at 1200ms (still unbound — no server ACK yet! CommitSequence = 1)
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 30; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }

        // 2. Utterance B: tentative commit at 800ms (unbound! CommitSequence = 2), then MUTED via ClearAudioBufferAsync!
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        await client.ClearAudioBufferAsync();

        // 3. Utterance C: promoted at 1200ms (unbound! CommitSequence = 3)
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 30; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }

        // 4. Server ACKs arrive in FIFO order:
        //    - ACK #1 -> binds older pre-suppression A (seq 1 < suppressed seq 2)!
        //    - ACK #2 -> belongs to quarantined muted B -> MUST be consumed into _suppressedItemIds (NEVER binding C)!
        //    - ACK #3 -> binds C cleanly!
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_A"}""");
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_B_muted"}""");
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_C"}""");

        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_A","transcript":"旧句A保留"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_B_muted","transcript":"静音句B必须丢弃"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_C","transcript":"新句C正常"}""");

        check(finals.SequenceEqual(["旧句A保留", "新句C正常"]) && !client.HasActiveContinuationStateForTesting,
            "v1.31 PR#125 P1#3 + R2#5: Promoted older unbound A survives mute of younger B while delayed ACK/Final for B is quarantined and never poisons C");
    }

    private static async Task TestP1_5ClearAudioBufferPreservesPromotedChainsAndCancelsActiveCaptureAsync(Action<bool, string> check)
    {
        double now = 250.0;
        var finals = new List<string>();
        var discards = new List<SpeechDiscardReason>();
        using var client = CreateDirectClient(new ConstantPredictor(0.10f), [], new CapturingSink(), () => now);
        client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);
        client.SpeechDiscarded += (_, r) => discards.Add(r);

        byte[] speech40 = MakePcm(40, 0.12);
        byte[] silence40 = new byte[speech40.Length];

        // Promote A (Finalized awaiting server Final)
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 30; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_promo_A"}""");

        // Start active tentative B (TentativeGuarded), then call ClearAudioBufferAsync!
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        await client.ClearAudioBufferAsync();

        // A's Final arrives after ClearAudioBufferAsync -> MUST still be delivered!
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_promo_A","transcript":"已晋升A不受静音清除影响"}""");

        check(discards.Count == 1 && discards[0] == SpeechDiscardReason.Cleared &&
              finals.SequenceEqual(["已晋升A不受静音清除影响"]),
            "v1.31 PR#125 P1#5: ClearAudioBufferAsync cancels active capture B while preserving already-promoted finalized chain A");
    }

    private static async Task TestFailClosedTimeoutAndServerErrorOnTentativeAndContinuationAsync(Action<bool, string> check)
    {
        double now = 300.0;
        var errors = new List<string>();
        var finals = new List<string>();
        var discards = new List<SpeechDiscardReason>();
        var sentTypes = new List<string>();
        using var client = CreateDirectClient(new ConstantPredictor(0.10f), sentTypes, new CapturingSink(), () => now);
        client.TranscriptionErrorReceived += (_, msg, _) => errors.Add(msg);
        client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);
        client.SpeechDiscarded += (_, r) => discards.Add(r);

        byte[] speech40 = MakePcm(40, 0.12);
        byte[] silence40 = new byte[speech40.Length];

        // Segment 1 tentative commits at 800ms, then server fails seg 1 during guard window -> immediate fail-closed abort!
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_fail1"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.failed","item_id":"item_fail1","error":{"code":"asr_fail","message":"boom"}}""");

        bool abortedGuard = !client.IsVadTentativeCommitActiveForTesting &&
                            !client.HasActiveContinuationStateForTesting &&
                            errors.Count == 1 &&
                            discards.Contains(SpeechDiscardReason.ServerError);

        // #148: Complete the remaining real silence boundary (400ms -> 1200ms total) so the next independent utterance starts cleanly!
        int commitsBeforeSilence = sentTypes.Count(t => t == "input_audio_buffer.commit");
        for (int i = 0; i < 10; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }

        // Two-segment continuation where seg 1 succeeds ("open") and seg 2 fails -> MUST NOT emit truncated "open"!
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        bool seg1ActuallyCommitted = sentTypes.Count(t => t == "input_audio_buffer.commit") == commitsBeforeSilence + 1;
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_ok1"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_ok1","transcript":"open"}""");
        for (int i = 0; i < 2; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 30; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        bool seg2ActuallyCommitted = sentTypes.Count(t => t == "input_audio_buffer.commit") == commitsBeforeSilence + 2;
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_bad2"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.failed","item_id":"item_bad2","error":{"code":"asr_fail2","message":"seg2 failed"}}""");

        check(abortedGuard && seg1ActuallyCommitted && seg2ActuallyCommitted &&
              finals.Count == 0 && errors.Count == 2 && !client.HasActiveContinuationStateForTesting,
            "v1.31 PR#125 Fail-Closed: Sole tentative failure aborts guard immediately, enforces real silence boundary, and segment-2 failure never emits truncated segment-1 text");
    }

    private static async Task TestLiveRunAsyncWebSocketWithSmartTurnPredictorAsync(Action<bool, string> check)
    {
        var completedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        int commitsSeen = 0;

        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration
            {
                SpeechStartThreshold = 0.015,
                SpeechStopThreshold = 0.008,
                MinOnsetFrames = 1,
                MinSpeechMs = 120,
                MinUtterancePeakRms = 0.015,
                EarlySmartTurnMinSilenceMs = 380,
                SmartTurnProbeSilenceMs = 480,
                SmartTurnTentativeCommitMs = 800,
                SmartTurnMaxSilenceMs = 1200
            },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            turnPredictor: new ConstantPredictor(0.10f),
            socketFactory: () => new TentativeLiveFakeSocket(() => Interlocked.Increment(ref commitsSeen)),
            connectOnStart: true);

        client.SpeechStoppedWithContext += (_, _, _, _, _) => { lock (order) order.Add("speech_stopped"); };
        client.CompletedTranscriptReceived += (_, text, _) =>
        {
            lock (order) order.Add("completed");
            completedTcs.TrySetResult(text);
        };

        var pcm = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task runTask = client.RunAsync(pcm.Reader.ReadAllAsync(cts.Token), cts.Token);
        await Task.Delay(60);

        byte[] speech40 = MakePcm(40, 0.12);
        byte[] silence40 = new byte[speech40.Length];
        // Seg 1 (240ms) + 800ms silence -> tentative commit #1 -> pause 80ms -> Seg 2 (240ms) + 1200ms silence -> commit #2 & promote!
        for (int i = 0; i < 6; i++) pcm.Writer.TryWrite(speech40);
        for (int i = 0; i < 20; i++) pcm.Writer.TryWrite(silence40);
        await Task.Delay(40);
        for (int i = 0; i < 2; i++) pcm.Writer.TryWrite(silence40);
        for (int i = 0; i < 6; i++) pcm.Writer.TryWrite(speech40);
        for (int i = 0; i < 30; i++) pcm.Writer.TryWrite(silence40);

        string merged = await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(4));
        pcm.Writer.Complete();
        await client.StopAsync();
        try { await runTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }

        bool orderOk;
        lock (order) orderOk = order.SequenceEqual(["speech_stopped", "completed"]);
        check(Volatile.Read(ref commitsSeen) == 2 && merged == "打开设置" && orderOk,
            "v1.31 PR#125 Live RunAsync: Real IVoiceSocketAdapter + Smart-Turn predictor runs unified tentative commit & continuation merge end-to-end");
    }

    private static async Task TestInterruptedCaptureAsync(Action<bool, string> check)
    {
        byte[] speech = MakePcm(40, 0.12);
        byte[] quiet = new byte[speech.Length];
        foreach (string cut in new[] { "speech", "guard", "continuation" })
        {
            var sent = new List<string>();
            var starts = new List<string>();
            var discards = new List<(string?, SpeechDiscardReason)>();
            var finals = new List<string>();
            double now = 0;
            using var client = CreateDirectClient(new ConstantPredictor(0.1f), sent, new CapturingSink(), () => now);
            client.SpeechStarted += starts.Add;
            client.SpeechDiscarded += (id, reason) => discards.Add((id, reason));
            client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);
            async Task Feed(byte[] pcm, int frames)
            {
                for (int i = 0; i < frames; i++)
                {
                    now += 0.04;
                    await client.AppendAudioPcm16Async(pcm);
                }
            }
            async Task Reconnect()
            {
                await client.ConnectDirectAsync();
                client.HandleServerEventJson("""{"type":"session.updated"}""");
            }

            await Feed(speech, 6);
            if (cut != "speech")
                await Feed(quiet, 20);
            if (cut == "continuation")
            {
                client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"prefix"}""");
                client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"prefix","transcript":"don't"}""");
                await Feed(speech, 4);
            }

            sent.Clear();
            await Reconnect();
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"orphan","transcript":"send"}""");
            if (cut == "guard")
            {
                await Feed(quiet, 10); // The pre-disconnect 800 ms still counts toward the 1200 ms boundary.
            }
            else
            {
                await Feed(speech, 4);
                await Reconnect();
                await Feed(speech, 5);
                await client.FlushTurnIfSpeakingAsync();
                await client.CommitAudioBufferAsync();
                await Feed(quiet, 29);
                await Feed(speech, 4); // 1160 ms is still part of the interrupted utterance.
                await Feed(quiet, 30);
            }
            bool isolated = sent.All(t => t == "session.update") && starts.Count == 1 && finals.Count == 0 &&
                            discards.SequenceEqual([(starts[0], SpeechDiscardReason.Disconnected)]) &&
                            client.PendingCommitSlotCountForTesting == 0 && !client.HasActiveContinuationStateForTesting;
            await Feed(speech, 6);
            await Feed(quiet, 30);
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"fresh"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"fresh","transcript":"calendar"}""");
            check(isolated && starts.Count == 2 && sent.Count(t => t == "input_audio_buffer.commit") == 1 &&
                  finals.SequenceEqual(["calendar"]) && client.PendingCommitSlotCountForTesting == 0,
                $"Transport loss in {cut} drops one logical UID and no suffix escapes before real silence (starts={starts.Count}, discards={discards.Count}, finals={finals.Count})");
        }
    }

    private static async Task TestTimeoutDuringCaptureAsync(Action<bool, string> check, bool capped)
    {
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = new List<string>();
        var discarded = new ConcurrentQueue<(string?, SpeechDiscardReason)>();
        int appends = 0, commits = 0;
        using var client = new PersistentVoiceClient(
            new HybridVadConfiguration { MinOnsetFrames = 1, SilenceDurationMs = 200, MaxTurnSeconds = 0.4 },
            outboundSenderOverride: json =>
            {
                if (json.Contains("input_audio_buffer.append", StringComparison.Ordinal)) appends++;
                if (json.Contains("input_audio_buffer.commit", StringComparison.Ordinal)) commits++;
            }, telemetry: new CapturingSink(), commitFinalTimeoutSeconds: 0.2, stallRecoveryCooldownSeconds: 0);
        client.SpeechStarted += starts.Add;
        client.SpeechDiscarded += (id, reason) => discarded.Enqueue((id, reason));
        client.AsrCommitTimedOut += (_, _, _, _) => recovered.TrySetResult();
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        byte[] speech = MakePcm(160, 0.12);
        if (capped)
            await client.AppendAudioPcm16Async(MakePcm(400, 0.12));
        else
        {
            await client.AppendAudioPcm16Async(speech);
            await client.CommitAudioBufferAsync(); // A will time out without an ACK while B is speaking.
            await client.AppendAudioPcm16Async(speech);
        }
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        int beforeTail = appends;
        for (int i = 0; i < 5; i++)
            await client.AppendAudioPcm16Async(speech);
        await client.AppendAudioPcm16Async(new byte[PersistentVoiceClient.FrameBytes20ms * 10]);
        int interruptedStarts = capped ? 1 : 2;
        bool isolated = appends == beforeTail && commits == 1 && starts.Count == interruptedStarts &&
                        (capped ? discarded.IsEmpty : discarded.SequenceEqual([(starts[1], SpeechDiscardReason.Disconnected)]));
        await client.AppendAudioPcm16Async(speech);
        await client.CommitAudioBufferAsync();
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"after_stall"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"after_stall","transcript":"ok"}""");
        check(isolated && commits == 2 && starts.Count == interruptedStarts + 1 && client.PendingCommitSlotCountForTesting == 0,
            $"A timeout cannot admit an interrupted tail without silence, even over the duration limit (capped={capped}, commits={commits})");
    }

    private static async Task TestEndToEndAgentSessionWithSpeculativePartialAsrAsync(Action<bool, string> check)
    {
        double now = 400.0;
        var modelPrompts = new ConcurrentQueue<string>();
        int speculativeStarts = 0;
        var turnDoneTcs = new TaskCompletionSource<AgentTurnReport>(TaskCreationOptions.RunContinuationsAsynchronously);

        var model = new SpecTrackingModel(
            onSpecStart: () => Interlocked.Increment(ref speculativeStarts),
            onStream: prompt =>
            {
                modelPrompts.Enqueue(prompt);
                return "say \"OK\"\ndone\n";
            });
        var desktop = new SimpleDesktopEnv();
        using var session = new AgentSession(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            new SimpleOverlay(),
            new CapturingSink(),
            new SimpleArchive(),
            new SimpleMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                EnableAutoCaptureOnTurnStart = false,
                SpeculativePartialAsrEnabled = true,
                MaxStepsPerTurn = 4
            });
        session.ScreenAccessEnabled = true;
        session.DesktopControlEnabled = true;
        session.OnVoiceSessionStarted();

        using var client = CreateDirectClient(new ConstantPredictor(0.10f), [], new CapturingSink(), () => now);
        client.SpeechStarted += uid => session.OnVoiceSpeechStarted(uid);
        client.SpeechStoppedWithContext += (uid, partial, _, metrics, _) =>
            session.OnVoiceSpeechStopped(metrics, itemId: uid, authoritativePartial: partial);
        client.SpeechDiscarded += (uid, reason) => session.OnVoiceSpeechDiscarded(uid, reason);
        client.TranscriptReceived += ev =>
        {
            if (ev.IsFinal && !string.IsNullOrWhiteSpace(ev.Text))
            {
                _ = Task.Run(async () =>
                {
                    var r = await session.HandleVoiceFinalTranscriptAsync(ev.Text, ev.UtteranceMetrics, ev.UtteranceId);
                    if (r is not null)
                        turnDoneTcs.TrySetResult(r);
                });
            }
        };

        byte[] speech40 = MakePcm(40, 0.12);
        byte[] silence40 = new byte[speech40.Length];
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        // Final arrives BEFORE 1200ms promotion!
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_e2e1"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_e2e1","transcript":"帮我查一下天气"}""");
        // No premature dispatch before 1200ms!
        await Task.Delay(30);
        bool zeroPremature = modelPrompts.IsEmpty && !turnDoneTcs.Task.IsCompleted;

        // Finish remaining 400ms guard -> promotes with stoppedPartial="" (skips wasted speculative LLM!) & submits authoritative Final!
        for (int i = 0; i < 10; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        var report = await turnDoneTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

        check(zeroPremature &&
              report.Completed &&
              Volatile.Read(ref speculativeStarts) == 0 &&
              modelPrompts.TryDequeue(out string? p) && p.Contains("帮我查一下天气", StringComparison.Ordinal) &&
              session.ActiveVoiceHoldCount == 0 &&
              !client.HasActiveContinuationStateForTesting,
            "v1.31 PR#125 E2E AgentSession: Pre-arrived tentative Final causes 0 premature dispatches, skips wasted speculative LLM, executes cleanly, and leaks 0 holds/timers");
    }

    private static async Task TestPaired10x50LatencyJitterGateAsync(Action<bool, string> check)
    {
        // Deterministic 10 scenarios x 50 trials = 500 paired trials comparing real tentativeMs=800 vs real tentativeMs=0 control!
        const int scenarios = 10;
        const int trialsPerScenario = 50;
        var maxSilenceLatenciesTentative = new List<double>(250);
        var maxSilenceLatenciesControl = new List<double>(250);
        int prematureDispatches = 0;
        int droppedOrDuplicated = 0;
        int leakedStates = 0;

        byte[] speech40 = MakePcm(40, 0.12);
        byte[] silence40 = new byte[speech40.Length];

        for (int s = 0; s < scenarios; s++)
        {
            var rng = new Random(125_000 + s * 997);
            for (int t = 0; t < trialsPerScenario; t++)
            {
                // Profile mix: 50% max_silence hesitation (no resume), 30% mid-sentence continuation inside [840..1120ms], 20% Smart-Turn flip at 960ms
                int profile = t % 10;
                bool isMaxSilence = profile < 5;
                bool isContinuation = profile is >= 5 and < 8;
                int asrLatencyMs = 160 + rng.Next(0, 420); // 160..580ms cloud ASR jitter!
                int pauseFramesBeforeResume = 2 + rng.Next(0, 6); // 880..1080ms total pause before resume

                foreach (bool enableTentative in new[] { true, false })
                {
                    double now = 1000.0;
                    double lastSpeechEndAt = 0.0;
                    double? finalDispatchAt = null;
                    int finalCount = 0;
                    int stopCount = 0;
                    bool orderViolated = false;
                    int nextItemSeq = 0;
                    var scheduledFinals = new List<(double DueAt, string ItemId, string Text)>();
                    string? lastFinalText = null;

                    int probeCalls = 0;
                    IAcousticTurnPredictor predictor = isMaxSilence || isContinuation
                        ? new ConstantPredictor(0.12f)
                        : new DelegatePredictor(() => ++probeCalls >= 7 ? 0.85f : 0.15f); // flips around 960ms

                    using var client = new PersistentVoiceClient(
                        vadConfiguration: new HybridVadConfiguration
                        {
                            SpeechStartThreshold = 0.015,
                            SpeechStopThreshold = 0.008,
                            MinOnsetFrames = 1,
                            MinSpeechMs = 120,
                            MinUtterancePeakRms = 0.015,
                            EarlySmartTurnMinSilenceMs = 380,
                            SmartTurnProbeSilenceMs = 480,
                            SmartTurnTentativeCommitMs = enableTentative ? 800 : 0,
                            SmartTurnMaxSilenceMs = 1200
                        },
                        turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
                        turnPredictor: predictor,
                        outboundSenderOverride: json =>
                        {
                            if (json.Contains("input_audio_buffer.commit", StringComparison.Ordinal))
                            {
                                int seg = ++nextItemSeq;
                                string itemId = $"i_{s}_{t}_{seg}";
                                string text = isContinuation && enableTentative
                                    ? (seg == 1 ? "打开" : "设置")
                                    : "打开设置";
                                scheduledFinals.Add((now + asrLatencyMs / 1000.0, itemId, text));
                            }
                        },
                        nowProvider: () => now);
                    await client.ConnectDirectAsync();
                    client.HandleServerEventJson("""{"type":"session.updated"}""");
                    client.SpeechStoppedWithContext += (_, _, _, _, _) =>
                    {
                        stopCount++;
                        if (finalCount > 0)
                            orderViolated = true;
                    };
                    client.CompletedTranscriptReceived += (_, text, _) =>
                    {
                        finalCount++;
                        lastFinalText = text;
                        finalDispatchAt = now;
                        if (stopCount < 1)
                            orderViolated = true;
                    };

                    void DeliverDueFinals()
                    {
                        for (int i = scheduledFinals.Count - 1; i >= 0; i--)
                        {
                            if (scheduledFinals[i].DueAt <= now + 1e-6)
                            {
                                var f = scheduledFinals[i];
                                scheduledFinals.RemoveAt(i);
                                client.HandleServerEventJson($$"""{"type":"input_audio_buffer.committed","item_id":"{{f.ItemId}}"}""");
                                client.HandleServerEventJson($$"""{"type":"conversation.item.input_audio_transcription.completed","item_id":"{{f.ItemId}}","transcript":"{{f.Text}}"}""");
                            }
                        }
                    }

                    // Segment 1 speech (240ms) — zero Stop/Final allowed during speech!
                    for (int f = 0; f < 6; f++)
                    {
                        await client.AppendAudioPcm16Async(speech40);
                        now += 0.04;
                        DeliverDueFinals();
                        if (stopCount > 0 || finalCount > 0) prematureDispatches++;
                    }
                    lastSpeechEndAt = now;

                    if (isContinuation)
                    {
                        int totalPauseFrames = 20 + pauseFramesBeforeResume; // 880..1080ms (< 1200ms) -> ZERO Stop/Final allowed on EVERY frame!
                        for (int f = 0; f < totalPauseFrames; f++)
                        {
                            await client.AppendAudioPcm16Async(silence40);
                            now += 0.04;
                            DeliverDueFinals();
                            if (stopCount > 0 || finalCount > 0) prematureDispatches++;
                        }

                        // Segment 2 speech (240ms) + 1200ms silence (frames 0..28 = 40..1160ms must have ZERO Stop/Final!)
                        for (int f = 0; f < 6; f++)
                        {
                            await client.AppendAudioPcm16Async(speech40);
                            now += 0.04;
                            DeliverDueFinals();
                            if (stopCount > 0 || finalCount > 0) prematureDispatches++;
                        }
                        lastSpeechEndAt = now;
                        for (int f = 0; f < 30; f++)
                        {
                            await client.AppendAudioPcm16Async(silence40);
                            now += 0.04;
                            DeliverDueFinals();
                            if (f < 29 && (stopCount > 0 || finalCount > 0)) prematureDispatches++;
                        }
                    }
                    else
                    {
                        // Silence up to 1200ms: on max_silence profiles, ZERO Stop/Final allowed before frame 29 (1200ms)!
                        for (int f = 0; f < 30; f++)
                        {
                            await client.AppendAudioPcm16Async(silence40);
                            now += 0.04;
                            DeliverDueFinals();
                            if (isMaxSilence && f < 29 && (stopCount > 0 || finalCount > 0)) prematureDispatches++;
                        }
                    }

                    // Advance clock until all scheduled cloud ASR responses arrive
                    for (int tick = 0; tick < 30 && scheduledFinals.Count > 0; tick++)
                    {
                        now += 0.04;
                        DeliverDueFinals();
                    }

                    if (stopCount != 1 || finalCount != 1 || orderViolated || lastFinalText != "打开设置")
                        droppedOrDuplicated++;
                    if (client.HasActiveContinuationStateForTesting ||
                        client.IsVadTentativeCommitActiveForTesting ||
                        client.PendingCommitSlotCountForTesting != 0)
                        leakedStates++;

                    if (isMaxSilence && finalDispatchAt is { } doneAt)
                    {
                        double latencyMs = (doneAt - lastSpeechEndAt) * 1000.0;
                        if (enableTentative) maxSilenceLatenciesTentative.Add(latencyMs);
                        else maxSilenceLatenciesControl.Add(latencyMs);
                    }
                }
            }
        }

        maxSilenceLatenciesTentative.Sort();
        maxSilenceLatenciesControl.Sort();
        double p90Tentative = maxSilenceLatenciesTentative[(int)(maxSilenceLatenciesTentative.Count * 0.90)];
        double p90Control = maxSilenceLatenciesControl[(int)(maxSilenceLatenciesControl.Count * 0.90)];
        double p90ReductionMs = p90Control - p90Tentative;

        check(prematureDispatches == 0 &&
              droppedOrDuplicated == 0 &&
              leakedStates == 0 &&
              p90ReductionMs >= 360.0,
            $"v1.31 PR#125 10x50 Paired Gate: 0 premature, 0 dropped/duplicated, 0 leaks, max_silence P90 reduced by {p90ReductionMs:F0}ms ({p90Control:F0}ms -> {p90Tentative:F0}ms)");
    }

    private static async Task TestRound1ConcurrencyAndOwnershipRegressionsAsync(Action<bool, string> check)
    {
        byte[] speech40 = MakePcm(40, 0.12);
        byte[] silence40 = new byte[speech40.Length];

        // 1. R1 P1 #1: Multiple non-contiguous mutes (A live, B muted, C live, D muted) + commit_empty error for B!
        {
            double now = 500.0;
            var finals = new List<string>();
            using var client = CreateDirectClient(new ConstantPredictor(0.10f), [], new CapturingSink(), () => now);
            client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);

            // A promoted (seq 1, unbound)
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 30; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            // B tentative (seq 2, unbound) -> muted/cleared!
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            await client.ClearAudioBufferAsync();
            // C promoted (seq 3, unbound)
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 30; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            // D tentative (seq 4, unbound) -> muted/cleared!
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            await client.ClearAudioBufferAsync();

            // Server sends FIFO ACKs for A, B, C, D in order: A -> A, B -> suppressed, C -> C, D -> suppressed!
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"nc_A"}""");
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"nc_B"}""");
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"nc_C"}""");
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"nc_D"}""");

            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"nc_A","transcript":"A正确"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"nc_B","transcript":"B应丢弃"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"nc_C","transcript":"C正确"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"nc_D","transcript":"D应丢弃"}""");

            // Also verify commit_empty error for muted commit does NOT pop older ACKed live slot!
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 30; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"live_E"}""");
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            await client.ClearAudioBufferAsync(); // muted F (unbound!)
            client.HandleServerEventJson("""{"type":"error","error":{"code":"input_audio_buffer_commit_empty","message":"empty"}}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"live_E","transcript":"E存活"}""");

            check(finals.SequenceEqual(["A正确", "C正确", "E存活"]) &&
                  client.PendingCommitSlotCountForTesting == 0 &&
                  !client.HasActiveContinuationStateForTesting,
                "v1.31 PR#125 R1 P1#1: Interleaved non-contiguous mutes (A,B-muted,C,D-muted) & muted commit_empty error preserve exact ACK/Final ownership");
        }

        // 2. R1 P1 #2: Duplicate segment-1 Final arriving while segment 2 is pending unbound MUST NOT pop segment 2's slot!
        {
            double now = 550.0;
            var finals = new List<string>();
            using var client = CreateDirectClient(new ConstantPredictor(0.10f), [], new CapturingSink(), () => now);
            client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);

            // Seg 1 commits, ACKs, completes
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"dup_seg1"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"dup_seg1","transcript":"打开"}""");

            // User resumes -> Seg 2 commits & promotes (still unbound — no ACK yet!)
            for (int i = 0; i < 2; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 30; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }

            // Duplicate seg-1 Final arrives BEFORE seg-2 ACK! Must be deduplicated BEFORE touching seg-2's slot!
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"dup_seg1","transcript":"打开"}""");
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"dup_seg2"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"dup_seg2","transcript":"地图"}""");

            check(finals.SequenceEqual(["打开地图"]) &&
                  client.PendingCommitSlotCountForTesting == 0 &&
                  !client.HasActiveContinuationStateForTesting,
                "v1.31 PR#125 R1 P1#2: Duplicate segment-1 Final before segment-2 ACK is deduplicated without popping segment-2 slot");
        }

        // 3. R1 P1 #3 + #8: Cold-start (connectOnStart: false) Hybrid Live wake preserves first speech audio AND natural EOF drains late Final!
        {
            int appendsSent = 0;
            var eofFinal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var client = new PersistentVoiceClient(
                vadConfiguration: new HybridVadConfiguration
                {
                    SpeechStartThreshold = 0.015,
                    SpeechStopThreshold = 0.008,
                    MinOnsetFrames = 1,
                    MinSpeechMs = 120,
                    MinUtterancePeakRms = 0.015,
                    EarlySmartTurnMinSilenceMs = 380,
                    SmartTurnProbeSilenceMs = 480,
                    SmartTurnTentativeCommitMs = 800,
                    SmartTurnMaxSilenceMs = 1200
                },
                turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
                turnPredictor: new ConstantPredictor(0.10f),
                socketFactory: () => new ColdWakeAndDelayedFinalFakeSocket(() => Interlocked.Increment(ref appendsSent)),
                connectOnStart: false);
            client.CompletedTranscriptReceived += (_, text, _) => eofFinal.TrySetResult(text);

            var pcm = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task runTask = client.RunAsync(pcm.Reader.ReadAllAsync(cts.Token), cts.Token);

            // Feed 240ms speech (wakes cold socket!) + 800ms silence -> tentative commit, then CLOSE stream cleanly (EOF)!
            // RunHybridVadLiveAudioLoopAsync must flush + DrainPendingUtterancesAsync must wait for delayed Final!
            for (int i = 0; i < 6; i++) pcm.Writer.TryWrite(speech40);
            for (int i = 0; i < 20; i++) pcm.Writer.TryWrite(silence40);
            pcm.Writer.Complete();

            await runTask.WaitAsync(TimeSpan.FromSeconds(4));
            bool gotDelayedFinal = eofFinal.Task.IsCompletedSuccessfully && eofFinal.Task.Result == "冷启动首句完整";
            check(Volatile.Read(ref appendsSent) >= 6 && gotDelayedFinal,
                "v1.31 PR#125 R1 P1#3 + #8: Cold-start Hybrid Live wake preserves onset audio and clean EOF flushes & drains delayed Final");
        }

        // 4. R1 P1 #4: Rapid Muted = true -> false between chunks still transmits reliable server input_audio_buffer.clear!
        {
            double now = 600.0;
            var sentTypes = new ConcurrentQueue<string>();
            using var client = new PersistentVoiceClient(
                vadConfiguration: new HybridVadConfiguration
                {
                    SpeechStartThreshold = 0.015,
                    SpeechStopThreshold = 0.008,
                    MinOnsetFrames = 1,
                    MinSpeechMs = 120,
                    SmartTurnProbeSilenceMs = 480,
                    SmartTurnTentativeCommitMs = 800,
                    SmartTurnMaxSilenceMs = 1200
                },
                turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
                turnPredictor: new ConstantPredictor(0.10f),
                outboundSenderOverride: json =>
                {
                    using var doc = JsonDocument.Parse(json);
                    sentTypes.Enqueue(doc.RootElement.GetProperty("type").GetString() ?? "");
                },
                nowProvider: () => now);
            await client.ConnectDirectAsync();
            client.HandleServerEventJson("""{"type":"session.updated"}""");

            for (int i = 0; i < 4; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            client.Muted = true;
            client.Muted = false; // Instantaneous toggle before any next chunk!
            await Task.Delay(50);
            check(sentTypes.Contains("input_audio_buffer.clear"),
                "v1.31 PR#125 R1 P1#4: Rapid Muted=true->false between chunks transmits reliable input_audio_buffer.clear");
        }

        // 5. R1 P1 #5: ClearAudioBufferAsync racing with FlushTurnIfSpeakingAsync promotion does NOT strand Finalized chain!
        {
            double now = 650.0;
            var finals = new List<string>();
            int stops = 0;
            using var client = CreateDirectClient(new ConstantPredictor(0.10f), [], new CapturingSink(), () => now);
            client.SpeechStoppedWithContext += (_, _, _, _, _) => stops++;
            client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);

            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"flush_A"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"flush_A","transcript":"刷新晋升"}""");

            // Invoke FlushTurnIfSpeakingAsync concurrently with ClearAudioBufferAsync: promoted chain A MUST complete cleanly!
            Task flushTask = client.FlushTurnIfSpeakingAsync();
            Task clearTask = client.ClearAudioBufferAsync();
            await Task.WhenAll(flushTask, clearTask);

            check(stops == 1 && finals.SequenceEqual(["刷新晋升"]) && !client.HasActiveContinuationStateForTesting,
                "v1.31 PR#125 R1 P1#5: FlushTurnIfSpeakingAsync promotion survives concurrent ClearAudioBufferAsync without stranding Finalized chain");
        }

        // 6. R1 P1 #7: Disconnect during [800ms, 1200ms) guard window resets HybridVAD and never emits an empty commit!
        {
            double now = 700.0;
            var sentTypes = new List<string>();
            using var client = CreateDirectClient(new ConstantPredictor(0.10f), sentTypes, new CapturingSink(), () => now);

            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            int commitsBeforeDisconnect = sentTypes.Count(static t => t == "input_audio_buffer.commit");

            // Simulate disconnect/reconnect resetting commit tracking mid-guard!
            await client.ConnectDirectAsync();
            client.HandleServerEventJson("""{"type":"session.updated"}""");
            bool vadResetOnReconnect = !client.IsVadTentativeCommitActiveForTesting && !client.HasActiveContinuationStateForTesting;

            // Continue silence to 1200ms -> MUST NOT send any orphan empty commit!
            for (int i = 0; i < 12; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            int commitsAfterDisconnect = sentTypes.Count(static t => t == "input_audio_buffer.commit");

            check(vadResetOnReconnect && commitsBeforeDisconnect == 1 && commitsAfterDisconnect == 1,
                "v1.31 PR#125 R1 P1#7: Disconnect/reconnect during guard window resets HybridVAD and never emits an orphan empty commit");
        }

        // 7. R2 P1 #1: Duplicate ACK for already-bound A MUST NOT consume muted B's suppressed placeholder!
        {
            double now = 750.0;
            var finals = new List<string>();
            using var client = CreateDirectClient(new ConstantPredictor(0.10f), [], new CapturingSink(), () => now);
            client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);

            // A promoted & ALREADY ACKed as `dup_ack_A`
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 30; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"dup_ack_A"}""");

            // B tentative (unbound) -> cleared (suppressed placeholder queued)
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            await client.ClearAudioBufferAsync();

            // C promoted (unbound)
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 30; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }

            // Server replays duplicate ACK for A! MUST be idempotent and leave B's placeholder intact!
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"dup_ack_A"}""");
            // Next ACK is B -> MUST be consumed by B's placeholder!
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"dup_ack_B_muted"}""");
            // Next ACK is C -> MUST bind C!
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"dup_ack_C"}""");

            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"dup_ack_A","transcript":"A完整"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"dup_ack_B_muted","transcript":"B丢弃"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"dup_ack_C","transcript":"C完整"}""");

            check(finals.SequenceEqual(["A完整", "C完整"]) &&
                  client.PendingCommitSlotCountForTesting == 0 &&
                  !client.HasActiveContinuationStateForTesting,
                "v1.31 PR#125 R2 P1#1: Duplicate ACK for bound A is idempotent and leaves muted B placeholder intact so B never binds C");
        }

        // 8. R2 P1 #5/#6: ClearAudioBufferAsync triggered inside SmartTurnProbed on frozen continuation final segment preserves Finalized chain!
        {
            double now = 800.0;
            var finals = new List<string>();
            int probeNum = 0;
            bool clearedOnFlip = false;
            PersistentVoiceClient? clientRef = null;
            using var client = CreateDirectClient(
                new DelegatePredictor(() => ++probeNum >= 10 ? 0.90f : 0.10f), // seg 1 holds through 800ms, seg 2 flips early at ~480ms!
                [],
                new CapturingSink(),
                () => now);
            clientRef = client;
            Task? clearTask = null;
            client.SmartTurnProbed += probe =>
            {
                if (probe.Decision == "commit" && !clearedOnFlip)
                {
                    clearedOnFlip = true;
                    // Synchronously advances _audioBufferClearEpoch under _stateLock and queues clear AFTER this sendSlot!
                    clearTask = clientRef!.ClearAudioBufferAsync();
                }
            };
            client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);

            // Seg 1 (240ms + 800ms -> tentative commit #1)
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"fz_seg1"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"fz_seg1","transcript":"打开"}""");

            // Seg 2 resumes -> flips at ~480ms -> SmartTurnProbed invokes ClearAudioBufferAsync -> frozen tail MUST still commit & complete!
            for (int i = 0; i < 2; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 16 && !clearedOnFlip; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            if (clearTask is not null)
                await clearTask;
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"fz_seg2"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"fz_seg2","transcript":"音乐"}""");

            check(clearedOnFlip && finals.SequenceEqual(["打开音乐"]) && !client.HasActiveContinuationStateForTesting,
                "v1.31 PR#125 R2 P1#5/#6: ClearAudioBufferAsync during SmartTurnProbed never aborts or deletes an already-frozen Finalized continuation tail");
        }
    }

    private sealed class ColdWakeAndDelayedFinalFakeSocket(Action onAppend) : IVoiceSocketAdapter
    {
        private readonly System.Threading.Channels.Channel<string?> _inbound =
            System.Threading.Channels.Channel.CreateUnbounded<string?>();
        private volatile WebSocketState _state = WebSocketState.None;
        public WebSocketState State => _state;

        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            _state = WebSocketState.Open;
            _inbound.Writer.TryWrite("""{"type":"session.created","session":{"id":"cold1"}}""");
            return Task.CompletedTask;
        }

        public Task SendTextAsync(string text, CancellationToken ct)
        {
            if (text.Contains("\"session.update\"", StringComparison.Ordinal))
            {
                string modelJson = JsonSerializer.Serialize(AzureConnection.SpeechModel);
                _inbound.Writer.TryWrite(
                    $"{{\"type\":\"session.updated\",\"session\":{{\"type\":\"transcription\",\"audio\":{{\"input\":{{\"format\":{{\"type\":\"audio/pcm\",\"rate\":24000}},\"transcription\":{{\"model\":{modelJson}}},\"turn_detection\":null}}}}}}}}");
            }
            else if (text.Contains("input_audio_buffer.append", StringComparison.Ordinal))
            {
                onAppend();
            }
            else if (text.Contains("input_audio_buffer.commit", StringComparison.Ordinal))
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(80).ConfigureAwait(false);
                    _inbound.Writer.TryWrite("""{"type":"input_audio_buffer.committed","item_id":"cold_item_1"}""");
                    _inbound.Writer.TryWrite("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"cold_item_1","status":"completed","transcript":"冷启动首句完整"}""");
                });
            }
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken ct)
        {
            try { return await _inbound.Reader.ReadAsync(ct).ConfigureAwait(false); }
            catch (System.Threading.Channels.ChannelClosedException) { return null; }
        }

        public Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct)
        {
            _state = WebSocketState.Closed;
            _inbound.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _state = WebSocketState.Closed;
            _inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private static PersistentVoiceClient CreateDirectClient(
        IAcousticTurnPredictor predictor,
        List<string> sentTypes,
        ITelemetrySink telemetry,
        Func<double> nowProvider)
    {
        var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration
            {
                SpeechStartThreshold = 0.015,
                SpeechStopThreshold = 0.008,
                MinOnsetFrames = 1,
                MinSpeechMs = 120,
                MinUtterancePeakRms = 0.015,
                EarlySmartTurnMinSilenceMs = 380,
                SmartTurnProbeSilenceMs = 480,
                SmartTurnTentativeCommitMs = 800,
                SmartTurnMaxSilenceMs = 1200
            },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            turnPredictor: predictor,
            telemetry: telemetry,
            nowProvider: nowProvider,
            outboundSenderOverride: json =>
            {
                using var doc = JsonDocument.Parse(json);
                sentTypes.Add(doc.RootElement.GetProperty("type").GetString() ?? "");
            });
        client.ConnectDirectAsync().GetAwaiter().GetResult();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        return client;
    }

    private sealed class ConstantPredictor(float probability) : IAcousticTurnPredictor
    {
        public TurnPredictionResult? PredictEndOfTurn(ReadOnlySpan<byte> pcm16Mono24k) =>
            new(probability, 5.0);
    }

    private sealed class DelegatePredictor(Func<float> probFn) : IAcousticTurnPredictor
    {
        public TurnPredictionResult? PredictEndOfTurn(ReadOnlySpan<byte> pcm16Mono24k) =>
            new(probFn(), 5.0);
    }

    private sealed class TentativeLiveFakeSocket(Action onCommit) : IVoiceSocketAdapter
    {
        private readonly System.Threading.Channels.Channel<string?> _inbound =
            System.Threading.Channels.Channel.CreateUnbounded<string?>();
        private volatile WebSocketState _state = WebSocketState.None;
        private int _commitSeq;
        public WebSocketState State => _state;

        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            _state = WebSocketState.Open;
            _inbound.Writer.TryWrite("""{"type":"session.created","session":{"id":"s1"}}""");
            return Task.CompletedTask;
        }

        public Task SendTextAsync(string text, CancellationToken ct)
        {
            if (text.Contains("\"session.update\"", StringComparison.Ordinal))
            {
                string modelJson = JsonSerializer.Serialize(AzureConnection.SpeechModel);
                _inbound.Writer.TryWrite(
                    $"{{\"type\":\"session.updated\",\"session\":{{\"type\":\"transcription\",\"audio\":{{\"input\":{{\"format\":{{\"type\":\"audio/pcm\",\"rate\":24000}},\"transcription\":{{\"model\":{modelJson}}},\"turn_detection\":null}}}}}}}}");
            }
            else if (text.Contains("input_audio_buffer.commit", StringComparison.Ordinal))
            {
                onCommit();
                int seq = Interlocked.Increment(ref _commitSeq);
                string itemId = $"live_seg_{seq}";
                string txt = seq == 1 ? "打开" : "设置";
                _inbound.Writer.TryWrite($$"""{"type":"input_audio_buffer.committed","item_id":"{{itemId}}"}""");
                _inbound.Writer.TryWrite($$"""{"type":"conversation.item.input_audio_transcription.completed","item_id":"{{itemId}}","status":"completed","transcript":"{{txt}}"}""");
            }
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken ct)
        {
            try { return await _inbound.Reader.ReadAsync(ct).ConfigureAwait(false); }
            catch (System.Threading.Channels.ChannelClosedException) { return null; }
        }

        public Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct)
        {
            _state = WebSocketState.Closed;
            _inbound.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _state = WebSocketState.Closed;
            _inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CapturingSink : ITelemetrySink
    {
        private readonly ConcurrentBag<string> _events = [];
        private int _u;
        public string? TelemetryDirectory => null;
        public void RecordEvent(string eventType, int turn, IReadOnlyDictionary<string, object?>? fields = null) => _events.Add(eventType);
        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;
        public string? GenerateHtmlReport() => null;
        public string AllocateUtteranceId() => $"u{Interlocked.Increment(ref _u):000}";
        public int Count(string eventType) => _events.Count(e => string.Equals(e, eventType, StringComparison.Ordinal));
    }

    private sealed class SpecTrackingModel(Action onSpecStart, Func<string, string> onStream) : IAgentModelClient
    {
        private ulong _gen;
        public bool SupportsSpeculativeResponses => true;
        public ulong? ReserveResponseGeneration() => Interlocked.Increment(ref _gen);
        public Task<Guid?> StartSpeculativeResponseAsync(ModelTurnRequest request, CancellationToken ct = default)
        {
            onSpecStart();
            return Task.FromResult<Guid?>(Guid.NewGuid());
        }
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct) =>
            StreamTurnAsync(request, onTextDelta, null, ct);
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, ulong? responseGeneration, CancellationToken ct)
        {
            string txt = onStream(request.UserText);
            onTextDelta(txt);
            return Task.FromResult(new ModelTurnOutcome(txt, $"r-{responseGeneration ?? 0}", "completed", CompletedCleanly: true, ResponseGeneration: responseGeneration));
        }
        public void ResetConversation() { }
    }

    private sealed class SimpleDesktopEnv : IDesktopEnvironment
    {
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWin";
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        private static CapturedFrame MakeFrame() => new(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1000, 500, new PixelRect(0, 0, 1000, 500), 1, 1001, "TestApp", "TestWin");
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) => Task.FromResult(MakeFrame());
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) => Task.FromResult((MakeFrame(), true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class SimpleOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) => Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => "none";
    }

    private sealed class SimpleArchive : IScreenArchive
    {
        private int _s;
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => Interlocked.Increment(ref _s);
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class SimpleMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => string.Empty;
    }
}
