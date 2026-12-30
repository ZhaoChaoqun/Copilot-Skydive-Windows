using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Deterministic offline test suite for macOS PR #49 (Isolated 1-Token Tier-1 KV Cache Warmup
/// + P1/P2 adversarial review concurrency, auth-await reentrancy, post-disconnect non-recreation,
/// and outcome-gated HEAD connection prewarm fallback fixes).
/// </summary>
public static class TerraKvCacheWarmupTests
{
    private static readonly AzureConnection FakeConnection = new(_ => ValueTask.FromResult("test-entra-token"));

    public static async Task RunAsync(Action<bool, string> check)
    {
        await RunPayloadContractAndTelemetryTestsAsync(check);
        await RunIsolationAndRealTurnCancellationTestsAsync(check);
        await RunDeduplicationCooldownMemoryAndRealTurnSkipTestsAsync(check);
        await RunSilentErrorHandlingTestsAsync(check);
        await RunEnvToggleAndTestHarnessGuardTestsAsync(check);
        await RunCoordinatorLifecycleAndGeometryPredictionTestsAsync(check);
        await RunAuthAwaitReentrancyAndPostAuthPrefixTestsAsync(check);
        await RunTestHarnessHeadGuardAndPostDisconnectNonRecreationTestsAsync(check);
        await RunOutcomeGatedHeadFallbackAndPreCancelledGuardTestsAsync(check);
        await RunVisualKvCacheWarmupAndPrefixAlignmentTestsAsync(check);
    }

    // MARK: - 1. Exact Tier-1 Prefix Payload Contract & Telemetry

    private static async Task RunPayloadContractAndTelemetryTestsAsync(Action<bool, string> check)
    {
        var sink = new CapturingTelemetrySink();
        var clock = new FakeClock(5_000.0);
        var probe = new WarmupRequestProbe();

        using var client = new TerraResponsesClient(
            FakeConnection,
            options: new TerraClientOptions(DefaultReasoningEffort: "low"),
            telemetry: sink,
            memorySnapshot: "- Prefer concise replies.",
            sessionId: "kv-contract-01",
            kvWarmupExecutorOverride: async (req, ct) =>
            {
                clock.Advance(0.42);
                return await probe.HandleAsync(req, ct);
            },
            nowProvider: () => clock.Now);

        _ = client.SyncPictureGeometry(1280, 720, 2.0, CursorSpeedPreset.Balanced);
        byte[] realTurnBytes = client.BuildRequestBodyForTesting();
        using var realDoc = JsonDocument.Parse(realTurnBytes);
        var realRoot = realDoc.RootElement;

        TerraKvWarmupOutcome outcome = await client.PrewarmKvCacheAsync();

        bool oneRequest = probe.Count == 1;
        var req = probe.Requests[0];
        bool requestMetaOk =
            req.Method == HttpMethod.Post &&
            req.Uri == AzureConnection.Responses &&
            req.AuthHeader == "Bearer test-entra-token" &&
            req.ContentType == "application/json" &&
            req.AcceptHeader == "application/json";

        using var warmDoc = JsonDocument.Parse(req.Body);
        var warmRoot = warmDoc.RootElement;

        string warmedInst = warmRoot.GetProperty("instructions").GetString() ?? "";
        bool prefixMatchOk =
            warmRoot.GetProperty("model").GetString() == realRoot.GetProperty("model").GetString() &&
            warmedInst == realRoot.GetProperty("instructions").GetString() &&
            warmRoot.GetProperty("prompt_cache_key").GetString() == realRoot.GetProperty("prompt_cache_key").GetString() &&
            warmRoot.GetProperty("reasoning").GetProperty("effort").GetString() == realRoot.GetProperty("reasoning").GetProperty("effort").GetString() &&
            warmRoot.GetProperty("reasoning").GetProperty("effort").GetString() == "low" &&
            !warmedInst.Contains("1280x720", StringComparison.Ordinal) &&
            warmedInst.Contains("Prefer concise replies.", StringComparison.Ordinal);

        var inputArr = warmRoot.GetProperty("input");
        var contentArr = inputArr[0].GetProperty("content");
        bool contractOk =
            outcome == TerraKvWarmupOutcome.Warmed &&
            !warmRoot.GetProperty("store").GetBoolean() &&
            !warmRoot.GetProperty("stream").GetBoolean() &&
            warmRoot.GetProperty("max_output_tokens").GetInt32() == 16 &&
            !warmRoot.TryGetProperty("previous_response_id", out _) &&
            inputArr.GetArrayLength() == 1 &&
            inputArr[0].GetProperty("role").GetString() == "user" &&
            contentArr.GetArrayLength() == 1 &&
            contentArr[0].GetProperty("type").GetString() == "input_text" &&
            !string.IsNullOrEmpty(contentArr[0].GetProperty("text").GetString()) &&
            !req.Body.Contains("input_image", StringComparison.Ordinal) &&
            !req.Body.Contains("data:image/", StringComparison.Ordinal);

        var events = sink.ByEvent("terra.kv_warmup_done");
        bool telemetryOk = events.Count == 1 &&
                           Equals(events[0]["status_code"], 200) &&
                           Equals(events[0]["elapsed_ms"], 420) &&
                           Equals(events[0]["input_tokens"], 3_420) &&
                           Equals(events[0]["cached_tokens"], 0) &&
                           Equals(events[0]["output_tokens"], 1) &&
                           !events[0].ContainsKey("skipped_reason");

        check(oneRequest && requestMetaOk && prefixMatchOk && contractOk && telemetryOk,
            "PR49: KV warmup matches real turn (model, instructions, prompt_cache_key, reasoning) with store=false, stream=false, max_output_tokens=16, 0 images & exact telemetry");
    }

    // MARK: - 2. Strict Isolation Guarantees & Real-Turn Cancellation

