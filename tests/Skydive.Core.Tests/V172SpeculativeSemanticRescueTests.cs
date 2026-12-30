using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Skydive.Core.Tests;

internal static class V172SpeculativeSemanticRescueTests
{
    private static readonly SpeechUtteranceMetrics Near = new(.06, .03, 300, 10);
    private static readonly AzureConnection FakeConnection = new(_ => ValueTask.FromResult("test-bearer-token"));

    public static async Task RunAsync(Action<bool, string> check)
    {
        TestDeterministicPreGateInvariants(check);
        await TestEndToEndLocalActiveRescueAndShadowCloudBypassAsync(check);
        await TestGemmaIncompatibleAndTimeoutColdFallbackAsync(check);
        await TestNewSpeechOnsetInterruptionPreservesFinalAndInputDriftForcesFreshCaptureAsync(check);
        await TestMultiSegmentDecisionChainSemanticRescueAsync(check);
        await TestRound1RegressionsAsync(check);
    }

    private static void TestDeterministicPreGateInvariants(Action<bool, string> check)
    {
        // Positive cases: strictly equivalent after benign filler / polite lead-in removal
        var p1 = SpeculativeSemanticRescueGate.Evaluate("嗯，我们打开 Teams", "打开 Teams");
        var p2 = SpeculativeSemanticRescueGate.Evaluate("uh please open Chrome", "open Chrome");
        var p3 = SpeculativeSemanticRescueGate.Evaluate("那个，帮我打开设置", "打开设置");
        var p4 = SpeculativeSemanticRescueGate.Evaluate("打开 嗯，设置", "打开 设置");
        var p5 = SpeculativeSemanticRescueGate.Evaluate("打开 Chrome", "嗯，打开 Chrome");

        check(p1.IsEligible && p1.Kind == SpeculativeSemanticRescueKind.Equivalent &&
              p2.IsEligible && p3.IsEligible && p4.IsEligible && p5.IsEligible,
            $"v1.72 gate: benign filler & polite lead-in equivalents pass deterministic pre-gate (p1={p1.Reason}, p2={p2.Reason}, p3={p3.Reason}, p4={p4.Reason}, p5={p5.Reason})");

        // Negative cases: MUST fail closed without ever invoking Gemma!
        var nStrict = SpeculativeSemanticRescueGate.Evaluate("打开 Teams", "打开 Teams。");
        var nAdditive = SpeculativeSemanticRescueGate.Evaluate("打开 Teams", "打开 Teams 并搜索 Alice");
        var nCjkSwap = SpeculativeSemanticRescueGate.Evaluate("给张三打电话", "给李四打电话");
        var nAppSwap = SpeculativeSemanticRescueGate.Evaluate("打开微信", "打开日历");
        var nHomophone = SpeculativeSemanticRescueGate.Evaluate("找玉林", "找玉玲");
        var nAsciiSwap = SpeculativeSemanticRescueGate.Evaluate("open Teams", "open Chrome");
        var nCaseOnly = SpeculativeSemanticRescueGate.Evaluate("open Teams", "open teams");
        var nLeadCaseDiff = SpeculativeSemanticRescueGate.Evaluate("我们打开 Teams", "打开 teams");
        var nDictation = SpeculativeSemanticRescueGate.Evaluate("发消息说 嗯 你好", "发消息说 你好");
        var nQuoted = SpeculativeSemanticRescueGate.Evaluate("查找 \"um hello\"", "查找 \"hello\"");
        var nDigits = SpeculativeSemanticRescueGate.Evaluate("设置 1 分钟", "设置 1.5 分钟");
        var nSymbols = SpeculativeSemanticRescueGate.Evaluate("打开 a+b", "打开 a$b");
        var nInternalPunct = SpeculativeSemanticRescueGate.Evaluate("打开 C:\\a", "打开 C:/a");
        var nOverride = SpeculativeSemanticRescueGate.Evaluate("打开 Chrome", "不对打开 Chrome");
        var nBrake = SpeculativeSemanticRescueGate.Evaluate("打开 Chrome", "停下算了");
        var nPossessive = SpeculativeSemanticRescueGate.Evaluate("我的文档", "文档");
        var nPoliteQuestion = SpeculativeSemanticRescueGate.Evaluate("请问现在几点", "现在几点");
        var nConnector = SpeculativeSemanticRescueGate.Evaluate("打开 Chrome 然后搜索", "打开 Chrome 搜索");

        check(!nStrict.IsEligible && nStrict.Reason == "already_strict_match" &&
              !nAdditive.IsEligible &&
              !nCjkSwap.IsEligible &&
              !nAppSwap.IsEligible &&
              !nHomophone.IsEligible &&
              !nAsciiSwap.IsEligible && nAsciiSwap.Reason == "ascii_entity_mismatch" &&
              !nCaseOnly.IsEligible && nCaseOnly.Reason == "case_only" &&
              !nLeadCaseDiff.IsEligible &&
              !nDictation.IsEligible && nDictation.Reason == "dictation_mismatch" &&
              !nQuoted.IsEligible && nQuoted.Reason == "quoted_literal_mismatch" &&
              !nDigits.IsEligible && nDigits.Reason == "digit_mismatch" &&
              !nSymbols.IsEligible && nSymbols.Reason == "symbol_mismatch" &&
              !nInternalPunct.IsEligible && nInternalPunct.Reason == "internal_punctuation" &&
              !nOverride.IsEligible && nOverride.Reason == "brake_or_override" &&
              !nBrake.IsEligible &&
              !nPossessive.IsEligible &&
              !nPoliteQuestion.IsEligible &&
              !nConnector.IsEligible,
            "v1.72 gate: strictly rejects additive tails, CJK/app/ASCII entity swaps, dictation/quotes/digits/symbols/case/override/possessive/connectors");

        // StrictPromotionKey MUST remain untouched!
        check(!PartialASRShadowEvaluator.MatchesForSpeculativePromotion("嗯，我们打开 Teams", "打开 Teams"),
            "v1.72 gate: StrictPromotionKey / MatchesForSpeculativePromotion remains strictly unchanged");

        // Multi-segment chain gate rejects cross-fragment dictation payload drift, prefix entity swap (Grok P1),
        // mid-sentence pronoun recipient swap (Codex P1#4a), and ALL-CAPS English acronyms UM/UH (Codex P1#4b)!
        var chainDict = SpeculativeSemanticRescueGate.EvaluateChain(
            "嗯 你好", "你好",
            "发消息说 嗯 你好", "发消息说 你好");
        var chainPrefixSwap = SpeculativeSemanticRescueGate.EvaluateChain(
            "嗯，查天气", "查天气",
            "给张三发邮件 嗯，查天气", "给李四发邮件 查天气");
        var chainRecipientSwap = SpeculativeSemanticRescueGate.EvaluateChain(
            "我发邮件", "我们发邮件",
            "请给 我发邮件", "请给 我们发邮件");
        var allCapsAcronym = SpeculativeSemanticRescueGate.Evaluate(
            "Open the UM admissions page",
            "Open the UH admissions page");
        var dictationPunct = SpeculativeSemanticRescueGate.Evaluate(
            "please type Ready?",
            "type Ready!");
        check(!chainDict.IsEligible && chainDict.Reason == "chain_dictation_mismatch" &&
              !chainPrefixSwap.IsEligible && chainPrefixSwap.Reason == "chain_prefix_mismatch" &&
              !chainRecipientSwap.IsEligible &&
              !allCapsAcronym.IsEligible && allCapsAcronym.Reason == "ascii_entity_mismatch" &&
              !dictationPunct.IsEligible && dictationPunct.Reason == "dictation_mismatch",
            $"v1.72 gate: blocks cross-fragment dictation, prefix swap, mid-sentence recipient swap, UM/UH acronyms, and dictation trailing punct (dict={chainDict.Reason}, pref={chainPrefixSwap.Reason}, recip={chainRecipientSwap.Reason}, acro={allCapsAcronym.Reason}, dpunct={dictationPunct.Reason})");
    }

