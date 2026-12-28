using System.Buffers.Binary;
using System.Text.Json;
using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Deterministic offline test suite for macOS PR #48 (Stepped 220ms Smart-Turn Early Probe +
/// Partial ASR Shadow Telemetry + P1/P2 adversarial review fixes) and PR #51 (Voice Live v1
/// <c>intermediate</c> wire parsing + <see cref="StreamingPartialTranscriptBuffer"/> + interleaved guard).
/// </summary>
public static class SteppedSmartTurnAndPartialShadowTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        RunSteppedSmartTurn220msTests(check);
        RunSteppedSmartTurnNearFieldAndGuardTests(check);
        RunEnvConfigEarlySmartTurnTests(check);
        RunPartialAsrShadowEvaluatorTests(check);
        await RunEndToEndSteppedAndShadowTelemetryTestsAsync(check);
        await RunSpeechResumptionAndOverlappingTurnsTestsAsync(check);
        await RunStaleCommittedItemIdRegressionTestsAsync(check);
        await RunServerVadOverlappingCompletedTestsAsync(check);
        await RunLockedStablePartialRevisedTestsAsync(check);
        await RunFailedUnboundItemIdFifoTestsAsync(check);
        RunStreamingPartialTranscriptBufferTests(check);
        RunVoiceLiveV1IntermediateWireParsingTests(check);
        await RunVoiceLiveIntermediateShadowTrackerTestsAsync(check);
        RunVoicePartialTranscriptTrackerAndInterleavedGuardTests(check);
    }

    // MARK: - 1. Stepped Smart-Turn Early Endpointing (220ms vs Standard >= 360ms)

    private static void RunSteppedSmartTurn220msTests(Action<bool, string> check)
    {
        // 1a. Commits early at exact 220ms ONLY when prob >= 0.92
        {
            var predictor = new SequencePredictor([0.92], inferenceMs: 7.5);
            var cfg = new HybridVadConfiguration
            {
                SampleRate = 24_000,
                SpeechStartThreshold = 0.02,
                SpeechStopThreshold = 0.01,
                SilenceDurationMs = 600,
                MinSpeechMs = 120,
                PreRollChunks = 1,
                MinOnsetFrames = 2,
                SmartTurnProbeSilenceMs = 360,
                SmartTurnRecheckIntervalMs = 150,
                SmartTurnThreshold = 0.50,
                SmartTurnMaxSilenceMs = 1200,
                MinUtterancePeakRms = 0.015,
                EarlySmartTurnMinSilenceMs = 220,
                EarlySmartTurnThreshold = 0.92
            };
            var vad = new HybridVoiceActivityDetector(cfg, predictor: predictor);
            byte[] speech = MakeSinePcm16(20, 0.06);
            byte[] floor = MakeSinePcm16(20, 0.002);

            for (int i = 0; i < 8; i++) _ = vad.Process(speech); // 160ms speech
            bool speakingOk = vad.IsSpeaking;

            bool noEarlyBefore220 = true;
            for (int step = 1; step <= 10; step++) // 20..200ms
            {
                var d = vad.Process(floor);
                if (d.ShouldCommit || d.SmartTurnProbe is not null)
                    noEarlyBefore220 = false;
            }
            bool zeroCallsBefore220 = predictor.CallCount == 0;

            var commit = vad.Process(floor); // 220ms
            check(speakingOk && noEarlyBefore220 && zeroCallsBefore220 &&
                  predictor.CallCount == 1 &&
                  commit.DidEndSpeech && commit.ShouldCommit &&
                  commit.SmartTurnProbe is { Decision: "commit", EarlySteppedCommit: true } &&
                  Math.Abs(commit.SmartTurnProbe.TrailingSilenceMs - 220.0) < 0.1 &&
                  Math.Abs((commit.SmartTurnProbe.Probability ?? -1) - 0.92) < 1e-6 &&
                  Math.Abs((commit.EndpointLatencyMs ?? -1) - 227.5) < 0.1,
                "PR48: Stepped Smart-Turn commits early at exact 220ms when prob >= 0.92");
        }

        // 1b. prob=0.80 holds at 220ms, does NOT commit across 220..340ms, commits at standard 360ms
        {
            var predictor = new SequencePredictor([0.80, 0.80], inferenceMs: 6.0);
            var cfg = new HybridVadConfiguration
            {
                SampleRate = 24_000,
                SpeechStartThreshold = 0.02,
                SpeechStopThreshold = 0.01,
                SilenceDurationMs = 600,
                MinSpeechMs = 120,
                PreRollChunks = 1,
                MinOnsetFrames = 2,
                SmartTurnProbeSilenceMs = 360,
                SmartTurnRecheckIntervalMs = 150,
                SmartTurnThreshold = 0.50,
                SmartTurnMaxSilenceMs = 1200,
                MinUtterancePeakRms = 0.015,
                EarlySmartTurnMinSilenceMs = 220,
                EarlySmartTurnThreshold = 0.92
            };
            var vad = new HybridVoiceActivityDetector(cfg, predictor: predictor);
            byte[] speech = MakeSinePcm16(20, 0.06);
            byte[] floor = MakeSinePcm16(20, 0.002);

            for (int i = 0; i < 8; i++) _ = vad.Process(speech);

            bool heldAllEarly = true;
            bool sawEarlyHoldAt220 = false;
            for (int step = 1; step <= 17; step++) // 20..340ms
            {
                int ms = step * 20;
                var d = vad.Process(floor);
                if (d.ShouldCommit) heldAllEarly = false;
                if (ms == 220)
                    sawEarlyHoldAt220 = d.SmartTurnProbe is { Decision: "hold", EarlySteppedCommit: false };
            }
            bool oneCallBefore360 = predictor.CallCount == 1;

            var standardCommit = vad.Process(floor); // 360ms
            check(heldAllEarly && sawEarlyHoldAt220 && oneCallBefore360 &&
                  predictor.CallCount == 2 &&
                  standardCommit.ShouldCommit &&
                  standardCommit.SmartTurnProbe is { Decision: "commit", EarlySteppedCommit: false } &&
                  Math.Abs(standardCommit.SmartTurnProbe.TrailingSilenceMs - 360.0) < 0.1,
                "PR48: prob=0.80 holds at 220ms (never commits 220..340ms) and commits at standard 360ms with EarlySteppedCommit=false");
        }

        // 1c. PR #86 Default 40ms cadence: comma pauses (240..360ms) hold cleanly;
        // Case A (0.95 -> 400ms early), Case B (0.80 -> 480ms standard), Case C (hesitant 0.25/0.30/0.72 -> 640ms)
        {
            byte[] speech = MakeSinePcm16(40, 0.06);
            byte[] floor = MakeSinePcm16(40, 0.002);

            var fastVad = new HybridVoiceActivityDetector(HybridVadConfiguration.Default, predictor: new SequencePredictor([0.95], 9.0));
            for (int i = 0; i < 4; i++) _ = fastVad.Process(speech);
            bool pre400NoCommit = true;
            for (int i = 0; i < 9; i++) if (fastVad.Process(floor).ShouldCommit) pre400NoCommit = false; // 40..360ms comma pauses hold!
            var earlyD = fastVad.Process(floor); // 400ms (>= 380ms early stepped threshold)
            bool caseA = pre400NoCommit && earlyD.ShouldCommit &&
                         earlyD.SmartTurnProbe is { EarlySteppedCommit: true } &&
                         Math.Abs(earlyD.SmartTurnProbe.TrailingSilenceMs - 400.0) < 0.1;

            var stdVad = new HybridVoiceActivityDetector(HybridVadConfiguration.Default, predictor: new SequencePredictor([0.80, 0.80], 9.0));
            for (int i = 0; i < 4; i++) _ = stdVad.Process(speech);
            bool pre480NoCommit = true;
            for (int i = 0; i < 11; i++) if (stdVad.Process(floor).ShouldCommit) pre480NoCommit = false;
            var stdD = stdVad.Process(floor); // 480ms standard probe
            bool caseB = pre480NoCommit && stdD.ShouldCommit &&
                         stdD.SmartTurnProbe is { EarlySteppedCommit: false } &&
                         Math.Abs(stdD.SmartTurnProbe.TrailingSilenceMs - 480.0) < 0.1;

            var hesVad = new HybridVoiceActivityDetector(HybridVadConfiguration.Default, predictor: new SequencePredictor([0.25, 0.30, 0.72], 9.0));
            for (int i = 0; i < 4; i++) _ = hesVad.Process(speech);
            double? hesCommitMs = null;
            bool hesEarlyFlag = true;
            for (int step = 1; step <= 20; step++)
            {
                var d = hesVad.Process(floor);
                if (d.ShouldCommit)
                {
                    hesCommitMs = step * 40.0;
                    hesEarlyFlag = d.SmartTurnProbe?.EarlySteppedCommit ?? true;
                    break;
                }
            }
            bool caseC = hesCommitMs == 560.0 && !hesEarlyFlag;

            check(caseA && caseB && caseC,
                "PR48+PR86+PR113: Default 40ms cadence holds 240-360ms comma pauses, commits early at 400ms (0.95>=0.91), standard at 480ms (0.80), and hesitant pause at 560ms (80ms recheck)");
        }
    }

    private static void RunSteppedSmartTurnNearFieldAndGuardTests(Action<bool, string> check)
    {
        byte[] farField = MakeSinePcm16(40, 0.012);
        byte[] nearField = MakeSinePcm16(40, 0.060);
        byte[] micFloor = MakeSinePcm16(40, 0.002);

        // P1 fix: weak start (RMS=0.012 < 0.015) defers early probe to standard 480ms (never early-cleared at 380..440ms)
        var probs = Enumerable.Repeat(0.92f, 4).Concat(Enumerable.Repeat(0.04f, 12)).ToList();
        var silero = new StubSpeechDetector(probs);
        var highConfPred = new SequencePredictor([0.98], 5.0);
        var vad = new HybridVoiceActivityDetector(HybridVadConfiguration.Default, predictor: highConfPred, speechDetector: silero);

        for (int i = 0; i < 4; i++) _ = vad.Process(farField);
        bool stayedActiveTo440 = true;
        for (int step = 1; step <= 11; step++) // 40..440ms
        {
            var d = vad.Process(micFloor);
            if (d.DidEndSpeech || d.ShouldCommit || d.ShouldClearBuffer || !d.IsSpeaking)
                stayedActiveTo440 = false;
        }
        bool zeroWastedEarlyCalls = highConfPred.CallCount == 0;
        var farEnd = vad.Process(micFloor); // 480ms
        bool deferredRejectOk = stayedActiveTo440 && zeroWastedEarlyCalls && highConfPred.CallCount == 1 &&
                                farEnd is { DidEndSpeech: true, ShouldCommit: false, ShouldClearBuffer: true, RejectedAsFarField: true } &&
                                farEnd.SmartTurnProbe is { Decision: "far_field_rejected", EarlySteppedCommit: false };

        // Quiet 160ms start (0.012) -> 400ms pause (NOT cleared!) -> loud continuation (0.06) -> early commit at 400ms!
        var contProbs = Enumerable.Repeat(0.90f, 4)
            .Concat(Enumerable.Repeat(0.04f, 10))
            .Concat(Enumerable.Repeat(0.95f, 4))
            .Concat(Enumerable.Repeat(0.04f, 10)).ToList();
        var contVad = new HybridVoiceActivityDetector(
            HybridVadConfiguration.Default,
            predictor: new SequencePredictor([0.96], 5.0),
            speechDetector: new StubSpeechDetector(contProbs));
        for (int i = 0; i < 4; i++) _ = contVad.Process(farField);
        bool survivedPause = true;
        for (int i = 0; i < 10; i++)
        {
            var d = contVad.Process(micFloor);
            if (!d.IsSpeaking || d.ShouldClearBuffer) survivedPause = false;
        }
        for (int i = 0; i < 4; i++) _ = contVad.Process(nearField);
        for (int i = 0; i < 9; i++) _ = contVad.Process(micFloor);
        var loudCommit = contVad.Process(micFloor); // 400ms
        bool promotedEarlyOk = survivedPause && loudCommit.ShouldCommit && loudCommit.SmartTurnProbe is { EarlySteppedCommit: true };

        // Short burst < MinSpeechMs never runs early Smart-Turn
        var shortPred = new SequencePredictor([0.99], 5.0);
        var shortVad = new HybridVoiceActivityDetector(HybridVadConfiguration.Default, predictor: shortPred);
        _ = shortVad.Process(nearField);
        _ = shortVad.Process(nearField); // 80ms < 120ms
        for (int i = 0; i < 15; i++) _ = shortVad.Process(micFloor);
        bool shortZeroCalls = shortPred.CallCount == 0;

        // ActiveTurnBargeInGuard preserved
        var guard = new ActiveTurnBargeInGuard();
        var nearMetrics = new SpeechUtteranceMetrics(0.06, 0.05, 160, 4);
        var coworkerMetrics = new SpeechUtteranceMetrics(0.018, 0.015, 400, 10);
        bool guardOk = guard.Evaluate("stop", nearMetrics) is { ShouldAllow: true, Reason: "explicit_control_command" } &&
                       guard.Evaluate("let us review the deployment schedule", coworkerMetrics) is { ShouldAllow: false, Reason: "low_energy_during_active_turn" };

        check(deferredRejectOk && promotedEarlyOk && shortZeroCalls && guardOk,
            "PR48+PR86 P1: Weak start defers early probe to 480ms (survives 400ms pause to promote loudly), minSpeech & ActiveTurnBargeInGuard preserved");
    }

    private static void RunEnvConfigEarlySmartTurnTests(Action<bool, string> check)
    {
        bool defaultsOk =
            SkydiveEnvConfig.ResolveSmartTurnProbeSilenceMs(_ => null) == 480 &&
            SkydiveEnvConfig.ResolveSmartTurnRecheckIntervalMs(_ => null) == 80 &&
            SkydiveEnvConfig.ResolveSmartTurnEarlyMinSilenceMs(_ => null) == 380 &&
            Math.Abs(SkydiveEnvConfig.ResolveSmartTurnEarlyThreshold(_ => null) - 0.91) < 1e-9 &&
            !SkydiveEnvConfig.ResolveSmartTurnShadowProbesEnabled(_ => null) &&
            SkydiveEnvConfig.ResolveSmartTurnProbeSilenceMsOverride(_ => null) is null &&
            SkydiveEnvConfig.ResolveSmartTurnRecheckIntervalMsOverride(_ => null) is null &&
            SkydiveEnvConfig.ResolveSmartTurnEarlyMinSilenceMsOverride(_ => null) is null &&
            SkydiveEnvConfig.ResolveSmartTurnEarlyThresholdOverride(_ => null) is null &&
            SkydiveEnvConfig.ResolveSmartTurnShadowProbesEnabledOverride(_ => null) is null;

        Func<string, string?> customEnv = k => k switch
        {
            SkydiveEnvConfig.SmartTurnProbeSilenceMsEnvVar => "520",
            SkydiveEnvConfig.SmartTurnEarlyMinSilenceMsEnvVar => "260",
            SkydiveEnvConfig.SmartTurnEarlyThresholdEnvVar => "0.96",
            _ => null
        };
        using var customClient = new PersistentVoiceClient(
            vadConfiguration: HybridVadConfiguration.Default,
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            envReader: customEnv,
            outboundSenderOverride: _ => { });
        bool customOk =
            customClient.CurrentVadConfiguration is { SmartTurnProbeSilenceMs: 520, EarlySmartTurnMinSilenceMs: 260 } &&
            Math.Abs(customClient.CurrentVadConfiguration.EarlySmartTurnThreshold - 0.96) < 1e-9 &&
            customClient.CurrentVadConfiguration.HasEarlySteppedProbe;

        bool allDisableTokensZero = new[] { "0", "off", "false", "none", "disabled" }
            .All(tok => SkydiveEnvConfig.ResolveSmartTurnEarlyMinSilenceMs(k =>
                k == SkydiveEnvConfig.SmartTurnEarlyMinSilenceMsEnvVar ? tok : null) == 0);
        using var disabledClient = new PersistentVoiceClient(
            vadConfiguration: HybridVadConfiguration.Default,
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            envReader: k => k == SkydiveEnvConfig.SmartTurnEarlyMinSilenceMsEnvVar ? "off" : null,
            outboundSenderOverride: _ => { });
        bool disabledOk = allDisableTokensZero &&
                          disabledClient.CurrentVadConfiguration is { EarlySmartTurnMinSilenceMs: 0, HasEarlySteppedProbe: false };

        check(defaultsOk && customOk && disabledOk,
            "PR48: SkydiveEnvConfig parses SKYDIVE_SMART_TURN_EARLY_MIN_SILENCE_MS/THRESHOLD overrides & disable flags into PersistentVoiceClient");
    }

    // MARK: - 2. Pure Partial ASR Shadow Evaluator

    private static void RunPartialAsrShadowEvaluatorTests(Action<bool, string> check)
    {
        bool normOk =
            PartialASRShadowEvaluator.Normalize("  Open   Safari! ") == "open safari" &&
            PartialASRShadowEvaluator.Normalize("Open Safari.") == "open safari" &&
            PartialASRShadowEvaluator.Normalize("don't stop...") == "dont stop" &&
            PartialASRShadowEvaluator.Normalize("打开日历，查看明天会议。") == "打开日历查看明天会议" &&
            PartialASRShadowEvaluator.Normalize("打开日历查看明天会议") == "打开日历查看明天会议" &&
            PartialASRShadowEvaluator.Normalize("-5") != PartialASRShadowEvaluator.Normalize("5") &&
            PartialASRShadowEvaluator.Normalize("C++") != PartialASRShadowEvaluator.Normalize("C") &&
            PartialASRShadowEvaluator.Normalize("C#") != PartialASRShadowEvaluator.Normalize("C") &&
            PartialASRShadowEvaluator.Normalize("$100") != PartialASRShadowEvaluator.Normalize("100") &&
            PartialASRShadowEvaluator.Normalize("50%") != PartialASRShadowEvaluator.Normalize("50") &&
            PartialASRShadowEvaluator.Normalize("C++.") == PartialASRShadowEvaluator.Normalize("c++") &&
            PartialASRShadowEvaluator.Normalize("set volume to -5!") == PartialASRShadowEvaluator.Normalize("set volume to -5");

        var matching = PartialASRShadowEvaluator.Evaluate(
            new PartialASRShadowSnapshot(10.000, 10.220, 10.160, "  open   Safari "),
            "Open Safari.",
            10.470);
        bool matchOk = matching.HadStablePartial && matching.ExactMatch && matching.PrefixMatch && !matching.StablePartialRevised &&
                       Math.Abs((matching.CommitToFinalMs ?? -1) - 250.0) < 0.01 &&
                       Math.Abs((matching.LastVoicedToFinalMs ?? -1) - 470.0) < 0.01 &&
                       Math.Abs(matching.SpeculativeLeadMs - 310.0) < 0.01;

        var extended = PartialASRShadowEvaluator.Evaluate(
            new PartialASRShadowSnapshot(20.000, 20.240, 20.160, "打开日历"),
            "打开日历，查看明天会议。",
            20.500);
        bool extendedOk = extended.HadStablePartial && !extended.ExactMatch && extended.PrefixMatch &&
                          Math.Abs(extended.SpeculativeLeadMs - 340.0) < 0.01;

        var nearPrefix = PartialASRShadowEvaluator.Evaluate(
            new PartialASRShadowSnapshot(30.000, 30.240, null, "open safari browser"),
            "open safari browse",
            30.490);
        bool nearPrefixOk = !nearPrefix.HadStablePartial && !nearPrefix.ExactMatch && nearPrefix.PrefixMatch &&
                            Math.Abs(nearPrefix.SpeculativeLeadMs - 250.0) < 0.01;

        var modified = PartialASRShadowEvaluator.Evaluate(
            new PartialASRShadowSnapshot(40.000, 40.240, 40.180, "open chrome"),
            "close finder",
            40.540);
        bool modifiedOk = modified.HadStablePartial && !modified.ExactMatch && !modified.PrefixMatch &&
                          Math.Abs((modified.CommitToFinalMs ?? -1) - 300.0) < 0.01 &&
                          Math.Abs(modified.SpeculativeLeadMs - 360.0) < 0.01;

        var missing = PartialASRShadowEvaluator.Evaluate(
            new PartialASRShadowSnapshot(50.000, 50.220, null, null),
            "Open Safari.",
            50.520);
        bool missingOk = !missing.HadStablePartial && !missing.ExactMatch && !missing.PrefixMatch &&
                         Math.Abs((missing.CommitToFinalMs ?? -1) - 300.0) < 0.01 &&
                         Math.Abs((missing.LastVoicedToFinalMs ?? -1) - 520.0) < 0.01 &&
                         Math.Abs(missing.SpeculativeLeadMs - 0.0) < 0.01;

        check(normOk && matchOk && extendedOk && nearPrefixOk && modifiedOk && missingOk,
            "PR48 P2: PartialASRShadowEvaluator preserves math/code symbols (+,-,$,%,#) and evaluates exact/prefix/near/modified/missing cases");
    }

    // MARK: - 3. End-to-End PersistentVoiceClient Telemetry & P1/P2 Fixes

    private static async Task RunEndToEndSteppedAndShadowTelemetryTestsAsync(Action<bool, string> check)
    {
        var sink = new CapturingTelemetrySink();
        var outbound = new List<string>();
        var clock = new MockClock(100.0);
        var predictor = new SequencePredictor([0.95, 0.80, 0.80, 0.96], inferenceMs: 8.0);

        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration { SmartTurnProbeSilenceMs = 340, EarlySmartTurnMinSilenceMs = 220, EarlySmartTurnThreshold = 0.92 },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            turnPredictor: predictor,
            telemetry: sink,
            nowProvider: () => clock.Now,
            outboundSenderOverride: raw => outbound.Add(raw));

        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.created"}""");
        client.HandleServerEventJson("""{"type":"session.updated"}""");

        byte[] speech40 = MakeSinePcm16(40, 0.06);
        byte[] floor40 = MakeSinePcm16(40, 0.002);

        // Turn 1: stable matching partial + early stepped commit at 240ms
        for (int i = 0; i < 4; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(speech40); }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","transcript":"  open Safari  "}""");
        for (int i = 0; i < 6; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_t1"}""");
        clock.AdvanceMs(210);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_t1","transcript":"Open Safari."}""");

        // Turn 2: missing partial + standard commit at 360ms (holds at 240ms on prob=0.80)
        clock.AdvanceMs(500);
        for (int i = 0; i < 4; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(speech40); }
        for (int i = 0; i < 9; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_t2"}""");
        clock.AdvanceMs(180);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_t2","transcript":"打开设置"}""");

        // Turn 3: late modified partial (< 160ms unchanged before early commit)
        clock.AdvanceMs(500);
        for (int i = 0; i < 4; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(speech40); }
        for (int i = 0; i < 3; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","transcript":"open chrome"}""");
        for (int i = 0; i < 3; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_t3"}""");
        clock.AdvanceMs(250);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_t3","transcript":"Close Finder."}""");

        // Zero extra network requests: only session.update, append, and 3 commits
        var outTypes = outbound.Select(GetJsonType).ToList();
        bool outboundOk = outTypes.Count(t => t == "input_audio_buffer.commit") == 3 &&
                          outTypes.All(t => t is "session.update" or "input_audio_buffer.append" or "input_audio_buffer.commit");

        var probes = sink.ByEvent("smart_turn.probe");
        bool probesOk = probes.Count == 4 &&
                        Equals(probes[0]["early_stepped_commit"], true) &&
                        Approx(probes[0]["smart_turn_prob"], 0.95) &&
                        Approx(probes[0]["trailing_silence_ms"], 240.0) &&
                        Equals(probes[1]["decision"], "hold") &&
                        Equals(probes[1]["early_stepped_commit"], false) &&
                        Equals(probes[2]["decision"], "commit") &&
                        Equals(probes[2]["early_stepped_commit"], false) &&
                        Approx(probes[2]["trailing_silence_ms"], 360.0);

        var metrics = sink.ByEvent("vad.utterance_metrics");
        bool metricsOk = metrics.Count == 3 &&
                         Equals(metrics[0]["early_stepped_commit"], true) &&
                         Approx(metrics[0]["smart_turn_prob"], 0.95) &&
                         Approx(metrics[0]["trailing_silence_ms"], 240.0) &&
                         Equals(metrics[1]["early_stepped_commit"], false) &&
                         Approx(metrics[1]["trailing_silence_ms"], 360.0) &&
                         Equals(metrics[2]["early_stepped_commit"], true);

        var shadows = sink.ByEvent("voice.partial_shadow_eval");
        bool shadowsOk = shadows.Count == 3 &&
                         // Turn 1: stable matching partial
                         Equals(shadows[0]["had_stable_partial"], true) &&
                         Equals(shadows[0]["exact_match"], true) &&
                         Equals(shadows[0]["prefix_match"], true) &&
                         Approx(shadows[0]["commit_to_final_ms"], 210.0, 0.5) &&
                         Approx(shadows[0]["last_voiced_to_final_ms"], 450.0, 0.5) &&
                         Approx(shadows[0]["speculative_lead_ms"], 290.0, 0.5) &&
                         // Turn 2: missing partial
                         Equals(shadows[1]["had_stable_partial"], false) &&
                         Equals(shadows[1]["exact_match"], false) &&
                         Approx(shadows[1]["commit_to_final_ms"], 180.0, 0.5) &&
                         Approx(shadows[1]["last_voiced_to_final_ms"], 540.0, 0.5) &&
                         Approx(shadows[1]["speculative_lead_ms"], 0.0, 0.1) &&
                         // Turn 3: late modified partial (lead falls back to commit_to_final_ms = 250ms)
                         Equals(shadows[2]["had_stable_partial"], false) &&
                         Equals(shadows[2]["exact_match"], false) &&
                         Approx(shadows[2]["commit_to_final_ms"], 250.0, 0.5) &&
                         Approx(shadows[2]["last_voiced_to_final_ms"], 490.0, 0.5) &&
                         Approx(shadows[2]["speculative_lead_ms"], 250.0, 0.5);

        check(outboundOk && probesOk && metricsOk && shadowsOk,
            "PR48: End-to-end PersistentVoiceClient emits smart_turn.probe, vad.utterance_metrics & voice.partial_shadow_eval with zero extra network requests");
    }

    private static async Task RunSpeechResumptionAndOverlappingTurnsTestsAsync(Action<bool, string> check)
    {
        var sink = new CapturingTelemetrySink();
        var clock = new MockClock(200.0);
        var predictor = new SequencePredictor([0.20, 0.95, 0.96], inferenceMs: 5.0);

        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration { SmartTurnProbeSilenceMs = 340, EarlySmartTurnMinSilenceMs = 220, EarlySmartTurnThreshold = 0.92 },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            turnPredictor: predictor,
            telemetry: sink,
            nowProvider: () => clock.Now,
            outboundSenderOverride: _ => { });

        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.created"}""");
        client.HandleServerEventJson("""{"type":"session.updated"}""");

        byte[] speech40 = MakeSinePcm16(40, 0.06);
        byte[] floor40 = MakeSinePcm16(40, 0.002);

        // Turn 1 part 1: mid-sentence pause holds on prob=0.20
        for (int i = 0; i < 4; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(speech40); }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","transcript":"open"}""");
        for (int i = 0; i < 6; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }

        // Resume speaking -> clears mid-sentence stability!
        for (int i = 0; i < 3; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(speech40); }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","transcript":"open safari"}""");
        for (int i = 0; i < 6; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_u1"}""");

        // Turn 2 commits BEFORE Turn 1 completes
        for (int i = 0; i < 4; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(speech40); }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","transcript":"打开日历"}""");
        for (int i = 0; i < 6; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_u2"}""");

        clock.AdvanceMs(100);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_u1","transcript":"Open Safari."}""");
        clock.AdvanceMs(100);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_u2","transcript":"打开日历。"}""");

        var shadows = sink.ByEvent("voice.partial_shadow_eval");
        bool ok = shadows.Count == 2 &&
                  Equals(shadows[0]["had_stable_partial"], true) &&
                  Equals(shadows[0]["exact_match"], true) &&
                  Approx(shadows[0]["commit_to_final_ms"], 500.0, 0.5) &&
                  Approx(shadows[0]["last_voiced_to_final_ms"], 740.0, 0.5) &&
                  Approx(shadows[0]["speculative_lead_ms"], 580.0, 0.5) &&
                  Equals(shadows[1]["had_stable_partial"], true) &&
                  Equals(shadows[1]["exact_match"], true) &&
                  Approx(shadows[1]["commit_to_final_ms"], 200.0, 0.5) &&
                  Approx(shadows[1]["last_voiced_to_final_ms"], 440.0, 0.5) &&
                  Approx(shadows[1]["speculative_lead_ms"], 280.0, 0.5);

        check(ok, "PR48: Speech resumption clears mid-sentence partial stability and overlapping turns stay isolated");
    }

    private static async Task RunStaleCommittedItemIdRegressionTestsAsync(Action<bool, string> check)
    {
        var sink = new CapturingTelemetrySink();
        var clock = new MockClock(300.0);
        var predictor = new SequencePredictor([0.95, 0.96], inferenceMs: 5.0);

        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration { SmartTurnProbeSilenceMs = 340, EarlySmartTurnMinSilenceMs = 220, EarlySmartTurnThreshold = 0.92 },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            turnPredictor: predictor,
            telemetry: sink,
            nowProvider: () => clock.Now,
            outboundSenderOverride: _ => { });

        var emittedIntermediates = new List<(string Text, string? ItemId)>();
        client.IntermediateHypothesisReceived += (t, id) => emittedIntermediates.Add((t, id));

        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.created"}""");
        client.HandleServerEventJson("""{"type":"session.updated"}""");

        byte[] speech40 = MakeSinePcm16(40, 0.06);
        byte[] floor40 = MakeSinePcm16(40, 0.002);

        // Utterance 1 commits as item_1
        for (int i = 0; i < 4; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(speech40); }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_1","intermediate":"first turn"}""");
        for (int i = 0; i < 6; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_1"}""");

        // Utterance 2 starts speaking; receives delta("open") + intermediate(" safari") AND stale late item_1 partials!
        for (int i = 0; i < 4; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(speech40); }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_2","delta":"open"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_2","intermediate":" safari"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_1","intermediate":"stale first turn override"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_1","delta":" corrupted"}""");

        for (int i = 0; i < 6; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_2"}""");

        clock.AdvanceMs(150);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_1","transcript":"First turn."}""");
        clock.AdvanceMs(50);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_2","transcript":"Open Safari."}""");

        var shadows = sink.ByEvent("voice.partial_shadow_eval");
        bool staleDroppedFromEvents = emittedIntermediates.All(e => e.Text != "stale first turn override");
        bool ok = shadows.Count == 2 && staleDroppedFromEvents &&
                  Equals(shadows[1]["had_stable_partial"], true) &&
                  Equals(shadows[1]["stable_partial_revised"], false) &&
                  Equals(shadows[1]["exact_match"], true) &&
                  Equals(shadows[1]["prefix_match"], true);

        check(ok, "PR48 P1: Stale committed item_id intermediate/delta events never contaminate next utterance shadow state");
    }

    private static async Task RunServerVadOverlappingCompletedTestsAsync(Action<bool, string> check)
    {
        var sink = new CapturingTelemetrySink();
        var clock = new MockClock(400.0);

        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration { SmartTurnProbeSilenceMs = 340, EarlySmartTurnMinSilenceMs = 220, EarlySmartTurnThreshold = 0.92 },
            turnDetectionMode: AzureTurnDetectionMode.ServerVad,
            telemetry: sink,
            nowProvider: () => clock.Now,
            outboundSenderOverride: _ => { })
        {
            IdleDormancyTimeout = TimeSpan.FromMilliseconds(120)
        };

        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.created"}""");
        client.HandleServerEventJson("""{"type":"session.updated"}""");

        // U1 speaks and stops
        client.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started"}""");
        clock.AdvanceMs(100);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","intermediate":"hello"}""");
        clock.AdvanceMs(200);
        client.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped"}""");
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"srv_1"}""");

        // U2 begins speaking BEFORE U1's completed arrives
        clock.AdvanceMs(40);
        client.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started"}""");

        // U1 completed arrives mid-U2: must NOT clear ServerVadSpeechActive or trigger dormancy!
        clock.AdvanceMs(40);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"srv_1","transcript":"Hello."}""");

        await Task.Delay(180);
        bool stayedReadyDuringU2 = client.ConnectionState == VoiceConnectionState.Ready && client.ServerVadSpeechActive;

        // U2 partial arrives AFTER U1 completed -> must still track into U2's activeShadow
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","intermediate":"open safari"}""");
        clock.AdvanceMs(200);
        client.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped"}""");
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"srv_2"}""");
        clock.AdvanceMs(160);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"srv_2","transcript":"Open Safari."}""");

        var shadows = sink.ByEvent("voice.partial_shadow_eval");
        bool ok = stayedReadyDuringU2 && shadows.Count == 2 &&
                  Equals(shadows[1]["had_stable_partial"], true) &&
                  Equals(shadows[1]["exact_match"], true) &&
                  Approx(shadows[1]["commit_to_final_ms"], 160.0, 0.5);

        check(ok, "PR48 P1: Overlapping ServerVAD completed never clears serverVADSpeechActive or arms dormancy during U2");
    }

    private static async Task RunLockedStablePartialRevisedTestsAsync(Action<bool, string> check)
    {
        var sink = new CapturingTelemetrySink();
        var clock = new MockClock(500.0);
        var predictor = new SequencePredictor([0.95], inferenceMs: 6.0);

        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration { SmartTurnProbeSilenceMs = 340, EarlySmartTurnMinSilenceMs = 220, EarlySmartTurnThreshold = 0.92 },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            turnPredictor: predictor,
            telemetry: sink,
            nowProvider: () => clock.Now,
            outboundSenderOverride: _ => { });

        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.created"}""");
        client.HandleServerEventJson("""{"type":"session.updated"}""");

        byte[] speech40 = MakeSinePcm16(40, 0.06);
        byte[] floor40 = MakeSinePcm16(40, 0.002);

        for (int i = 0; i < 4; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(speech40); }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","intermediate":"open chrome"}""");

        // 4 x 40ms = 160ms silence -> locks firstStablePartialAt = 500.320, stablePartialText = "open chrome"
        for (int i = 0; i < 4; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }

        // At 200ms silence (pre-commit), ASR revises partial to "open safari"!
        clock.AdvanceMs(40);
        await client.AppendAudioPcm16Async(floor40);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","intermediate":"open safari"}""");

        // 6th silence frame (240ms) -> early commit
        clock.AdvanceMs(40);
        await client.AppendAudioPcm16Async(floor40);
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_rev"}""");

        clock.AdvanceMs(220);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_rev","transcript":"Open Safari."}""");

        var shadows = sink.ByEvent("voice.partial_shadow_eval");
        bool ok = shadows.Count == 1 &&
                  Equals(shadows[0]["had_stable_partial"], true) &&
                  Equals(shadows[0]["stable_partial_revised"], true) &&
                  Equals(shadows[0]["exact_match"], false) &&
                  Approx(shadows[0]["commit_to_final_ms"], 220.0, 0.5) &&
                  Approx(shadows[0]["speculative_lead_ms"], 300.0, 0.5);

        check(ok, "PR48 P1: Locked stable partial revised before commit preserves first snapshot and flags stable_partial_revised=true");
    }

    private static async Task RunFailedUnboundItemIdFifoTestsAsync(Action<bool, string> check)
    {
        var sink = new CapturingTelemetrySink();
        var clock = new MockClock(600.0);
        var predictor = new SequencePredictor([0.95, 0.96], inferenceMs: 5.0);

        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration { SmartTurnProbeSilenceMs = 340, EarlySmartTurnMinSilenceMs = 220, EarlySmartTurnThreshold = 0.92 },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            turnPredictor: predictor,
            telemetry: sink,
            nowProvider: () => clock.Now,
            outboundSenderOverride: _ => { });

        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.created"}""");
        client.HandleServerEventJson("""{"type":"session.updated"}""");

        byte[] speech40 = MakeSinePcm16(40, 0.06);
        byte[] floor40 = MakeSinePcm16(40, 0.002);

        // Turn 1 commits, then fails with an unbound item_id (no prior input_audio_buffer.committed)
        for (int i = 0; i < 4; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(speech40); }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","intermediate":"wrong turn"}""");
        for (int i = 0; i < 6; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.failed","item_id":"item_unbound_fail","error":{"code":"transcription_failed","message":"Failed"}}""");

        // Turn 2 commits normally and must bind to its OWN shadow snapshot (NOT Turn 1's!)
        clock.AdvanceMs(200);
        for (int i = 0; i < 4; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(speech40); }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","intermediate":"C++ -5"}""");
        for (int i = 0; i < 6; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_good_2"}""");
        clock.AdvanceMs(190);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_good_2","transcript":"C++ -5."}""");

        var shadows = sink.ByEvent("voice.partial_shadow_eval");
        bool ok = shadows.Count == 1 &&
                  Equals(shadows[0]["had_stable_partial"], true) &&
                  Equals(shadows[0]["exact_match"], true) &&
                  Approx(shadows[0]["commit_to_final_ms"], 190.0, 0.5);

        check(ok, "PR48 P2: Failed event with unbound item_id pops pendingCommitEntries FIFO so subsequent turn aligns cleanly");
    }

    // MARK: - 4. PR #51 StreamingPartialTranscriptBuffer, Voice Live v1 Intermediate Parsing & Interleaved Guard

    private static void RunStreamingPartialTranscriptBufferTests(Action<bool, string> check)
    {
        var buffer = new StreamingPartialTranscriptBuffer();
        bool emptyStart = buffer.IsEmpty && buffer.CombinedText == string.Empty;

        string r1 = buffer.ApplyDelta("打开");
        bool afterDelta = r1 == "打开" && buffer.ConfirmedPrefix == "打开" && buffer.ProvisionalSuffix == "";

        string r2 = buffer.ApplyIntermediate("日历");
        bool afterInter = r2 == "打开日历" && buffer.ConfirmedPrefix == "打开" && buffer.ProvisionalSuffix == "日历";

        // intermediate("") clears ONLY provisionalSuffix while preserving confirmedPrefix
        string r3 = buffer.ApplyIntermediate("");
        bool afterClearProvisional = r3 == "打开" && buffer.ConfirmedPrefix == "打开" && buffer.ProvisionalSuffix == "";

        // Leading space preservation & consecutive intermediate replacement
        buffer.Reset();
        bool afterReset = buffer.IsEmpty;
        string r4 = buffer.ApplyDelta("open");
        string r5 = buffer.ApplyIntermediate(" safari");
        string r6 = buffer.ApplyIntermediate(" settings");
        bool spacingOk = r4 == "open" && r5 == "open safari" && r6 == "open settings" &&
                         buffer.ConfirmedPrefix == "open" && buffer.ProvisionalSuffix == " settings";

        // Next delta supersedes prior provisionalSuffix without double-duplicating
        buffer.Reset();
        string r7 = buffer.ApplyIntermediate("open saf");
        string r8 = buffer.ApplyDelta("open");
        bool clearedProvisionalAfterDelta = buffer.ConfirmedPrefix == "open" && buffer.ProvisionalSuffix == "";
        string r9 = buffer.ApplyIntermediate(" safari");
        bool supersedeOk = r7 == "open saf" && r8 == "open" && clearedProvisionalAfterDelta &&
                           r9 == "open safari" && buffer.ProvisionalSuffix == " safari";

        check(emptyStart && afterDelta && afterInter && afterClearProvisional && afterReset && spacingOk && supersedeOk,
            "PR51: StreamingPartialTranscriptBuffer maintains confirmedPrefix + provisionalSuffix transitions cleanly");
    }

    private static void RunVoiceLiveV1IntermediateWireParsingTests(Action<bool, string> check)
    {
        var sink = new CapturingTelemetrySink();
        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration { SmartTurnProbeSilenceMs = 340, EarlySmartTurnMinSilenceMs = 220, EarlySmartTurnThreshold = 0.92 },
            turnDetectionMode: AzureTurnDetectionMode.ManualCommit,
            telemetry: sink,
            outboundSenderOverride: _ => { });

        var events = new List<(string Kind, string Text, string? ItemId)>();
        client.IntermediateHypothesisReceived += (t, id) => events.Add(("inter", t, id));
        client.DeltaReceived += (t, id) => events.Add(("delta", t, id));
        client.TranscriptionErrorReceived += (code, _, id) => events.Add(("err", code ?? "", id));

        // 1. Exact Voice Live v1 server wire JSON using `intermediate` (NO `transcript` key)
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_1","intermediate":"打开日历"}""");
        // 2. Explicit empty `intermediate` MUST emit "" (never dropped and NEVER falls back to `transcript`)
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_1","intermediate":"","transcript":"should_be_ignored"}""");
        // 3. Leading spaces in `intermediate` after a delta MUST be preserved verbatim
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_2","delta":"open"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_2","intermediate":" safari"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_2","intermediate":" settings"}""");
        // 4. Whitespace-only `intermediate` normalizes to "" to clear provisional suffix cleanly
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_2","intermediate":"   "}""");
        // 5. Legacy fallback works ONLY when `intermediate` key is absent
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_3","transcript":"  legacy fallback  "}""");
        // 6. Error event carries item_id
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.failed","item_id":"item_4","error":{"code":"audio_too_short","message":"Buffer too short"}}""");

        var expected = new (string, string, string?)[]
        {
            ("inter", "打开日历", "item_1"),
            ("inter", "", "item_1"),
            ("delta", "open", "item_2"),
            ("inter", " safari", "item_2"),
            ("inter", " settings", "item_2"),
            ("inter", "", "item_2"),
            ("inter", "legacy fallback", "item_3"),
            ("err", "audio_too_short", "item_4")
        };

        check(events.SequenceEqual(expected),
            "PR51: Voice Live v1 intermediate parsing prioritizes json[intermediate], preserves leading spaces & explicit empty clear, and carries ItemId");

        events.Clear();
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_5","delta":"\ufffd"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_5","delta":"open \ufffd calendar  📅"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_5","intermediate":" 明\ufffd天\n第二行"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_5","transcript":"\ufffd"}""");
        var repairs = sink.ByEvent("voice.asr_replacement_chars_removed");
        check(events.Select(e => e.Text).SequenceEqual(["open calendar  📅", " 明天\n第二行", ""]) &&
              repairs.Count == 4 && repairs.All(f => f.Count == 2 && f["count"] is 1 && f["kind"] is "delta" or "intermediate"),
            "Replacement-only deltas drop, fallback retracts, and repairs preserve spacing, CJK, emoji and line breaks without logging text");
    }

    private static async Task RunVoiceLiveIntermediateShadowTrackerTestsAsync(Action<bool, string> check)
    {
        var sink = new CapturingTelemetrySink();
        var clock = new MockClock(700.0);
        var predictor = new SequencePredictor([0.95, 0.95, 0.95, 0.95, 0.95], inferenceMs: 5.0);

        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration { SmartTurnProbeSilenceMs = 340, EarlySmartTurnMinSilenceMs = 220, EarlySmartTurnThreshold = 0.92 },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            turnPredictor: predictor,
            telemetry: sink,
            nowProvider: () => clock.Now,
            outboundSenderOverride: _ => { });

        var intermediates = new List<string>();
        client.IntermediateHypothesisReceived += (t, _) => intermediates.Add(t);

        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.created"}""");
        client.HandleServerEventJson("""{"type":"session.updated"}""");

        byte[] speech40 = MakeSinePcm16(40, 0.06);
        byte[] floor40 = MakeSinePcm16(40, 0.002);

        // Turn 1: wire `intermediate` only
        for (int i = 0; i < 4; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(speech40); }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_1","intermediate":"打开日历"}""");
        for (int i = 0; i < 6; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_1"}""");
        clock.AdvanceMs(150);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_1","transcript":"打开日历"}""");

        // Turn 2: delta("打开") + intermediate("日历") -> "打开日历"
        clock.AdvanceMs(200);
        for (int i = 0; i < 4; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(speech40); }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_2","delta":"打开"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_2","intermediate":"日历"}""");
        for (int i = 0; i < 6; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_2"}""");
        clock.AdvanceMs(150);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_2","transcript":"打开日历。"}""");

        // Turn 3: delta("打开") + intermediate("日历") + intermediate("") -> "打开"
        clock.AdvanceMs(200);
        for (int i = 0; i < 4; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(speech40); }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_3","delta":"打开"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_3","intermediate":"日历"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_3","intermediate":""}""");
        for (int i = 0; i < 6; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_3"}""");
        clock.AdvanceMs(150);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_3","transcript":"打开"}""");

        // Turn 4: intermediate("open saf") -> delta("open") -> intermediate(" safari") -> intermediate(" settings") -> "open settings"
        clock.AdvanceMs(200);
        for (int i = 0; i < 4; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(speech40); }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_4","intermediate":"open saf"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_4","delta":"open"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_4","intermediate":" safari"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_4","intermediate":" settings"}""");
        for (int i = 0; i < 6; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_4"}""");
        clock.AdvanceMs(150);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_4","transcript":"Open settings."}""");

        // Turn 5: sole intermediate retracted via "" leaves no stale hypothesis
        clock.AdvanceMs(200);
        for (int i = 0; i < 4; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(speech40); }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_5","intermediate":"noise"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_5","intermediate":""}""");
        for (int i = 0; i < 6; i++) { clock.AdvanceMs(40); await client.AppendAudioPcm16Async(floor40); }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_5"}""");
        clock.AdvanceMs(150);
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_5","transcript":"打开终端"}""");

        var shadows = sink.ByEvent("voice.partial_shadow_eval");
        bool intermediatesOk = intermediates.SequenceEqual(["打开日历", "日历", "日历", "", "open saf", " safari", " settings", "noise", ""]);
        bool turns1To4Ok = shadows.Count == 5 &&
                           Enumerable.Range(0, 4).All(i =>
                               Equals(shadows[i]["had_stable_partial"], true) &&
                               Equals(shadows[i]["exact_match"], true) &&
                               Equals(shadows[i]["prefix_match"], true));
        bool turn5RetractedOk = shadows.Count == 5 &&
                                Equals(shadows[4]["had_stable_partial"], false) &&
                                Equals(shadows[4]["exact_match"], false) &&
                                Equals(shadows[4]["prefix_match"], false) &&
                                Approx(shadows[4]["speculative_lead_ms"], 0.0, 0.01);

        check(intermediatesOk && turns1To4Ok && turn5RetractedOk,
            "PR51: End-to-end 5-turn Voice Live v1 intermediate + two-buffer shadow tracker handles delta+intermediate, '' clear, and sole retraction");
    }

    private static void RunVoicePartialTranscriptTrackerAndInterleavedGuardTests(Action<bool, string> check)
    {
        // 1. End-to-end wire integration across PersistentVoiceClient + VoicePartialTranscriptTracker + resets
        using (var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration { SmartTurnProbeSilenceMs = 340, EarlySmartTurnMinSilenceMs = 220, EarlySmartTurnThreshold = 0.92 },
            turnDetectionMode: AzureTurnDetectionMode.ManualCommit,
            outboundSenderOverride: _ => { }))
        {
            var tracker = new VoicePartialTranscriptTracker();
            var records = new List<(string Text, bool IsFinal)>();

            client.SpeechStarted += _ => tracker.OnSpeechStarted();
            client.SpeechStopped += (_, _, _) => tracker.OnSpeechStopped();
            client.IntermediateHypothesisReceived += (t, id) => records.Add((tracker.OnIntermediate(t, id), false));
            client.DeltaReceived += (t, id) => records.Add((tracker.OnDelta(t, id), false));
            client.CompletedTranscriptReceived += (id, t, _) => { tracker.OnCompleted(id); records.Add((t, true)); };
            client.TranscriptionErrorReceived += (_, _, id) => tracker.OnError(id);

            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"i1","intermediate":"打开日历"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"i1","transcript":"打开日历"}""");

            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"i2","delta":"打开"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"i2","intermediate":"日历"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"i2","intermediate":""}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"i2","transcript":"打开"}""");

            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"i3","delta":"open"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"i3","intermediate":" safari"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"i3","intermediate":" settings"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"i3","delta":" now"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.failed","item_id":"i3","error":{"code":"transcription_failed","message":"boom"}}""");

            // Turn after .failed MUST start clean (no leaked "open now"!)
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"i4","intermediate":"fresh"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"i4","transcript":"fresh"}""");

            var expected = new (string, bool)[]
            {
                ("打开日历", false), ("打开日历", true),
                ("打开", false), ("打开日历", false), ("打开", false), ("打开", true),
                ("open", false), ("open safari", false), ("open settings", false), ("open now", false),
                ("fresh", false), ("fresh", true)
            };

            // Verify explicit reset clears both buffers
            tracker.OnDelta("a", "r1");
            tracker.OnIntermediate(" b", "r1");
            bool nonEmptyBeforeReset = tracker.CurrentBuffer.CombinedText == "a b";
            tracker.Reset(clearSpeechActive: true);
            bool emptyAfterReset = tracker.CurrentBuffer.IsEmpty && tracker.ActivePartialItemId is null && !tracker.IsVoiceSpeechActive;

            check(records.SequenceEqual(expected) && nonEmptyBeforeReset && emptyAfterReset,
                "PR51: VoicePartialTranscriptTracker wires two-buffer Voice Live v1 stream and resets cleanly on completed/failed/reset");
        }

        // 2. Interleaved late `.completed` and late `.failed` NEVER wipe newer utterance's partial buffer!
        using (var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration { SmartTurnProbeSilenceMs = 340, EarlySmartTurnMinSilenceMs = 220, EarlySmartTurnThreshold = 0.92 },
            turnDetectionMode: AzureTurnDetectionMode.ServerVad,
            outboundSenderOverride: _ => { }))
        {
            var tracker = new VoicePartialTranscriptTracker();
            var records = new List<(string Text, bool IsFinal)>();

            client.SpeechStarted += _ => tracker.OnSpeechStarted();
            client.SpeechStopped += (_, _, _) => tracker.OnSpeechStopped();
            client.IntermediateHypothesisReceived += (t, id) => records.Add((tracker.OnIntermediate(t, id), false));
            client.DeltaReceived += (t, id) => records.Add((tracker.OnDelta(t, id), false));
            client.CompletedTranscriptReceived += (id, t, _) => { tracker.OnCompleted(id); records.Add((t, true)); };
            client.TranscriptionErrorReceived += (_, _, id) => tracker.OnError(id);

            // Utterance A speaks & commits before its completed arrives
            client.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_A","delta":"first"}""");
            client.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped"}""");
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_A"}""");

            // Utterance B starts speaking and gets delta("open")
            client.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_B","delta":"open"}""");

            // Late .completed for A arrives while B is active -> MUST NOT wipe B's ConfirmedPrefix!
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_A","transcript":"First."}""");

            // B receives intermediate(" Safari") -> MUST be "open Safari"!
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_B","intermediate":" Safari"}""");
            client.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped"}""");
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_B"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_B","transcript":"Open Safari."}""");

            // Late .failed for item_B2 arriving while item_C is pending completion -> MUST preserve item_C's "打开"!
            client.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started"}""");
            client.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped"}""");
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_B2"}""");

            client.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_C","delta":"打开"}""");
            client.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped"}""");
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_C"}""");

            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.failed","item_id":"item_B2","error":{"code":"transcription_failed","message":"late fail"}}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_C","intermediate":"日历"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_C","transcript":"打开日历"}""");

            var expected = new (string, bool)[]
            {
                ("first", false),
                ("open", false),
                ("First.", true),
                ("open Safari", false),
                ("Open Safari.", true),
                ("打开", false),
                ("打开日历", false),
                ("打开日历", true)
            };

            check(records.SequenceEqual(expected) && tracker.CurrentBuffer.IsEmpty,
                "PR51: Interleaved late .completed or .failed from older utterance never wipes newer utterance's partial buffer");
        }
    }

    // MARK: - Helpers & Deterministic Doubles

    private static byte[] MakeSinePcm16(int durationMs, double targetRms, int sampleRate = 24_000)
    {
        int sampleCount = sampleRate * durationMs / 1000;
        double peak = Math.Clamp(targetRms * Math.Sqrt(2.0), 0.0, 1.0);
        var buf = new byte[sampleCount * 2];
        for (int i = 0; i < sampleCount; i++)
        {
            double v = peak * Math.Sin(2.0 * Math.PI * 300.0 * i / sampleRate);
            short s = (short)Math.Clamp((int)Math.Round(v * 32768.0), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(i * 2, 2), s);
        }
        return buf;
    }

    private static string GetJsonType(string rawJson)
    {
        using var doc = JsonDocument.Parse(rawJson);
        return doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
    }

    private static bool Approx(object? val, double expected, double tolerance = 1e-4) =>
        val is double d && Math.Abs(d - expected) <= tolerance;

    private sealed class MockClock(double start)
    {
        private readonly object _gate = new();
        private double _now = start;
        public double Now { get { lock (_gate) return _now; } }
        public void AdvanceMs(double ms) { lock (_gate) _now += ms / 1000.0; }
    }

    private sealed class SequencePredictor(IEnumerable<double?> responses, double inferenceMs = 8.0) : IAcousticTurnPredictor
    {
        private readonly Queue<double?> _queue = new(responses);
        public int CallCount { get; private set; }
        public TurnPredictionResult? PredictEndOfTurn(ReadOnlySpan<byte> pcm24kMono)
        {
            CallCount++;
            double? prob = _queue.Count > 0 ? _queue.Dequeue() : null;
            return prob is { } p ? new TurnPredictionResult(p, inferenceMs) : null;
        }
    }

    private sealed class StubSpeechDetector(IEnumerable<float> probs) : ISpeechActivityDetector
    {
        private readonly Queue<float> _queue = new(probs);
        public string Name => "stub_silero_vad";
        public SpeechActivityEvaluation? Evaluate(ReadOnlySpan<byte> pcm24kMono, float startThreshold, float stopThreshold, bool isCurrentlySpeaking)
        {
            float p = _queue.Count > 0 ? _queue.Dequeue() : 0f;
            float threshold = isCurrentlySpeaking ? stopThreshold : startThreshold;
            return new SpeechActivityEvaluation(p, p >= threshold);
        }
        public void Reset() { }
    }

    private sealed class CapturingTelemetrySink : ITelemetrySink
    {
        private readonly object _gate = new();
        private readonly List<(string EventType, Dictionary<string, object?> Fields)> _events = [];
        public string? TelemetryDirectory => null;

        public void RecordEvent(string eventType, int turn, IReadOnlyDictionary<string, object?>? fields = null)
        {
            var copy = fields is not null ? new Dictionary<string, object?>(fields) : new Dictionary<string, object?>();
            lock (_gate) _events.Add((eventType, copy));
        }

        public List<Dictionary<string, object?>> ByEvent(string eventType)
        {
            lock (_gate) return _events.Where(e => e.EventType == eventType).Select(e => e.Fields).ToList();
        }

        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;
        public string? GenerateHtmlReport() => null;
    }
}