    private static async Task RunIsolationAndRealTurnCancellationTestsAsync(Action<bool, string> check)
    {
        var probe = new WarmupRequestProbe();
        using var client = new TerraResponsesClient(
            FakeConnection,
            instructions: "STATIC_TIER1_PROMPT",
            sessionId: "iso-01",
            streamExecutorOverride: (_, _) => Task.FromResult(MakeRealTurnSseResponse("resp_real_turn_1")),
            kvWarmupExecutorOverride: (req, ct) => probe.HandleAsync(req, ct));

        var warmupOutcome = await client.PrewarmKvCacheAsync();
        bool isolatedAfterWarmup =
            warmupOutcome == TerraKvWarmupOutcome.Warmed &&
            client.Window.ItemCount == 0 &&
            client.Window.ImageCount == 0 &&
            client.Window.PreviousResponseId is null &&
            !client.HasCompletedRealTurnInConversation;

        // Real turn starting while a slow warmup is in flight cancels warmup cleanly and succeeds unblocked
        client.SetInstructions("STATIC_TIER1_PROMPT_V2");
        probe.Configure(delayMs: 600);
        Task<TerraKvWarmupOutcome> slowWarmupTask = client.PrewarmKvCacheAsync();
        await probe.WaitForStartAsync(expectedCount: 2);

        var realOutcome = await client.StreamTurnAsync(
            new ModelTurnRequest("", "打开备忘录", []),
            _ => { },
            CancellationToken.None);
        TerraKvWarmupOutcome cancelledOutcome = await slowWarmupTask;

        bool cancelledAndRealTurnOk =
            cancelledOutcome == TerraKvWarmupOutcome.Cancelled &&
            probe.CancelledCount == 1 &&
            realOutcome.CompletedCleanly &&
            realOutcome.ResponseId == "resp_real_turn_1" &&
            client.Window.PreviousResponseId == "resp_real_turn_1" &&
            client.Window.ItemCount == 2;

        check(isolatedAfterWarmup && cancelledAndRealTurnOk,
            "PR49: KV warmup never mutates window/chain state and yields cleanly via cancellation when a real turn starts");
    }

    // MARK: - 3. Deduplication, Cooldown, Concurrent Burst, Geometry/Memory Change & Real-Turn Skip

