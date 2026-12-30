using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Skydive.Core.Tests;

internal static class V171LocalGemmaDecisionTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestLoopbackUrlValidationAndBackendParsing(check);
        await TestDualSlotProtocolCalibrationAndIndependentCancelThresholdAsync(check);
        await TestWarmUpPreemptionAndSetupStoppedRaceAndTimeoutDrainAsync(check);
        await TestZeroAzureDependencyShadowDefaultAndHandoffPrimitiveAsync(check);
        await TestRound1P2RegressionsAsync(check);
    }

    private static void TestLoopbackUrlValidationAndBackendParsing(Action<bool, string> check)
    {
        Uri? uDefault = LlamaGemmaDecisionClient.ResolveLoopbackLocalUrl(null);
        Uri? uLocalhost = LlamaGemmaDecisionClient.ResolveLoopbackLocalUrl("http://localhost:8090/");
        Uri? uIpv6 = LlamaGemmaDecisionClient.ResolveLoopbackLocalUrl("http://[::1]:8088");
        Uri? uHttps = LlamaGemmaDecisionClient.ResolveLoopbackLocalUrl("https://127.0.0.1:8088");
        Uri? u127002 = LlamaGemmaDecisionClient.ResolveLoopbackLocalUrl("http://127.0.0.2:8088");
        Uri? uDecimal = LlamaGemmaDecisionClient.ResolveLoopbackLocalUrl("http://2130706433:8088");
        Uri? uDns = LlamaGemmaDecisionClient.ResolveLoopbackLocalUrl("http://my-pc.local:8088");
        Uri? uPath = LlamaGemmaDecisionClient.ResolveLoopbackLocalUrl("http://127.0.0.1:8088/v1");
        Uri? uUserInfo = LlamaGemmaDecisionClient.ResolveLoopbackLocalUrl("http://user:pass@127.0.0.1:8088");
        Uri? uQuery = LlamaGemmaDecisionClient.ResolveLoopbackLocalUrl("http://127.0.0.1:8088/?x=1");
        Uri? uPortZero = LlamaGemmaDecisionClient.ResolveLoopbackLocalUrl("http://127.0.0.1:0");

        check(uDefault?.AbsoluteUri == "http://127.0.0.1:8088/" &&
              uLocalhost?.AbsoluteUri == "http://127.0.0.1:8090/" &&
              uIpv6?.AbsoluteUri == "http://[::1]:8088/" &&
              uHttps is null &&
              u127002 is null &&
              uDecimal is null &&
              uDns is null &&
              uPath is null &&
              uUserInfo is null &&
              uQuery is null &&
              uPortZero is null,
            $"v1.71 local Gemma: strict loopback URL allowlist rewrites localhost->127.0.0.1 and rejects https/127.0.0.2/decimal/DNS/path/userinfo/query/port0 (def={uDefault}, lh={uLocalhost}, v6={uIpv6})");

        var telemetry = new RecordingTelemetry();
        using var invalidBackend = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("Azure connection MUST NOT be constructed for invalid backend"),
            telemetry,
            () => "Edge",
            k => k == SkydiveEnvConfig.DecisionBackendEnvVar ? "gemma_magic" : null);
        using var badLocalUrl = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("Azure connection MUST NOT be constructed for local backend"),
            telemetry,
            () => "Edge",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                SkydiveEnvConfig.DecisionLocalUrlEnvVar => "http://evil.example.com:8088",
                _ => null
            });

        bool invalidLogged = telemetry.Events.Any(e => e.Name == "voice.cloud_decision_disabled" && Equals(e.Fields["reason"], "invalid_backend"));
        bool nonLoopbackLogged = telemetry.Events.Any(e => e.Name == "voice.cloud_decision_disabled" && Equals(e.Fields["reason"], "non_loopback_local_url"));
        check(invalidBackend is null && badLocalUrl is null && invalidLogged && nonLoopbackLogged,
            "v1.71 local Gemma: invalid backend and non-loopback local URL fail closed with voice.cloud_decision_disabled and zero Azure calls");
    }

    private static async Task TestDualSlotProtocolCalibrationAndIndependentCancelThresholdAsync(Action<bool, string> check)
    {
        var server = new FakeLlamaServer();
        var telemetry = new RecordingTelemetry();
        double now = 0;

        // 1. High start (raw ~0.9999 -> calibrated ~0.91), low cancel (raw 0.00001 -> calibrated ~0.99? Wait: test exact Platt calibration!)
        // Check Platt formula for slot 1: a=1.4603312928737358, b=23.050934446864993
        // At raw = 1e-9 -> logit = ln(1e-9) = -20.723 -> a*logit+b = -30.26 + 23.05 = -7.21 -> sigmoid ~ 0.00074 (<< 0.328!)
        // At raw = 1e-7 -> logit = ln(1e-7) = -16.118 -> a*logit+b = -23.54 + 23.05 = -0.49 -> sigmoid ~ 0.380 (>= 0.328477 -> CANCEL!)
        // At slot 0: a=0.1538982287277053, b=0.8881435252687626: raw=0.999 -> logit=6.906 -> 1.06+0.89=1.95 -> sigmoid ~ 0.875 (>= 0.85 -> DISPATCH!)
        server.Slot0YesProb = 0.999;
        server.Slot1YesProb = 1e-9;

        int azureFactoryCalls = 0;
        var proposals = new ConcurrentQueue<CloudDecisionSidecar.Proposal>();
        using var sidecar = CloudDecisionSidecar.Create(
            () => { Interlocked.Increment(ref azureFactoryCalls); throw new InvalidOperationException("No Azure"); },
            telemetry,
            () => "Chrome",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                SkydiveEnvConfig.DecisionLocalUrlEnvVar => "http://127.0.0.1:8088",
                "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                _ => null
            },
            server.CreateHandler(),
            () => now);

        sidecar!.PlanSuggested += p => proposals.Enqueue(p);
        sidecar.Start("u_loc_1", preempted: false);
        // local minElapsedMs defaults to 0!
        sidecar.Partial("u_loc_1", "打开 Chrome 查一下天气");
        await sidecar.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));

        bool dispatchedFirst = proposals.TryDequeue(out var prop1) && prop1.Uid == "u_loc_1";
        var tick1 = telemetry.Events.FirstOrDefault(e => e.Name == "voice.cloud_decision_tick");
        bool tick1Ok = tick1.Name == "voice.cloud_decision_tick" &&
                       Equals(tick1.Fields["backend"], "local") &&
                       Equals(tick1.Fields["outcome"], "plan_eligible");

        // Verify compact UTF-8 unescaped CJK state JSON & exact sampling params sent to /completion!
        bool protocolOk = server.HealthCalls == 1 &&
                          server.TokenizeCalls == 2 &&
                          server.ApplyTemplateCalls == 2 &&
                          server.CompletionPrompts.Any(p => p.Contains("\"user_partial_transcript\":\"打开 Chrome 查一下天气\"", StringComparison.Ordinal)) &&
                          server.SawValidCompletionParams;

        // 2. Test independent Gemma cancel threshold (0.32847715446080833):
        //    calibrated cancel ~ 0.380 is < cloud 0.85 yet >= Gemma 0.328477 -> MUST classify cancel_or_correction and NOT dispatch!
        server.Slot0YesProb = 0.999;
        server.Slot1YesProb = 1e-7;
        sidecar.Start("u_loc_2", preempted: false);
        sidecar.Partial("u_loc_2", "打开 Chrome 算了别开了");
        await sidecar.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));

        var ticks = telemetry.Events.Where(e => e.Name == "voice.cloud_decision_tick").ToList();
        bool gemmaCancelTriggered = ticks.Count == 2 &&
                                    Equals(ticks[1].Fields["outcome"], "cancel_or_correction") &&
                                    Equals(ticks[1].Fields["would_dispatch"], false) &&
                                    proposals.IsEmpty;

        check(azureFactoryCalls == 0 && dispatchedFirst && tick1Ok && protocolOk && gemmaCancelTriggered,
            $"v1.71 local Gemma: dual-slot /health+/tokenize+/apply-template+/completion Platt calibration, 0ms local default, and independent 0.3285 cancel threshold verified (az={azureFactoryCalls}, disp={dispatchedFirst}, proto={protocolOk}, cancel={gemmaCancelTriggered})");
    }

    private static async Task TestWarmUpPreemptionAndSetupStoppedRaceAndTimeoutDrainAsync(Action<bool, string> check)
    {
        // 1. WarmUp preemption: slow warmup /completion gets cancelled immediately when live ClassifyAsync arrives,
        //    and setup (/health+/tokenize+/apply-template) is reused without re-running!
        var warmupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var warmupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool warmupWasCancelled = false;
        var srv = new FakeLlamaServer
        {
            Slot0YesProb = 0.999,
            Slot1YesProb = 1e-9,
            OnCompletionAsync = async (prompt, ct) =>
            {
                if (prompt.Contains("\"user_partial_transcript\":\"\"", StringComparison.Ordinal))
                {
                    warmupEntered.TrySetResult();
                    try { await warmupGate.Task.WaitAsync(ct); }
                    catch (OperationCanceledException) { warmupWasCancelled = true; throw; }
                }
            }
        };

        using (var client = new LlamaGemmaDecisionClient(new Uri("http://127.0.0.1:8088/"), srv.CreateHandler()))
        {
            Task warmTask = client.WarmUpAsync();
            await warmupEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var liveRes = await client.ClassifyAsync("打开设置", "Explorer", "idle");
            await warmTask.WaitAsync(TimeSpan.FromSeconds(2));
            check(warmupWasCancelled && liveRes.HasScores && srv.HealthCalls == 1 && srv.ApplyTemplateCalls == 2,
                $"v1.71 local Gemma: live ClassifyAsync preempts in-flight warmup completions while reusing cached setup (preempted={warmupWasCancelled}, ok={liveRes.HasScores}, health={srv.HealthCalls})");
        }

        // 2. SpeechStopped during Setup wait MUST NOT emit a first post-stop dispatch!
        var setupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSetup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var srvRace = new FakeLlamaServer
        {
            OnHealthAsync = async ct =>
            {
                setupEntered.TrySetResult();
                await releaseSetup.Task.WaitAsync(ct);
            }
        };
        var telRace = new RecordingTelemetry();
        using (var sidecarRace = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            telRace,
            () => "Chrome",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                _ => null
            },
            srvRace.CreateHandler(),
            () => 0))
        {
            sidecarRace!.Start("u_race", preempted: false);
            sidecarRace.Partial("u_race", "打开浏览器");
            await setupEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            sidecarRace.Stop("u_race", allowSalvage: true); // speech stopped BEFORE setup finished!
            releaseSetup.TrySetResult();
            await sidecarRace.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            check(srvRace.CompletionCalls == 0 && !telRace.Events.Any(e => e.Name == "voice.cloud_decision_tick"),
                $"v1.71 local Gemma: SpeechStopped during setup aborts before /completion dispatch (completions={srvRace.CompletionCalls})");
        }

        // 3. Logical timeout (120ms) records timeout abstain immediately AND cancels in-flight completions cleanly!
        bool liveCancelledOnTimeout = false;
        var srvTimeout = new FakeLlamaServer
        {
            OnCompletionAsync = async (_, ct) =>
            {
                try { await Task.Delay(5000, ct); }
                catch (OperationCanceledException) { liveCancelledOnTimeout = true; throw; }
            }
        };
        var telTimeout = new RecordingTelemetry();
        using (var sidecarTimeout = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            telTimeout,
            () => "Chrome",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                "SKYDIVE_DECISION_TIMEOUT_MS" => "120",
                _ => null
            },
            srvTimeout.CreateHandler(),
            () => 0))
        {
            sidecarTimeout!.Start("u_to", preempted: false);
            sidecarTimeout.Partial("u_to", "打开计算器");
            await sidecarTimeout.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            bool timedOutTick = telTimeout.Events.Any(e => e.Name == "voice.cloud_decision_tick" && Equals(e.Fields["abstain_reason"], "timeout"));
            check(timedOutTick && liveCancelledOnTimeout,
                $"v1.71 local Gemma: timeout records abstain(timeout) and cancels/drains in-flight local completions (tick={timedOutTick}, cancelled={liveCancelledOnTimeout})");
        }
    }

    private static async Task TestZeroAzureDependencyShadowDefaultAndHandoffPrimitiveAsync(Action<bool, string> check)
    {
        // 1. Default mode for local backend (when SKYDIVE_CLOUD_DECISION_MODE unset) MUST be shadow (zero proposals emitted)!
        var srv = new FakeLlamaServer { Slot0YesProb = 0.999, Slot1YesProb = 1e-9 };
        var tel = new RecordingTelemetry();
        int proposalCount = 0;
        using (var shadowSidecar = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            tel,
            () => "Chrome",
            k => k == SkydiveEnvConfig.DecisionBackendEnvVar ? "local" : null,
            srv.CreateHandler(),
            () => 0))
        {
            shadowSidecar!.PlanSuggested += _ => Interlocked.Increment(ref proposalCount);
            shadowSidecar.Start("u_sh", preempted: false);
            shadowSidecar.Partial("u_sh", "打开 Chrome");
            await shadowSidecar.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            var tick = tel.Events.FirstOrDefault(e => e.Name == "voice.cloud_decision_tick");
            check(!shadowSidecar.IsActive &&
                  proposalCount == 0 &&
                  Equals(tick.Fields["mode"], "shadow") &&
                  Equals(tick.Fields["outcome"], "shadow_would_dispatch"),
                $"v1.71 local Gemma: SKYDIVE_DECISION_BACKEND=local defaults to shadow with zero early proposals (active={shadowSidecar.IsActive}, proposals={proposalCount})");
        }

        // 2. HTTP 3xx redirect is strictly rejected as non_loopback_local_url!
        using (var redirClient = new LlamaGemmaDecisionClient(
            new Uri("http://127.0.0.1:8088/"),
            new LambdaHandler(_ =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://attacker.example.com/");
                return r;
            })))
        {
            var redirOutcome = await redirClient.ClassifyAsync("open Chrome", "Explorer", "idle");
            check(!redirOutcome.HasScores && redirOutcome.AbstainReason == "non_loopback_local_url",
                $"v1.71 local Gemma: HTTP 3xx redirect rejected as non_loopback_local_url (reason={redirOutcome.AbstainReason})");
        }

        // 3. VerifyEarlyHandoffCompatibilityAsync primitive (compatible >= 0.80, incompatible < 0.80, id_slot=-1, n_probs=16)!
        var srvHandoff = new FakeLlamaServer { HandoffYesProb = 0.92 };
        using (var handoffClient = new LlamaGemmaDecisionClient(new Uri("http://127.0.0.1:8088/"), srvHandoff.CreateHandler()))
        {
            var vCompat = await handoffClient.VerifyEarlyHandoffCompatibilityAsync("我们打开 Teams", "打开 Teams 给玉林发消息");
            srvHandoff.HandoffYesProb = 0.12;
            var vIncompat = await handoffClient.VerifyEarlyHandoffCompatibilityAsync("打开 Teams", "打开 Chrome");
            check(vCompat.Kind == LocalHandoffVerdictKind.Compatible &&
                  vCompat.Probability > 0.90 &&
                  vIncompat.Kind == LocalHandoffVerdictKind.Incompatible &&
                  vIncompat.Probability < 0.20 &&
                  srvHandoff.SawHandoffSlotMinusOne,
                $"v1.71 local Gemma: VerifyEarlyHandoffCompatibilityAsync uses id_slot=-1 & 0.80 threshold cleanly (compat={vCompat.Kind}, incompat={vIncompat.Kind})");
        }
    }

    private static async Task TestRound1P2RegressionsAsync(Action<bool, string> check)
    {
        // P2 #1: Local Gemma threshold MUST NOT inherit cloud SKYDIVE_DECISION_THRESHOLD (must remain 0.85 unless SKYDIVE_GEMMA_DECISION_THRESHOLD is set).
        // Slot 0 raw=0.6 -> logit=0.4055 -> 0.1539*0.4055 + 0.8881 = 0.9505 -> sigmoid ~ 0.721 (< 0.85, > 0.20)!
        var srvThresh = new FakeLlamaServer { Slot0YesProb = 0.60, Slot1YesProb = 1e-9 };
        var telThresh = new RecordingTelemetry();
        int cloudLeakProposals = 0;
        using (var sidecarThresh = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            telThresh,
            () => "Chrome",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                "SKYDIVE_DECISION_THRESHOLD" => "0.20",
                _ => null
            },
            srvThresh.CreateHandler(),
            () => 0))
        {
            sidecarThresh!.PlanSuggested += _ => Interlocked.Increment(ref cloudLeakProposals);
            sidecarThresh.Start("u_thr", preempted: false);
            sidecarThresh.Partial("u_thr", "打开 Chrome");
            await sidecarThresh.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            var t = telThresh.Events.FirstOrDefault(e => e.Name == "voice.cloud_decision_tick");
            check(cloudLeakProposals == 0 && Equals(t.Fields["outcome"], "hold"),
                $"v1.71 P2#1: local backend ignores cloud SKYDIVE_DECISION_THRESHOLD=0.20 and enforces 0.85 default (proposals={cloudLeakProposals}, outcome={t.Fields["outcome"]})");
        }

        // P2 #2: Shared monotonic deadline across setup + inference (setup consuming >= budget times out BEFORE /completion).
        double clockMs = 0;
        var srvBudget = new FakeLlamaServer
        {
            OnHealthAsync = _ => { clockMs += 900; return Task.CompletedTask; }
        };
        var telBudget = new RecordingTelemetry();
        using (var sidecarBudget = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            telBudget,
            () => "Chrome",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                "SKYDIVE_DECISION_TIMEOUT_MS" => "850",
                _ => null
            },
            srvBudget.CreateHandler(),
            () => clockMs))
        {
            sidecarBudget!.Start("u_bdg", preempted: false);
            sidecarBudget.Partial("u_bdg", "打开设置");
            await sidecarBudget.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            bool budgetAbstained = telBudget.Events.Any(e => e.Name == "voice.cloud_decision_tick" && Equals(e.Fields["abstain_reason"], "timeout"));
            check(budgetAbstained && srvBudget.CompletionCalls == 0,
                $"v1.71 P2#2: setup exhausting shared logical deadline abstains as timeout without starting /completion (completions={srvBudget.CompletionCalls})");
        }

        // P2 #3: Strict physical single-flight on non-cooperative timeout (never overlaps a second ClassifyAsync while first is still running).
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int activeCalls = 0, maxConcurrentCalls = 0, totalClassifyCalls = 0;
        var fakeStub = new StubLocalPredictor(
            classifyAsync: async (text, _, _, _) =>
            {
                int callNum = Interlocked.Increment(ref totalClassifyCalls);
                int cur = Interlocked.Increment(ref activeCalls);
                int prev;
                do { prev = Volatile.Read(ref maxConcurrentCalls); }
                while (cur > prev && Interlocked.CompareExchange(ref maxConcurrentCalls, cur, prev) != prev);
                try
                {
                    if (callNum == 1)
                    {
                        firstEntered.TrySetResult();
                        await releaseFirst.Task.ConfigureAwait(false); // deliberately ignores CancellationToken!
                        return LocalDecisionOutcome.Abstain("timeout");
                    }
                    return LocalDecisionOutcome.FromScores(0.95, 0.01);
                }
                finally
                {
                    Interlocked.Decrement(ref activeCalls);
                }
            });
        var telSf = new RecordingTelemetry();
        using (var sidecarSf = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            telSf,
            () => "Chrome",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                "SKYDIVE_DECISION_TIMEOUT_MS" => "60",
                _ => null
            },
            nowMs: () => 0,
            localPredictor: fakeStub))
        {
            sidecarSf!.Start("u_sf", preempted: false);
            sidecarSf.Partial("u_sf", "打开第一段");
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(120); // first call timed out logically, still physically running!
            sidecarSf.Partial("u_sf", "打开第一段补充更多内容");
            await Task.Delay(80);
            bool stillSingleFlight = Volatile.Read(ref totalClassifyCalls) == 1;
            releaseFirst.TrySetResult();
            await sidecarSf.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            check(stillSingleFlight && Volatile.Read(ref maxConcurrentCalls) == 1 && Volatile.Read(ref totalClassifyCalls) == 2,
                $"v1.71 P2#3: physical single-flight holds until non-cooperative timed-out flight actually drains (beforeRelease={stillSingleFlight}, maxConc={maxConcurrentCalls}, total={totalClassifyCalls})");
        }

        // P2 #4: Sole waiter times out on setup while underlying /health later fails; next caller after server recovery MUST succeed on first try!
        var failGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var healthEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int healthAttempt = 0;
        var srvRecover = new FakeLlamaServer
        {
            Slot0YesProb = 0.999,
            Slot1YesProb = 1e-9,
            OnHealthAsync = async _ =>
            {
                if (Interlocked.Increment(ref healthAttempt) == 1)
                {
                    healthEntered.TrySetResult();
                    await failGate.Task.ConfigureAwait(false);
                    throw new HttpRequestException("server down on attempt 1");
                }
            }
        };
        using (var recoverClient = new LlamaGemmaDecisionClient(new Uri("http://127.0.0.1:8088/"), srvRecover.CreateHandler()))
        {
            using var waiterCts = new CancellationTokenSource();
            Task<string?> firstSetup = recoverClient.EnsureSetupAsync(waiterCts.Token);
            await healthEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            waiterCts.Cancel(); // sole waiter cancels BEFORE underlying /health faults!
            string? firstErr = await firstSetup.WaitAsync(TimeSpan.FromSeconds(2));
            failGate.TrySetResult(); // now underlying task faults!
            await Task.Delay(50);
            var recoveredOutcome = await recoverClient.ClassifyAsync("打开记事本", "Explorer", "idle");
            check(firstErr == "cancelled" && recoveredOutcome.HasScores && healthAttempt == 2,
                $"v1.71 P2#4: faulted shared setup after waiter cancellation self-clears so next caller succeeds immediately (firstErr={firstErr}, ok={recoveredOutcome.HasScores}, attempts={healthAttempt})");
        }

        // R2 #1: Deadline exceeded by the time synchronous/fast inference returns MUST still abstain as timeout!
        double clockR2 = 0;
        var stubLate = new StubLocalPredictor(
            classifyAsync: (_, _, _, _) =>
            {
                clockR2 += 900; // inference crossed 850ms monotonic deadline!
                return Task.FromResult(LocalDecisionOutcome.FromScores(0.95, 0.01));
            });
        var telR2 = new RecordingTelemetry();
        int r2Proposals = 0;
        using (var sidecarR2 = CloudDecisionSidecar.Create(
            () => throw new InvalidOperationException("No Azure"),
            telR2,
            () => "Chrome",
            k => k switch
            {
                SkydiveEnvConfig.DecisionBackendEnvVar => "local",
                "SKYDIVE_CLOUD_DECISION_MODE" => "active",
                "SKYDIVE_DECISION_TIMEOUT_MS" => "850",
                _ => null
            },
            nowMs: () => clockR2,
            localPredictor: stubLate))
        {
            sidecarR2!.PlanSuggested += _ => Interlocked.Increment(ref r2Proposals);
            sidecarR2.Start("u_r2", preempted: false);
            sidecarR2.Partial("u_r2", "打开计算器");
            await sidecarR2.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            bool r2TimedOut = telR2.Events.Any(e => e.Name == "voice.cloud_decision_tick" && Equals(e.Fields["abstain_reason"], "timeout"));
            check(r2Proposals == 0 && r2TimedOut,
                $"v1.71 R2: inference crossing shared monotonic deadline abstains as timeout and never dispatches (proposals={r2Proposals}, timedOut={r2TimedOut})");
        }

        // R2 #2: llama-server restarted with a different model ("model" field changed) rejects stale-template score and re-runs setup on next call!
        var srvSwap = new FakeLlamaServer { Slot0YesProb = 0.999, Slot1YesProb = 1e-9, ModelName = "gemma-4-E2B-v1.gguf" };
        using (var swapClient = new LlamaGemmaDecisionClient(new Uri("http://127.0.0.1:8088/"), srvSwap.CreateHandler()))
        {
            var r1 = await swapClient.ClassifyAsync("打开浏览器", "Explorer", "idle");
            srvSwap.ModelName = "gemma-4-E4B-v2.gguf"; // server swapped model silently between turns!
            var r2 = await swapClient.ClassifyAsync("打开设置", "Explorer", "idle");
            var r3 = await swapClient.ClassifyAsync("打开记事本", "Explorer", "idle");
            check(r1.HasScores && !r2.HasScores && r2.AbstainReason == "invalid_local_completion" && r3.HasScores && srvSwap.HealthCalls == 2,
                $"v1.71 R2: silent llama-server model swap invalidates cached setup/slots and re-runs /health+/tokenize+/apply-template (r1={r1.HasScores}, r2={r2.AbstainReason}, r3={r3.HasScores}, health={srvSwap.HealthCalls})");
        }

        // R3: allowSetup=false abstains synchronously without calling /health when setup is not cached!
        var srvNoSetup = new FakeLlamaServer();
        using (var noSetupClient = new LlamaGemmaDecisionClient(new Uri("http://127.0.0.1:8088/"), srvNoSetup.CreateHandler()))
        {
            var res = await noSetupClient.ClassifyAsync("打开设置", "Explorer", "idle", allowSetup: false);
            check(!res.HasScores && res.AbstainReason == "local_server_unreachable" && srvNoSetup.HealthCalls == 0 && srvNoSetup.CompletionCalls == 0,
                $"v1.71 R3: ClassifyAsync(allowSetup:false) abstains synchronously with zero /health or /completion calls when setup cache is empty");
        }
    }

    private sealed class StubLocalPredictor(Func<string, string, string, CancellationToken, Task<LocalDecisionOutcome>> classifyAsync) : ILocalDecisionPredictor
    {
        public Task<string?> EnsureSetupAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task WarmUpAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<LocalDecisionOutcome> ClassifyAsync(string partialTranscript, string frontmostApp, string activeTurnStatus, CancellationToken ct = default, bool allowSetup = true) =>
            classifyAsync(partialTranscript, frontmostApp, activeTurnStatus, ct);
        public Task<LocalHandoffVerdict> VerifyEarlyHandoffCompatibilityAsync(string dispatchedPartial, string finalTranscript, CancellationToken ct = default) =>
            Task.FromResult(LocalHandoffVerdict.Abstain("unused"));
        public void Dispose() { }
    }

    private sealed class FakeLlamaServer
    {
        public double Slot0YesProb { get; set; } = 0.999;
        public double Slot1YesProb { get; set; } = 1e-9;
        public double HandoffYesProb { get; set; } = 0.90;
        public string? ModelName { get; set; }
        public Func<CancellationToken, Task>? OnHealthAsync { get; set; }
        public Func<string, CancellationToken, Task>? OnCompletionAsync { get; set; }

        public int HealthCalls;
        public int TokenizeCalls;
        public int ApplyTemplateCalls;
        public int CompletionCalls;
        public bool SawValidCompletionParams;
        public bool SawHandoffSlotMinusOne;
        public ConcurrentQueue<string> CompletionPrompts { get; } = new();

        public HttpMessageHandler CreateHandler() => new AsyncLambdaHandler(HandleAsync);

        private async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage req, CancellationToken ct)
        {
            string path = req.RequestUri!.AbsolutePath.TrimStart('/');
            string body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : string.Empty;

            switch (path)
            {
                case "health":
                    Interlocked.Increment(ref HealthCalls);
                    if (OnHealthAsync is not null)
                        await OnHealthAsync(ct).ConfigureAwait(false);
                    return JsonOk("{\"status\":\"ok\"}");

                case "tokenize":
                    Interlocked.Increment(ref TokenizeCalls);
                    using (var td = JsonDocument.Parse(body))
                    {
                        string content = td.RootElement.GetProperty("content").GetString() ?? "";
                        int id = content == "true" ? 101 : 102;
                        return JsonOk($"{{\"tokens\":[{id}]}}");
                    }

                case "apply-template":
                    Interlocked.Increment(ref ApplyTemplateCalls);
                    return JsonOk("{\"prompt\":\"<bos><start_of_turn>user\\n$STATE$<end_of_turn>\\n<start_of_turn>model\\n\"}");

                case "completion":
                    Interlocked.Increment(ref CompletionCalls);
                    using (var cd = JsonDocument.Parse(body))
                    {
                        int slot = cd.RootElement.GetProperty("id_slot").GetInt32();
                        string prompt = cd.RootElement.GetProperty("prompt").GetString() ?? "";
                        if (OnCompletionAsync is not null)
                            await OnCompletionAsync(prompt, ct).ConfigureAwait(false);
                        CompletionPrompts.Enqueue(prompt);
                        bool cachePrompt = cd.RootElement.GetProperty("cache_prompt").GetBoolean();
                        int nPredict = cd.RootElement.GetProperty("n_predict").GetInt32();
                        int seed = cd.RootElement.GetProperty("seed").GetInt32();
                        if (slot is 0 or 1 && cachePrompt && nPredict == 1 && seed == 83 &&
                            cd.RootElement.GetProperty("n_probs").GetInt32() == 2 &&
                            cd.RootElement.GetProperty("top_k").GetInt32() == 2)
                        {
                            SawValidCompletionParams = true;
                        }
                        if (slot == -1 && cd.RootElement.GetProperty("n_probs").GetInt32() == 16)
                            SawHandoffSlotMinusOne = true;

                        double yes = slot == 0 ? Slot0YesProb : (slot == 1 ? Slot1YesProb : HandoffYesProb);
                        double no = 1.0 - yes;
                        string modelPart = string.IsNullOrEmpty(ModelName) ? "" : $"\"model\":\"{ModelName}\",";
                        string json = string.Format(
                            System.Globalization.CultureInfo.InvariantCulture,
                            "{{{2}\"tokens_predicted\":1,\"completion_probabilities\":[{{\"top_probs\":[{{\"id\":101,\"prob\":{0:G17}}},{{\"id\":102,\"prob\":{1:G17}}}]}}]}}",
                            yes, no, modelPart);
                        return JsonOk(json);
                    }

                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private static HttpResponseMessage JsonOk(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class AsyncLambdaHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }

    private sealed class LambdaHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request));
    }

    private sealed class RecordingTelemetry : ITelemetrySink
    {
        private int _seq;
        public ConcurrentQueue<(string Name, int TurnId, Dictionary<string, object?> Fields)> Events { get; } = new();
        public string TelemetryDirectory => string.Empty;
        public int AllocateTurnId() => Interlocked.Increment(ref _seq);
        public string AllocateUtteranceId() => $"u_loc_{Interlocked.Increment(ref _seq)}";
        public string SaveFrame(int turnId, int step, string label, byte[] jpeg) => string.Empty;
        public string? GenerateHtmlReport() => null;
        public void RecordEvent(string eventName, int turnId, IReadOnlyDictionary<string, object?>? fields = null)
        {
            var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (fields is not null)
                foreach (var kv in fields)
                    copy[kv.Key] = kv.Value;
            Events.Enqueue((eventName, turnId, copy));
        }
    }
}
