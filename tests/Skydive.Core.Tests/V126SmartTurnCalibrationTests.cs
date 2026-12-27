using System.Buffers.Binary;
using System.Collections.Concurrent;
using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Focused regression suite for Windows v1.26.0 (macOS PR #113: Smart-Turn 2-step endpointing curve
/// 400ms@0.91 -> 480ms@0.50 -> 80ms recheck -> 1200ms cap, explicit vs defaulted early threshold env override
/// clamping, opt-in 240/320ms observation-only shadow probes with consolidated smart_turn.shadow telemetry,
/// manual/flush commit shadow extraction, nil predictor shadow handling, and reentrant UID freeze-before-await).
/// </summary>
public static class V126SmartTurnCalibrationTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestTwoStepCurve091BoundaryAndNo440MidpointCommit(check);
        TestRecheckInterval80msAndEnvOverrideClamping(check);
        await TestOptIn240And320ShadowProbesNeverCommitAndConsolidateTelemetryAsync(check);
        await TestShadowNilPredictorManualCommitAndFlushExtractionAsync(check);
        await TestReentrantUtteranceUidFrozenBeforeAwaitSuspensionAsync(check);
    }

    private static void TestTwoStepCurve091BoundaryAndNo440MidpointCommit(Action<bool, string> check)
    {
        byte[] speech = MakeSinePcm16(40, 0.06);
        byte[] floor = MakeSinePcm16(40, 0.002);

        // Exact 0.91 boundary commits early at 400ms (10 x 40ms frames >= 380ms)
        var exactPred = new SequencePredictor([0.91], 7.0);
        var exactVad = new HybridVoiceActivityDetector(HybridVadConfiguration.Default, predictor: exactPred);
        for (int i = 0; i < 4; i++) _ = exactVad.Process(speech);
        bool heldBefore400 = true;
        for (int i = 0; i < 9; i++)
            if (exactVad.Process(floor).ShouldCommit) heldBefore400 = false;
        var at400 = exactVad.Process(floor);
        bool exact091CommitsEarly = heldBefore400 &&
                                    at400.ShouldCommit &&
                                    at400.SmartTurnProbe is { Decision: "commit", EarlySteppedCommit: true } &&
                                    Math.Abs(at400.SmartTurnProbe.TrailingSilenceMs - 400.0) < 0.1 &&
                                    exactPred.CallCount == 1;

        // Negative control: 0.909 at 400ms MUST hold (no +1e-12 forgiveness), MUST NOT probe or commit at 440ms (no midpoint tier!),
        // and commits at standard 480ms with EarlySteppedCommit=false.
        var belowPred = new SequencePredictor([0.909, 0.72], 7.0);
        var belowVad = new HybridVoiceActivityDetector(HybridVadConfiguration.Default, predictor: belowPred);
        for (int i = 0; i < 4; i++) _ = belowVad.Process(speech);
        for (int i = 0; i < 9; i++) _ = belowVad.Process(floor); // 360ms
        var d400 = belowVad.Process(floor); // 400ms -> hold (prob 0.909 < 0.91)
        var d440 = belowVad.Process(floor); // 440ms -> NO probe, NO midpoint commit!
        var d480 = belowVad.Process(floor); // 480ms -> standard commit (0.72 >= 0.50)

        bool below091Clean2Step = !d400.ShouldCommit &&
                                  d400.SmartTurnProbe is { Decision: "hold", EarlySteppedCommit: false } &&
                                  !d440.ShouldCommit &&
                                  d440.SmartTurnProbe is null &&
                                  d480.ShouldCommit &&
                                  d480.SmartTurnProbe is { Decision: "commit", EarlySteppedCommit: false } &&
                                  Math.Abs(d480.SmartTurnProbe.TrailingSilenceMs - 480.0) < 0.1 &&
                                  belowPred.CallCount == 2;

        check(exact091CommitsEarly && below091Clean2Step,
            "v1.26 PR113: exact 0.91 early boundary commits at 400ms, 0.909 holds cleanly through 440ms (2-step curve), and commits at 480ms");
    }

    private static void TestRecheckInterval80msAndEnvOverrideClamping(Action<bool, string> check)
    {
        byte[] speech = MakeSinePcm16(40, 0.06);
        byte[] floor = MakeSinePcm16(40, 0.002);

        // 1. Default 80ms recheck probes strictly at 400ms -> 480ms -> 560ms -> 640ms
        var recheckPred = new SequencePredictor([0.20, 0.30, 0.40, 0.85], 6.0);
        var recheckVad = new HybridVoiceActivityDetector(HybridVadConfiguration.Default, predictor: recheckPred);
        for (int i = 0; i < 4; i++) _ = recheckVad.Process(speech);
        var probedMs = new List<double>();
        for (int step = 1; step <= 20; step++)
        {
            var d = recheckVad.Process(floor);
            if (d.SmartTurnProbe is { } p)
                probedMs.Add(Math.Round(p.TrailingSilenceMs, 1));
            if (d.ShouldCommit)
                break;
        }
        bool recheck80Ok = probedMs.SequenceEqual([400.0, 480.0, 560.0, 640.0]);

        // 2. SKYDIVE_SMART_TURN_RECHECK_INTERVAL_MS=120 override -> 400ms -> 480ms -> 600ms; invalid "0" ignored
        var customRecheckCfg = HybridVadConfiguration.ResolveWithEnvironment(
            HybridVadConfiguration.Default,
            k => k == SkydiveEnvConfig.SmartTurnRecheckIntervalMsEnvVar ? "120" : null);
        bool envRecheckOk = customRecheckCfg.SmartTurnRecheckIntervalMs == 120 &&
                            SkydiveEnvConfig.ResolveSmartTurnRecheckIntervalMsOverride(k => k == SkydiveEnvConfig.SmartTurnRecheckIntervalMsEnvVar ? "0" : null) is null &&
                            SkydiveEnvConfig.ResolveSmartTurnRecheckIntervalMsOverride(k => k == SkydiveEnvConfig.SmartTurnRecheckIntervalMsEnvVar ? "-40" : null) is null;

        // 3. Explicit vs defaulted EarlySmartTurnThreshold when SmartTurnThreshold (0.94) > default (0.91):
        // ENV=0.97 MUST apply cleanly (NOT skipped just because effective getter clamped 0.91 -> 0.94!),
        // ENV=0.85 MUST still clamp >= SmartTurnThreshold (0.94), and explicit baseConfig.EarlySmartTurnThreshold=0.96 MUST NOT be overridden by ENV!
        var highStdBase = new HybridVadConfiguration { SmartTurnThreshold = 0.94 };
        var envAboveHighStd = HybridVadConfiguration.ResolveWithEnvironment(
            highStdBase,
            k => k == SkydiveEnvConfig.SmartTurnEarlyThresholdEnvVar ? "0.97" : null);
        var envBelowHighStd = HybridVadConfiguration.ResolveWithEnvironment(
            highStdBase,
            k => k == SkydiveEnvConfig.SmartTurnEarlyThresholdEnvVar ? "0.85" : null);
        var explicitBase = new HybridVadConfiguration { SmartTurnThreshold = 0.94, EarlySmartTurnThreshold = 0.96 };
        var envBlockedByExplicit = HybridVadConfiguration.ResolveWithEnvironment(
            explicitBase,
            k => k == SkydiveEnvConfig.SmartTurnEarlyThresholdEnvVar ? "0.99" : null);

        bool earlyClampingOk = !highStdBase.HasExplicitEarlySmartTurnThreshold &&
                               Math.Abs(highStdBase.EffectiveEarlySmartTurnThreshold - 0.94) < 1e-9 &&
                               Math.Abs(envAboveHighStd.EffectiveEarlySmartTurnThreshold - 0.97) < 1e-9 &&
                               Math.Abs(envBelowHighStd.EffectiveEarlySmartTurnThreshold - 0.94) < 1e-9 &&
                               explicitBase.HasExplicitEarlySmartTurnThreshold &&
                               Math.Abs(envBlockedByExplicit.EffectiveEarlySmartTurnThreshold - 0.96) < 1e-9;

        var nanBeforeStd = new HybridVadConfiguration { EarlySmartTurnThreshold = double.NaN, SmartTurnThreshold = 0.20 };
        var stdBeforeNan = new HybridVadConfiguration { SmartTurnThreshold = 0.20, EarlySmartTurnThreshold = double.NaN };
        bool nanOrderIndependent = Math.Abs(nanBeforeStd.EffectiveEarlySmartTurnThreshold - 0.20) < 1e-9 &&
                                   Math.Abs(stdBeforeNan.EffectiveEarlySmartTurnThreshold - 0.20) < 1e-9;

        check(recheck80Ok && envRecheckOk && earlyClampingOk && nanOrderIndependent,
            "v1.26 PR113: default 80ms recheck cadence, SKYDIVE_SMART_TURN_RECHECK_INTERVAL_MS override, explicit-vs-defaulted clamping, and order-independent NaN fallback work cleanly");
    }

    private static async Task TestOptIn240And320ShadowProbesNeverCommitAndConsolidateTelemetryAsync(Action<bool, string> check)
    {
        byte[] speech = MakeSinePcm16(40, 0.06);
        byte[] floor = MakeSinePcm16(40, 0.002);

        // 1. Default opt-out: ZERO predictor calls during 40..360ms silence
        var defaultPred = new SequencePredictor([0.99, 0.99, 0.99], 5.0);
        var defaultVad = new HybridVoiceActivityDetector(HybridVadConfiguration.Default, predictor: defaultPred);
        for (int i = 0; i < 4; i++) _ = defaultVad.Process(speech);
        for (int i = 0; i < 9; i++) _ = defaultVad.Process(floor); // 360ms
        bool defaultZeroShadowCalls = defaultPred.CallCount == 0 && !HybridVadConfiguration.Default.SmartTurnShadowProbesEnabled;

        // 2. Opt-in via SKYDIVE_SMART_TURN_SHADOW_PROBES=1: runs passive 240ms & 320ms probes WITHOUT ever committing (even at prob=0.99!),
        // emits smart_turn.shadow on speech resumption (did_resume_after_shadow=true, outcome="resumed") AND on final commit (did_resume_after_shadow=false),
        // with ZERO duplicate shadow fields on smart_turn.probe or vad.utterance_metrics!
        var telemetry = new RecordingTelemetry();
        var shadowPred = new SequencePredictor([0.99, 0.98, 0.88, 0.97, 0.95], 4.5);
        using var voice = new PersistentVoiceClient(
            vadConfiguration: HybridVadConfiguration.Default,
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            telemetry: telemetry,
            turnPredictor: shadowPred,
            envReader: k => k == SkydiveEnvConfig.SmartTurnShadowProbesEnvVar ? "1" : null,
            outboundSenderOverride: _ => { });
        await voice.ConnectDirectAsync();
        voice.HandleServerEventJson("""{"type":"session.updated"}""");

        for (int i = 0; i < 4; i++) await voice.AppendAudioPcm16Async(speech);
        // 8 silent frames = 320ms -> triggers 240ms (0.99) + 320ms (0.98) shadow probes, MUST NOT commit!
        for (int i = 0; i < 8; i++) await voice.AppendAudioPcm16Async(floor);
        bool stillSpeakingAfterHighShadow = voice.LastSpeechStoppedItemId is null && shadowPred.CallCount == 2;

        // Speech resumes -> emits smart_turn.shadow with did_resume_after_shadow=true, outcome="resumed"!
        await voice.AppendAudioPcm16Async(speech);
        await voice.AppendAudioPcm16Async(speech);

        // Now pause 400ms -> 240ms (0.88), 320ms (0.97), 400ms early commit (0.95)!
        for (int i = 0; i < 10; i++) await voice.AppendAudioPcm16Async(floor);

        var shadowEvents = telemetry.Events.Where(e => e.Type == "smart_turn.shadow").ToList();
        var probeEvents = telemetry.Events.Where(e => e.Type == "smart_turn.probe").ToList();
        var metricEvents = telemetry.Events.Where(e => e.Type == "vad.utterance_metrics").ToList();

        bool resumedShadowOk = shadowEvents.Count == 2 &&
                               shadowEvents[0].Fields["did_resume_after_shadow"] is true &&
                               string.Equals(shadowEvents[0].Fields["outcome"]?.ToString(), "resumed", StringComparison.Ordinal) &&
                               Math.Abs(Convert.ToDouble(shadowEvents[0].Fields["shadow_240ms_prob"]) - 0.99) < 1e-4 &&
                               Math.Abs(Convert.ToDouble(shadowEvents[0].Fields["shadow_320ms_prob"]) - 0.98) < 1e-4 &&
                               Math.Abs(Convert.ToDouble(shadowEvents[0].Fields["shadow_240_actual_ms"]) - 240.0) < 0.1 &&
                               Math.Abs(Convert.ToDouble(shadowEvents[0].Fields["shadow_320_actual_ms"]) - 320.0) < 0.1;

        bool committedShadowOk = shadowEvents.Count == 2 &&
                                 shadowEvents[1].Fields["did_resume_after_shadow"] is false &&
                                 string.Equals(shadowEvents[1].Fields["outcome"]?.ToString(), "commit", StringComparison.Ordinal) &&
                                 Math.Abs(Convert.ToDouble(shadowEvents[1].Fields["shadow_240ms_prob"]) - 0.88) < 1e-4 &&
                                 Math.Abs(Convert.ToDouble(shadowEvents[1].Fields["shadow_320ms_prob"]) - 0.97) < 1e-4 &&
                                 !string.IsNullOrEmpty(shadowEvents[1].Fields["utterance_id"]?.ToString());

        bool noDuplicateFields = probeEvents.All(e => !e.Fields.ContainsKey("shadow_240ms_prob") && !e.Fields.ContainsKey("did_resume_after_shadow")) &&
                                 metricEvents.All(e => !e.Fields.ContainsKey("shadow_240ms_prob") && !e.Fields.ContainsKey("did_resume_after_shadow"));

        check(defaultZeroShadowCalls && stillSpeakingAfterHighShadow && resumedShadowOk && committedShadowOk && noDuplicateFields,
            "v1.26 PR113: opt-in 240/320ms shadow probes never commit early and consolidate telemetry strictly onto smart_turn.shadow");
    }

    private static async Task TestShadowNilPredictorManualCommitAndFlushExtractionAsync(Action<bool, string> check)
    {
        byte[] speech = MakeSinePcm16(40, 0.06);
        byte[] floor = MakeSinePcm16(40, 0.002);

        // 1. Predictor returning null on shadow probe still records shadow_240_actual_ms & shadow_240_infer_ms without shadow_240ms_prob,
        // and explicit CommitAudioBufferAsync extracts it before vad.Reset() with outcome="manual_commit"!
        var telemetry = new RecordingTelemetry();
        using var voice = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration { SmartTurnShadowProbesEnabled = true },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            telemetry: telemetry,
            turnPredictor: new NullPredictor(),
            envReader: _ => null,
            outboundSenderOverride: _ => { });
        await voice.ConnectDirectAsync();
        voice.HandleServerEventJson("""{"type":"session.updated"}""");

        for (int i = 0; i < 4; i++) await voice.AppendAudioPcm16Async(speech);
        for (int i = 0; i < 6; i++) await voice.AppendAudioPcm16Async(floor); // 240ms shadow returns null!
        await voice.CommitAudioBufferAsync();

        var manualEvent = telemetry.Events.FirstOrDefault(e => e.Type == "smart_turn.shadow");
        bool nilManualOk = manualEvent is not null &&
                           string.Equals(manualEvent.Fields["outcome"]?.ToString(), "manual_commit", StringComparison.Ordinal) &&
                           manualEvent.Fields["did_resume_after_shadow"] is false &&
                           !manualEvent.Fields.ContainsKey("shadow_240ms_prob") &&
                           Math.Abs(Convert.ToDouble(manualEvent.Fields["shadow_240_actual_ms"]) - 240.0) < 0.1 &&
                           manualEvent.Fields.ContainsKey("shadow_240_infer_ms");

        // 2. FlushTurnIfSpeakingAsync extracts & emits smart_turn.shadow with outcome="flush_commit"!
        var flushTel = new RecordingTelemetry();
        using var flushVoice = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration { SmartTurnShadowProbesEnabled = true },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            telemetry: flushTel,
            turnPredictor: new SequencePredictor([0.77], 3.5),
            envReader: _ => null,
            outboundSenderOverride: _ => { });
        await flushVoice.ConnectDirectAsync();
        flushVoice.HandleServerEventJson("""{"type":"session.updated"}""");
        for (int i = 0; i < 4; i++) await flushVoice.AppendAudioPcm16Async(speech);
        for (int i = 0; i < 6; i++) await flushVoice.AppendAudioPcm16Async(floor); // 240ms shadow
        await flushVoice.FlushTurnIfSpeakingAsync();

        var flushEvent = flushTel.Events.FirstOrDefault(e => e.Type == "smart_turn.shadow");
        bool flushOk = flushEvent is not null &&
                       string.Equals(flushEvent.Fields["outcome"]?.ToString(), "flush_commit", StringComparison.Ordinal) &&
                       Math.Abs(Convert.ToDouble(flushEvent.Fields["shadow_240ms_prob"]) - 0.77) < 1e-4;

        check(nilManualOk && flushOk,
            "v1.26 PR113: nil shadow probes emit actual/infer ms without prob, and manual/flush commits extract shadow before reset");
    }

    private static async Task TestReentrantUtteranceUidFrozenBeforeAwaitSuspensionAsync(Action<bool, string> check)
    {
        byte[] speechA = MakeSinePcm16(40, 0.06, freqHz: 300.0);
        byte[] speechB = MakeSinePcm16(40, 0.06, freqHz: 660.0);
        byte[] floor = MakeSinePcm16(40, 0.002);
        string speechBB64 = Convert.ToBase64String(speechB);

        // PR #113 Round-2 P1 verification:
        // 1) Reentrant AppendAudioPcm16Async(speechB) fired directly inside A's SmartTurnProbed callback MUST NOT
        //    send B's audio before A's tail append & commit (strict FIFO wire order: A appends -> A commit -> B appends -> B commit)!
        // 2) Concurrent utterance 2 onset while A's commit send is suspended still gets distinct frozen UIDs via SpeechStoppedWithContext!
        var telemetry = new RecordingTelemetry();
        var wireEvents = new ConcurrentQueue<string>();
        var startedUids = new ConcurrentQueue<string>();
        var stoppedContextUids = new ConcurrentQueue<string>();
        Task? reentrantBTask = null;
        int probeCount = 0;

        using var voice = new PersistentVoiceClient(
            vadConfiguration: HybridVadConfiguration.Default,
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            telemetry: telemetry,
            turnPredictor: new SequencePredictor([0.95, 0.95], 5.0),
            envReader: _ => null,
            outboundSenderOverride: json =>
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                string? msgType = doc.RootElement.GetProperty("type").GetString();
                if (msgType == "input_audio_buffer.commit")
                    wireEvents.Enqueue("commit");
                else if (msgType == "input_audio_buffer.append")
                {
                    string? audio = doc.RootElement.GetProperty("audio").GetString();
                    wireEvents.Enqueue(audio == speechBB64 ? "append_B" : "append_A_or_floor");
                }
            });

        voice.SpeechStarted += id => startedUids.Enqueue(id);
        voice.SpeechStoppedWithContext += (id, _, _, _, _) =>
        {
            if (id is not null)
                stoppedContextUids.Enqueue(id);
        };
        voice.SmartTurnProbed += _ =>
        {
            if (Interlocked.Increment(ref probeCount) == 1)
            {
                // Reentrantly start and finish utterance B from inside A's SmartTurnProbed callback!
                reentrantBTask = Task.Run(async () =>
                {
                    for (int i = 0; i < 4; i++) await voice.AppendAudioPcm16Async(speechB);
                    for (int i = 0; i < 10; i++) await voice.AppendAudioPcm16Async(floor);
                });
            }
        };

        await voice.ConnectDirectAsync();
        voice.HandleServerEventJson("""{"type":"session.updated"}""");

        for (int i = 0; i < 4; i++) await voice.AppendAudioPcm16Async(speechA);
        for (int i = 0; i < 10; i++) await voice.AppendAudioPcm16Async(floor); // triggers A commit + reentrant B!
        if (reentrantBTask is not null)
            await reentrantBTask.WaitAsync(TimeSpan.FromSeconds(3));

        var wire = wireEvents.ToArray();
        int firstCommitIdx = Array.IndexOf(wire, "commit");
        int firstAppendBIdx = Array.IndexOf(wire, "append_B");
        int secondCommitIdx = Array.LastIndexOf(wire, "commit");
        bool strictWireOrder = firstCommitIdx > 0 &&
                               firstAppendBIdx > firstCommitIdx &&
                               secondCommitIdx > firstAppendBIdx;

        var started = startedUids.ToArray();
        var stopped = stoppedContextUids.ToArray();
        bool distinctUids = started.Length == 2 &&
                            stopped.Length == 2 &&
                            started[0] != started[1] &&
                            stopped[0] == started[0] &&
                            stopped[1] == started[1];

        check(strictWireOrder && distinctUids,
            $"v1.26 PR113: reentrant SmartTurnProbed callback preserves strict wire order (commit1={firstCommitIdx} < appendB={firstAppendBIdx} < commit2={secondCommitIdx}) and distinct frozen UIDs ({string.Join(",", started)} -> {string.Join(",", stopped)})");
    }

    private static byte[] MakeSinePcm16(int durationMs, double targetRms, double freqHz = 300.0)
    {
        int samples = VoiceLive.SampleRate * durationMs / 1000;
        double peak = Math.Clamp(targetRms * Math.Sqrt(2.0), 0.0, 1.0);
        var buf = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            double v = peak * Math.Sin(2.0 * Math.PI * freqHz * i / VoiceLive.SampleRate);
            short s = (short)Math.Clamp((int)Math.Round(v * 32768.0), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(i * 2, 2), s);
        }
        return buf;
    }

    private sealed class SequencePredictor(double[] probs, double inferenceMs) : IAcousticTurnPredictor
    {
        private int _idx;
        public int CallCount => Volatile.Read(ref _idx);
        public string Name => "sequence";
        public TurnPredictionResult? PredictEndOfTurn(ReadOnlySpan<byte> pcm24kMono)
        {
            int i = Interlocked.Increment(ref _idx) - 1;
            double prob = i < probs.Length ? probs[i] : probs[^1];
            return new TurnPredictionResult(prob, inferenceMs);
        }
    }

    private sealed class NullPredictor : IAcousticTurnPredictor
    {
        public string Name => "null";
        public TurnPredictionResult? PredictEndOfTurn(ReadOnlySpan<byte> pcm24kMono) => null;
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
}