    private static async Task TestEndToEndLocalActiveRescueAndShadowCloudBypassAsync(Action<bool, string> check)
    {
        // 1. local + active rescues "嗯，我们打开 Chrome" -> "打开 Chrome" and promotes with 1 total LLM request!
        var telemetry = new RecordingTelemetry();
        var desktop = new ControllableDesktop();
        var stubPredictor = new ControlledLocalPredictor
        {
            HandoffVerdictFactory = (_, _, _) => Task.FromResult(LocalHandoffVerdict.Compatible(0.94))
        };
        using var localActive = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            telemetry,
            () => "TestApp",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                _ => null
            },
            nowMs: () => 0,
            localPredictor: stubPredictor)!;

        int modelRequests = 0;
        using var terra = CreateTerra(() =>
        {
            Interlocked.Increment(ref modelRequests);
            return CompletedReply("rescued_plan");
        });
        using var session = CreateSession(terra, desktop, telemetry, localActive);
        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u_rescue_1");
        session.OnVoicePartialTranscript("嗯，我们打开 Chrome", "u_rescue_1", Near, identityVerified: true);
        session.OnVoiceSpeechStopped(Near, "u_rescue_1", "嗯，我们打开 Chrome");
        await WaitUntilAsync(() => Volatile.Read(ref modelRequests) == 1 && session.HasActiveSpeculativeTurnForTesting);

        var report = await session.HandleVoiceFinalTranscriptAsync("打开 Chrome", Near, "u_rescue_1")
            .WaitAsync(TimeSpan.FromSeconds(5));

        var verifyEvt = telemetry.Events.FirstOrDefault(e => e.Name == "voice.speculative_semantic_verify");
        string serializedVerify = JsonSerializer.Serialize(verifyEvt.Fields ?? new Dictionary<string, object?>());
        bool privacySafe = verifyEvt.Name == "voice.speculative_semantic_verify" &&
                           Equals(verifyEvt.Fields!["verdict"], "compatible") &&
                           Equals(verifyEvt.Fields["backend"], "local") &&
                           !serializedVerify.Contains("Chrome", StringComparison.Ordinal) &&
                           !serializedVerify.Contains("打开", StringComparison.Ordinal);
        bool promotedHit = telemetry.Events.Any(e => e.Name == "speculative.outcome" && Equals(e.Fields["hit"], true));

        check(report is { Completed: true, FinalSay: "rescued_plan" } &&
              Volatile.Read(ref modelRequests) == 1 &&
              stubPredictor.HandoffCalls == 1 &&
              promotedHit &&
              privacySafe,
            $"v1.72 E2E: local+active rescues filler/lead-in mismatch with 1 LLM call, promotes hit, and logs zero raw text (reqs={modelRequests}, handoff={stubPredictor.HandoffCalls}, hit={promotedHit}, priv={privacySafe})");

        // 2. local + shadow MUST NEVER invoke VerifyEarlyHandoffCompatibilityAsync (observe-only)!
        var telShadow = new RecordingTelemetry();
        var stubShadow = new ControlledLocalPredictor();
        using var localShadow = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            telShadow,
            () => "TestApp",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                "SKYDIVE_CLOUD_DECISION_MODE" => "shadow",
                _ => null
            },
            nowMs: () => 0,
            localPredictor: stubShadow)!;
        int shadowModelReqs = 0;
        using var terraShadow = CreateTerra(() =>
        {
            Interlocked.Increment(ref shadowModelReqs);
            return CompletedReply("shadow_cold");
        });
        using var shadowSession = CreateSession(terraShadow, new ControllableDesktop(), telShadow, localShadow);
        shadowSession.OnVoiceSessionStarted();
        shadowSession.OnVoiceSpeechStarted("u_sh_1");
        shadowSession.OnVoicePartialTranscript("嗯，我们打开 Chrome", "u_sh_1", Near, identityVerified: true);
        shadowSession.OnVoiceSpeechStopped(Near, "u_sh_1", "嗯，我们打开 Chrome");
        await WaitUntilAsync(() => Volatile.Read(ref shadowModelReqs) == 1);
        var shadowRep = await shadowSession.HandleVoiceFinalTranscriptAsync("打开 Chrome", Near, "u_sh_1")
            .WaitAsync(TimeSpan.FromSeconds(5));

        check(!localShadow.SupportsSemanticHandoffVerification &&
              stubShadow.HandoffCalls == 0 &&
              Volatile.Read(ref shadowModelReqs) == 2 &&
              shadowRep is { Completed: true, FinalSay: "shadow_cold" },
            $"v1.72 E2E: local+shadow preserves strict observe-only isolation with zero Gemma verify calls (handoff={stubShadow.HandoffCalls}, reqs={shadowModelReqs})");
    }

    private static async Task TestGemmaIncompatibleAndTimeoutColdFallbackAsync(Action<bool, string> check)
    {
        foreach (bool isTimeout in new[] { false, true })
        {
            var telemetry = new RecordingTelemetry();
            var stub = new ControlledLocalPredictor
            {
                HandoffVerdictFactory = async (_, _, ct) =>
                {
                    if (isTimeout)
                    {
                        await Task.Delay(1200, ct);
                        return LocalHandoffVerdict.Compatible(0.99);
                    }
                    return LocalHandoffVerdict.Incompatible(0.22);
                }
            };
            using var sidecar = CloudDecisionSidecar.Create(
                () => throw new InvalidOperationException("No Azure"),
                telemetry,
                () => "TestApp",
                k => k switch
                {
                    SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                    "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                    _ => null
                },
                nowMs: () => 0,
                localPredictor: stub)!;

            int modelReqs = 0;
            using var terra = CreateTerra(() =>
            {
                int n = Interlocked.Increment(ref modelReqs);
                return CompletedReply(n == 1 ? "spec_discarded" : "cold_fallback");
            });
            using var session = CreateSession(terra, new ControllableDesktop(), telemetry, sidecar);
            session.OnVoiceSessionStarted();
            session.OnVoiceSpeechStarted("u_rej");
            session.OnVoicePartialTranscript("嗯，打开设置", "u_rej", Near, identityVerified: true);
            session.OnVoiceSpeechStopped(Near, "u_rej", "嗯，打开设置");
            await WaitUntilAsync(() => Volatile.Read(ref modelReqs) == 1 && session.HasActiveSpeculativeTurnForTesting);

            var rep = await session.HandleVoiceFinalTranscriptAsync("打开设置", Near, "u_rej")
                .WaitAsync(TimeSpan.FromSeconds(5));
            var verifyEvt = telemetry.Events.FirstOrDefault(e => e.Name == "voice.speculative_semantic_verify");
            string expectedVerdict = isTimeout ? "abstain" : "incompatible";
            check(rep is { Completed: true, FinalSay: "cold_fallback" } &&
                  Volatile.Read(ref modelReqs) == 2 &&
                  Equals(verifyEvt.Fields?["verdict"], expectedVerdict),
                $"v1.72 E2E: Gemma {(isTimeout ? "timeout" : "incompatible")} fails closed to exactly one full Final cold fallback (reqs={modelReqs}, verdict={verifyEvt.Fields?["verdict"]})");
        }
    }

    private static async Task TestNewSpeechOnsetInterruptionPreservesFinalAndInputDriftForcesFreshCaptureAsync(Action<bool, string> check)
    {
        // 1. New speech onset during semantic verify cancels verify, preserves interrupted Final in _unactedVoiceBuffer,
        //    and NEVER double-submits!
        var enteredVerify = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifyCancelObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stubInt = new ControlledLocalPredictor
        {
            HandoffVerdictFactory = async (_, _, ct) =>
            {
                enteredVerify.TrySetResult();
                try { await Task.Delay(5000, ct); return LocalHandoffVerdict.Compatible(0.95); }
                catch (OperationCanceledException) { verifyCancelObserved.TrySetResult(); throw; }
            }
        };
        var telInt = new RecordingTelemetry();
        using var sidecarInt = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            telInt,
            () => "TestApp",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                _ => null
            },
            nowMs: () => 0,
            localPredictor: stubInt)!;

        int reqsInt = 0;
        var capturedBodies = new ConcurrentQueue<string>();
        using var terraInt = CreateTerra(body =>
        {
            capturedBodies.Enqueue(body);
            Interlocked.Increment(ref reqsInt);
            return CompletedReply("merged_turn");
        });
        using var sessionInt = CreateSession(terraInt, new ControllableDesktop(), telInt, sidecarInt);
        sessionInt.OnVoiceSessionStarted();
        sessionInt.OnVoiceSpeechStarted("u_int_1");
        sessionInt.OnVoicePartialTranscript("嗯，打开设置", "u_int_1", Near, identityVerified: true);
        sessionInt.OnVoiceSpeechStopped(Near, "u_int_1", "嗯，打开设置");
        await WaitUntilAsync(() => Volatile.Read(ref reqsInt) == 1 && sessionInt.HasActiveSpeculativeTurnForTesting);

        Task<AgentTurnReport?> interruptedFinalTask = sessionInt.HandleVoiceFinalTranscriptAsync("打开设置", Near, "u_int_1");
        await enteredVerify.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // User starts speaking continuation while Gemma verification is still in flight!
        sessionInt.OnVoiceSpeechStarted("u_int_2");
        var interruptedReport = await interruptedFinalTask.WaitAsync(TimeSpan.FromSeconds(2));
        await verifyCancelObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        bool verifyCancelled = verifyCancelObserved.Task.IsCompletedSuccessfully;
        bool bufferedPreserved = sessionInt.HasDeferredPreemptedVoiceFragmentsForTesting;

        // Finish second utterance -> should compose buffered "打开设置" with "查一下蓝牙"!
        sessionInt.OnVoicePartialTranscript("查一下蓝牙", "u_int_2", Near, identityVerified: true);
        sessionInt.OnVoiceSpeechStopped(Near, "u_int_2", "查一下蓝牙");
        var secondRep = await sessionInt.HandleVoiceFinalTranscriptAsync("查一下蓝牙", Near, "u_int_2")
            .WaitAsync(TimeSpan.FromSeconds(5));
        string lastBody = System.Text.RegularExpressions.Regex.Unescape(capturedBodies.LastOrDefault() ?? "");
        check(verifyCancelled &&
              interruptedReport is null &&
              bufferedPreserved &&
              secondRep is { Completed: true } &&
              lastBody.Contains("打开设置", StringComparison.Ordinal) &&
              lastBody.Contains("查一下蓝牙", StringComparison.Ordinal),
            $"v1.72 E2E: new speech onset during semantic verify cancels verify, returns null without double-submit, preserves Final in buffer, and merges with next speech (cancelled={verifyCancelled}, buf={bufferedPreserved})");

        // 2. Physical input tick changing during semantic verify MUST abort promotion and force fresh capture!
        var desktopDrift = new ControllableDesktop();
        var stubDrift = new ControlledLocalPredictor
        {
            HandoffVerdictFactory = (_, _, _) =>
            {
                desktopDrift.InputTick += 100; // simulated user physical key/click during verify!
                return Task.FromResult(LocalHandoffVerdict.Compatible(0.96));
            }
        };
        var telDrift = new RecordingTelemetry();
        using var sidecarDrift = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            telDrift,
            () => "TestApp",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                _ => null
            },
            nowMs: () => 0,
            localPredictor: stubDrift)!;
        int driftReqs = 0;
        using var terraDrift = CreateTerra(() =>
        {
            int n = Interlocked.Increment(ref driftReqs);
            return CompletedReply(n == 1 ? "stale_spec" : "fresh_after_drift");
        });
        using var sessionDrift = CreateSession(terraDrift, desktopDrift, telDrift, sidecarDrift);
        sessionDrift.OnVoiceSessionStarted();
        sessionDrift.OnVoiceSpeechStarted("u_dr");
        sessionDrift.OnVoicePartialTranscript("嗯，打开设置", "u_dr", Near, identityVerified: true);
        sessionDrift.OnVoiceSpeechStopped(Near, "u_dr", "嗯，打开设置");
        await WaitUntilAsync(() => Volatile.Read(ref driftReqs) == 1 && sessionDrift.HasActiveSpeculativeTurnForTesting);
        int capturesBeforeFinal = desktopDrift.CaptureCount;
        var driftRep = await sessionDrift.HandleVoiceFinalTranscriptAsync("打开设置", Near, "u_dr")
            .WaitAsync(TimeSpan.FromSeconds(5));
        check(driftRep is { Completed: true, FinalSay: "fresh_after_drift" } &&
              Volatile.Read(ref driftReqs) == 2 &&
              desktopDrift.CaptureCount > capturesBeforeFinal,
            $"v1.72 E2E: physical input tick change during semantic verify blocks promotion and forces fresh capture (reqs={driftReqs}, caps={capturesBeforeFinal}->{desktopDrift.CaptureCount})");
    }

    private static async Task TestMultiSegmentDecisionChainSemanticRescueAsync(Action<bool, string> check)
    {
        double now = 0;
        var telemetry = new RecordingTelemetry();
        var desktop = new ControllableDesktop();
        string? seenEarly = null, seenFinal = null;
        var stub = new ControlledLocalPredictor
        {
            ClassifyFactory = (_, _, _, _) => Task.FromResult(LocalDecisionOutcome.FromScores(0.95, 0.01)),
            HandoffVerdictFactory = (early, final, _) =>
            {
                seenEarly = early;
                seenFinal = final;
                return Task.FromResult(LocalHandoffVerdict.Compatible(0.93));
            }
        };
        using var sidecar = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            telemetry,
            () => "TestApp",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                _ => null
            },
            nowMs: () => Volatile.Read(ref now),
            localPredictor: stub)!;

        int reqs = 0;
        using var terra = CreateTerra(() =>
        {
            Interlocked.Increment(ref reqs);
            return CompletedReply("multi_seg_rescued");
        });
        using var session = CreateSession(terra, desktop, telemetry, sidecar);
        session.OnVoiceSessionStarted();

        // Segment A: "Find"
        session.OnVoiceSpeechStarted("seg_a");
        now = 200;
        session.OnVoiceSpeechStopped(Near, "seg_a", "");
        now = 300;
        // Segment B preempts A before A's Final arrives
        session.OnVoiceSpeechStarted("seg_b");
        now = 400;
        await session.HandleVoiceFinalTranscriptAsync("打开 Chrome", Near, "seg_a");
        session.OnVoicePartialTranscript("嗯，查天气", "seg_b", Near, identityVerified: true);
        await sidecar.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => Volatile.Read(ref reqs) == 1 && session.HasActiveSpeculativeTurnForTesting);

        session.OnVoiceSpeechStopped(Near, "seg_b", "嗯，查天气");
        var rep = await session.HandleVoiceFinalTranscriptAsync("查天气", Near, "seg_b")
            .WaitAsync(TimeSpan.FromSeconds(5));

        check(rep is { Completed: true, FinalSay: "multi_seg_rescued" } &&
              Volatile.Read(ref reqs) == 1 &&
              seenEarly is not null && seenEarly.Contains("打开 Chrome", StringComparison.Ordinal) && seenEarly.Contains("嗯，查天气", StringComparison.Ordinal) &&
              seenFinal is not null && seenFinal.Contains("打开 Chrome", StringComparison.Ordinal) && seenFinal.Contains("查天气", StringComparison.Ordinal),
            $"v1.72 E2E: multi-segment Decision chain passes full joined early/final text to Gemma and promotes cleanly (reqs={reqs}, early='{seenEarly}', final='{seenFinal}')");
    }

    private static async Task TestRound1RegressionsAsync(Action<bool, string> check)
    {
        // 1. Repaired transcript (TranscriptRepaired=true) MUST bypass semantic rescue completely (Codex P1#5).
        var telRep = new RecordingTelemetry();
        var stubRep = new ControlledLocalPredictor();
        using var sidecarRep = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            telRep, () => "TestApp",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                _ => null
            },
            nowMs: () => 0, localPredictor: stubRep)!;
        int repReqs = 0;
        using var terraRep = CreateTerra(() => { Interlocked.Increment(ref repReqs); return CompletedReply("repaired_cold"); });
        using var sessRep = CreateSession(terraRep, new ControllableDesktop(), telRep, sidecarRep);
        sessRep.OnVoiceSessionStarted();
        sessRep.OnVoiceSpeechStarted("u_rep");
        sessRep.OnVoicePartialTranscript("嗯，打开设置", "u_rep", Near, identityVerified: true);
        sessRep.OnVoiceSpeechStopped(Near, "u_rep", "嗯，打开设置");
        await WaitUntilAsync(() => Volatile.Read(ref repReqs) == 1);
        var repairedMetrics = Near with { TranscriptRepaired = true };
        var repOutcome = await sessRep.HandleVoiceFinalTranscriptAsync("打开设置", repairedMetrics, "u_rep").WaitAsync(TimeSpan.FromSeconds(5));
        check(stubRep.HandoffCalls == 0 && Volatile.Read(ref repReqs) == 2 && repOutcome is { Completed: true, FinalSay: "repaired_cold" },
            $"v1.72 R1 P1#5: TranscriptRepaired=true skips Gemma semantic rescue and runs full Final cold fallback (handoff={stubRep.HandoffCalls}, reqs={repReqs})");

        // 2. ClearDesktopAnnotations during semantic verify wakes verify and runs ONE fresh-capture cold fallback instead of swallowing Final (Codex P1#2)!
        var enteredClear = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stubClear = new ControlledLocalPredictor
        {
            HandoffVerdictFactory = async (_, _, ct) =>
            {
                enteredClear.TrySetResult();
                await Task.Delay(5000, ct);
                return LocalHandoffVerdict.Compatible(0.95);
            }
        };
        var telClear = new RecordingTelemetry();
        using var sidecarClear = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            telClear, () => "TestApp",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                _ => null
            },
            nowMs: () => 0, localPredictor: stubClear)!;
        var deskClear = new ControllableDesktop();
        int clearReqs = 0;
        using var terraClear = CreateTerra(() => { int n = Interlocked.Increment(ref clearReqs); return CompletedReply(n == 1 ? "spec_stale" : "fresh_after_clear"); });
        using var sessClear = CreateSession(terraClear, deskClear, telClear, sidecarClear);
        sessClear.OnVoiceSessionStarted();
        sessClear.OnVoiceSpeechStarted("u_clr");
        sessClear.OnVoicePartialTranscript("嗯，打开设置", "u_clr", Near, identityVerified: true);
        sessClear.OnVoiceSpeechStopped(Near, "u_clr", "嗯，打开设置");
        await WaitUntilAsync(() => Volatile.Read(ref clearReqs) == 1 && sessClear.HasActiveSpeculativeTurnForTesting);
        int capsBeforeClear = deskClear.CaptureCount;
        Task<AgentTurnReport?> clrTask = sessClear.HandleVoiceFinalTranscriptAsync("打开设置", Near, "u_clr");
        await enteredClear.Task.WaitAsync(TimeSpan.FromSeconds(2));
        sessClear.ClearDesktopAnnotationsByUser();
        var clrRep = await clrTask.WaitAsync(TimeSpan.FromSeconds(5));
        check(clrRep is { Completed: true, FinalSay: "fresh_after_clear" } &&
              Volatile.Read(ref clearReqs) == 2 &&
              deskClear.CaptureCount > capsBeforeClear,
            $"v1.72 R1 P1#2: clearing annotations during semantic verify wakes verify and runs fresh-capture cold fallback instead of swallowing Final (say={clrRep?.FinalSay}, reqs={clearReqs})");

        // 3. Atomic handoff during synchronous voice.speculative_semantic_verify telemetry + latency_ms in ms (Codex P1#1 & P2#7)!
        double monoSec = 10.0;
        bool firedOnsetDuringTelemetry = false;
        AgentSession? sessRef = null;
        var telHook = new RecordingTelemetry
        {
            OnEvent = (name, _) =>
            {
                if (name == "voice.speculative_semantic_verify" && !firedOnsetDuringTelemetry)
                {
                    firedOnsetDuringTelemetry = true;
                    // Intervening speech onset during telemetry callback MUST see _isPromotingSpeculative=true (turnBusy),
                    // NEVER silently drop A!
                    sessRef?.OnVoiceSpeechStarted("u_intervene_b");
                }
            }
        };
        var stubUnit = new ControlledLocalPredictor
        {
            HandoffVerdictFactory = (_, _, _) =>
            {
                monoSec += 0.125; // 125 ms in seconds!
                return Task.FromResult(LocalHandoffVerdict.Compatible(0.95));
            }
        };
        using var sidecarUnit = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            telHook, () => "TestApp",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                _ => null
            },
            nowMs: () => monoSec * 1000.0, localPredictor: stubUnit)!;
        int unitReqs = 0;
        using var terraUnit = CreateTerra(() => { Interlocked.Increment(ref unitReqs); return CompletedReply("atomic_handoff_ok"); });
        using var sessUnit = new AgentSession(
            terraUnit, SkydiveWireProtocol.Default, new ControllableDesktop(), new NullOverlay(),
            telHook, new NullArchive(), new NullMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false, SpeculativePartialAsrEnabled = true, VoiceHoldEnabled = false, VadMinUtterancePeakRms = 0.015 },
            monotonicNowProvider: () => monoSec, cloudDecision: sidecarUnit);
        sessUnit.DesktopControlEnabled = true;
        sessUnit.ScreenAccessEnabled = true;
        sessRef = sessUnit;
        sessUnit.OnVoiceSessionStarted();
        sessUnit.OnVoiceSpeechStarted("u_atomic_a");
        sessUnit.OnVoicePartialTranscript("嗯，打开设置", "u_atomic_a", Near, identityVerified: true);
        sessUnit.OnVoiceSpeechStopped(Near, "u_atomic_a", "嗯，打开设置");
        await WaitUntilAsync(() => Volatile.Read(ref unitReqs) == 1 && sessUnit.HasActiveSpeculativeTurnForTesting);
        var atomicRep = await sessUnit.HandleVoiceFinalTranscriptAsync("打开设置", Near, "u_atomic_a").WaitAsync(TimeSpan.FromSeconds(5));
        var unitEvt = telHook.Events.FirstOrDefault(e => e.Name == "voice.speculative_semantic_verify");
        double reportedLatencyMs = unitEvt.Fields is not null && unitEvt.Fields.TryGetValue("latency_ms", out var lm) && lm is double d ? d : -1.0;
        check(firedOnsetDuringTelemetry &&
              atomicRep is { Completed: true, FinalSay: "atomic_handoff_ok" } &&
              Math.Abs(reportedLatencyMs - 125.0) < 0.5,
            $"v1.72 R1 P1#1 & P2#7: atomic handoff prevents A loss during telemetry onset & reports latency_ms in ms (fired={firedOnsetDuringTelemetry}, say={atomicRep?.FinalSay}, latencyMs={reportedLatencyMs})");

        // 4. Concurrent CloudDecisionSidecar.Dispose during VerifyEarlyHandoffCompatibilityAsync never throws ObjectDisposedException (Codex P2#6)!
        var enteredDisp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stubDisp = new ControlledLocalPredictor
        {
            HandoffVerdictFactory = async (_, _, ct) =>
            {
                enteredDisp.TrySetResult();
                await Task.Delay(5000, ct);
                return LocalHandoffVerdict.Compatible(0.95);
            }
        };
        var sidecarDisp = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            new RecordingTelemetry(), () => "TestApp",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                _ => null
            },
            nowMs: () => 0, localPredictor: stubDisp)!;
        Task<LocalHandoffVerdict> dispTask = sidecarDisp.VerifyEarlyHandoffCompatibilityAsync("嗯，打开设置", "打开设置");
        await enteredDisp.Task.WaitAsync(TimeSpan.FromSeconds(2));
        sidecarDisp.Dispose();
        LocalHandoffVerdict dispVerdict = await dispTask.WaitAsync(TimeSpan.FromSeconds(2));
        LocalHandoffVerdict afterDispVerdict = await sidecarDisp.VerifyEarlyHandoffCompatibilityAsync("嗯，打开设置", "打开设置");
        check(dispVerdict.Kind == LocalHandoffVerdictKind.Abstain &&
              afterDispVerdict.Kind == LocalHandoffVerdictKind.Abstain &&
              afterDispVerdict.AbstainReason == "unsupported",
            $"v1.72 R1 P2#6: concurrent & post-Dispose VerifyEarlyHandoffCompatibilityAsync abstain cleanly with zero ObjectDisposedException (during={dispVerdict.AbstainReason}, after={afterDispVerdict.AbstainReason})");

        // 5. ClearDesktopAnnotations followed immediately by OnVoiceSpeechStarted before verify wakes MUST still preserve Final in buffer (Codex R2 P1#1)!
        var enteredClrOnset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClrOnset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stubClrOnset = new ControlledLocalPredictor
        {
            HandoffVerdictFactory = async (_, _, _) =>
            {
                enteredClrOnset.TrySetResult();
                await releaseClrOnset.Task.ConfigureAwait(false); // stays suspended until after Clear + OnVoiceSpeechStarted!
                return LocalHandoffVerdict.Abstain("cancelled");
            }
        };
        var telClrOnset = new RecordingTelemetry();
        using var sidecarClrOnset = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            telClrOnset, () => "TestApp",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                _ => null
            },
            nowMs: () => 0, localPredictor: stubClrOnset)!;
        int clrOnsetReqs = 0;
        using var terraClrOnset = CreateTerra(() => { Interlocked.Increment(ref clrOnsetReqs); return CompletedReply("ok"); });
        using var sessClrOnset = CreateSession(terraClrOnset, new ControllableDesktop(), telClrOnset, sidecarClrOnset);
        sessClrOnset.OnVoiceSessionStarted();
        sessClrOnset.OnVoiceSpeechStarted("u_co_1");
        sessClrOnset.OnVoicePartialTranscript("嗯，打开设置", "u_co_1", Near, identityVerified: true);
        sessClrOnset.OnVoiceSpeechStopped(Near, "u_co_1", "嗯，打开设置");
        await WaitUntilAsync(() => Volatile.Read(ref clrOnsetReqs) == 1 && sessClrOnset.HasActiveSpeculativeTurnForTesting);
        Task<AgentTurnReport?> coTask = sessClrOnset.HandleVoiceFinalTranscriptAsync("打开设置", Near, "u_co_1");
        await enteredClrOnset.Task.WaitAsync(TimeSpan.FromSeconds(2));
        sessClrOnset.ClearDesktopAnnotationsByUser();
        sessClrOnset.OnVoiceSpeechStarted("u_co_2"); // arrives BEFORE verify task resumes!
        releaseClrOnset.TrySetResult();
        var coRep = await coTask.WaitAsync(TimeSpan.FromSeconds(2));
        check(coRep is null && sessClrOnset.HasDeferredPreemptedVoiceFragmentsForTesting,
            $"v1.72 R2 P1#1: ClearDesktopAnnotations + immediate OnVoiceSpeechStarted preserves Final in unacted buffer (buf={sessClrOnset.HasDeferredPreemptedVoiceFragmentsForTesting})");
    }

    private static TerraResponsesClient CreateTerra(Func<HttpResponseMessage> reply) =>
        CreateTerra(_ => reply());

    private static TerraResponsesClient CreateTerra(Func<string, HttpResponseMessage> reply)
    {
        var terra = new TerraResponsesClient(FakeConnection, new LambdaHttpHandler(async req =>
        {
            string body = req.Content is not null ? await req.Content.ReadAsStringAsync() : "";
            return reply(body);
        }));
        terra.SyncPictureGeometry(1056, 594, 1.5, CursorSpeedPreset.Balanced);
        return terra;
    }

    private static AgentSession CreateSession(TerraResponsesClient terra, ControllableDesktop desktop, RecordingTelemetry telemetry, CloudDecisionSidecar sidecar)
    {
        var opts = new AgentSessionOptions
        {
            EnableInterCommandPacing = false,
            SpeculativePartialAsrEnabled = true,
            VoiceHoldEnabled = false,
            VadMinUtterancePeakRms = 0.015
        };
        var session = new AgentSession(
            terra,
            SkydiveWireProtocol.Default,
            desktop,
            new NullOverlay(),
            telemetry,
            new NullArchive(),
            new NullMemory(),
            opts,
            cloudDecision: sidecar);
        session.DesktopControlEnabled = true;
        session.ScreenAccessEnabled = true;
        return session;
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

    private static HttpResponseMessage CompletedReply(string say)
    {
        string sse =
            "data: {\"type\":\"response.created\",\"response\":{\"id\":\"r_v172\"}}\n\n" +
            $"data: {{\"type\":\"response.output_text.delta\",\"delta\":{JsonSerializer.Serialize($"say \"{say}\"\ndone\n")}}}\n\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"r_v172\",\"status\":\"completed\"}}\n\n";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };
    }

    private static async Task WaitUntilAsync(Func<bool> cond, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(10);
    }

    private sealed class ControlledLocalPredictor : ILocalDecisionPredictor
    {
        public int HandoffCalls;
        public Func<string, string, string, CancellationToken, Task<LocalDecisionOutcome>>? ClassifyFactory { get; set; }
        public Func<string, string, CancellationToken, Task<LocalHandoffVerdict>>? HandoffVerdictFactory { get; set; }

        public Task WarmUpAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<string?> EnsureSetupAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<LocalDecisionOutcome> ClassifyAsync(string partialTranscript, string frontmostApp, string activeTurnStatus, CancellationToken ct = default, bool allowSetup = true) =>
            ClassifyFactory is not null
                ? ClassifyFactory(partialTranscript, frontmostApp, activeTurnStatus, ct)
                : Task.FromResult(LocalDecisionOutcome.FromScores(0.05, 0.01));

        public Task<LocalHandoffVerdict> VerifyEarlyHandoffCompatibilityAsync(string dispatchedPartial, string finalTranscript, CancellationToken ct = default)
        {
            Interlocked.Increment(ref HandoffCalls);
            return HandoffVerdictFactory is not null
                ? HandoffVerdictFactory(dispatchedPartial, finalTranscript, ct)
                : Task.FromResult(LocalHandoffVerdict.Compatible(0.95));
        }

        public void Dispose() { }
    }

    private sealed class LambdaHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => fn(request);
    }

    private sealed class ControllableDesktop : IDesktopEnvironment
    {
        private static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xD9];
        public int CaptureCount;
        public uint InputTick = 42;
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "Window";
        public bool IsForegroundSelf => false;
        public int ActiveExternalProcessId => 1001;
        public nint ActiveExternalWindowHandle => (nint)2001;
        public nint ActiveDisplayHandle => (nint)3001;
        public bool IsInUnstableDisplayTransition => false;
        public long DisplayTopologyRevision => 1;
        public CursorSpeedPreset CursorSpeed => CursorSpeedPreset.Balanced;
        public IReadOnlyList<string> HeldInputs => Array.Empty<string>();
        public uint GetLastInputTick() => InputTick;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct)
        {
            int seq = Interlocked.Increment(ref CaptureCount);
            return Task.FromResult(new CapturedFrame(
                seq,
                DateTimeOffset.UtcNow,
                FakeJpeg,
                1056,
                594,
                new PixelRect(0, 0, 1584, 891),
                (nint)3001,
                (nint)2001,
                "TestApp",
                "Window"));
        }
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", mutatesDesktop: true));
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class RecordingTelemetry : ITelemetrySink
    {
        private int _seq;
        public Action<string, IReadOnlyDictionary<string, object?>?>? OnEvent { get; set; }
        public ConcurrentQueue<(string Name, int TurnId, Dictionary<string, object?> Fields)> Events { get; } = new();
        public string TelemetryDirectory => string.Empty;
        public int AllocateTurnId() => Interlocked.Increment(ref _seq);
        public string AllocateUtteranceId() => $"u_v172_{Interlocked.Increment(ref _seq)}";
        public string SaveFrame(int turnId, int step, string label, byte[] jpeg) => string.Empty;
        public string? GenerateHtmlReport() => null;
        public void RecordEvent(string eventName, int turnId, IReadOnlyDictionary<string, object?>? fields = null)
        {
            var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (fields is not null)
                foreach (var kv in fields)
                    copy[kv.Key] = kv.Value;
            Events.Enqueue((eventName, turnId, copy));
            OnEvent?.Invoke(eventName, copy);
        }
    }
}
