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

    private sealed class FakeLlamaServer
    {
        public double Slot0YesProb { get; set; } = 0.999;
        public double Slot1YesProb { get; set; } = 1e-9;
        public double HandoffYesProb { get; set; } = 0.90;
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
                        string json = string.Format(
                            System.Globalization.CultureInfo.InvariantCulture,
                            "{{\"tokens_predicted\":1,\"completion_probabilities\":[{{\"top_probs\":[{{\"id\":101,\"prob\":{0:G17}}},{{\"id\":102,\"prob\":{1:G17}}}]}}]}}",
                            yes, no);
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