    private static async Task RunDeduplicationCooldownMemoryAndRealTurnSkipTestsAsync(Action<bool, string> check)
    {
        string tempMemRoot = Path.Combine(Path.GetTempPath(), $"skydive-kv-mem-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempMemRoot);
        try
        {
            var vfs = new VFSMemoryStore(tempMemRoot);
            var sink = new CapturingTelemetrySink();
            var clock = new FakeClock(10_000.0);
            var probe = new WarmupRequestProbe();

            using var client = new TerraResponsesClient(
                FakeConnection,
                telemetry: sink,
                vfsMemory: vfs,
                sessionId: "dedup-01",
                streamExecutorOverride: (_, _) => Task.FromResult(MakeRealTurnSseResponse("resp_dedup_real_1")),
                kvWarmupExecutorOverride: (req, ct) => probe.HandleAsync(req, ct),
                nowProvider: () => clock.Now);

            // 1. Cold start warms once
            var o1 = await client.PrewarmKvCacheAsync(240);
            bool c1 = o1 == TerraKvWarmupOutcome.Warmed && probe.Count == 1;

            // 2. Repeat within cooldown (100s < 240s) skips HTTP
            clock.Advance(100);
            var o2 = await client.PrewarmKvCacheAsync(240);
            bool c2 = o2 == TerraKvWarmupOutcome.SkippedCooldown && probe.Count == 1;

            // 3. Past cooldown (total 250s >= 240s) with no real turn refreshes warmup
            clock.Advance(150);
            var o3 = await client.PrewarmKvCacheAsync(240);
            bool c3 = o3 == TerraKvWarmupOutcome.Warmed && probe.Count == 2;

            // 4. Concurrent burst (4 tasks) coalesces into 1 HTTP request
            clock.Advance(300);
            probe.Configure(delayMs: 80);
            var burst = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.PrewarmKvCacheAsync(240)));
            probe.Configure(delayMs: 0);
            bool c4 = probe.Count == 3 && burst.All(o => o == TerraKvWarmupOutcome.Warmed);

            // 5. #185: SyncPictureGeometry keeps Tier-1 KV-immutable -> already-warm prefix stays SkippedCooldown!
            _ = client.SyncPictureGeometry(1280, 720, 2.0, CursorSpeedPreset.Balanced);
            var o5a = await client.PrewarmKvCacheAsync(240);
            var o5b = await client.PrewarmKvCacheAsync(240);
            bool c5 = o5a == TerraKvWarmupOutcome.SkippedCooldown && o5b == TerraKvWarmupOutcome.SkippedCooldown && probe.Count == 3;

            // 6. Real turn completes with this prefix -> subsequent warmup skips even past 600s!
            _ = await client.StreamTurnAsync(new ModelTurnRequest("", "ping", []), _ => { }, CancellationToken.None);
            clock.Advance(600);
            var o6 = await client.PrewarmKvCacheAsync(240);
            bool c6 = o6 == TerraKvWarmupOutcome.SkippedRealTurnCompleted && probe.Count == 3;

            // 7. VFS memory refresh across ResetConversation changes instructions hash -> allows fresh warmup!
            vfs.Write(VfsVirtualFile.Preferences, "- User prefers dark mode.\n");
            client.ResetConversation(rotateCacheKey: false);
            var o7 = await client.PrewarmKvCacheAsync(240);
            bool c7 = o7 == TerraKvWarmupOutcome.Warmed && probe.Count == 4;

            // 8. ResetConversation(rotateCacheKey: true) rotates PromptCacheKey -> allows fresh warmup!
            string keyBefore = client.Window.PromptCacheKey;
            client.ResetConversation(rotateCacheKey: true);
            string keyAfter = client.Window.PromptCacheKey;
            var o8 = await client.PrewarmKvCacheAsync(240);
            bool c8 = keyBefore != keyAfter && o8 == TerraKvWarmupOutcome.Warmed && probe.Count == 5;

            var skippedReasons = sink.ByEvent("terra.kv_warmup_done")
                .Where(e => e.TryGetValue("skipped_reason", out var v) && v is string)
                .Select(e => (string)e["skipped_reason"]!)
                .ToHashSet(StringComparer.Ordinal);
            bool reasonsOk = skippedReasons.Contains("already_warm") &&
                             skippedReasons.Contains("in_flight") &&
                             skippedReasons.Contains("real_turn_completed");

            check(c1 && c2 && c3 && c4 && c5 && c6 && c7 && c8 && reasonsOk,
                "PR49: SHA-256 prefix dedup, 240s cooldown, burst coalescing, geometry/memory/cache-key refresh & real-turn skip all verified");
        }
        finally
        {
            try { Directory.Delete(tempMemRoot, recursive: true); } catch { }
        }
    }

    // MARK: - 4. Silent Error Handling (HTTP 400 / 500 / Network Error)

    private static async Task RunSilentErrorHandlingTestsAsync(Action<bool, string> check)
    {
        var sink = new CapturingTelemetrySink();
        var probe = new WarmupRequestProbe();
        using var client = new TerraResponsesClient(
            FakeConnection,
            instructions: "STATIC_FAIL_TEST",
            telemetry: sink,
            streamExecutorOverride: (_, _) => Task.FromResult(MakeRealTurnSseResponse("resp_after_warmup_failures")),
            kvWarmupExecutorOverride: (req, ct) => probe.HandleAsync(req, ct));

        probe.Configure(statusCode: 400, body: """{"error":{"message":"Bad request"}}""", error: null);
        var o400 = await client.PrewarmKvCacheAsync();

        probe.Configure(statusCode: 500, body: """{"error":{"message":"Upstream overloaded"}}""", error: null);
        var o500 = await client.PrewarmKvCacheAsync();

        probe.Configure(statusCode: 0, body: "", error: new HttpRequestException("Network timed out"));
        var oNet = await client.PrewarmKvCacheAsync();

        bool failedSilently = o400 == TerraKvWarmupOutcome.Failed &&
                              o500 == TerraKvWarmupOutcome.Failed &&
                              oNet == TerraKvWarmupOutcome.Failed &&
                              client.KvWarmupExecutionCount == 0;

        var realOutcome = await client.StreamTurnAsync(new ModelTurnRequest("", "继续工作", []), _ => { }, CancellationToken.None);
        var events = sink.ByEvent("terra.kv_warmup_done");
        bool telemetryOk = events.Count == 3 &&
                           events.Select(e => e["status_code"]).SequenceEqual(new object[] { 400, 500, 0 }) &&
                           events.All(e => e.TryGetValue("error", out var err) && err is string s && s.Length > 0);

        check(failedSilently && realOutcome.CompletedCleanly && realOutcome.ResponseId == "resp_after_warmup_failures" && telemetryOk,
            "PR49: HTTP 400/500 & network errors fail silently, log terra.kv_warmup_done errors, and never disrupt real turns");
    }

    // MARK: - 5. SKYDIVE_KV_WARMUP Env Toggle & Automatic Test-Harness Disable Guard

    private static async Task RunEnvToggleAndTestHarnessGuardTestsAsync(Action<bool, string> check)
    {
        bool envOk =
            SkydiveEnvConfig.ResolveKvWarmupEnabled(_ => null) &&
            SkydiveEnvConfig.ResolveKvWarmupEnabled(k => k == SkydiveEnvConfig.KvWarmupEnvVar ? "1" : null) &&
            SkydiveEnvConfig.ResolveKvWarmupEnabled(k => k == SkydiveEnvConfig.KvWarmupEnvVar ? "true" : null) &&
            !SkydiveEnvConfig.ResolveKvWarmupEnabled(k => k == SkydiveEnvConfig.KvWarmupEnvVar ? "0" : null) &&
            !SkydiveEnvConfig.ResolveKvWarmupEnabled(k => k == SkydiveEnvConfig.KvWarmupEnvVar ? "false" : null) &&
            !SkydiveEnvConfig.ResolveKvWarmupEnabled(k => k == SkydiveEnvConfig.KvWarmupEnvVar ? "off" : null);

        var sink = new CapturingTelemetrySink();
        var probe = new WarmupRequestProbe();

        // Disabled via SKYDIVE_KV_WARMUP=0 even with executor override
        using (var disabledClient = new TerraResponsesClient(
            FakeConnection,
            options: TerraClientOptions.FromEnvironment(k => k == SkydiveEnvConfig.KvWarmupEnvVar ? "0" : null),
            telemetry: sink,
            instructions: "STATIC",
            kvWarmupExecutorOverride: (req, ct) => probe.HandleAsync(req, ct)))
        {
            var oDisabled = await disabledClient.PrewarmKvCacheAsync();
            check(envOk && oDisabled == TerraKvWarmupOutcome.SkippedDisabled && probe.Count == 0,
                "PR49: SKYDIVE_KV_WARMUP=0/false/off disables KV warmup cleanly even when executor override is present");
        }

        // Under test harness without kvWarmupExecutorOverride -> skips with SkippedTestHarness & 0 live network calls
        int authCalls = 0;
        var countingConn = new AzureConnection(_ => { Interlocked.Increment(ref authCalls); return ValueTask.FromResult("tok"); });
        using (var guardedClient = new TerraResponsesClient(
            countingConn,
            options: new TerraClientOptions(KvWarmupEnabled: true),
            telemetry: sink,
            instructions: "STATIC"))
        {
            var oGuarded = await guardedClient.PrewarmKvCacheAsync();
            var skipped = sink.ByEvent("terra.kv_warmup_done")
                .Where(e => e.ContainsKey("skipped_reason"))
                .Select(e => (string)e["skipped_reason"]!)
                .ToList();
            check(oGuarded == TerraKvWarmupOutcome.SkippedTestHarness &&
                  authCalls == 0 &&
                  guardedClient.KvWarmupExecutionCount == 0 &&
                  !guardedClient.HasActiveHttpClientForTesting &&
                  skipped.SequenceEqual(["disabled", "xctest_disabled"]),
                "PR49: Automatic test-harness guard skips KV warmup before auth/network with xctest_disabled telemetry");
        }
    }

    // MARK: - 6. ModelPrewarmCoordinator Lifecycle Triggers, Cancellation & Geometry Prediction

    private static async Task RunCoordinatorLifecycleAndGeometryPredictionTestsAsync(Action<bool, string> check)
    {
        // Geometry prediction formula verification (16:9 1920x1080, 2560x1440, 1512x982)
        var g1080 = TerraResponsesClient.PredictPictureGeometry(1920, 1080, 1056);
        var g1440 = TerraResponsesClient.PredictPictureGeometry(2560, 1440, 1056);
        var g1512 = TerraResponsesClient.PredictPictureGeometry(1512, 982, 1056);
        var gInvalid = TerraResponsesClient.PredictPictureGeometry(100, 100, 1056);
        bool geoOk =
            g1080 is { Width: 1056, Height: 594 } && Math.Abs(g1080.Value.DisplayPointsPerPixel - 1.82) < 0.01 &&
            g1440 is { Width: 1056, Height: 594 } && Math.Abs(g1440.Value.DisplayPointsPerPixel - 2.42) < 0.01 &&
            g1512 is { Width: 1056, Height: 686 } && Math.Abs(g1512.Value.DisplayPointsPerPixel - 1.43) < 0.01 &&
            gInvalid is null;

        var probe = new WarmupRequestProbe();
        using var client = new TerraResponsesClient(
            FakeConnection,
            streamExecutorOverride: (_, _) => Task.FromResult(MakeRealTurnSseResponse("resp_coord_1")),
            kvWarmupExecutorOverride: (req, ct) => probe.HandleAsync(req, ct));
        using var coordinator = new ModelPrewarmCoordinator(client);

        // 1. MarkConnected kicks off background KV warmup (bounded to 1)
        await client.ConnectAsync();
        coordinator.MarkConnected(triggerBackgroundPrewarm: true);
        bool warmed1 = await WaitUntilAsync(() => probe.Count == 1);

        // 2. OnVoiceConnect deduplicates against already-warmed prefix (no duplicate HTTP)
        coordinator.OnVoiceConnect();
        await Task.Delay(40);
        bool dedupVoiceConnect = probe.Count == 1;

        // 3. #185: SyncPictureGeometryAndRewarmIfNeeded keeps Tier-1 KV-immutable -> never triggers redundant rewarm!
        _ = coordinator.SyncPictureGeometryAndRewarmIfNeeded(1056, 686, 1.43, CursorSpeedPreset.Balanced);
        await Task.Delay(40);
        bool noRewarmOnGeoChange = probe.Count == 1;

        // Identical geometry repeat also must NOT re-warm
        _ = coordinator.SyncPictureGeometryAndRewarmIfNeeded(1056, 686, 1.43, CursorSpeedPreset.Balanced);
        await Task.Delay(40);
        bool noRepeatOnSameGeo = probe.Count == 1;

        // 4. Disconnect cancels an in-flight KV warmup cleanly (triggered by real prefix change via cache key rotation)
        probe.Configure(delayMs: 600);
        client.ResetConversation(rotateCacheKey: true);
        coordinator.OnVoiceConnect();
        await probe.WaitForStartAsync(expectedCount: 2);
        coordinator.Disconnect();
        bool cancelledOnDisconnect = await WaitUntilAsync(() => probe.CancelledCount >= 1);

        check(geoOk && warmed1 && noRewarmOnGeoChange && dedupVoiceConnect && noRepeatOnSameGeo && cancelledOnDisconnect,
            "PR49 + #185: ModelPrewarmCoordinator preserves Tier-1 KV across geometry sync and cancels Disconnect in-flight warmup cleanly");
    }

    // MARK: - 7. P1: Auth-Await Reentrancy Guard & Post-Auth Prefix Accounting

    private static async Task RunAuthAwaitReentrancyAndPostAuthPrefixTestsAsync(Action<bool, string> check)
    {
        var authEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int pauseNext = 1;
        var pausingConn = new AzureConnection(async ct =>
        {
            if (Interlocked.Exchange(ref pauseNext, 0) == 1)
            {
                authEntered.TrySetResult();
                await authRelease.Task.WaitAsync(ct);
            }
            return "mock-token";
        });

        int headCalls = 0;
        var probe = new WarmupRequestProbe();
        using var client = new TerraResponsesClient(
            pausingConn,
            instructions: "PRE_AUTH_INSTRUCTIONS",
            sessionId: "auth-reentrancy-01",
            streamExecutorOverride: (_, _) => Task.FromResult(MakeRealTurnSseResponse("resp_post_auth")),
            prewarmHandlerOverride: (_, _) => { Interlocked.Increment(ref headCalls); return Task.FromResult(405); },
            kvWarmupExecutorOverride: (req, ct) => probe.HandleAsync(req, ct));

        // Pause Turn 1 inside AuthorizeAsync() (`_isPreparingResponse == true`)
        Task<ModelTurnOutcome> turnTask = client.StreamTurnAsync(new ModelTurnRequest("", "执行操作", []), _ => { }, CancellationToken.None);
        await authEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Concurrent KV warmup & HEAD connection prewarm must BOTH be blocked!
        var duringAuthKv = await client.PrewarmKvCacheAsync();
        bool duringAuthHead = await client.PreWarmConnectionAsync(maxIdleSeconds: 0);
        bool blockedDuringAuth = duringAuthKv == TerraKvWarmupOutcome.SkippedActiveTurn &&
                                 !duringAuthHead &&
                                 probe.Count == 0 &&
                                 headCalls == 0;

        // Mutate instructions WHILE paused in auth await -> payload sent post-auth uses POST_AUTH_INSTRUCTIONS!
        client.SetInstructions("POST_AUTH_INSTRUCTIONS");
        authRelease.TrySetResult();
        var turnResult = await turnTask;

        // Post-auth prefix actually sent over the wire MUST be marked as real-turn completed!
        var postAuthOutcome = await client.PrewarmKvCacheAsync();
        bool postAuthSkipped = postAuthOutcome == TerraKvWarmupOutcome.SkippedRealTurnCompleted && probe.Count == 0;

        // Pre-auth prefix was never sent over the wire -> switching back allows a warmup!
        client.SetInstructions("PRE_AUTH_INSTRUCTIONS");
        var preAuthOutcome = await client.PrewarmKvCacheAsync();
        bool preAuthWarmed = preAuthOutcome == TerraKvWarmupOutcome.Warmed && probe.Count == 1;

        check(blockedDuringAuth && turnResult.CompletedCleanly && postAuthSkipped && preAuthWarmed,
            "PR49 P1: _isPreparingResponse blocks KV+HEAD during AuthorizeAsync await and post-auth prefix accounting tracks exact wire instructions");
    }

    // MARK: - 8. P1: Test-Harness HEAD Guard & Post-Disconnect HttpClient Non-Recreation

    private static async Task RunTestHarnessHeadGuardAndPostDisconnectNonRecreationTestsAsync(Action<bool, string> check)
    {
        // 1. Public constructor under test harness with no override -> PreWarmConnectionAsync skips BEFORE auth and never creates HttpClient
        int authCalls = 0;
        var countingConn = new AzureConnection(_ => { Interlocked.Increment(ref authCalls); return ValueTask.FromResult("tok"); });
        using (var guarded = new TerraResponsesClient(countingConn, instructions: "TEST_HEAD_GUARD"))
        {
            bool ok = await guarded.PreWarmConnectionAsync(maxIdleSeconds: 0);
            check(!ok && authCalls == 0 && guarded.PrewarmExecutionCount == 0 && !guarded.HasActiveHttpClientForTesting,
                "PR49 P1: PreWarmConnectionAsync under test harness skips before auth resolution and never allocates HttpClient");
        }

        // 2. Explicit Disconnect() prevents post-disconnect HEAD/KV warmup and NEVER recreates HttpClient until ConnectAsync()
        int headCalls = 0;
        var probe = new WarmupRequestProbe();
        using (var client = new TerraResponsesClient(
            FakeConnection,
            instructions: "DISCONNECT_GUARD",
            prewarmHandlerOverride: (_, _) => { Interlocked.Increment(ref headCalls); return Task.FromResult(405); },
            kvWarmupExecutorOverride: (req, ct) => probe.HandleAsync(req, ct)))
        {
            await client.ConnectAsync();
            bool hasClientAfterConnect = client.HasActiveHttpClientForTesting;

            client.Disconnect();
            bool clearedAfterDisconnect = !client.HasActiveHttpClientForTesting;

            var discOutcome = await client.PrewarmKvCacheAsync();
            bool discHead = await client.PreWarmConnectionAsync(maxIdleSeconds: 0);
            bool blockedAfterDisconnect =
                discOutcome == TerraKvWarmupOutcome.Disconnected &&
                !discHead &&
                headCalls == 0 &&
                probe.Count == 0 &&
                !client.HasActiveHttpClientForTesting;

            // Reconnecting clears explicit disconnect state so warmup succeeds again
            await client.ConnectAsync();
            var reconnOutcome = await client.PrewarmKvCacheAsync();
            bool reconnectedOk = reconnOutcome == TerraKvWarmupOutcome.Warmed && probe.Count == 1;

            check(hasClientAfterConnect && clearedAfterDisconnect && blockedAfterDisconnect && reconnectedOk,
                "PR49 P1: Disconnect blocks post-disconnect HEAD/KV warmup, prevents HttpClient recreation, and ConnectAsync restores warmup");
        }
    }

    // MARK: - 9. P1/P2: Outcome-Gated HEAD Fallback & Pre-Cancelled Guard

    private static async Task RunOutcomeGatedHeadFallbackAndPreCancelledGuardTestsAsync(Action<bool, string> check)
    {
        // Verify enum extension policy directly
        bool policyOk =
            !TerraKvWarmupOutcome.Warmed.ShouldAllowConnectionPrewarmFallback() &&
            !TerraKvWarmupOutcome.SkippedActiveTurn.ShouldAllowConnectionPrewarmFallback() &&
            !TerraKvWarmupOutcome.Cancelled.ShouldAllowConnectionPrewarmFallback() &&
            !TerraKvWarmupOutcome.Disconnected.ShouldAllowConnectionPrewarmFallback() &&
            TerraKvWarmupOutcome.SkippedDisabled.ShouldAllowConnectionPrewarmFallback() &&
            TerraKvWarmupOutcome.SkippedTestHarness.ShouldAllowConnectionPrewarmFallback() &&
            TerraKvWarmupOutcome.SkippedCooldown.ShouldAllowConnectionPrewarmFallback() &&
            TerraKvWarmupOutcome.SkippedRealTurnCompleted.ShouldAllowConnectionPrewarmFallback() &&
            TerraKvWarmupOutcome.CoalescedInFlight.ShouldAllowConnectionPrewarmFallback() &&
            TerraKvWarmupOutcome.Failed.ShouldAllowConnectionPrewarmFallback();

        var authEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int armPause = 0;
        var pausingConn = new AzureConnection(async ct =>
        {
            if (Interlocked.Exchange(ref armPause, 0) == 1)
            {
                authEntered.TrySetResult();
                await authRelease.Task.WaitAsync(ct);
            }
            return "tok";
        });

        int headCalls = 0;
        var probe = new WarmupRequestProbe();
        using var client = new TerraResponsesClient(
            pausingConn,
            instructions: "OUTCOME_GATE_V1",
            streamExecutorOverride: (_, _) => Task.FromResult(MakeRealTurnSseResponse("resp_outcome_gate")),
            prewarmHandlerOverride: (_, _) => { Interlocked.Increment(ref headCalls); return Task.FromResult(405); },
            kvWarmupExecutorOverride: (req, ct) => probe.HandleAsync(req, ct));
        using var coordinator = new ModelPrewarmCoordinator(client);

        // 1. Pre-cancelled CancellationToken returns Cancelled with 0 HTTP calls
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        var preCancelledOutcome = await client.PrewarmKvCacheAsync(ct: preCancelled.Token);
        bool preCancelledOk = preCancelledOutcome == TerraKvWarmupOutcome.Cancelled && probe.Count == 0;

        // 2. Disconnected must NOT fall through to HEAD
        coordinator.Disconnect();
        _ = await coordinator.PrewarmResponsesConnectionAsync(connectionMaxIdleSeconds: 0);
        bool disconnectedNoHead = headCalls == 0;

        // 3. Cancelled in-flight explicit prewarm must NOT fall through to HEAD
        probe.Configure(delayMs: 600);
        await client.ConnectAsync();
        var explicitPrewarm = coordinator.PrewarmResponsesConnectionAsync(connectionMaxIdleSeconds: 0);
        await probe.WaitForStartAsync(expectedCount: 1);
        coordinator.Disconnect();
        _ = await explicitPrewarm;
        bool cancelledNoHead = headCalls == 0;

        // 4. Active turn (.SkippedActiveTurn) must NOT fall through to HEAD
        probe.Configure(delayMs: 0);
        await client.ConnectAsync();
        coordinator.MarkConnected(triggerBackgroundPrewarm: true);
        bool initialWarmed = await WaitUntilAsync(() => client.KvWarmupExecutionCount == 1);
        client.SetInstructions("OUTCOME_GATE_V2");
        Interlocked.Exchange(ref armPause, 1);
        var activeTurnTask = client.StreamTurnAsync(new ModelTurnRequest("", "检查状态", []), _ => { }, CancellationToken.None);
        await authEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        _ = await coordinator.PrewarmResponsesConnectionAsync(connectionMaxIdleSeconds: 0);
        bool activeTurnNoHead = headCalls == 0;
        authRelease.TrySetResult();
        _ = await activeTurnTask;

        // 5. Real-turn completed (.SkippedRealTurnCompleted) ALLOWS HEAD fallback when connection is idle!
        _ = await coordinator.PrewarmResponsesConnectionAsync(connectionMaxIdleSeconds: 0);
        bool completedAllowsHead = headCalls == 1;

        check(policyOk && preCancelledOk && disconnectedNoHead && cancelledNoHead && initialWarmed && activeTurnNoHead && completedAllowsHead,
            "PR49 P1/P2: Outcome-gated HEAD fallback skips on Warmed/Disconnected/Cancelled/ActiveTurn, allows on RealTurnCompleted, and pre-cancelled returns Cancelled");
    }

    // MARK: - 10. PR #168 + #173 Speech-Start Visual KV Cache Warmup & Prefix Alignment

    private static async Task RunVisualKvCacheWarmupAndPrefixAlignmentTestsAsync(Action<bool, string> check)
    {
        // (a) EnvConfig SKYDIVE_VISUAL_KV_WARMUP parsing
        bool envOk =
            SkydiveEnvConfig.ParseVisualKvWarmupEnabled(null) &&
            SkydiveEnvConfig.ParseVisualKvWarmupEnabled("") &&
            SkydiveEnvConfig.ParseVisualKvWarmupEnabled("1") &&
            SkydiveEnvConfig.ParseVisualKvWarmupEnabled("true") &&
            SkydiveEnvConfig.ParseVisualKvWarmupEnabled("enabled") &&
            !SkydiveEnvConfig.ParseVisualKvWarmupEnabled("0") &&
            !SkydiveEnvConfig.ParseVisualKvWarmupEnabled("false") &&
            !SkydiveEnvConfig.ParseVisualKvWarmupEnabled("off") &&
            !SkydiveEnvConfig.ParseVisualKvWarmupEnabled("no") &&
            !SkydiveEnvConfig.ParseVisualKvWarmupEnabled("disabled") &&
            TerraKvWarmupOutcome.SkippedFlickerCooldown.ToWireReason() == "flicker_cooldown" &&
            TerraKvWarmupOutcome.SkippedFlickerCooldown.ShouldAllowConnectionPrewarmFallback();
        check(envOk,
            "v1.59 #168: SKYDIVE_VISUAL_KV_WARMUP defaults true, disables on 0/false/off/no/disabled, and SkippedFlickerCooldown allows HEAD fallback");

        // (b) Prefix alignment: uncaptioned image placed BEFORE dynamic text (byte-exact prefix with visual warmup),
        //     while captioned multi-image preserves [text, caption1, image1, caption2, image2].
        byte[] fakeJpegA = [0xFF, 0xD8, 0xFF, 0xE0, 0x11, 0x22, 0xFF, 0xD9];
        byte[] fakeJpegB = [0xFF, 0xD8, 0xFF, 0xE0, 0x33, 0x44, 0xFF, 0xD9];
        var sink = new CapturingTelemetrySink();
        var clock = new FakeClock(10_000.0);
        var probe = new WarmupRequestProbe();
        string dynamicInst = "DYNAMIC_TURN_SYSTEM_PROMPT_WITH_OVERLAYS_V1";

        using var client = new TerraResponsesClient(
            FakeConnection,
            options: new TerraClientOptions(DefaultReasoningEffort: "low"),
            telemetry: sink,
            instructions: "BASE_INSTRUCTIONS",
            sessionId: "vkv-prefix-01",
            streamExecutorOverride: (_, _) => Task.FromResult(MakeRealTurnSseResponse("resp_vkv_1")),
            kvWarmupExecutorOverride: (req, ct) => probe.HandleAsync(req, ct),
            nowProvider: () => clock.Now);

        byte[] warmBody = client.BuildVisualKvWarmupRequestBodyForTesting(fakeJpegA, instructions: dynamicInst);
        var realWin = client.Window.CloneSnapshot();
        realWin.AppendUserTurn("Header\n\nOpen calculator", [new FrameAttachment(fakeJpegA, 1056, 660, string.Empty)]);
        var captionedWin = client.Window.CloneSnapshot();
        captionedWin.AppendUserTurn("Inspect", [
            new FrameAttachment(fakeJpegA, 640, 360, "Frame #1"),
            new FrameAttachment(fakeJpegB, 640, 360, "Frame #2")
        ]);

        using var warmDoc = JsonDocument.Parse(warmBody);
        var warmRoot = warmDoc.RootElement;
        var warmContent = warmRoot.GetProperty("input")[0].GetProperty("content");
        var realInputJson = JsonSerializer.SerializeToElement(realWin.BuildPayloadInput(deltaOnly: false));
        var realContent = realInputJson[0].GetProperty("content");
        var capInputJson = JsonSerializer.SerializeToElement(captionedWin.BuildPayloadInput(deltaOnly: false));
        var capContent = capInputJson[0].GetProperty("content");

        bool prefixAlignedOk =
            !warmRoot.GetProperty("store").GetBoolean() &&
            !warmRoot.GetProperty("stream").GetBoolean() &&
            warmRoot.GetProperty("max_output_tokens").GetInt32() == 16 &&
            warmRoot.GetProperty("instructions").GetString() == dynamicInst &&
            warmContent[0].GetProperty("type").GetString() == "input_image" &&
            warmContent[1].GetProperty("type").GetString() == "input_text" &&
            realContent[0].GetProperty("type").GetString() == "input_image" &&
            realContent[1].GetProperty("type").GetString() == "input_text" &&
            warmContent[0].GetRawText() == realContent[0].GetRawText() &&
            capContent.GetArrayLength() == 5 &&
            capContent[0].GetProperty("type").GetString() == "input_text" &&
            capContent[1].GetProperty("text").GetString() == "Frame #1" &&
            capContent[2].GetProperty("type").GetString() == "input_image" &&
            capContent[3].GetProperty("text").GetString() == "Frame #2" &&
            capContent[4].GetProperty("type").GetString() == "input_image";
        check(prefixAlignedOk,
            "v1.59 #168: uncaptioned input_image precedes dynamic text with byte-identical visual warmup prefix while captioned multi-image preserves ordering");

        // (c) Dedup (30s), flicker cooldown (3s armed ONLY on success — NEVER on cancelled!),
        //     speculative preservation vs formal turn cancellation, and direct HTTP cancel on CancelVisualKvWarmup!
        var out1 = await client.PrewarmVisualKvCacheAsync(fakeJpegA, instructions: dynamicInst);
        bool didNotMutateWindow = client.Window.ItemCount == 0 && client.Window.PreviousResponseId is null;
        var outDup = await client.PrewarmVisualKvCacheAsync(fakeJpegA, instructions: dynamicInst);
        clock.Advance(1.0);
        var outFlicker = await client.PrewarmVisualKvCacheAsync(fakeJpegB, instructions: dynamicInst);
        clock.Advance(3.5);
        // Cancelled attempt MUST NOT arm flicker cooldown!
        probe.Configure(delayMs: 500);
        var cancelledTask = client.PrewarmVisualKvCacheAsync(fakeJpegB, instructions: dynamicInst);
        await probe.WaitForStartAsync(expectedCount: 2);
        client.CancelVisualKvWarmup();
        var outCancelled = await cancelledTask;
        probe.Configure(delayMs: 0);
        clock.Advance(0.08);
        var outAfterCancel = await client.PrewarmVisualKvCacheAsync(fakeJpegB, instructions: dynamicInst);

        // In-flight visual warmup SURVIVES StartSpeculativeResponseAsync (store:false non-mutating)
        // and IS cancelled by formal StreamTurnAsync!
        clock.Advance(35.0);
        var visualStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visualRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int visualHttpCancelled = 0;
        using var clientSpec = new TerraResponsesClient(
            FakeConnection,
            options: new TerraClientOptions(DefaultReasoningEffort: "low"),
            telemetry: sink,
            streamExecutorOverride: (_, _) => Task.FromResult(MakeRealTurnSseResponse("resp_spec_live")),
            kvWarmupExecutorOverride: async (req, ct) =>
            {
                visualStarted.TrySetResult();
                try
                {
                    await visualRelease.Task.WaitAsync(ct);
                    return ("{\"usage\":{\"input_tokens\":1200,\"output_tokens\":2,\"input_tokens_details\":{\"cached_tokens\":1100}}}", 200);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref visualHttpCancelled);
                    throw;
                }
            },
            nowProvider: () => clock.Now);

        var inFlightWarm = clientSpec.PrewarmVisualKvCacheAsync(fakeJpegA, instructions: dynamicInst);
        await visualStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Guid? specId = await clientSpec.StartSpeculativeResponseAsync(
            new ModelTurnRequest(dynamicInst, "partial", [new FrameAttachment(fakeJpegA, 640, 360, string.Empty)]));
        await Task.Delay(30);
        bool survivedSpeculative = specId.HasValue && clientSpec.IsVisualKvWarmupInFlight && Volatile.Read(ref visualHttpCancelled) == 0;
        visualRelease.TrySetResult();
        var survivedOutcome = await inFlightWarm.WaitAsync(TimeSpan.FromSeconds(2));

        // Now verify formal StreamTurnAsync cancels a fresh in-flight visual warmup AND cancels its HTTP token directly!
        clock.Advance(35.0);
        var visualStarted2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visualHold2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var clientFormal = new TerraResponsesClient(
            FakeConnection,
            streamExecutorOverride: (_, _) => Task.FromResult(MakeRealTurnSseResponse("resp_formal_turn")),
            kvWarmupExecutorOverride: async (_, ct) =>
            {
                visualStarted2.TrySetResult();
                try
                {
                    await visualHold2.Task.WaitAsync(ct);
                    return ("{}", 200);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref visualHttpCancelled);
                    throw;
                }
            },
            nowProvider: () => clock.Now);
        var warmFormalTask = clientFormal.PrewarmVisualKvCacheAsync(fakeJpegA, instructions: dynamicInst);
        await visualStarted2.Task.WaitAsync(TimeSpan.FromSeconds(2));
        _ = await clientFormal.StreamTurnAsync(
            new ModelTurnRequest(dynamicInst, "Run formal", [new FrameAttachment(fakeJpegA, 640, 360, string.Empty)]),
            _ => { },
            CancellationToken.None);
        var formalCancelledWarm = await warmFormalTask.WaitAsync(TimeSpan.FromSeconds(2));

        // R1 P1 #1: hardRevocationToken directly cancels the outbound HTTP token even if waiter token is still live!
        using var hardRevokeCts = new CancellationTokenSource();
        var hardStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hardHttpCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int hardCancelledCount = 0;
        using var clientHard = new TerraResponsesClient(
            FakeConnection,
            kvWarmupExecutorOverride: async (_, ct) =>
            {
                hardStarted.TrySetResult();
                try
                {
                    await Task.Delay(5000, ct);
                    return ("{}", 200);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref hardCancelledCount);
                    hardHttpCancelled.TrySetResult();
                    throw;
                }
            },
            nowProvider: () => clock.Now);
        var hardWarmTask = clientHard.PrewarmVisualKvCacheAsync(
            fakeJpegA,
            instructions: dynamicInst,
            ct: CancellationToken.None,
            hardRevocationToken: hardRevokeCts.Token);
        await hardStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        hardRevokeCts.Cancel();
        var hardRevokeOutcome = await hardWarmTask.WaitAsync(TimeSpan.FromSeconds(2));
        await hardHttpCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));

        check(out1 == TerraKvWarmupOutcome.Warmed &&
              didNotMutateWindow &&
              outDup == TerraKvWarmupOutcome.SkippedCooldown &&
              outFlicker == TerraKvWarmupOutcome.SkippedFlickerCooldown &&
              outCancelled == TerraKvWarmupOutcome.Cancelled &&
              outAfterCancel == TerraKvWarmupOutcome.Warmed &&
              survivedSpeculative &&
              survivedOutcome == TerraKvWarmupOutcome.Warmed &&
              formalCancelledWarm == TerraKvWarmupOutcome.Cancelled &&
              Volatile.Read(ref visualHttpCancelled) == 1 &&
              hardRevokeOutcome == TerraKvWarmupOutcome.Cancelled &&
              Volatile.Read(ref hardCancelledCount) == 1,
            $"v1.59 #168: visual KV warmup dedup, success-only flicker cooldown, speculative preservation, formal-turn & hardRevocationToken HTTP cancellation (out1={out1}, dup={outDup}, flk={outFlicker}, canc={outCancelled}, after={outAfterCancel}, surv={survivedSpeculative}/{survivedOutcome}, formal={formalCancelledWarm}, httpCanc={visualHttpCancelled}, hard={hardRevokeOutcome}/{hardCancelledCount})");
    }

    // MARK: - Helpers & Deterministic Doubles

    private static HttpResponseMessage MakeRealTurnSseResponse(string responseId, string text = "ok\ndone\n")
    {
        string escaped = text.Replace("\n", "\\n");
        string sse =
            $"event: response.created\ndata: {{\"type\":\"response.created\",\"response\":{{\"id\":\"{responseId}\"}}}}\n\n" +
            $"event: response.output_text.delta\ndata: {{\"type\":\"response.output_text.delta\",\"delta\":\"{escaped}\"}}\n\n" +
            $"event: response.output_text.done\ndata: {{\"type\":\"response.output_text.done\",\"text\":\"{escaped}\"}}\n\n" +
            $"event: response.completed\ndata: {{\"type\":\"response.completed\",\"response\":{{\"id\":\"{responseId}\",\"status\":\"completed\",\"usage\":{{\"input_tokens\":3500,\"output_tokens\":4,\"input_tokens_details\":{{\"cached_tokens\":3400}},\"output_tokens_details\":{{\"reasoning_tokens\":0}}}}}}}}\n\n" +
            "data: [DONE]\n\n";
        var resp = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };
        resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return resp;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate()) return true;
            await Task.Delay(10);
        }
        return predicate();
    }

    private sealed class FakeClock(double initial)
    {
        private readonly object _gate = new();
        private double _now = initial;
        public double Now { get { lock (_gate) return _now; } }
        public void Advance(double seconds) { lock (_gate) _now += seconds; }
    }

    private sealed record RecordedWarmupRequest(
        HttpMethod Method,
        Uri? Uri,
        string? AuthHeader,
        string? ContentType,
        string? AcceptHeader,
        string Body);

    private sealed class WarmupRequestProbe
    {
        private readonly object _gate = new();
        private readonly List<RecordedWarmupRequest> _requests = [];
        private int _statusCode = 200;
        private string _body = MakeSuccessJson();
        private Exception? _error;
        private int _delayMs;
        private int _cancelledCount;
        private (int Target, TaskCompletionSource Tcs)? _waiter;

        public int Count { get { lock (_gate) return _requests.Count; } }
        public int CancelledCount { get { lock (_gate) return _cancelledCount; } }
        public IReadOnlyList<RecordedWarmupRequest> Requests { get { lock (_gate) return [.. _requests]; } }

        public static string MakeSuccessJson(
            string responseId = "resp_warmup_001",
            int inputTokens = 3_420,
            int cachedTokens = 0,
            int outputTokens = 1) =>
            JsonSerializer.Serialize(new
            {
                id = responseId,
                status = "completed",
                output = new[]
                {
                    new
                    {
                        type = "message",
                        role = "assistant",
                        content = new[] { new { type = "output_text", text = "ok" } }
                    }
                },
                usage = new
                {
                    input_tokens = inputTokens,
                    output_tokens = outputTokens,
                    input_tokens_details = new { cached_tokens = cachedTokens },
                    output_tokens_details = new { reasoning_tokens = 0 }
                }
            });

        public void Configure(int statusCode = 200, string? body = null, Exception? error = null, int delayMs = 0)
        {
            lock (_gate)
            {
                _statusCode = statusCode;
                if (body is not null) _body = body;
                _error = error;
                _delayMs = delayMs;
            }
        }

        public Task WaitForStartAsync(int expectedCount)
        {
            lock (_gate)
            {
                if (_requests.Count >= expectedCount)
                    return Task.CompletedTask;
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiter = (expectedCount, tcs);
                return tcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }

        public async Task<(string Body, int StatusCode)> HandleAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string reqBody = request.Content is not null ? await request.Content.ReadAsStringAsync(ct) : "";
            int delayMs;
            int statusCode;
            string respBody;
            Exception? error;
            TaskCompletionSource? waiterToFire = null;

            lock (_gate)
            {
                _requests.Add(new RecordedWarmupRequest(
                    request.Method,
                    request.RequestUri,
                    request.Headers.Authorization?.ToString(),
                    request.Content?.Headers.ContentType?.MediaType,
                    request.Headers.Accept.FirstOrDefault()?.MediaType,
                    reqBody));
                delayMs = _delayMs;
                statusCode = _statusCode;
                respBody = _body;
                error = _error;
                if (_waiter is { } w && _requests.Count >= w.Target)
                {
                    waiterToFire = w.Tcs;
                    _waiter = null;
                }
            }

            waiterToFire?.TrySetResult();

            if (delayMs > 0)
            {
                try
                {
                    await Task.Delay(delayMs, ct);
                }
                catch (OperationCanceledException)
                {
                    lock (_gate) _cancelledCount++;
                    throw;
                }
            }

            if (ct.IsCancellationRequested)
            {
                lock (_gate) _cancelledCount++;
                throw new OperationCanceledException(ct);
            }

            if (error is not null)
                throw error;

            return (respBody, statusCode);
        }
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
