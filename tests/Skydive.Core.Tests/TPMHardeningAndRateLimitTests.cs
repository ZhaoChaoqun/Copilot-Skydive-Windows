using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Unit &amp; integration tests for v1.16 macOS PR #62 North Star parity:
/// TerraRateLimitGate, 429 / SSE rate_limit_exceeded chain preservation &amp; single retry,
/// KV warmup / connection prewarm / MemoryConsolidator shared cooldown, speculative circuit breaker,
/// default max_output_tokens=1024, 12->4 watermark + >=6->2 turn-end compaction, and unchanged-sleep screen deduplication.
/// </summary>
internal static class TPMHardeningAndRateLimitTests
{
    private static readonly AzureConnection FakeConnection = new(_ => ValueTask.FromResult("test-token"));
    private static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0xFF, 0xD9];

    public static async Task RunAsync(Action<bool, string> check)
    {
        TestRateLimitGateParsingClampingAndPhrases(check);
        TestDefaultOptionsMaxOutputTokensAndWatermark(check);
        await TestHttp429SingleRetryAndChainPreservationAsync(check);
        await TestSseRateLimitPreservesChainAndArmsGateAsync(check);
        await TestSseRateLimitExponentialBackoffAndPrewarmCachedOnlyAsync(check);
        await TestSharedGateBlocksKvWarmupSpeculationAndConsolidatorAsync(check);
        await TestCompletedTurnCompactionAndImageBudgetCircuitBreakerAsync(check);
        TestSleepScreenSnapshotUnchangedAndLocalizedDiff(check);
        await TestEndToEndPureSleepContinuationDedupAndResetAsync(check);
        await TestSpeculativeTwoMismatchCircuitBreakerAsync(check);
    }

    private static void TestRateLimitGateParsingClampingAndPhrases(Action<bool, string> check)
    {
        double now = 100.0;
        var gate = new TerraRateLimitGate(() => now);
        check(!gate.IsCoolingDown && gate.RemainingSeconds == 0.0, "PR62: gate starts idle");

        // Clamps low hint (<35s) up to 35s and monotonically extends up to 120s
        gate.Arm(retryAfterSeconds: 2.0);
        bool clampedLow = Math.Abs(gate.RemainingSeconds - 35.0) < 0.01;
        gate.Arm(retryAfterSeconds: 10.0); // shorter extension never shortens deadline
        bool monotonic = Math.Abs(gate.RemainingSeconds - 35.0) < 0.01;
        gate.Arm(retryAfterSeconds: 500.0); // clamped at 120s
        bool clampedHigh = Math.Abs(gate.RemainingSeconds - 120.0) < 0.01;
        now += 120.1;
        bool expired = !gate.IsCoolingDown;

        // Compound header & body parsing
        using var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        resp.Headers.TryAddWithoutValidation("x-ms-retry-after-ms", "4500");
        resp.Headers.TryAddWithoutValidation("x-ratelimit-reset-tokens", "1m15s");
        double? maxHint = TerraRateLimitGate.ExtractRetryAfterSeconds(resp, "Please retry after 12 seconds.");
        bool headerParsed = maxHint is { } h && Math.Abs(h - 75.0) < 0.01;

        double? bodyOnly = TerraRateLimitGate.ExtractRetryAfterSeconds(null, "Rate limit hit, try again in 800 ms");
        bool bodyParsed = bodyOnly is { } b && Math.Abs(b - 0.8) < 0.01;

        // Phrase matching without false-matching bare "429"
        bool phraseOk = TerraRateLimitGate.IsRateLimitMessage("rate_limit_exceeded") &&
                        TerraRateLimitGate.IsRateLimitMessage("Too Many Requests") &&
                        TerraRateLimitGate.IsRateLimitMessage("You exceeded token rate limit for gpt-4.1") &&
                        !TerraRateLimitGate.IsRateLimitMessage("Moved mouse to x=429, y=300") &&
                        !TerraRateLimitGate.IsRateLimitMessage("Error code 42912");

        check(clampedLow && monotonic && clampedHigh && expired && headerParsed && bodyParsed && phraseOk,
            "PR62: TerraRateLimitGate clamps 35s..120s monotonically, parses headers/durations/body, and matches phrases without bare '429'");
    }

    private static void TestDefaultOptionsMaxOutputTokensAndWatermark(Action<bool, string> check)
    {
        var defaults = TerraClientOptions.FromEnvironment(envReader: _ => null);
        bool defaultsOk = defaults.MaxOutputTokens == 1024 &&
                          defaults.ImageHighWatermark == 12 &&
                          defaults.ImageTargetAfterPrune == 4;

        var clampedLow = TerraClientOptions.FromEnvironment(envReader: k => k == SkydiveEnvConfig.TerraMaxOutputTokensEnvVar ? "4" : null);
        var clampedHigh = TerraClientOptions.FromEnvironment(envReader: k => k == SkydiveEnvConfig.TerraMaxOutputTokensEnvVar ? "999999" : null);
        var custom = TerraClientOptions.FromEnvironment(envReader: k => k == SkydiveEnvConfig.TerraMaxOutputTokensEnvVar ? "2048" : null);

        string prompt = SkydiveWireProtocol.Default.BuildSystemPrompt(["sleep", "say", "done"], 1056, 594, null);
        bool promptHasSleep800 = prompt.Contains("sleep 800", StringComparison.Ordinal);

        check(defaultsOk && clampedLow.MaxOutputTokens == 16 && clampedHigh.MaxOutputTokens == 16384 &&
              custom.MaxOutputTokens == 2048 && promptHasSleep800,
            "PR62: defaults max_output_tokens=1024 (clamped 16..16384), watermark=12->4, and prompt guides sleep 800");
    }

    private static async Task TestHttp429SingleRetryAndChainPreservationAsync(Action<bool, string> check)
    {
        double now = 10.0;
        var gate = new TerraRateLimitGate(() => now);
        var sleptDelays = new List<double>();
        int attempts = 0;

        Task<HttpResponseMessage> Executor(HttpRequestMessage req, CancellationToken ct)
        {
            int n = Interlocked.Increment(ref attempts);
            if (n == 1)
            {
                return Task.FromResult(MakeSse("r_committed", "say \"step1\"\ndone"));
            }
            if (n == 2)
            {
                var r429 = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":{"code":"rate_limit_exceeded","message":"Retry after 1 second"}}""", Encoding.UTF8, "application/json")
                };
                r429.Headers.TryAddWithoutValidation("retry-after-ms", "1000");
                return Task.FromResult(r429);
            }
            return Task.FromResult(MakeSse("r_after_retry", "say \"recovered\"\ndone"));
        }

        using var terra = new TerraResponsesClient(
            FakeConnection,
            new TerraClientOptions(EnableChaining: true),
            streamExecutorOverride: Executor,
            rateLimitGate: gate,
            retrySleep: (sec, _) => { sleptDelays.Add(sec); return Task.CompletedTask; });

        var turn1 = await terra.StreamTurnAsync(new ModelTurnRequest("inst", "First turn", []), _ => { }, CancellationToken.None);
        var turn2 = await terra.StreamTurnAsync(new ModelTurnRequest("inst", "Second turn", []), _ => { }, CancellationToken.None);

        bool retryWorked = turn1.CompletedCleanly && turn2.CompletedCleanly &&
                           attempts == 3 && sleptDelays.Count == 1 &&
                           sleptDelays[0] >= 1.0 && sleptDelays[0] <= 1.5 &&
                           gate.IsCoolingDown && terra.Window.PreviousResponseId == "r_after_retry";

        // Now verify unretriable 429 (>10s) rolls back ONLY the pending turn while preserving committed PreviousResponseId!
        int failAttempts = 0;
        Task<HttpResponseMessage> Fail429(HttpRequestMessage _, CancellationToken __)
        {
            int n = Interlocked.Increment(ref failAttempts);
            if (n == 1)
                return Task.FromResult(MakeSse("r_chain_keep", "say \"ok\"\ndone"));
            var r429 = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"code":"rate_limit_exceeded","message":"Retry after 45 seconds"}}""", Encoding.UTF8, "application/json")
            };
            return Task.FromResult(r429);
        }

        var gate2 = new TerraRateLimitGate(() => now);
        using var terra2 = new TerraResponsesClient(
            FakeConnection,
            new TerraClientOptions(EnableChaining: true),
            streamExecutorOverride: Fail429,
            rateLimitGate: gate2,
            retrySleep: (_, _) => Task.CompletedTask);

        await terra2.StreamTurnAsync(new ModelTurnRequest("inst", "Keep me", []), _ => { }, CancellationToken.None);
        bool threw = false;
        try { await terra2.StreamTurnAsync(new ModelTurnRequest("inst", "Throttled turn", []), _ => { }, CancellationToken.None); }
        catch (AssistantException) { threw = true; }

        bool preservedChain = threw && failAttempts == 2 &&
                              terra2.Window.ItemCount == 2 &&
                              terra2.Window.PreviousResponseId == "r_chain_keep" &&
                              !terra2.Window.ChainInvalidated &&
                              gate2.RemainingSeconds >= 44.5;

        check(retryWorked && preservedChain,
            "PR62: HTTP 429 retries once before output (<=10s), arms gate monotonically, and preserves previous_response_id chain on rollback");
    }

    private static async Task TestSseRateLimitPreservesChainAndArmsGateAsync(Action<bool, string> check)
    {
        double now = 50.0;
        var gate = new TerraRateLimitGate(() => now);
        int call = 0;

        Task<HttpResponseMessage> Executor(HttpRequestMessage _, CancellationToken __)
        {
            int n = Interlocked.Increment(ref call);
            if (n == 1)
                return Task.FromResult(MakeSse("r_sse_chain", "say \"ok\"\ndone"));
            string sseErr =
                "data: {\"type\":\"response.created\",\"response\":{\"id\":\"r_fail\"}}\n\n" +
                "data: {\"type\":\"response.failed\",\"response\":{\"id\":\"r_fail\",\"error\":{\"code\":\"rate_limit_exceeded\",\"message\":\"Too many requests, retry after 30 seconds\"}}}\n\n";
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sseErr, Encoding.UTF8, "text/event-stream") };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(resp);
        }

        using var terra = new TerraResponsesClient(
            FakeConnection,
            new TerraClientOptions(EnableChaining: true),
            streamExecutorOverride: Executor,
            rateLimitGate: gate,
            retrySleep: (_, _) => Task.CompletedTask);

        await terra.StreamTurnAsync(new ModelTurnRequest("inst", "Base", []), _ => { }, CancellationToken.None);
        bool threw = false;
        try { await terra.StreamTurnAsync(new ModelTurnRequest("inst", "Hits SSE limit", []), _ => { }, CancellationToken.None); }
        catch (AssistantException) { threw = true; }

        check(threw && gate.IsCoolingDown &&
              terra.Window.ItemCount == 2 &&
              terra.Window.PreviousResponseId == "r_sse_chain" &&
              !terra.Window.ChainInvalidated,
            "PR62: SSE rate_limit_exceeded arms TerraRateLimitGate and preserves committed server chain");
    }

    private static async Task TestSseRateLimitExponentialBackoffAndPrewarmCachedOnlyAsync(Action<bool, string> check)
    {
        // Issue #4: SSE rate_limit_exceeded WITHOUT Retry-After backs off exponentially (6s/12s/24s + jitter),
        // notifies HUD via RateLimitRetryScheduled, and recovers cleanly while preserving PreviousResponseId.
        double now = 100.0;
        var gate = new TerraRateLimitGate(() => now);
        var sleeps = new List<double>();
        var notices = new List<(int Attempt, int Max, double Delay)>();
        int calls = 0;
        string sseNoHint =
            "data: {\"type\":\"response.created\",\"response\":{\"id\":\"r_rl\"}}\n\n" +
            "data: {\"type\":\"response.failed\",\"response\":{\"id\":\"r_rl\",\"error\":{\"code\":\"rate_limit_exceeded\",\"message\":\"Your requests to gpt-6.1-terra have exceeded token rate limit.\"}}}\n\n";

        Task<HttpResponseMessage> RecoverOn4th(HttpRequestMessage _, CancellationToken __)
        {
            int n = Interlocked.Increment(ref calls);
            if (n == 1)
                return Task.FromResult(MakeSse("r_step1", "say \"step1\"\ndone"));
            if (n <= 4)
            {
                var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sseNoHint, Encoding.UTF8, "text/event-stream") };
                r.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                return Task.FromResult(r);
            }
            return Task.FromResult(MakeSse("r_step2", "say \"recovered\"\ndone"));
        }

        using var terra = new TerraResponsesClient(
            FakeConnection,
            new TerraClientOptions(EnableChaining: true),
            streamExecutorOverride: RecoverOn4th,
            nowProvider: () => now,
            rateLimitGate: gate,
            retrySleep: (sec, ct) => { ct.ThrowIfCancellationRequested(); sleeps.Add(sec); now += sec; return Task.CompletedTask; });
        terra.RateLimitRetryScheduled += (a, m, d) => notices.Add((a, m, d));

        await terra.StreamTurnAsync(new ModelTurnRequest("inst", "Step 1", []), _ => { }, CancellationToken.None);
        var recovered = await terra.StreamTurnAsync(new ModelTurnRequest("inst", "Step 2", []), _ => { }, CancellationToken.None);
        bool backoffOk = recovered.CompletedCleanly && calls == 5 &&
                         sleeps.Count == 3 &&
                         sleeps[0] >= 6.0 && sleeps[0] <= 6.5 &&
                         sleeps[1] >= 12.0 && sleeps[1] <= 12.5 &&
                         sleeps[2] >= 24.0 && sleeps[2] <= 24.5 &&
                         notices.Count == 3 && notices[0].Attempt == 1 && notices[2].Attempt == 3 &&
                         terra.Window.PreviousResponseId == "r_step2";

        // Exhaustion throws friendly localized message (not raw English [rate_limit_exceeded]) and preserves chain;
        // cancellation during backoff stops immediately without a further attempt.
        double now2 = 200.0;
        var gate2 = new TerraRateLimitGate(() => now2);
        int exhaustCalls = 0;
        using var exhaustClient = new TerraResponsesClient(
            FakeConnection,
            new TerraClientOptions(EnableChaining: true),
            streamExecutorOverride: (_, _) =>
            {
                int n = Interlocked.Increment(ref exhaustCalls);
                if (n == 1) return Task.FromResult(MakeSse("r_keep", "say \"ok\"\ndone"));
                var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sseNoHint, Encoding.UTF8, "text/event-stream") };
                r.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                return Task.FromResult(r);
            },
            nowProvider: () => now2,
            rateLimitGate: gate2,
            retrySleep: (sec, ct) => { ct.ThrowIfCancellationRequested(); now2 += sec; return Task.CompletedTask; });
        await exhaustClient.StreamTurnAsync(new ModelTurnRequest("inst", "Base", []), _ => { }, CancellationToken.None);
        string? exhaustedError = null;
        try { await exhaustClient.StreamTurnAsync(new ModelTurnRequest("inst", "Exhaust", []), _ => { }, CancellationToken.None); }
        catch (AssistantException ex) { exhaustedError = ex.Message; }
        bool exhaustFriendly = exhaustCalls == 5 &&
                               exhaustedError == TerraResponsesClient.RateLimitExhaustedMessage &&
                               exhaustClient.Window.PreviousResponseId == "r_keep" &&
                               !exhaustClient.Window.ChainInvalidated;

        using var cancelCts = new CancellationTokenSource();
        int cancelCalls = 0;
        using var cancelClient = new TerraResponsesClient(
            FakeConnection,
            new TerraClientOptions(EnableChaining: true),
            streamExecutorOverride: (_, _) =>
            {
                Interlocked.Increment(ref cancelCalls);
                var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sseNoHint, Encoding.UTF8, "text/event-stream") };
                r.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                return Task.FromResult(r);
            },
            retrySleep: (_, ct) => { cancelCts.Cancel(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; });
        bool cancelled = false;
        try { await cancelClient.StreamTurnAsync(new ModelTurnRequest("inst", "Cancel", []), _ => { }, cancelCts.Token); }
        catch (OperationCanceledException) { cancelled = true; }

        // Issue #2: Background prewarm uses cached-only prewarmConnection and NEVER touches interactive main connection.
        int interactiveAuthCalls = 0;
        int cachedPrewarmCalls = 0;
        var interactiveConn = new AzureConnection(_ => { Interlocked.Increment(ref interactiveAuthCalls); return ValueTask.FromResult("tok"); });
        var cachedOnlyConn = new AzureConnection(_ => { Interlocked.Increment(ref cachedPrewarmCalls); throw new AssistantException("no cached token"); });
        using var prewarmClient = new TerraResponsesClient(
            interactiveConn,
            new TerraClientOptions(KvWarmupEnabled: true),
            kvWarmupExecutorOverride: (_, _) => Task.FromResult(("{}", 200)),
            prewarmHandlerOverride: (_, _) => Task.FromResult(200),
            prewarmConnection: cachedOnlyConn);
        var kvOut = await prewarmClient.PrewarmKvCacheAsync();
        bool connOut = await prewarmClient.PreWarmConnectionAsync();
        bool prewarmIsolated = kvOut == TerraKvWarmupOutcome.Failed && !connOut &&
                               interactiveAuthCalls == 0 && cachedPrewarmCalls == 2;

        check(backoffOk && exhaustFriendly && cancelled && cancelCalls == 1 && prewarmIsolated,
            $"v1.52 #2/#4: SSE rate_limit_exceeded backs off 6/12/24s, localizes exhaustion, cancels cleanly, and isolates cached-only prewarm (backoff={backoffOk}, friendly={exhaustFriendly}, cancelled={cancelled}, prewarm={prewarmIsolated})");
    }

    private static async Task TestSharedGateBlocksKvWarmupSpeculationAndConsolidatorAsync(Action<bool, string> check)
    {
        double now = 200.0;
        var sharedGate = new TerraRateLimitGate(() => now);
        sharedGate.Arm(40.0);

        int kvCalls = 0;
        int prewarmCalls = 0;
        using var terra = new TerraResponsesClient(
            FakeConnection,
            new TerraClientOptions(EnableChaining: true, KvWarmupEnabled: true),
            kvWarmupExecutorOverride: (_, _) => { kvCalls++; return Task.FromResult(("{}", 200)); },
            prewarmHandlerOverride: (_, _) => { prewarmCalls++; return Task.FromResult(200); },
            rateLimitGate: sharedGate);

        var kvOutcome = await terra.PrewarmKvCacheAsync();
        bool connPrewarm = await terra.PreWarmConnectionAsync();
        Guid? specId = await terra.StartSpeculativeResponseAsync(new ModelTurnRequest("inst", "Hi", []));

        string tmp = Path.Combine(Path.GetTempPath(), $"skydive-pr62-gate-{Guid.NewGuid():N}");
        bool consolSkipped;
        try
        {
            var store = new VFSMemoryStore(tmp);
            int consolCalls = 0;
            using var consolidator = new MemoryConsolidator(
                store,
                enabled: true,
                httpExecutor: (_, _) => { consolCalls++; return Task.FromResult(("{}", 200)); },
                rateLimitGate: sharedGate);

            var res = await consolidator.ConsolidateAsync(
                [new MemoryTrajectoryRecord("Remember X", ["Edge"], [], false, false)],
                MemoryConsolidationReason.SessionWrapUp);
            consolSkipped = res.Skipped && res.SkipReason == "rate_limit_cooldown" && consolCalls == 0;
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }

        check(kvOutcome == TerraKvWarmupOutcome.RateLimited &&
              !kvOutcome.ShouldAllowConnectionPrewarmFallback() &&
              kvCalls == 0 && !connPrewarm && prewarmCalls == 0 &&
              specId is null && terra.SpeculativeSkipReason == "rate_limit_cooldown" &&
              consolSkipped,
            "PR62: shared TerraRateLimitGate blocks KV warmup, HEAD prewarm, speculation, and MemoryConsolidator during cooldown");
    }

    private static async Task TestCompletedTurnCompactionAndImageBudgetCircuitBreakerAsync(Action<bool, string> check)
    {
        using var terra = new TerraResponsesClient(
            FakeConnection,
            new TerraClientOptions(EnableChaining: true, ImageHighWatermark: 12, ImageTargetAfterPrune: 4),
            streamExecutorOverride: (_, _) => Task.FromResult(MakeSse($"r_{Guid.NewGuid():N}", "say \"ok\"\ndone")));

        // Seed 8 screenshots -> image_budget circuit breaker trips (>=8)
        for (int i = 0; i < 8; i++)
        {
            await terra.StreamTurnAsync(
                new ModelTurnRequest("inst", $"Step {i}", [new FrameAttachment(FakeJpeg, 1056, 594, $"F{i}")]),
                _ => { },
                CancellationToken.None);
        }
        bool trippedAt8 = terra.Window.ImageCount == 8 && terra.SpeculativeSkipReason == "image_budget";

        // Completed-turn boundary compaction prunes >=6 down to 2 terminal frames and clears image_budget block
        await terra.CompactAfterCompletedTurnAsync();
        bool compactedTo2 = terra.Window.ImageCount == 2 &&
                            terra.Window.PreviousResponseId is null &&
                            terra.SpeculativeSkipReason is null;

        check(trippedAt8 && compactedTo2,
            "PR62: >=8 retained screenshots trip speculative image_budget breaker and CompactAfterCompletedTurnAsync prunes >=6 -> 2");
    }

    private static void TestSleepScreenSnapshotUnchangedAndLocalizedDiff(Action<bool, string> check)
    {
        byte[] thumbA = new byte[32 * 20];
        Array.Fill(thumbA, (byte)120);
        byte[] thumbSame = (byte[])thumbA.Clone();
        thumbSame[0] = 121; // tiny 1/255 luma noise -> block MAD 0.0625 < 2.0

        byte[] thumbLocalizedChange = (byte[])thumbA.Clone();
        // Change a single 4x4 block by +10 luma (global MAD = 0.25, but max block MAD = 10.0 >= 2.0!)
        for (int dy = 0; dy < 4; dy++)
            for (int dx = 0; dx < 4; dx++)
                thumbLocalizedChange[(8 + dy) * 32 + (12 + dx)] = 130;

        var frameA = new CapturedFrame(1, DateTimeOffset.UtcNow, FakeJpeg, 1056, 594, new PixelRect(0, 0, 1920, 1080), 101, 2001, "Edge", "Tab", LumaThumbnail: thumbA);
        var frameSame = frameA with { FrameId = 2, LumaThumbnail = thumbSame };
        var frameChanged = frameA with { FrameId = 3, LumaThumbnail = thumbLocalizedChange };
        var frameSwitchedWindow = frameSame with { WindowHandle = 2002 };

        bool unchangedMatch = SessionCaptureCoordinator.IsScreenUnchangedAfterSleep(frameA, frameSame);
        bool localizedDetected = !SessionCaptureCoordinator.IsScreenUnchangedAfterSleep(frameA, frameChanged);
        bool windowSwitchDetected = !SessionCaptureCoordinator.IsScreenUnchangedAfterSleep(frameA, frameSwitchedWindow);

        check(unchangedMatch && localizedDetected && windowSwitchDetected,
            "PR62: SleepScreenSnapshot detects unchanged screens (max_block_mad < 2.0) while catching localized 4x4 changes & window switches");
    }

    private static async Task TestEndToEndPureSleepContinuationDedupAndResetAsync(Action<bool, string> check)
    {
        byte[] staticThumb = new byte[32 * 20];
        Array.Fill(staticThumb, (byte)100);
        var requests = new List<ModelTurnRequest>();
        int turnIdx = 0;

        var fakeModel = new RecordingModel(req =>
        {
            requests.Add(req);
            int n = Interlocked.Increment(ref turnIdx);
            return n switch
            {
                1 => "sleep 50 hard\n",          // single pure sleep -> unchanged -> omit screenshot
                2 => "sleep 50 hard\nsleep 50 hard\n", // multi pure sleep -> unchanged -> omit both screenshots
                _ => "say \"done\"\ndone\n"
            };
        });

        var staticEnv = new StaticThumbEnv(staticThumb);
        using var session = new AgentSession(
            fakeModel,
            SkydiveWireProtocol.Default,
            staticEnv,
            new StubOverlay(),
            NullTelemetrySink.Instance,
            new StubArchive(),
            new StubMemory(),
            options: new AgentSessionOptions { EnableAutoCaptureOnTurnStart = true });

        var report = await session.SubmitTurnAsync("Wait for page", fromVoice: false);
        bool singleDeduped = requests.Count >= 2 &&
                             requests[0].Images.Count == 1 &&
                             requests[1].Images.Count == 0 &&
                             requests[1].UserText.Contains("[Screen unchanged after sleep]", StringComparison.Ordinal);
        bool multiDeduped = requests.Count == 3 &&
                            requests[2].Images.Count == 0 &&
                            requests[2].UserText.Contains("[Screen unchanged after sleep]", StringComparison.Ordinal);

        // Also verify ResetSession resets speculative mismatch backoff cleanly
        session.ResetSession();
        bool resetClean = session.SpeculativeMismatchStreakForTesting == 0 &&
                          session.SpeculativeMismatchCooldownUntilForTesting is null;

        check(report.Completed && singleDeduped && multiDeduped && resetClean,
            "PR62: AgentSession deduplicates unchanged single- & multi-sleep continuation screenshots end-to-end and resets backoff on ResetSession");
    }

    private sealed class RecordingModel(Func<ModelTurnRequest, string> responder) : IAgentModelClient
    {
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            string text = responder(request);
            onTextDelta(text);
            return Task.FromResult(new ModelTurnOutcome(text, "r_rec", "completed", CompletedCleanly: true));
        }
        public void ResetConversation() { }
    }

    private sealed class StaticThumbEnv(byte[] thumb) : IDesktopEnvironment
    {
        private long _fid;
        public string ActiveAppName => "Edge";
        public string ActiveWindowTitle => "Tab";
        public int ActiveExternalProcessId => 42;
        public nint ActiveExternalWindowHandle => 9001;
        public nint ActiveDisplayHandle => 1;
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(
                Interlocked.Increment(ref _fid), DateTimeOffset.UtcNow, FakeJpeg, 1056, 594,
                new PixelRect(0, 0, 1920, 1080), 1, 9001, "Edge", "Tab", LumaThumbnail: thumb));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, false, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{}"));
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private static async Task TestSpeculativeTwoMismatchCircuitBreakerAsync(Action<bool, string> check)
    {
        double now = 500.0;
        var streamGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int specStarts = 0;

        using var terra = new TerraResponsesClient(
            FakeConnection,
            new TerraClientOptions(EnableChaining: true),
            streamExecutorOverride: async (_, ct) =>
            {
                Interlocked.Increment(ref specStarts);
                await streamGate.Task.WaitAsync(ct).ConfigureAwait(false);
                return MakeSse("r_spec", "say \"hi\"\ndone");
            });

        var session = new AgentSession(
            terra,
            SkydiveWireProtocol.Default,
            new StubEnv(),
            new StubOverlay(),
            NullTelemetrySink.Instance,
            new StubArchive(),
            new StubMemory(),
            options: new AgentSessionOptions { EnableAutoCaptureOnTurnStart = false, SpeculativePartialAsrEnabled = true },
            monotonicNowProvider: () => now);

        session.OnVoiceSessionStarted();
        var metrics = new SpeechUtteranceMetrics(0.08, 0.05, 400, 10);

        // PR #111: Mismatch strikes count ONLY for genuinely dispatched independent utterances!
        // Miss 1 (utterance u1): stop -> dispatch -> Final mismatch -> streak == 1
        session.OnVoiceSpeechStarted("u1");
        session.OnVoicePartialTranscript("open calc", "u1");
        session.OnVoiceSpeechStopped(metrics, "u1");
        var wait1 = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref specStarts) < 1 && DateTime.UtcNow < wait1)
            await Task.Delay(10);
        streamGate.TrySetResult();
        _ = await session.HandleVoiceFinalTranscriptAsync("open notepad", metrics, "u1");
        bool afterFirst = session.SpeculativeMismatchStreakForTesting == 1 &&
                          session.SpeculativeMismatchCooldownUntilForTesting is null;

        foreach (var (uid, partial, final) in new[]
        {
            ("tail-en", "open Teams", "open Teams and search how to cancel a subscription"),
            ("tail-zh", "打开 Teams", "打开Teams然后搜索取消订单流程")
        })
        {
            int before = Volatile.Read(ref specStarts);
            session.OnVoiceSpeechStarted(uid);
            session.OnVoicePartialTranscript(partial, uid);
            session.OnVoiceSpeechStopped(metrics, uid);
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (Volatile.Read(ref specStarts) == before && DateTime.UtcNow < deadline)
                await Task.Delay(10);
            var report = await session.HandleVoiceFinalTranscriptAsync(final, metrics, uid);
            check(report is { Completed: true } && Volatile.Read(ref specStarts) == before + 2 &&
                  session.SpeculativeMismatchStreakForTesting == 1 && session.SpeculativeMismatchCooldownUntilForTesting is null,
                $"{uid}: discard and rerun an extended transcript without counting or erasing a prior rewrite");
        }
        check(PartialASRShadowEvaluator.ClassifySpeculativeMismatch("打开 Teams", "打开 Teams 然后取消吧") == PartialASRStrictDiffKind.LexicalRewrite &&
              PartialASRShadowEvaluator.ClassifySpeculativeMismatch("打开 Teams", "打开Teams 算了不要开了") == PartialASRStrictDiffKind.LexicalRewrite &&
              PartialASRShadowEvaluator.ClassifySpeculativeMismatch("Open Teams", "Open Teams cancel that") == PartialASRStrictDiffKind.LexicalRewrite &&
              PartialASRShadowEvaluator.ClassifySpeculativeMismatch("输入 1.5", "输入 1/5 再保存") == PartialASRStrictDiffKind.LexicalRewrite,
            "An appended brake, negation, or changed punctuation is not a benign speech continuation");
        check(PartialASRShadowEvaluator.ClassifySpeculativeMismatch("打开 Teams", "打开 Teams，然后搜索不要打开陌生链接的原因") == PartialASRStrictDiffKind.TailAppend &&
              PartialASRShadowEvaluator.ClassifySpeculativeMismatch("打开 Teams", "打开 Teams 然后搜索“算了，别发”") == PartialASRStrictDiffKind.TailAppend &&
              PartialASRShadowEvaluator.ClassifySpeculativeMismatch("Open Teams", "Open Teams and search why we don't open links") == PartialASRStrictDiffKind.TailAppend,
            "Negation inside quoted examples or a search object does not count as a directive");

        // Miss 2 (utterance u2): stop -> dispatch -> Final mismatch -> streak == 2 -> trips 35s cooldown!
        int beforeSecond = Volatile.Read(ref specStarts);
        session.OnVoiceSpeechStarted("u2");
        session.OnVoicePartialTranscript("open paint", "u2");
        session.OnVoiceSpeechStopped(metrics, "u2");
        var wait2 = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref specStarts) == beforeSecond && DateTime.UtcNow < wait2)
            await Task.Delay(10);
        _ = await session.HandleVoiceFinalTranscriptAsync("open terminal", metrics, "u2");
        bool trippedCooldown = session.SpeculativeMismatchStreakForTesting == 2 &&
                               session.SpeculativeMismatchCooldownUntilForTesting is { } until &&
                               Math.Abs(until - (now + 35.0)) < 0.01 &&
                               !session.HasPendingSpeculativeTurnForTesting;

        // During cooldown (utterance u3): skipped without launching
        session.OnVoiceSpeechStarted("u3");
        session.OnVoicePartialTranscript("open browser", "u3");
        session.OnVoiceSpeechStopped(metrics, "u3");
        bool skippedDuringCooldown = !session.HasPendingSpeculativeTurnForTesting;

        // After 35s passes, cooldown expires cleanly (utterance u4)
        now += 36.0;
        session.OnVoiceSpeechStarted("u4");
        session.OnVoicePartialTranscript("open settings", "u4");
        session.OnVoiceSpeechStopped(metrics, "u4");
        bool resumedAfterCooldown = session.HasPendingSpeculativeTurnForTesting &&
                                    session.SpeculativeMismatchStreakForTesting == 0;

        session.OnVoiceDisconnected("done");

        check(afterFirst && trippedCooldown && skippedDuringCooldown && resumedAfterCooldown,
            "PR62+PR111: 2 consecutive dispatched independent utterance text_mismatch misses trip 35s cooldown and auto-reset after expiry");
    }

    private static HttpResponseMessage MakeSse(string id, string wireText)
    {
        string deltaJson = JsonSerializer.Serialize(new { type = "response.output_text.delta", delta = wireText });
        string sse =
            $"data: {{\"type\":\"response.created\",\"response\":{{\"id\":\"{id}\"}}}}\n\n" +
            $"data: {deltaJson}\n\n" +
            $"data: {{\"type\":\"response.completed\",\"response\":{{\"id\":\"{id}\",\"status\":\"completed\"}}}}\n\n";
        var resp = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };
        resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return resp;
    }

    private sealed class StubEnv : IDesktopEnvironment
    {
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "Win";
        public int ActiveExternalProcessId => 42;
        public nint ActiveExternalWindowHandle => 9001;
        public nint ActiveDisplayHandle => 1;
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, FakeJpeg, 1056, 594, new PixelRect(0, 0, 1920, 1080), 1, 9001, "TestApp", "Win"));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{}"));
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class StubOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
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
        public string PatchMemory(string fileName, string content, string mode) => "ok";
    }
}
