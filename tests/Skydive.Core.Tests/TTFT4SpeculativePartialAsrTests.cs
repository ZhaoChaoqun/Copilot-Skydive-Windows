using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Deterministic offline test suite for macOS PR #53 (TTFT-4 Isolated Partial ASR Speculative Inference
/// with Context-First Final Verification Gate, deterministic ResponseGeneration, item_id cancellation hygiene,
/// response.incomplete trailing buffer discard, 160->80 compaction rollback) PLUS `.env` dotenv loading &amp;
/// `AZURE_OPENAI_ENDPOINT` / `AZURE_OPENAI_API_KEY` normalization!
/// </summary>
public static class TTFT4SpeculativePartialAsrTests
{
    private static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xFF, 0xD9];
    private static readonly AzureConnection FakeConnection = new(_ => ValueTask.FromResult("test-bearer-token"));

    public static async Task RunAsync(Action<bool, string> check)
    {
        await TestDotEnvParsingPrecedenceAndAzureEndpointNormalizationAsync(check);
        await TestCloudDecisionShadowAsync(check);
        await TestDecisionSingleFlightAsync(check);
        await TestDecisionCadenceAsync(check);
        await TestDecisionInvalidationAsync(check);
        await TestActiveDecisionPlanAsync(check);
        await TestActiveDecisionFinalAsync(check);
        await TestActiveDecisionRevocationAsync(check);
        await TestDecisionStopRetiresDeferredAsync(check);
        await TestPreemptedDecisionStopAsync(check);
        await TestDecisionUnresolvedPredecessorAsync(check);
        await TestDecisionRedirectAndLossAsync(check);
        await TestDecisionPttAfterLossAsync(check);
        await TestDecisionMonotonicTtlOrderedSeqAndPostStopSalvageAsync(check);
        TestSpeculativeKillSwitchAndStrictPromotionMatcher(check);
        await TestSpeculativeHitStreamingBuffersPromotesAtomicallyAndReplaysLiveFifoAsync(check);
        await TestSpeculativeHitAlreadyCompletedBeforeFinalFinalizesImmediatelyAsync(check);
        await TestSpeculativeMissTextMismatchCancelsLeavesConversationUntouchedAndFallsBackAsync(check);
        await TestSpeculativeMissOnContextInvariantsFailureIncompleteAndEmptyFinalAsync(check);
        await TestSimultaneousTextMismatchAndWindowSwitchForcesFreshFallbackCaptureAsync(check);
        await TestGeometryChangeAndDisplayTransitionSkipWithZeroLiveMutationAsync(check);
        await TestEndToEnd160msStablePartialThroughPersistentVoiceClientAsync(check);
        await TestColdStartVoiceActionAsync(check);
        await TestItemIdCancellationHygieneLockedActiveUtteranceIdAndLateEmptyProtectionAsync(check);
        await TestHygiene2EmptyAsrCompletedClearsTranscribingHudBackToListeningEndToEndAsync(check);
        await TestHygiene3ResponseIncompleteDiscardsHalfLineAndRedactsPreviewAsync(check);
        await TestDocumentRecoveryAsync(check);
        await TestCancelledPromotionDoesNotCancelTurnBAndExistentialResponseGenerationAsync(check);
        await TestPromoteAfterItemCompactionRollsBackOnCancelAndNormalPrematureEofThrowsAsync(check);
    }

    // MARK: - 0. .env Loader & AZURE_OPENAI_ENDPOINT Normalization

    private static async Task TestDotEnvParsingPrecedenceAndAzureEndpointNormalizationAsync(Action<bool, string> check)
    {
        // 0a. Standard dotenv parsing: blank/#, export, quotes preserving #, inline whitespace-# comments, hex color.
        string sampleDotEnv = """
            # leading comment
            export AZURE_OPENAI_ENDPOINT=https://my-skydive-resource.cognitiveservices.azure.com # inline comment
            QUOTED_HASH="value # keep me" # trailing comment
            SINGLE_QUOTED='single # keep'
            ESCAPED="line1\nline2\"ok"
            HEX_COLOR=#00ff00
            EMPTY_COMMENT= # only comment
            SKYDIVE_SPECULATIVE_PARTIAL_ASR=0
            """;
        var parsed = SkydiveEnvConfig.ParseDotEnv(sampleDotEnv);
        bool parseOk =
            parsed["AZURE_OPENAI_ENDPOINT"] == "https://my-skydive-resource.cognitiveservices.azure.com" &&
            parsed["QUOTED_HASH"] == "value # keep me" &&
            parsed["SINGLE_QUOTED"] == "single # keep" &&
            parsed["ESCAPED"] == "line1\nline2\"ok" &&
            parsed["HEX_COLOR"] == "#00ff00" &&
            parsed["EMPTY_COMMENT"] == "" &&
            parsed["SKYDIVE_SPECULATIVE_PARTIAL_ASR"] == "0";

        // 0b. Low-to-high precedence across .env search paths + highest precedence for process env.
        string tempDir = Path.Combine(Path.GetTempPath(), $"skydive-dotenv-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string lowFile = Path.Combine(tempDir, "low.env");
            string highFile = Path.Combine(tempDir, "high.env");
            File.WriteAllText(lowFile, "AZURE_OPENAI_ENDPOINT=https://low-res.cognitiveservices.azure.com\nSKYDIVE_TERRA_MODEL=low-model\nSKYDIVE_CAPTURE_MAX_WIDTH=800\n");
            File.WriteAllText(highFile, "AZURE_OPENAI_ENDPOINT=https://my-skydive-resource.cognitiveservices.azure.com\nSKYDIVE_TERRA_MODEL=high-model\n");

            var reader = SkydiveEnvConfig.CreateReader(
                [lowFile, highFile],
                key => key == "SKYDIVE_TERRA_MODEL" ? "proc-model" : null);

            bool precedenceOk =
                SkydiveEnvConfig.ResolveAzureEndpoint(reader) == "https://my-skydive-resource.cognitiveservices.azure.com" &&
                SkydiveEnvConfig.ResolveTerraModel(reader) == "proc-model" &&
                SkydiveEnvConfig.ResolveCaptureMaxWidth(reader) == 800;

            var defaultPaths = SkydiveEnvConfig.DefaultDotEnvSearchPaths(
                localAppDataDir: @"C:\Users\demo\AppData\Local",
                baseDirectory: @"C:\App\bin",
                currentDirectory: @"C:\Repo\sub");
            bool pathOrderOk = defaultPaths.Count == 4 &&
                               defaultPaths[0].EndsWith(@"CopilotSkydive\.env", StringComparison.OrdinalIgnoreCase) &&
                               defaultPaths[1].EndsWith(@"C:\App\bin\.env", StringComparison.OrdinalIgnoreCase) &&
                               defaultPaths[2].EndsWith(@"C:\Repo\.env", StringComparison.OrdinalIgnoreCase) &&
                               defaultPaths[3].EndsWith(@"C:\Repo\sub\.env", StringComparison.OrdinalIgnoreCase);

            // 0c. Endpoint URL normalization for cognitiveservices, openai, services.ai, pre-suffixed, and defaults.
            Uri jpeResponses = AzureConnection.ResolveResponsesUri(reader);
            Uri jpeVoiceLive = AzureConnection.ResolveVoiceLiveUri(reader);
            string jpeResource = AzureConnection.ResolveResource(reader);

            Uri openAiV1 = AzureConnection.NormalizeResponsesEndpoint("https://myres.openai.azure.com/openai/v1");
            Uri openAiFull = AzureConnection.NormalizeResponsesEndpoint("https://myres.openai.azure.com/openai/v1/responses");
            Uri voiceFromOpenAi = AzureConnection.NormalizeVoiceLiveEndpoint("https://myres.openai.azure.com/?model=gpt-4o");
            Uri voiceFromServicesAi = AzureConnection.NormalizeVoiceLiveEndpoint("https://myres.services.ai.azure.com");
            Uri defaultResp = AzureConnection.ResolveResponsesUri(_ => null);
            Uri defaultVoice = AzureConnection.ResolveVoiceLiveUri(_ => null);
            string defaultRes = AzureConnection.ResolveResource(_ => null);

            bool normOk =
                jpeResponses.AbsoluteUri == "https://my-skydive-resource.openai.azure.com/openai/v1/responses" &&
                jpeVoiceLive.AbsoluteUri == "wss://my-skydive-resource.cognitiveservices.azure.com/voice-live/realtime?api-version=v1&intent=transcription" &&
                jpeResource == "my-skydive-resource" &&
                openAiV1.AbsoluteUri == "https://myres.openai.azure.com/openai/v1/responses" &&
                openAiFull.AbsoluteUri == "https://myres.openai.azure.com/openai/v1/responses" &&
                voiceFromOpenAi.AbsoluteUri == "wss://myres.cognitiveservices.azure.com/voice-live/realtime?api-version=v1&intent=transcription" &&
                voiceFromServicesAi.AbsoluteUri == "wss://myres.cognitiveservices.azure.com/voice-live/realtime?api-version=v1&intent=transcription" &&
                defaultResp.AbsoluteUri == "https://your-resource.openai.azure.com/openai/v1/responses" &&
                defaultVoice.AbsoluteUri == "wss://your-resource.cognitiveservices.azure.com/voice-live/realtime?api-version=v1&intent=transcription" &&
                defaultRes == "your-resource";

            // 0d. Optional AZURE_OPENAI_API_KEY & dedicated SKYDIVE_TRANSCRIPTION_API_KEY fallback vs default Entra ID Bearer auth.
            var apiKeyConn = new AzureConnection(
                _ => throw new InvalidOperationException("Entra token should not be requested when API key is set"),
                k => k == SkydiveEnvConfig.AzureApiKeyEnvVar ? "sk-test-key" : null);
            var apiKeyHeaders = await apiKeyConn.GetWebSocketAuthHeadersAsync(CancellationToken.None);
            var sttFallbackHeaders = await apiKeyConn.GetWebSocketAuthHeadersAsync(CancellationToken.None, forTranscription: true);
            var splitKeyConn = new AzureConnection(
                _ => throw new InvalidOperationException("Entra token should not be requested when split API keys are set"),
                k => k switch
                {
                    SkydiveEnvConfig.AzureApiKeyEnvVar => "sk-llm-key",
                    SkydiveEnvConfig.TranscriptionApiKeyEnvVar => "sk-asr-key",
                    _ => null
                });
            var splitLlmHeaders = await splitKeyConn.GetWebSocketAuthHeadersAsync(CancellationToken.None, forTranscription: false);
            var splitAsrHeaders = await splitKeyConn.GetWebSocketAuthHeadersAsync(CancellationToken.None, forTranscription: true);
            var bearerConn = new AzureConnection(
                _ => ValueTask.FromResult("entra-jwt"),
                _ => null);
            var bearerHeaders = await bearerConn.GetWebSocketAuthHeadersAsync(CancellationToken.None);
            bool tenantOk = SkydiveEnvConfig.ResolveAzureTenantId(_ => null) is null &&
                            SkydiveEnvConfig.ResolveAzureTenantId(k => k == SkydiveEnvConfig.AzureTenantIdEnvVar ? " 11111111-2222-3333-4444-555555555555 " : null) == "11111111-2222-3333-4444-555555555555";
            bool authOk = tenantOk &&
                          apiKeyHeaders.TryGetValue("api-key", out string? ak) && ak == "sk-test-key" &&
                          sttFallbackHeaders.TryGetValue("api-key", out string? sak) && sak == "sk-test-key" &&
                          splitLlmHeaders.TryGetValue("api-key", out string? llmAk) && llmAk == "sk-llm-key" &&
                          splitAsrHeaders.TryGetValue("api-key", out string? asrAk) && asrAk == "sk-asr-key" &&
                          bearerHeaders.TryGetValue("Authorization", out string? auth) && auth == "Bearer entra-jwt";

            check(parseOk && precedenceOk && pathOrderOk && normOk && authOk,
                "EnvConfig & AzureConnection: parses .env (quotes/comments/precedence), normalizes AZURE_OPENAI_ENDPOINT to Responses & VoiceLive URIs + Resource prefix, and supports optional API key");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // MARK: - 1. Kill Switch & Strict Promotion Comparator

    private static void TestSpeculativeKillSwitchAndStrictPromotionMatcher(Action<bool, string> check)
    {
        bool defaultOn = SkydiveEnvConfig.ResolveSpeculativePartialAsrEnabled(_ => null);
        bool offValues = new[] { "0", "false", "FALSE", "off", "no", "disabled" }
            .All(v => !SkydiveEnvConfig.ResolveSpeculativePartialAsrEnabled(k => k == SkydiveEnvConfig.SpeculativePartialAsrEnvVar ? v : null));
        bool onValues = new[] { "1", "true", "on", "yes", "enabled" }
            .All(v => SkydiveEnvConfig.ResolveSpeculativePartialAsrEnabled(k => k == SkydiveEnvConfig.SpeculativePartialAsrEnvVar ? v : null));

        // Strict promotion comparator accepts surrounding whitespace and trailing sentence-end punctuation ONLY.
        bool acceptsTrailing =
            PartialASRShadowEvaluator.MatchesForSpeculativePromotion("打开设置", "打开设置。") &&
            PartialASRShadowEvaluator.MatchesForSpeculativePromotion("  open notes  ", "open notes!") &&
            PartialASRShadowEvaluator.MatchesForSpeculativePromotion("帮我查一下？", "帮我查一下");

        // Must REJECT internal punctuation, symbol, and letter-case differences!
        bool rejectsInternalAndCase =
            !PartialASRShadowEvaluator.MatchesForSpeculativePromotion("输入 A/B", "输入 A.B") &&
            !PartialASRShadowEvaluator.MatchesForSpeculativePromotion("输入 1.5", "输入 1/5") &&
            !PartialASRShadowEvaluator.MatchesForSpeculativePromotion("type Hello", "type HELLO!") &&
            !PartialASRShadowEvaluator.MatchesForSpeculativePromotion("", "") &&
            !PartialASRShadowEvaluator.MatchesForSpeculativePromotion("。", "!");

        check(defaultOn && offValues && onValues && acceptsTrailing && rejectsInternalAndCase,
            "TTFT-4: SKYDIVE_SPECULATIVE_PARTIAL_ASR toggle and StrictPromotionKey preserve internal punctuation/symbols/case while trimming trailing punctuation");
    }

    // MARK: - 2. Speculative HIT (In-Flight Streaming)

    private static async Task TestSpeculativeHitStreamingBuffersPromotesAtomicallyAndReplaysLiveFifoAsync(Action<bool, string> check)
    {
        var specChannel = Channel.CreateUnbounded<string>();
        int httpCalls = 0;
        var handler = new StreamingStubHandler((req, ct) =>
        {
            Interlocked.Increment(ref httpCalls);
            return CreateChannelSseResponse(specChannel.Reader, ct);
        });

        using var terra = new TerraResponsesClient(FakeConnection, handler);
        var telemetry = new RecordingTelemetry();
        var desktop = new ControllableDesktop();
        double monoNow = 10.0;
        using var session = CreateSpeculativeSession(terra, desktop, telemetry, () => monoNow);

        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u1");
        var metrics = new SpeechUtteranceMetrics(0.05, 0.03, 400, 20);
        session.OnVoiceStablePartialTranscript("帮我查一下天气", metrics, "u1");
        await Task.Delay(30);
        bool noDispatchOnStablePartial = Volatile.Read(ref httpCalls) == 0;

        // TTFT-4.1 (PR #111): Speculation launches strictly on OnVoiceSpeechStopped single-shot!
        session.OnVoiceSpeechStopped(metrics, "u1");

        // Wait for speculative HTTP stream to launch & buffer initial deltas while still unpromoted!
        await WaitUntilAsync(() => Volatile.Read(ref httpCalls) == 1);
        specChannel.Writer.TryWrite("""{"type":"response.created","response":{"id":"resp_spec_1"}}""");
        specChannel.Writer.TryWrite(Delta("say \"北京今"));
        await Task.Delay(30);

        // Formal conversation window MUST remain 100% untouched prior to Final promotion!
        bool isolatedBeforeFinal = terra.Window.ItemCount == 0 && terra.HasPendingSpeculativeResponseForTesting;

        // Advance monotonic clock by 180ms to verify head_start_ms telemetry.
        monoNow += 0.180;
        var turnTask = session.HandleVoiceFinalTranscriptAsync("帮我查一下天气。", metrics, "u1");

        // Push post-promote live deltas in FIFO order after promotion!
        await Task.Delay(30);
        specChannel.Writer.TryWrite(Delta("天晴\"\n"));
        specChannel.Writer.TryWrite(Delta("done\n"));
        specChannel.Writer.TryWrite("""{"type":"response.completed","response":{"id":"resp_spec_1","status":"completed"}}""");
        specChannel.Writer.Complete();

        var report = await turnTask.WaitAsync(TimeSpan.FromSeconds(5));
        var outcomeEvent = telemetry.Events.FirstOrDefault(e => e.Type == "speculative.outcome");

        check(noDispatchOnStablePartial &&
              isolatedBeforeFinal &&
              report is { Completed: true, FinalSay: "北京今天晴" } &&
              Volatile.Read(ref httpCalls) == 1 &&
              terra.Window.ItemCount == 2 && // 1 user + 1 assistant committed ONCE
              outcomeEvent is not null &&
              outcomeEvent.Fields["hit"] is true &&
              string.Equals(outcomeEvent.Fields["trigger_source"]?.ToString(), "speech_stopped", StringComparison.Ordinal) &&
              outcomeEvent.Fields["request_dispatched"] is true &&
              Convert.ToDouble(outcomeEvent.Fields["head_start_ms"]) >= 179.0 &&
              Convert.ToInt32(outcomeEvent.Fields["buffered_chars"]) > 0,
            "TTFT-4: speculative HIT buffers isolated before Final, promotes atomically, commits once, replays live FIFO, and emits head_start_ms");
    }

    // MARK: - 3. Speculative HIT (Already Completed Before Final)

    private static async Task TestSpeculativeHitAlreadyCompletedBeforeFinalFinalizesImmediatelyAsync(Action<bool, string> check)
    {
        int httpCalls = 0;
        var handler = new StreamingStubHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return StaticSseResponse(
                """{"type":"response.created","response":{"id":"resp_pre_done"}}""",
                Delta("say \"秒回完成\"\ndone\n"),
                """{"type":"response.completed","response":{"id":"resp_pre_done","status":"completed"}}""");
        });

        using var terra = new TerraResponsesClient(FakeConnection, handler);
        var telemetry = new RecordingTelemetry();
        using var session = CreateSpeculativeSession(terra, new ControllableDesktop(), telemetry);

        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u1");
        var metrics = new SpeechUtteranceMetrics(0.06, 0.03, 300, 15);
        session.OnVoiceStablePartialTranscript("测试秒回", metrics, "u1");
        session.OnVoiceSpeechStopped(metrics, "u1");
        await WaitUntilAsync(() => Volatile.Read(ref httpCalls) == 1);
        await Task.Delay(50);

        bool stillUntouchedBeforeFinal = terra.Window.ItemCount == 0;
        var report = await session.HandleVoiceFinalTranscriptAsync("测试秒回", itemId: "u1");

        check(stillUntouchedBeforeFinal &&
              report is { Completed: true, FinalSay: "秒回完成" } &&
              Volatile.Read(ref httpCalls) == 1 &&
              terra.Window.ItemCount == 2 &&
              terra.Window.PreviousResponseId == "resp_pre_done",
            "TTFT-4: already-completed speculative response promotes and finalizes immediately with single HTTP request");
    }

    // MARK: - 4. Speculative MISS (Text Mismatch)

    private static async Task TestSpeculativeMissTextMismatchCancelsLeavesConversationUntouchedAndFallsBackAsync(Action<bool, string> check)
    {
        var cancelledFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int callCount = 0;
        var handler = new StreamingStubHandler((req, ct) =>
        {
            int n = Interlocked.Increment(ref callCount);
            if (n == 1)
            {
                var ch = Channel.CreateUnbounded<string>();
                ch.Writer.TryWrite("""{"type":"response.created","response":{"id":"resp_wrong"}}""");
                ch.Writer.TryWrite(Delta("say \"错误内容\"\n"));
                return CreateChannelSseResponse(ch.Reader, ct, () => cancelledFirst.TrySetResult());
            }
            return StaticSseResponse(
                """{"type":"response.created","response":{"id":"resp_real"}}""",
                Delta("say \"正式回退\"\ndone\n"),
                """{"type":"response.completed","response":{"id":"resp_real","status":"completed"}}""");
        });

        using var terra = new TerraResponsesClient(FakeConnection, handler);
        var telemetry = new RecordingTelemetry();
        using var session = CreateSpeculativeSession(terra, new ControllableDesktop(), telemetry);

        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u1");
        var metrics = new SpeechUtteranceMetrics(0.05, 0.03, 300, 15);
        session.OnVoiceStablePartialTranscript("打开计算器", metrics, "u1");
        session.OnVoiceSpeechStopped(metrics, "u1");
        await WaitUntilAsync(() => Volatile.Read(ref callCount) == 1);
        await Task.Delay(30);

        var report = await session.HandleVoiceFinalTranscriptAsync("打开记事本", itemId: "u1");
        await cancelledFirst.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var missEvent = telemetry.Events.FirstOrDefault(e => e.Type == "speculative.outcome");
        check(report is { Completed: true, FinalSay: "正式回退" } &&
              Volatile.Read(ref callCount) == 2 &&
              terra.Window.ItemCount == 2 &&
              terra.Window.PreviousResponseId == "resp_real" &&
              missEvent is not null &&
              missEvent.Fields["hit"] is false &&
              string.Equals(missEvent.Fields["reason"]?.ToString(), "text_mismatch", StringComparison.Ordinal),
            "TTFT-4: text mismatch cancels speculative HTTP stream, keeps formal window clean, and executes fallback");
    }

    // MARK: - 5. Speculative MISS (Frontmost PID, HWND, Display, Memory, HTTP Failure, Speculative Incomplete, Empty Final)

    private static async Task TestSpeculativeMissOnContextInvariantsFailureIncompleteAndEmptyFinalAsync(Action<bool, string> check)
    {
        async Task<string?> RunMissScenarioAsync(Action<ControllableDesktop, AgentSession> mutateBeforeFinal, HttpResponseMessage? specResp = null)
        {
            int calls = 0;
            var handler = new StreamingStubHandler((_, ct) =>
            {
                int n = Interlocked.Increment(ref calls);
                if (n == 1 && specResp is not null)
                    return specResp;
                if (n == 1)
                {
                    var ch = Channel.CreateUnbounded<string>();
                    ch.Writer.TryWrite("""{"type":"response.created","response":{"id":"r_spec"}}""");
                    return CreateChannelSseResponse(ch.Reader, ct);
                }
                return StaticSseResponse(
                    """{"type":"response.created","response":{"id":"r_fb"}}""",
                    Delta("say \"fallback\"\ndone\n"),
                    """{"type":"response.completed","response":{"id":"r_fb","status":"completed"}}""");
            });

            using var terra = new TerraResponsesClient(FakeConnection, handler);
            var telemetry = new RecordingTelemetry();
            var desktop = new ControllableDesktop { ExternalPid = 100, ExternalHwnd = 2001, DisplayHandle = 101 };
            using var session = CreateSpeculativeSession(terra, desktop, telemetry);

            session.OnVoiceSessionStarted();
            session.OnVoiceSpeechStarted("u1");
            var metrics = new SpeechUtteranceMetrics(0.05, 0.03, 300, 15);
            session.OnVoiceStablePartialTranscript("打开主页", metrics, "u1");
            session.OnVoiceSpeechStopped(metrics, "u1");
            await WaitUntilAsync(() => Volatile.Read(ref calls) == 1);
            await Task.Delay(35);

            mutateBeforeFinal(desktop, session);
            _ = await session.HandleVoiceFinalTranscriptAsync("打开主页", itemId: "u1");
            return telemetry.Events.FirstOrDefault(e => e.Type == "speculative.outcome")?.Fields["reason"]?.ToString();
        }

        string? pidReason = await RunMissScenarioAsync((d, _) => d.ExternalPid = 200);
        string? hwndReason = await RunMissScenarioAsync((d, _) => d.ExternalHwnd = 2002);
        string? dispReason = await RunMissScenarioAsync((d, _) => d.DisplayHandle = 202);
        string? memReason = await RunMissScenarioAsync((_, s) => s.OnMemoryStoreMutated(["Added preference"]));
        string? failReason = await RunMissScenarioAsync((_, _) => { }, new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("boom") });
        string? incompleteReason = await RunMissScenarioAsync((_, _) => { }, StaticSseResponse(
            """{"type":"response.created","response":{"id":"r_inc"}}""",
            Delta("click"),
            """{"type":"response.incomplete","response":{"id":"r_inc","status":"incomplete"}}"""));

        check(pidReason == "frontmost_changed" &&
              hwndReason == "window_changed" &&
              dispReason == "display_changed" &&
              memReason == "memory_changed" &&
              failReason == "speculative_failed" &&
              incompleteReason == "speculative_incomplete",
            $"TTFT-4: rejects speculation cleanly on PID/HWND/display/memory/HTTP-failure/speculative_incomplete ({pidReason},{hwndReason},{dispReason},{memReason},{failReason},{incompleteReason})");
    }

    // MARK: - 6. Simultaneous Text Mismatch + Window Switch Forces Fresh Capture

    private static async Task TestSimultaneousTextMismatchAndWindowSwitchForcesFreshFallbackCaptureAsync(Action<bool, string> check)
    {
        int httpCalls = 0;
        var handler = new StreamingStubHandler((_, ct) =>
        {
            int n = Interlocked.Increment(ref httpCalls);
            if (n == 1)
            {
                var ch = Channel.CreateUnbounded<string>();
                ch.Writer.TryWrite("""{"type":"response.created","response":{"id":"r_s"}}""");
                return CreateChannelSseResponse(ch.Reader, ct);
            }
            return StaticSseResponse(
                """{"type":"response.created","response":{"id":"r_f"}}""",
                Delta("say \"fresh\"\ndone\n"),
                """{"type":"response.completed","response":{"id":"r_f","status":"completed"}}""");
        });

        using var terra = new TerraResponsesClient(FakeConnection, handler);
        var telemetry = new RecordingTelemetry();
        var desktop = new ControllableDesktop { ExternalPid = 100, ExternalHwnd = 3001, DisplayHandle = 101 };
        using var session = CreateSpeculativeSession(terra, desktop, telemetry);

        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u1");
        // Pre-fetch onset frame on Window 3001
        await session.PreFetchVoiceFrameAsync();
        int capturesAfterOnset = desktop.CaptureCount;

        var metrics = new SpeechUtteranceMetrics(0.05, 0.03, 300, 15);
        session.OnVoiceStablePartialTranscript("打开窗口一", metrics, "u1");
        session.OnVoiceSpeechStopped(metrics, "u1");
        await WaitUntilAsync(() => Volatile.Read(ref httpCalls) == 1);

        // Simultaneously switch window AND alter transcript text!
        desktop.ExternalHwnd = 3002;
        var report = await session.HandleVoiceFinalTranscriptAsync("打开窗口二", itemId: "u1");

        var missEvent = telemetry.Events.FirstOrDefault(e => e.Type == "speculative.outcome");
        check(report is { Completed: true } &&
              missEvent is not null &&
              string.Equals(missEvent.Fields["reason"]?.ToString(), "window_changed", StringComparison.Ordinal) &&
              desktop.CaptureCount > capturesAfterOnset,
            "TTFT-4: checks context invariants BEFORE text match so simultaneous mismatch + window switch invalidates onset and captures fresh");
    }

    // MARK: - 7. Geometry Change & Display Transition Skip With Zero Live Mutation

    private static async Task TestGeometryChangeAndDisplayTransitionSkipWithZeroLiveMutationAsync(Action<bool, string> check)
    {
        int httpCalls = 0;
        var handler = new StreamingStubHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return StaticSseResponse(
                """{"type":"response.created","response":{"id":"r1"}}""",
                Delta("done\n"),
                """{"type":"response.completed","response":{"id":"r1","status":"completed"}}""");
        });

        using var terra = new TerraResponsesClient(FakeConnection, handler);
        terra.SyncPictureGeometry(1056, 594, 1.5, CursorSpeedPreset.Balanced);
        string instructionsBefore = terra.CurrentInstructions;

        var telemetry = new RecordingTelemetry();
        var desktop = new ControllableDesktop { FrameWidth = 1280, FrameHeight = 800 }; // different geometry!
        using var session = CreateSpeculativeSession(terra, desktop, telemetry);

        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u1");
        var metrics = new SpeechUtteranceMetrics(0.05, 0.03, 300, 15);
        session.OnVoiceStablePartialTranscript("几何变化测试", metrics, "u1");
        session.OnVoiceSpeechStopped(metrics, "u1");
        await Task.Delay(50);

        bool geomSkipped = telemetry.Events.Any(e => e.Type == "speculative.skipped" && e.Fields["reason"]?.ToString() == "geometry_changed") &&
                           Volatile.Read(ref httpCalls) == 0 &&
                           terra.CurrentInstructions == instructionsBefore &&
                           session.LatestCapturedFrame is null;

        desktop.IsInUnstableDisplayTransition = true;
        session.OnVoiceSpeechStarted("u2");
        session.OnVoiceStablePartialTranscript("显示切换中", metrics, "u2");
        session.OnVoiceSpeechStopped(metrics, "u2");
        bool transitionSkipped = telemetry.Events.Any(e => e.Type == "speculative.skipped" && e.Fields["reason"]?.ToString() == "display_transition");

        check(geomSkipped && transitionSkipped,
            "TTFT-4: geometry_changed & display_transition skip speculation read-only with zero live instruction/frame mutation");
    }

    private static async Task TestColdStartVoiceActionAsync(Action<bool, string> check)
    {
        var desktop = new ControllableDesktop();
        var telemetry = new RecordingTelemetry();
        int requests = 0;
        using var model = new TerraResponsesClient(FakeConnection, new StreamingStubHandler((_, _) =>
            Interlocked.Increment(ref requests) == 1
                ? StaticSseResponse(
                    """{"type":"response.created","response":{"id":"cold"}}""",
                    Delta("press a\ndone\n"),
                    """{"type":"response.completed","response":{"id":"cold","status":"completed"}}""")
                : DecisionReply("ok")));
        using var session = CreateSpeculativeSession(model, desktop, telemetry);
        session.ScreenAccessEnabled = session.DesktopControlEnabled = true;
        session.OnVoiceSessionStarted();
        var socket = new FullDuplexVoiceTests.FakeVoiceSocket((s, m) =>
        {
            if (m.GetProperty("type").GetString() == "session.update")
                s.EnqueueServer(FullDuplexVoiceTests.SessionUpdatedJson);
        }, autoCreated: false);
        using var voice = new PersistentVoiceClient(() => socket, connectOnStart: true, telemetry: telemetry);
        Task<AgentTurnReport?>? turn = null;
        voice.SpeechStarted += id => session.OnVoiceSpeechStarted(id);
        voice.SpeechStoppedWithContext += (id, partial, _, metrics, _) =>
        {
            session.OnVoiceSpeechStopped(metrics, id, partial);
            socket.EnqueueServer("""{"type":"input_audio_buffer.committed","item_id":"one"}""");
            socket.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"one","transcript":"press a"}""");
        };
        voice.CompletedTranscriptReceived += (item, text, metrics) =>
        {
            if (voice.ResolveUtteranceIdForCompletedItem(item, requireBound: true) is { } uid)
                turn = session.HandleVoiceFinalTranscriptAsync(text, metrics, uid);
        };
        async IAsyncEnumerable<byte[]> Audio()
        {
            yield return MakeSinePcm16(5200, 0.08);
            yield return MakeSinePcm16(700, 0);
            await Task.Yield();
            socket.EnqueueServer("""{"type":"session.created"}""");
        }
        await voice.RunAsync(Audio(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        var report = turn is null ? null : await turn.WaitAsync(TimeSpan.FromSeconds(5));
        check(socket.CommitCount == 1 && report is { Completed: true } && desktop.ExecutedTools.SequenceEqual(["press"]) &&
              telemetry.Events.Count(e => e.Type == "turn.start") == 1,
            "A complete command spoken before first Ready reaches one bound Final and one simulated desktop action");
    }

    // MARK: - 8. End-to-End 160ms Stable Partial Through PersistentVoiceClient

    private static async Task TestEndToEnd160msStablePartialThroughPersistentVoiceClientAsync(Action<bool, string> check)
    {
        double now = 100.0;
        var vadConfig = new HybridVadConfiguration
        {
            SilenceDurationMs = 400,
            MinSpeechMs = 80,
            MinUtterancePeakRms = 0.015,
            SpeechStartThreshold = 0.012
        };

        using var voice = new PersistentVoiceClient(
            vadConfig,
            AzureTurnDetectionMode.ClientEnergyVad,
            nowProvider: () => now,
            outboundSenderOverride: _ => { });

        int httpCalls = 0;
        var handler = new StreamingStubHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return StaticSseResponse(
                """{"type":"response.created","response":{"id":"r_e2e"}}""",
                Delta("say \"160ms命中\"\ndone\n"),
                """{"type":"response.completed","response":{"id":"r_e2e","status":"completed"}}""");
        });

        using var terra = new TerraResponsesClient(FakeConnection, handler);
        var telemetry = new RecordingTelemetry();
        using var session = CreateSpeculativeSession(terra, new ControllableDesktop(), telemetry);

        int stableEvents = 0;
        voice.SpeechStarted += id => session.OnVoiceSpeechStarted(id);
        voice.StablePartialReceived += (txt, itemId, metrics) =>
        {
            Interlocked.Increment(ref stableEvents);
            session.OnVoiceStablePartialTranscript(txt, metrics, itemId);
        };
        voice.SpeechStopped += (_, metrics, _) =>
        {
            string? stoppedId = voice.LastSpeechStoppedItemId;
            session.OnVoiceSpeechStopped(metrics, stoppedId, voice.GetLastSpeechStoppedPartialTranscript(stoppedId));
        };

        await voice.ConnectDirectAsync();
        voice.HandleServerEventJson("""{"type":"session.updated"}""");
        session.OnVoiceSessionStarted();

        byte[] voiced40ms = MakeSinePcm16(40, 0.06);
        byte[] silence40ms = new byte[voiced40ms.Length];

        // 3 voiced chunks = 120ms speech (>= 80ms minSpeechMs)
        for (int i = 0; i < 3; i++)
        {
            await voice.AppendAudioPcm16Async(voiced40ms);
            now += 0.040;
        }
        // Voice Live emits intermediate hypothesis
        voice.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"item_160","intermediate":"查一下天气"}""");

        // Feed 4 silence chunks (160ms trailing silence + 160ms unchanged hypothesis) -> fires StablePartialReceived (Shadow ONLY, ZERO speculative HTTP!)
        for (int i = 0; i < 4; i++)
        {
            now += 0.040;
            await voice.AppendAudioPcm16Async(silence40ms);
        }
        await Task.Delay(30);
        bool zeroBeforeSpeechStopped = Volatile.Read(ref stableEvents) == 1 && Volatile.Read(ref httpCalls) == 0;

        // Feed remaining silence to reach 400ms SilenceDurationMs -> SpeechStopped triggers single-shot speculation!
        for (int i = 0; i < 7; i++)
        {
            now += 0.040;
            await voice.AppendAudioPcm16Async(silence40ms);
        }

        await WaitUntilAsync(() => Volatile.Read(ref httpCalls) == 1);
        await Task.Delay(30);
        var report = await session.HandleVoiceFinalTranscriptAsync("查一下天气", itemId: voice.ResolveUtteranceIdForCompletedItem("item_160"));

        check(zeroBeforeSpeechStopped &&
              Volatile.Read(ref stableEvents) == 1 &&
              Volatile.Read(ref httpCalls) == 1 &&
              report is { Completed: true, FinalSay: "160ms命中" } &&
              telemetry.Events.Any(e => e.Type == "speculative.outcome" && e.Fields["hit"] is true),
            "TTFT-4: end-to-end 160ms stable partial stays Shadow-only, and SpeechStopped launches & hits single-shot speculative inference");
    }

    // MARK: - 9. Hygiene 1 + Round-1/2 item_id Cancellation & Locked activeUtteranceId

    private static async Task TestItemIdCancellationHygieneLockedActiveUtteranceIdAndLateEmptyProtectionAsync(Action<bool, string> check)
    {
        var executedPrompts = new List<string>();
        var mockModel = new CapturePromptModel(executedPrompts);
        var telemetry = new RecordingTelemetry();
        using var session = CreateSpeculativeSession(mockModel, new ControllableDesktop(), telemetry);

        session.OnVoiceSessionStarted();

        // Scenario A: Utterance A stops -> cancelled -> Utterance B starts & stops -> late partial from A arrives -> MUST NOT hijack B's activeUtteranceId or HUD!
        session.OnVoiceSpeechStarted("utt_A");
        session.OnVoicePartialTranscript("旧指令A", "utt_A");
        session.OnVoiceSpeechStopped(itemId: "utt_A");
        await session.InterruptAsync("cancel_A"); // records utt_A in cancelledUtteranceIds

        session.OnVoiceSpeechStarted("utt_B");
        session.OnVoicePartialTranscript("新指令B", "utt_B");
        session.OnVoiceSpeechStopped(itemId: "utt_B");

        // Late partial from stopped/cancelled A MUST NOT overwrite B!
        session.OnVoicePartialTranscript("幽灵A", "utt_A");
        bool bLocked = session.ActiveUtteranceIdForTesting == "utt_B" &&
                       session.TranscriptFeedback.Text == "新指令B";

        // Late empty completed from A MUST NOT wipe B's HUD!
        var lateAEmpty = await session.HandleVoiceFinalTranscriptAsync("", itemId: "utt_A");
        bool bHudSurvivedLateAEmpty = lateAEmpty is null &&
                                      session.TranscriptFeedback.IsVisible &&
                                      session.TranscriptFeedback.Text == "新指令B";

        // Late final from A is dropped, then B's final executes cleanly!
        var bReport = await session.HandleVoiceFinalTranscriptAsync("新指令B", itemId: "utt_B");

        // Scenario B: Interleaved utterance A active (unstopped) while B is stopped/cancelled; late empty from X != B protects B.
        session.OnVoiceSpeechStarted("utt_C");
        session.OnVoicePartialTranscript("指令C", "utt_C");
        session.OnVoiceSpeechStopped(itemId: "utt_C");
        var lateOtherEmpty = await session.HandleVoiceFinalTranscriptAsync("", itemId: "utt_OLD");
        bool cHudSurvived = lateOtherEmpty is null && session.TranscriptFeedback.Text == "指令C";

        check(bLocked && bHudSurvivedLateAEmpty &&
              bReport is { Completed: true } &&
              executedPrompts.Count == 1 &&
              executedPrompts[0].Contains("新指令B", StringComparison.Ordinal) &&
              cHudSurvived,
            "TTFT-4 Hygiene 1: item_id cancellation & locked activeUtteranceId prevent cross-utterance hijack and protect active HUD from late empty finals");
    }

    // MARK: - 10. Hygiene 2: Empty ASR Completed Clears Transcribing HUD Back to Listening

    private static async Task TestHygiene2EmptyAsrCompletedClearsTranscribingHudBackToListeningEndToEndAsync(Action<bool, string> check)
    {
        using var voice = new PersistentVoiceClient(
            HybridVadConfiguration.Default,
            AzureTurnDetectionMode.ServerVad,
            outboundSenderOverride: _ => { });

        var executedPrompts = new List<string>();
        var telemetry = new RecordingTelemetry();
        using var session = CreateSpeculativeSession(new CapturePromptModel(executedPrompts), new ControllableDesktop(), telemetry);

        (string ItemId, string Text)? observedCompleted = null;
        voice.CompletedTranscriptReceived += (itemId, transcript, metrics) =>
        {
            observedCompleted = (itemId, transcript);
            _ = session.HandleVoiceFinalTranscriptAsync(transcript, metrics, voice.ResolveUtteranceIdForCompletedItem(itemId));
        };

        await voice.ConnectDirectAsync();
        voice.HandleServerEventJson("""{"type":"session.updated"}""");
        session.OnVoiceSessionStarted();

        voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started"}""");
        session.OnVoiceSpeechStarted();
        voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped","item_id":"item_empty"}""");
        session.OnVoiceSpeechStopped(itemId: voice.LastSpeechStoppedItemId);
        bool wasTranscribing = session.TranscriptFeedback.Phase == TranscriptHudPhase.Transcribing &&
                               session.TranscriptFeedback.Text == "转写中…";

        // Server sends empty whitespace transcript -> explicit empty CompletedTranscriptReceived clears HUD back to Listening!
        voice.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_empty","transcript":"   "}""");
        await Task.Delay(25);

        check(wasTranscribing &&
              observedCompleted == ("item_empty", string.Empty) &&
              !session.TranscriptFeedback.IsVisible &&
              session.Snapshot.State == AgentSessionState.Listening &&
              executedPrompts.Count == 0 &&
              telemetry.Events.Any(e => e.Type == "transcription.empty_completed"),
            "TTFT-4 Hygiene 2: empty Voice Live completed emits explicit empty signal and restores Listening HUD without calling SubmitTurnAsync");
    }

    // MARK: - 11. Hygiene 3: response.incomplete Discards Half-Line Command & Redacts Telemetry Preview

    private static async Task TestHygiene3ResponseIncompleteDiscardsHalfLineAndRedactsPreviewAsync(Action<bool, string> check)
    {
        var handler = new StreamingStubHandler((_, _) => StaticSseResponse(
            """{"type":"response.created","response":{"id":"r_inc_live"}}""",
            Delta("move 100,100\nclick"), // truncated half-line command without newline!
            """{"type":"response.incomplete","response":{"id":"r_inc_live","status":"incomplete"}}"""));

        using var terra = new TerraResponsesClient(FakeConnection, handler);
        var desktop = new ControllableDesktop();
        var telemetry = new RecordingTelemetry();
        using var session = new AgentSession(
            terra,
            SkydiveWireProtocol.Default,
            desktop,
            new NullOverlay(),
            telemetry,
            new NullArchive(),
            new NullMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                MaxStepsPerTurn = 1,
                KeepTelemetryText = false // verify discarded_preview redaction!
            });

        _ = await session.SubmitTurnAsync("test incomplete", fromVoice: false);

        var discardEvent = telemetry.Events.FirstOrDefault(e => e.Type == "response.incomplete_trailing_discarded");
        check(desktop.ExecutedTools.Contains("move") &&
              !desktop.ExecutedTools.Contains("click") &&
              discardEvent is not null &&
              Convert.ToInt32(discardEvent.Fields["discarded_chars"]) == 5 &&
              string.Equals(discardEvent.Fields["discarded_preview"]?.ToString(), "<redacted:5>", StringComparison.Ordinal),
            "TTFT-4 Hygiene 3: response.incomplete discards truncated trailing half-line command without executing and redacts preview when KeepTelemetryText=false");
    }

    private static async Task TestDocumentRecoveryAsync(Action<bool, string> check)
    {
        foreach (var (name, head, tail, incomplete) in new[]
        {
            ("spilled Markdown", "text # Draft\n", "private body\nhotkey ctrl+s\npress enter\ndone\n", false),
            ("bare text", "text\n", "private body\npress enter\n", false),
            ("open block", "text <<END_TEXT\n", "private body\npress return", true),
            ("decorated tail", "- te", "xt private body", true),
            ("pending line", "text private body\n", "press ret", true),
            ("truncated reply after submit", "text private body\n", "press return\n", true)
        })
        {
            int calls = 0;
            var handler = new StreamingStubHandler((_, _) => ++calls == 1
                ? StaticSseResponse(
                    """{"type":"response.created","response":{"id":"r_text"}}""",
                    Delta(head), Delta(tail[..5]), Delta(tail[5..]),
                    incomplete
                        ? """{"type":"response.incomplete","response":{"id":"r_text","status":"incomplete"}}"""
                        : """{"type":"response.completed","response":{"id":"r_text","status":"completed"}}""")
                : StaticSseResponse(
                    """{"type":"response.created","response":{"id":"r_retry"}}""",
                    Delta("say \"Recovered\"\ndone\n"),
                    """{"type":"response.completed","response":{"id":"r_retry","status":"completed"}}"""));
            using var terra = new TerraResponsesClient(FakeConnection, handler);
            var desktop = new ControllableDesktop();
            var telemetry = new RecordingTelemetry();
            using var session = new AgentSession(terra, SkydiveWireProtocol.Default, desktop,
                new NullOverlay(), telemetry, new NullArchive(), new NullMemory(),
                new AgentSessionOptions { EnableInterCommandPacing = false, KeepTelemetryText = false });
            var narration = new List<ProseNarrationEvent>();
            session.NarrationUpdated += narration.Add;
            var result = await session.SubmitTurnAsync("Write the draft", fromVoice: false);
            check(result.Completed && result.FinalSay == "Recovered" && calls == 2 &&
                  desktop.ExecutedTools.Count == 0 && desktop.CaptureCount >= 2 &&
                  narration.All(e => string.IsNullOrEmpty(e.Text) || e.Text == "Recovered") &&
                  telemetry.Events.Count(e => e.Type == "wire.parse_error") == 1 &&
                  !telemetry.Events.Any(e => e.Fields.Values.Any(v => v is string s && s.Contains("private body"))),
                $"Text guard recovers on a fresh frame without typing, saving or narrating {name}");
        }
    }

    // MARK: - 12. Cancelled Promotion Isolation & Existential IAgentModelClient ResponseGeneration

    private static async Task TestCancelledPromotionDoesNotCancelTurnBAndExistentialResponseGenerationAsync(Action<bool, string> check)
    {
        var chA = Channel.CreateUnbounded<string>();
        var chB = Channel.CreateUnbounded<string>();
        int callNum = 0;
        var handler = new StreamingStubHandler((_, ct) =>
        {
            int n = Interlocked.Increment(ref callNum);
            return CreateChannelSseResponse(n == 1 ? chA.Reader : chB.Reader, ct);
        });

        using var concreteTerra = new TerraResponsesClient(FakeConnection, handler);
        IAgentModelClient erasedModel = concreteTerra; // Contract 5 existential dispatch!

        ulong? gen1 = erasedModel.ReserveResponseGeneration();
        ulong? gen2 = erasedModel.ReserveResponseGeneration();
        bool existentialMonotonic = gen1.HasValue && gen2.HasValue && gen2.Value > gen1.Value;

        // Start & promote Speculative Turn A
        Guid? idA = await erasedModel.StartSpeculativeResponseAsync(new ModelTurnRequest("inst", "Turn A", []));
        await WaitUntilAsync(() => Volatile.Read(ref callNum) == 1);
        chA.Writer.TryWrite("""{"type":"response.created","response":{"id":"rA"}}""");
        chA.Writer.TryWrite(Delta("A1"));
        await Task.Delay(25);
        var promA = await erasedModel.PromoteSpeculativeResponseAsync(idA!.Value);

        // Start formal Turn B (supersedes Turn A!)
        ulong? genB = erasedModel.ReserveResponseGeneration();
        var deltasB = new List<string>();
        var turnBTask = erasedModel.StreamTurnAsync(
            new ModelTurnRequest("inst", "Turn B", []),
            d => deltasB.Add(d),
            genB,
            CancellationToken.None);
        await WaitUntilAsync(() => Volatile.Read(ref callNum) == 2);

        // Late CancelPromotedSpeculativeResponseAsync(idA) MUST NOT cancel Turn B!
        await erasedModel.CancelPromotedSpeculativeResponseAsync(idA.Value);
        chB.Writer.TryWrite("""{"type":"response.created","response":{"id":"rB"}}""");
        chB.Writer.TryWrite(Delta("B_ok"));
        chB.Writer.TryWrite("""{"type":"response.completed","response":{"id":"rB","status":"completed"}}""");
        chB.Writer.Complete();
        var outcomeB = await turnBTask.WaitAsync(TimeSpan.FromSeconds(3));

        check(existentialMonotonic &&
              promA.Promoted &&
              promA.Snapshot?.ResponseGeneration is not null &&
              outcomeB.CompletedCleanly &&
              outcomeB.FullText == "B_ok" &&
              outcomeB.ResponseGeneration == genB,
            "TTFT-4: CancelPromotedSpeculativeResponseAsync(idA) never cancels Turn B, and existential IAgentModelClient preserves non-null monotonic ResponseGeneration");
    }

    // MARK: - 13. Compaction Rollback After Speculative Promotion & Normal Premature EOF Error

    private static async Task TestPromoteAfterItemCompactionRollsBackOnCancelAndNormalPrematureEofThrowsAsync(Action<bool, string> check)
    {
        // 13a. Fill conversation window to just below ItemHighWatermark (6 items with highWatermark=6, target=2),
        // promote a speculative turn triggering compaction, then cancel -> rolls back cleanly to exact pre-promote count!
        var chSpec = Channel.CreateUnbounded<string>();
        var handler = new StreamingStubHandler((_, ct) => CreateChannelSseResponse(chSpec.Reader, ct));
        using var terra = new TerraResponsesClient(
            FakeConnection,
            handler,
            new TerraClientOptions(ItemHighWatermark: 6, ItemTargetAfterPrune: 2));

        // Seed 5 committed items (2.5 exchanges) so appending 1 speculative user turn hits watermark 6 and compacts!
        for (int i = 0; i < 2; i++)
        {
            terra.Window.AppendUserTurn($"u{i}");
            terra.Window.CommitAssistantTurn($"a{i}", $"r{i}");
        }
        terra.Window.AppendUserTurn("u2");
        terra.Window.CommitAssistantTurn("a2", "r2"); // ItemCount = 6

        int countBeforePromote = terra.Window.ItemCount;
        Guid? specId = await terra.StartSpeculativeResponseAsync(new ModelTurnRequest("inst", "Spec Compact", []));
        await Task.Delay(25);
        var prom = await terra.PromoteSpeculativeResponseAsync(specId!.Value);
        await terra.CancelPromotedSpeculativeResponseAsync(specId.Value);
        bool rolledBackAfterCompaction = prom.Promoted && terra.Window.ItemCount == countBeforePromote;

        // 13b. Normal premature EOF (no response.completed / response.incomplete) surfaces AssistantException!
        var eofHandler = new StreamingStubHandler((_, _) => StaticSseResponse(
            """{"type":"response.created","response":{"id":"r_eof"}}""",
            Delta("halfway")));
        using var eofTerra = new TerraResponsesClient(FakeConnection, eofHandler);
        bool threwOnPrematureEof = false;
        try
        {
            await eofTerra.StreamTurnAsync(new ModelTurnRequest("inst", "eof", []), _ => { }, CancellationToken.None);
        }
        catch (AssistantException)
        {
            threwOnPrematureEof = true;
        }

        check(rolledBackAfterCompaction && threwOnPrematureEof,
            "TTFT-4: promoted speculative turn triggering item watermark compaction rolls back cleanly on cancel, and normal premature EOF throws");
    }

    private const string PositiveDecision = """{"answers":{"can_start_now":{"type":"noul","noul":0.9},"is_cancel_or_correction":{"type":"noul","noul":0.1}}}""";
    private static readonly SpeechUtteranceMetrics Near = new(.06, .03, 300, 10);

    private sealed class DecisionHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request);
    }

    private static Dictionary<string, string> DecisionConfig() => new()
    {
        ["AZURE_OPENAI_ENDPOINT"] = "https://unit.openai.azure.com/openai/v1/responses",
        ["SKYDIVE_DECISION_DEPLOYMENT"] = "ms-decision-1-1"
    };

    private static async Task TestCloudDecisionShadowAsync(Action<bool, string> check)
    {
        double now = 0;
        var telemetry = new RecordingTelemetry();
        var config = DecisionConfig();
        var bodies = new List<string>();
        bool correctPeer = false;
        var handler = new DecisionHandler(async request =>
        {
            correctPeer = request.Method == HttpMethod.Post &&
                request.RequestUri?.AbsoluteUri == "https://unit.services.ai.azure.com/providers/microsoft/v1/systemone" &&
                request.Headers.Authorization?.Scheme == "Bearer" && !request.Headers.Contains("api-key");
            bodies.Add(await request.Content!.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(PositiveDecision) };
        });
        CloudDecisionSidecar? Create() => CloudDecisionSidecar.Create(FakeConnection, telemetry, () => "Editor",
            key => config.GetValueOrDefault(key), handler, () => now);

        config.Remove("SKYDIVE_DECISION_DEPLOYMENT");
        config["SKYDIVE_CLOUD_DECISION_MODE"] = "active";
        bool noDeployment = Create() is null;
        config = DecisionConfig();
        config["SKYDIVE_CLOUD_DECISION_MODE"] = "off";
        bool off = Create() is null;
        config["SKYDIVE_CLOUD_DECISION_MODE"] = "automatic";
        bool unsupported = Create() is null;
        config.Remove("SKYDIVE_CLOUD_DECISION_MODE");
        bool rejected = new[] { "http://unit.services.ai.azure.com", "https://unit.services.ai.azure.com.other.test",
            "https://id@unit.services.ai.azure.com", "https://unit.services.ai.azure.com:8443",
            "https://unit.services.ai.azure.com/other", "https://external.test" }.All(endpoint =>
            {
                config["SKYDIVE_DECISION_ENDPOINT"] = endpoint;
                return Create() is null;
            });
        config.Remove("SKYDIVE_DECISION_ENDPOINT");
        config["SKYDIVE_DECISION_MIN_ELAPSED_MS"] = "0";
        check(noDeployment && off && unsupported && rejected && bodies.Count == 0,
            "Decision requires explicit deployment, a recognized mode and a trusted HTTPS Foundry origin");
        check(!CloudDecisionSidecar.HasMeaningfulChange("open saf", "open safa") &&
              CloudDecisionSidecar.HasMeaningfulChange("Search Alice", "Search Bob") &&
              !CloudDecisionSidecar.HasMeaningfulChange("看看", "看看天") &&
              CloudDecisionSidecar.HasMeaningfulChange("看看", "看看天气") &&
              !CloudDecisionSidecar.HasMeaningfulChange("看看天气", "看看天气。"),
            "Decision filters punctuation, unfinished Latin suffixes and single-character CJK churn");

        var prompts = new List<string>();
        var desktop = new ControllableDesktop();
        var observer = Create()!;
        using var session = CreateSpeculativeSession(new CapturePromptModel(prompts), desktop, telemetry, decision: observer);
        session.ScreenAccessEnabled = session.DesktopControlEnabled = true;
        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("first");
        now = 1199;
        session.OnVoicePartialTranscript("Find", "first", Near, identityVerified: true);
        await observer.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        session.OnVoiceSpeechStopped(Near, "first", "Find");
        now = 1300;
        session.OnVoiceSpeechStarted("second");
        now = 1600;
        session.OnVoicePartialTranscript("private document", "second", Near, identityVerified: true);
        await observer.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        bool waited = bodies.Count == 0;
        await session.HandleVoiceFinalTranscriptAsync("Find", Near, "first");
        await observer.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        var ticks = telemetry.Events.Where(e => e.Type == "voice.cloud_decision_tick").ToArray();
        using var json = JsonDocument.Parse(bodies.Single());
        var state = json.RootElement.GetProperty("state");
        var questions = json.RootElement.GetProperty("questions");
        string log = JsonSerializer.Serialize(ticks);
        check(waited && correctPeer && json.RootElement.GetProperty("model").GetString() == "ms-decision-1-1" &&
              state.GetProperty("user_partial_transcript").GetString() == "Find private document" &&
              state.GetProperty("frontmost_app").GetString() == "Editor" && state.GetProperty("active_turn_status").GetString() == "idle" &&
              questions.GetProperty("can_start_now").GetProperty("type").GetString() == "noul" &&
              questions.GetProperty("is_cancel_or_correction").GetProperty("type").GetString() == "noul" &&
              ticks.Length == 1 && ticks[0].Fields["would_dispatch"] is true &&
              !log.Contains("private document") && !log.Contains("Editor") && !log.Contains("test-bearer-token") &&
              prompts.Count == 0 && desktop.CaptureCount == 0 && desktop.ExecutedTools.Count == 0 && !session.HasActiveTurn,
            "The first eligible cross-UID shadow joins only admitted Finals; a positive score logs no private text and starts no plan");
        session.OnVoiceSpeechStopped(Near, "second", "private document");
        await session.HandleVoiceFinalTranscriptAsync("public document", Near, "second");
        check(prompts.Count == 1 && prompts[0].Contains("public document") && !prompts[0].Contains("private document"),
            "Only the real Final enters the model after a positive observation");
    }

    private static async Task TestDecisionSingleFlightAsync(Action<bool, string> check)
    {
        var telemetry = new RecordingTelemetry();
        var config = DecisionConfig();
        config["SKYDIVE_DECISION_TIMEOUT_MS"] = "50";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = new ConcurrentQueue<string>();
        double now = 0;
        var handler = new DecisionHandler(async request =>
        {
            posts.Enqueue(await request.Content!.ReadAsStringAsync());
            if (posts.Count == 1)
                await release.Task;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(PositiveDecision) };
        });
        using var observer = CloudDecisionSidecar.Create(FakeConnection, telemetry, () => "Editor",
            key => config.GetValueOrDefault(key), handler, () => Volatile.Read(ref now))!;
        observer.Start("a", false);
        Volatile.Write(ref now, 1200);
        observer.Partial("a", "Search one");
        await WaitUntilAsync(() => telemetry.Events.Any(e => e.Fields.GetValueOrDefault("abstain_reason") as string == "timeout"));
        observer.Reset();
        observer.Start("b", false);
        Volatile.Write(ref now, 2600);
        observer.Partial("b", "Search two");
        observer.Partial("b", "Search three");
        bool held = posts.Count == 1 && !observer.WhenIdle.IsCompleted;
        release.TrySetResult();
        await observer.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3));
        check(held && posts.Count == 2 && posts.Last().Contains("Search three") &&
              telemetry.Events.Count(e => e.Fields.GetValueOrDefault("would_dispatch") is true) == 1,
            "A logical timeout and reset keep the physical POST single-flight and drain only the latest eligible revision");

        var bad = new[] { "true", "null", "1.1", "-0.01", "\"0.98\"" };
        check(bad.All(value => !CloudDecisionSidecar.TryReadScores(
                Encoding.UTF8.GetBytes(PositiveDecision.Replace("0.9", value)), out _, out _)) &&
              !CloudDecisionSidecar.TryReadScores(Encoding.UTF8.GetBytes(PositiveDecision.Replace("\"noul\",\"noul\":", "1,\"noul\":")), out _, out _),
            "A malformed or non-numeric decision cannot be interpreted as a score");
    }

    private static async Task TestDecisionCadenceAsync(Action<bool, string> check)
    {
        var config = DecisionConfig();
        config["SKYDIVE_DECISION_CADENCE_MS"] = "50";
        var telemetry = new RecordingTelemetry();
        var auth = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var authStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new AzureConnection(ct =>
        {
            authStarted.TrySetResult();
            return new ValueTask<string>(auth.Task.WaitAsync(ct));
        });
        var firstSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = new ConcurrentQueue<double>();
        double now = 0;
        var handler = new DecisionHandler(async _ =>
        {
            starts.Enqueue(Volatile.Read(ref now));
            if (starts.Count == 1)
            {
                firstSent.TrySetResult();
                await firstReply.Task;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(PositiveDecision) };
        });
        using var observer = CloudDecisionSidecar.Create(connection, telemetry, () => "Editor",
            key => config.GetValueOrDefault(key), handler, () => Volatile.Read(ref now))!;
        observer.Start("a", false);
        Volatile.Write(ref now, 1200);
        observer.Partial("a", "Search Alice");
        await authStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Volatile.Write(ref now, 2000);
        auth.SetResult("test-only");
        await firstSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Volatile.Write(ref now, 2399);
        observer.Partial("a", "Search Bob");
        firstReply.SetResult();
        await Task.Delay(35);
        bool obsoleteIgnored = starts.Count == 1 && telemetry.Events.IsEmpty;
        Volatile.Write(ref now, 2400);
        await observer.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        check(obsoleteIgnored && starts.SequenceEqual([2000d, 2400d]) && telemetry.Events.Count == 1 &&
              telemetry.Events.Single().Fields["would_dispatch"] is true,
            "A revised partial discards the old positive result and retries at 400 ms measured from real POST, not from auth start");
    }

    private static async Task TestDecisionInvalidationAsync(Action<bool, string> check)
    {
        var config = DecisionConfig();
        double now = 0;
        var telemetry = new RecordingTelemetry();
        var authenticating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new AzureConnection(ct =>
        {
            authenticating.TrySetResult();
            return new ValueTask<string>(token.Task.WaitAsync(ct));
        });
        int posts = 0;
        var handler = new DecisionHandler(_ =>
        {
            Interlocked.Increment(ref posts);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TemporaryRedirect));
        });
        string? app = "Test";
        var pttObserver = CloudDecisionSidecar.Create(connection, telemetry, () => app,
            key => config.GetValueOrDefault(key), handler, () => Volatile.Read(ref now))!;
        using (var ptt = CreateSpeculativeSession(new CapturePromptModel([]), new ControllableDesktop(),
                   telemetry, decision: pttObserver, pushToTalk: true))
        {
            ptt.ScreenAccessEnabled = ptt.DesktopControlEnabled = true;
            ptt.OnVoiceSessionStarted();
            ptt.OnVoiceSpeechStarted("unheld");
            Volatile.Write(ref now, 1500);
            ptt.OnVoiceStablePartialTranscript("Open editor", Near, "unheld", identityVerified: true);
            await pttObserver.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            ptt.OnVoiceSpeechStopped(Near, "unheld", "Open editor");
            check(!authenticating.Task.IsCompleted && posts == 0 && !ptt.IsSpeechStoppedWatchdogArmedForTesting,
                "An unheld PTT partial cannot trigger Decision authentication, a POST or an awaiting-Final watchdog");
        }
        Volatile.Write(ref now, 0);
        var observer = CloudDecisionSidecar.Create(connection, telemetry, () => app,
            key => config.GetValueOrDefault(key), handler, () => Volatile.Read(ref now))!;
        using var session = CreateSpeculativeSession(new CapturePromptModel([]), new ControllableDesktop(), telemetry, decision: observer);
        session.ScreenAccessEnabled = session.DesktopControlEnabled = true;
        session.OnVoiceSessionStarted();
        void Start(string uid)
        {
            session.OnVoiceSpeechStarted(uid);
            Volatile.Write(ref now, now + 1200);
        }
        Start("live");
        session.OnVoicePartialTranscript("Open editor", "live", Near, identityVerified: true);
        await authenticating.Task.WaitAsync(TimeSpan.FromSeconds(2));
        session.OnVoiceMutedChanged(true);
        token.SetResult("test-only");
        await observer.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        session.OnVoiceMutedChanged(false);
        Start("empty");
        session.OnVoicePartialTranscript("Read", "empty", Near);
        session.OnVoicePartialTranscript("Read", "empty", Near, identityVerified: true);
        await observer.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        session.OnVoiceUtteranceRejected();
        Start("guarded");
        session.OnVoicePartialTranscript("Read", "unknown", Near, identityVerified: true);
        session.OnVoicePartialTranscript("Read", "guarded", Near with { PeakRms = .001 }, identityVerified: true);
        session.OnVoicePartialTranscript("stop", "guarded", Near, identityVerified: true);
        session.OnVoicePartialTranscript("Read", "guarded", Near, identityVerified: true);
        await observer.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        bool rejected = posts == 0;
        session.OnVoiceUtteranceRejected();
        Start("locked");
        app = null;
        session.OnVoicePartialTranscript("Read", "locked", Near, identityVerified: true);
        await observer.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        app = "Test";
        session.OnVoicePartialTranscript("Read again", "locked", Near, identityVerified: true);
        await observer.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        check(rejected && posts == 0, "Mute during auth, fallback IDs, weak speech, stop and a locked desktop prevent POST even after recovery");
        session.OnVoiceUtteranceRejected();
        foreach (bool screen in new[] { true, false })
        {
            string uid = screen ? "revoke-screen" : "revoke-control";
            var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockedConnection = new AzureConnection(ct =>
            {
                waiting.TrySetResult();
                return new ValueTask<string>(held.Task.WaitAsync(ct));
            });
            var observing = CloudDecisionSidecar.Create(blockedConnection, telemetry, () => app,
                key => config.GetValueOrDefault(key), handler, () => Volatile.Read(ref now))!;
            using var gated = CreateSpeculativeSession(new CapturePromptModel([]), new ControllableDesktop(), telemetry, decision: observing);
            gated.ScreenAccessEnabled = gated.DesktopControlEnabled = true;
            gated.OnVoiceSessionStarted();
            gated.OnVoiceSpeechStarted(uid);
            Volatile.Write(ref now, now + 1200);
            gated.OnVoicePartialTranscript("Read", uid, Near, identityVerified: true);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (screen) gated.ScreenAccessEnabled = false;
            else gated.DesktopControlEnabled = false;
            gated.ScreenAccessEnabled = gated.DesktopControlEnabled = true;
            held.SetResult("test-only");
            gated.OnVoicePartialTranscript("Read again", uid, Near, identityVerified: true);
            await observing.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            check(posts == 0, $"A permission cycle during auth requires a fresh speech onset ({uid})");
        }
        using var voice = new PersistentVoiceClient(new HybridVadConfiguration { MinOnsetFrames = 1 },
            AzureTurnDetectionMode.ClientEnergyVad, outboundSenderOverride: _ => { });
        voice.SpeechStarted += Start;
        voice.IntermediateHypothesisWithMetricsReceived += (text, itemId, metrics) =>
        {
            bool bound = voice.TryResolveBoundUtteranceId(itemId, out var uid);
            session.OnVoicePartialTranscript(text, uid, metrics, identityVerified: bound);
        };
        await voice.ConnectDirectAsync();
        voice.HandleServerEventJson("""{"type":"session.updated"}""");
        for (int i = 0; i < 6; ++i)
            await voice.AppendAudioPcm16Async(MakeSinePcm16(40, 0.09));
        voice.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"fresh-item","intermediate":"Read again"}""");
        await observer.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        check(posts == 1 && telemetry.Events.Any(e => e.Fields.GetValueOrDefault("abstain_reason") as string == "redirect_rejected"),
            "A fresh onset restores shadow observation, not authority to follow a redirect");
    }

    private static CloudDecisionSidecar ActiveDecision(RecordingTelemetry telemetry, Func<double> clock,
        Func<HttpRequestMessage, Task<HttpResponseMessage>>? score = null)
    {
        var config = DecisionConfig();
        config["SKYDIVE_CLOUD_DECISION_MODE"] = "active";
        return CloudDecisionSidecar.Create(FakeConnection, telemetry, () => "TestApp",
            key => config.GetValueOrDefault(key), new DecisionHandler(score ?? (_ =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(PositiveDecision) }))), clock)!;
    }

    private static HttpResponseMessage DecisionReply(string result) => StaticSseResponse(
        """{"type":"response.created","response":{"id":"r_plan"}}""",
        Delta($"say \"{result}\"\ndone\n"),
        """{"type":"response.completed","response":{"id":"r_plan","status":"completed"}}""");

    private static async Task TestActiveDecisionPlanAsync(Action<bool, string> check)
    {
        foreach (bool split in new[] { false, true })
        {
            double now = 0;
            var telemetry = new RecordingTelemetry();
            var desktop = new ControllableDesktop();
            var decision = ActiveDecision(telemetry, () => Volatile.Read(ref now));
            var requests = new ConcurrentQueue<string>();
            using var terra = new TerraResponsesClient(FakeConnection, new DecisionHandler(async request =>
            {
                requests.Enqueue(await request.Content!.ReadAsStringAsync());
                return DecisionReply("planned");
            }));
            terra.SyncPictureGeometry(1056, 594, 1.5, CursorSpeedPreset.Balanced);
            using var session = CreateSpeculativeSession(terra, desktop, telemetry, decision: decision);
            session.DesktopControlEnabled = session.ScreenAccessEnabled = true;
            session.OnVoiceSessionStarted();
            if (split)
            {
                session.OnVoiceSpeechStarted("a");
                now = 900;
                session.OnVoiceSpeechStopped(Near, "a", "");
                now = 991;
            }
            session.OnVoiceSpeechStarted("b");
            string text = split ? "private note" : "Find private note";
            now = 1199;
            session.OnVoicePartialTranscript(text, "b", Near, identityVerified: true);
            await decision.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            bool quiet = requests.IsEmpty && desktop.CaptureCount == 0;
            now = 1200;
            session.OnVoicePartialTranscript(text, "b", Near, identityVerified: true);
            if (split)
            {
                await decision.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
                quiet &= requests.IsEmpty && desktop.CaptureCount == 0;
                await session.HandleVoiceFinalTranscriptAsync("Find", Near, "a");
            }
            await decision.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(() => !requests.IsEmpty);
            bool preplanned = quiet && requests.Count == 1 && terra.Window.ItemCount == 0 &&
                              session.HasPendingSpeculativeTurnForTesting && !session.HasActiveTurn &&
                              !session.IsSpeechStoppedWatchdogArmedForTesting && desktop.ExecutedTools.Count == 0;
            string body = requests.FirstOrDefault() ?? "{}";
            using var parsed = JsonDocument.Parse(body);
            bool header = parsed.RootElement.TryGetProperty("input", out var input) &&
                input.GetRawText().Contains("[Live partial:") && input.GetRawText().Contains("private note") &&
                (!split || input.GetRawText().Contains("[Earlier unexecuted voice]: Find")) &&
                !parsed.RootElement.GetProperty("instructions").GetString()!.Contains("[Live partial:");
            now = 2200;
            session.OnVoicePartialTranscript(text, "b", Near, identityVerified: true);
            session.OnVoiceSpeechStopped(Near, "b", text);
            var report = await session.HandleVoiceFinalTranscriptAsync(text + ".", Near, "b").WaitAsync(TimeSpan.FromSeconds(5));
            var ticks = telemetry.Events.Where(e => e.Type is "voice.cloud_decision_tick" or "voice.early_turn_planning").ToArray();
            check(preplanned && header && report is { Completed: true, FinalSay: "planned" } && requests.Count == 1 &&
                  terra.Window.ItemCount == 2 && ticks.Length == 2 && !JsonSerializer.Serialize(ticks).Contains("private note") &&
                  telemetry.Events.Any(e => e.Type == "speculative.outcome" && e.Fields["hit"] is true &&
                      e.Fields["trigger_source"] is "cloud_decision"),
                $"Active Decision plans once before speech stop, uses only a dynamic header and adopts after exact Final (split={split}, early={preplanned}, header={header}, calls={requests.Count})");
        }
    }

    private static async Task TestActiveDecisionFinalAsync(Action<bool, string> check)
    {
        foreach (string scenario in new[] { "additive", "correction", "stop", "control", "window", "takeover", "repaired", "handoff", "unchanged" })
        {
            double now = 0;
            var telemetry = new RecordingTelemetry();
            var desktop = new ControllableDesktop();
            var decision = ActiveDecision(telemetry, () => Volatile.Read(ref now));
            var requests = new ConcurrentQueue<string>();
            using var terra = new TerraResponsesClient(FakeConnection, new DecisionHandler(async request =>
            {
                requests.Enqueue(await request.Content!.ReadAsStringAsync());
                if (scenario is "handoff" or "unchanged" && requests.Count == 1)
                    return StaticSseResponse(
                        """{"type":"response.created","response":{"id":"r_key"}}""",
                        Delta("press a\ndone\n"),
                        """{"type":"response.completed","response":{"id":"r_key","status":"completed"}}""");
                return DecisionReply(requests.Count == 1 ? "early" : "formal");
            }));
            terra.SyncPictureGeometry(1056, 594, 1.5, CursorSpeedPreset.Balanced);
            using var session = CreateSpeculativeSession(terra, desktop, telemetry, decision: decision);
            session.DesktopControlEnabled = session.ScreenAccessEnabled = true;
            session.OnVoiceSessionStarted();
            session.OnVoiceSpeechStarted("live");
            now = 1300;
            const string partial = "Find Alice";
            session.OnVoicePartialTranscript(partial, "live", Near, identityVerified: true);
            await decision.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(() => requests.Count == 1);
            bool planned = requests.Count == 1 && terra.Window.ItemCount == 0 && desktop.ExecutedTools.Count == 0;
            string final = scenario switch
            {
                "additive" => partial + " in contacts",
                "correction" => "Find Bob",
                "stop" => "stop",
                _ => partial
            };
            if (scenario is "correction" or "stop")
                session.OnVoicePartialTranscript(final, "live", Near, identityVerified: true);
            if (scenario == "control")
            {
                session.DesktopControlEnabled = false;
                session.DesktopControlEnabled = true;
            }
            if (scenario == "window") desktop.ExternalHwnd++;
            if (scenario == "takeover") desktop.InputTick++;
            if (scenario == "handoff") desktop.TakeoverOnObserve = true;
            bool revoked = scenario is not ("control" or "correction" or "stop") || !session.HasPendingSpeculativeTurnForTesting;
            session.OnVoiceSpeechStopped(Near, "live", scenario == "additive" ? partial : final);
            var result = await session.HandleVoiceFinalTranscriptAsync(final,
                Near with { TranscriptRepaired = scenario == "repaired" }, "live").WaitAsync(TimeSpan.FromSeconds(5));
            bool handoff = scenario switch
            {
                "stop" => result is null && requests.Count == 1 && terra.Window.ItemCount == 0,
                "handoff" => result is { Interrupted: true, ToolCallsExecuted: 0 } && requests.Count == 1,
                "unchanged" => result is { Completed: true } && desktop.ExecutedTools.SequenceEqual(["press"]),
                _ => result is { Completed: true, FinalSay: "formal" } && requests.Count == 2 &&
                     requests.Last().Contains(final) && !requests.Last().Contains("[Live partial:")
            };
            check(planned && revoked && handoff && (scenario == "unchanged" || desktop.ExecutedTools.Count == 0),
                $"Active Decision never replays a changed or stale plan ({scenario}, calls={requests.Count}, tools={string.Join(',', desktop.ExecutedTools)})");
        }
    }

    private static async Task TestActiveDecisionRevocationAsync(Action<bool, string> check)
    {
        foreach (string scenario in new[] { "stale", "veto", "muted", "unverified", "ptt", "auth" })
        {
            double now = 0;
            var telemetry = new RecordingTelemetry();
            var scoring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var decision = ActiveDecision(telemetry, () => Volatile.Read(ref now), async _ =>
            {
                scoring.TrySetResult();
                await reply.Task;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(scenario == "veto" ? PositiveDecision.Replace("0.1", "0.16") : PositiveDecision)
                };
            });
            var authenticating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var auth = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var connection = new AzureConnection(ct =>
            {
                authenticating.TrySetResult();
                return new ValueTask<string>(auth.Task.WaitAsync(ct));
            });
            int posts = 0;
            using var terra = new TerraResponsesClient(connection, new StreamingStubHandler((_, _) =>
            {
                Interlocked.Increment(ref posts);
                return DecisionReply("unexpected");
            }), telemetry: telemetry);
            var desktop = new ControllableDesktop();
            using var session = CreateSpeculativeSession(terra, desktop, telemetry, decision: decision, pushToTalk: scenario == "ptt");
            session.ScreenAccessEnabled = session.DesktopControlEnabled = true;
            session.OnVoiceSessionStarted();
            session.OnVoiceSpeechStarted("a");
            now = 1200;
            session.OnVoicePartialTranscript("Find Alice", "a", Near, identityVerified: scenario != "unverified");
            if (scenario is not ("unverified" or "ptt")) await scoring.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (scenario == "stale") session.OnVoiceSpeechStarted("b");
            if (scenario == "muted") session.OnVoiceMutedChanged(true);
            reply.SetResult();
            await decision.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            if (scenario == "auth")
            {
                await authenticating.Task.WaitAsync(TimeSpan.FromSeconds(2));
                desktop.InputTick++;
            }
            auth.SetResult("fake");
            bool checkedAtPost = true;
            if (scenario == "auth")
            {
                bool RevocationObserved() => telemetry.Events.Any(e => e.Type == "speculative.skipped" &&
                    e.Fields["reason"] is "decision_revoked" && e.Fields["trigger_source"] is "cloud_decision");
                await WaitUntilAsync(() => RevocationObserved() || Volatile.Read(ref posts) != 0);
                checkedAtPost = RevocationObserved();
                session.OnVoiceSpeechStopped(Near, "a", "Find Alice");
                await session.HandleVoiceFinalTranscriptAsync("stop", Near, "a");
            }
            check(checkedAtPost && Volatile.Read(ref posts) == 0 && !session.HasPendingSpeculativeTurnForTesting &&
                  (scenario == "auth" || desktop.CaptureCount == 0) &&
                  (scenario is not ("unverified" or "ptt") || !scoring.Task.IsCompleted),
                $"Active Decision rejects ineligible speech or a revoked verdict without sending the planner request ({scenario})");
        }
    }

    private static async Task TestDecisionStopRetiresDeferredAsync(Action<bool, string> check)
    {
        var telemetry = new RecordingTelemetry();
        var decision = ActiveDecision(telemetry, () => 0);
        var prompts = new List<string>();
        using var session = CreateSpeculativeSession(new CapturePromptModel(prompts), new ControllableDesktop(),
            telemetry, decision: decision, pushToTalk: true);
        session.ScreenAccessEnabled = session.DesktopControlEnabled = true;
        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("a", pushToTalkHeld: true);
        session.OnVoiceSpeechStopped(Near, "a", "");
        session.OnVoiceSpeechStarted("b", pushToTalkHeld: true);
        session.OnVoiceSpeechStopped(Near, "b", "");
        bool stopped = false;
        bool DeliverStopAfterClaim()
        {
            // A has been retired in the UID ledger but not yet stored for replay.
            if (!stopped && !session.IsVoiceCommandAdmitted("a"))
            {
                stopped = true;
                session.HandleVoiceFinalTranscriptAsync("stop", Near, "b").GetAwaiter().GetResult();
            }
            return true;
        }
        await session.HandleVoiceFinalTranscriptAsync("Old command", Near, "a", entryStillValid: DeliverStopAfterClaim);
        session.OnVoiceSpeechStarted("c", pushToTalkHeld: true);
        session.OnVoiceSpeechStopped(Near, "c", "");
        await session.HandleVoiceFinalTranscriptAsync("New command", Near, "c");
        check(stopped && prompts.Count == 1 && prompts[0].Contains("New command") && !prompts[0].Contains("Old command"),
            "A stop Final between an earlier fragment's claim and buffering cannot resurrect it in the next request");
    }

    private static async Task TestPreemptedDecisionStopAsync(Action<bool, string> check)
    {
        foreach (string scenario in new[] { "late", "claimed", "newer", "waiting" })
        {
            var prompts = new List<string>();
            var telemetry = new RecordingTelemetry();
            using var session = CreateSpeculativeSession(new CapturePromptModel(prompts), new ControllableDesktop(),
                telemetry, decision: ActiveDecision(telemetry, () => 0), pushToTalk: scenario == "claimed");
            session.ScreenAccessEnabled = session.DesktopControlEnabled = true;
            session.OnVoiceSessionStarted();
            void Speak(string id)
            {
                session.OnVoiceSpeechStarted(id, pushToTalkHeld: true);
                session.OnVoiceSpeechStopped(Near, id, "");
            }
            Speak("a");
            Speak("b");
            Speak("c");
            if (scenario == "waiting")
            {
                await session.HandleVoiceFinalTranscriptAsync("Old command", Near, "a");
                await session.HandleVoiceFinalTranscriptAsync("", Near, "c");
                await session.HandleVoiceFinalTranscriptAsync("stop", Near, "b");
                check(prompts.Count == 0 && !session.HasDeferredPreemptedVoiceFragmentsForTesting,
                    "An empty successor cannot replay a partial chain before the intervening stop Final arrives");
                continue;
            }
            if (scenario == "newer")
            {
                Speak("d");
                await session.HandleVoiceFinalTranscriptAsync("Keep this", Near, "c");
            }
            bool stopped = false;
            bool DeliverStop()
            {
                if (!stopped && (scenario != "claimed" || !session.IsVoiceCommandAdmitted("a")))
                {
                    stopped = true;
                    session.HandleVoiceFinalTranscriptAsync("stop", Near, "b").GetAwaiter().GetResult();
                }
                return true;
            }
            DeliverStop();
            await session.HandleVoiceFinalTranscriptAsync("Old command", Near, "a", entryStillValid: DeliverStop);
            await session.HandleVoiceFinalTranscriptAsync("", Near, scenario == "newer" ? "d" : "c");
            check(stopped && (scenario == "newer"
                    ? prompts.Count == 1 && prompts[0].Contains("Keep this") && !prompts[0].Contains("Old command")
                    : prompts.Count == 0),
                $"A preempted stop retires only the prefix through its onset, regardless of Final order ({scenario})");
        }
    }

    private static async Task TestDecisionUnresolvedPredecessorAsync(Action<bool, string> check)
    {
        foreach (string scenario in new[] { "new-command", "late-stop", "speech-order", "empty", "timeout" })
        {
            var prompts = new List<string>();
            var telemetry = new RecordingTelemetry();
            using var session = CreateSpeculativeSession(new CapturePromptModel(prompts), new ControllableDesktop(),
                telemetry, decision: ActiveDecision(telemetry, () => 0));
            session.ScreenAccessEnabled = session.DesktopControlEnabled = true;
            session.OnVoiceSessionStarted();
            void Speak(string id)
            {
                session.OnVoiceSpeechStarted(id);
                session.OnVoiceSpeechStopped(Near, id, "");
            }
            Speak("a");
            Speak("b");
            Speak("c");
            await session.HandleVoiceFinalTranscriptAsync("First", Near, "a");
            if (scenario == "new-command")
            {
                await session.HandleVoiceFinalTranscriptAsync("", Near, "c");
                Speak("d");
                await session.HandleVoiceFinalTranscriptAsync("Last", Near, "d");
            }
            else
            {
                Speak("d");
                await session.HandleVoiceFinalTranscriptAsync("Last", Near, "c");
                await session.HandleVoiceFinalTranscriptAsync("", Near, "d");
            }
            bool waited = prompts.Count == 0;
            if (scenario == "timeout")
            {
                session.OnVoiceAsrCommitTimedOut("b");
                Speak("next");
                await session.HandleVoiceFinalTranscriptAsync("Independent", Near, "next");
            }
            else
            {
                string middle = scenario switch { "speech-order" => "Second", "empty" => "", _ => "stop" };
                await session.HandleVoiceFinalTranscriptAsync(middle, Near, "b");
            }
            string prompt = prompts.Count == 1 ? prompts[0] : string.Empty;
            bool correct = scenario switch
            {
                "speech-order" => prompt.Contains("First | Second") && prompt.Contains("[Latest voice]: Last"),
                "empty" => prompt.Contains("First") && prompt.Contains("[Latest voice]: Last"),
                "timeout" => prompt.Contains("Independent") && !prompt.Contains("First") && !prompt.Contains("Last"),
                _ => prompt.Contains("Last") && !prompt.Contains("First")
            };
            check(waited && correct, $"An unresolved Decision predecessor fences replay and formal merging until settled ({scenario})");
        }
    }

    private static async Task TestDecisionRedirectAndLossAsync(Action<bool, string> check)
    {
        foreach (string scenario in new[] { "redirect-first", "redirect-late", "timeout", "error", "discard", "anonymous" })
        {
            var prompts = new List<string>();
            var telemetry = new RecordingTelemetry();
            using var session = CreateSpeculativeSession(new CapturePromptModel(prompts), new ControllableDesktop(),
                telemetry, decision: ActiveDecision(telemetry, () => 0));
            session.ScreenAccessEnabled = session.DesktopControlEnabled = true;
            session.OnVoiceSessionStarted();
            void Speak(string id)
            {
                session.OnVoiceSpeechStarted(id);
                session.OnVoiceSpeechStopped(Near, id, "");
            }
            Speak("a");
            Speak("b");
            Speak("c");
            if (scenario.StartsWith("redirect", StringComparison.Ordinal))
            {
                if (scenario == "redirect-late")
                    await session.HandleVoiceFinalTranscriptAsync("保留附件", Near, "c");
                await session.HandleVoiceFinalTranscriptAsync("别发，改存草稿", Near, "b");
                await session.HandleVoiceFinalTranscriptAsync("发送邮件", Near, "a");
                if (scenario == "redirect-first")
                    await session.HandleVoiceFinalTranscriptAsync("保留附件", Near, "c");
                check(prompts.Count == 1 && prompts[0].Contains("别发，改存草稿") && prompts[0].Contains("保留附件") &&
                      !prompts[0].Contains("发送邮件"),
                    $"Decision retains a compound correction and later words, not the cancelled prefix ({scenario})");
                continue;
            }

            await session.HandleVoiceFinalTranscriptAsync("Only simulate", Near, "a");
            switch (scenario)
            {
                case "anonymous":
                case "timeout": session.OnVoiceAsrCommitTimedOut("b"); break;
                case "error": session.OnVoiceTranscriptionError("unavailable", "b"); break;
                case "discard": session.OnVoiceSpeechDiscarded("b", SpeechDiscardReason.Disconnected); break;
            }
            await session.HandleVoiceFinalTranscriptAsync("Send the email", Near, scenario == "anonymous" ? null : "c");
            Speak("d");
            await session.HandleVoiceFinalTranscriptAsync("Independent", Near, "d");
            check(prompts.Count == 1 && prompts[0].Contains("Independent") && !prompts[0].Contains("Send the email") &&
                  !session.IsSpeechStoppedWatchdogArmedForTesting,
                $"A missing middle segment retires the unconfirmed tail without affecting the next onset ({scenario})");
        }
    }

    private static async Task TestDecisionPttAfterLossAsync(Action<bool, string> check)
    {
        var telemetry = new RecordingTelemetry();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = Channel.CreateUnbounded<string>();
        using var terra = new TerraResponsesClient(FakeConnection, new StreamingStubHandler((_, ct) =>
        {
            entered.TrySetResult();
            return CreateChannelSseResponse(channel.Reader, ct);
        }));
        var desktop = new ControllableDesktop();
        using var session = CreateSpeculativeSession(terra, desktop, telemetry,
            decision: ActiveDecision(telemetry, () => 0), pushToTalk: true);
        session.ScreenAccessEnabled = session.DesktopControlEnabled = true;
        session.OnVoiceSessionStarted();
        foreach (string id in new[] { "a", "b", "c" })
        {
            session.OnVoiceSpeechStarted(id, pushToTalkHeld: true);
            session.OnVoiceSpeechStopped(Near, id, "");
        }
        session.OnVoiceAsrCommitTimedOut("b");
        var work = session.SubmitTurnAsync("Prepare a draft", fromVoice: false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        session.OnVoiceSpeechStarted("ambient");
        session.OnVoiceSpeechStopped(Near, "ambient");
        await session.HandleVoiceFinalTranscriptAsync("change recipient", Near, "ambient");
        check(session.ActiveVoiceHoldCount == 0 && session.HasActiveTurn &&
              session.ActiveSteeringInboxForTesting?.HasSteered == false,
            "Unheld speech after Decision loss releases its own hold without steering a new text turn");
        session.OnVoiceSpeechStarted("brake");
        session.OnVoiceSpeechStopped(Near, "brake");
        await session.HandleVoiceFinalTranscriptAsync("stop", Near, "brake");
        bool stopped = session.ActiveVoiceHoldCount == 0 && !session.HasActiveTurn;
        if (!stopped) await session.InterruptAsync();
        channel.Writer.TryComplete();
        var result = await work.WaitAsync(TimeSpan.FromSeconds(3));
        check(stopped && result.Interrupted && desktop.ExecutedTools.Count == 0,
            "An unheld PTT Final can still stop a text turn after an abandoned Decision chain without a brake partial");
    }

    private static async Task TestDecisionMonotonicTtlOrderedSeqAndPostStopSalvageAsync(Action<bool, string> check)
    {
        // 1. #162 + #159: Monotonic 15s predecessor inactivity TTL prunes expired deferred clauses before Decision POST,
        //    bilingual first-step criteria are included while default threshold stays 0.85, and eval_seq is strictly monotonic.
        {
            double now = 0;
            var telemetry = new RecordingTelemetry();
            var payloads = new ConcurrentQueue<string>();
            var config = DecisionConfig();
            using var sidecar = CloudDecisionSidecar.Create(FakeConnection, telemetry, () => "TestApp",
                key => config.GetValueOrDefault(key),
                new DecisionHandler(async req =>
                {
                    payloads.Enqueue(await req.Content!.ReadAsStringAsync());
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(PositiveDecision) };
                }),
                () => Volatile.Read(ref now))!;
            sidecar.Start("a", preempted: false);
            now = 600;
            sidecar.Stop("a");
            now = 900;
            sidecar.Start("b", preempted: true);
            now = 1000;
            sidecar.DeferFinal("a", "Open Mail");
            now = 17_000; // >15s inactivity since predecessor "a" was recorded at 1000ms
            sidecar.Partial("b", "search budget");
            await sidecar.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            now = 17_500;
            sidecar.Partial("b", "search budget report");
            await sidecar.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));

            var sentBodies = payloads.ToArray();
            var seqs = telemetry.Events
                .Where(e => e.Type == "voice.cloud_decision_tick")
                .Select(e => Convert.ToInt64(e.Fields["eval_seq"]))
                .ToArray();
            string firstTranscript = sentBodies.Length > 0
                ? JsonDocument.Parse(sentBodies[0]).RootElement.GetProperty("state").GetProperty("user_partial_transcript").GetString() ?? ""
                : "";
            string firstInstructions = sentBodies.Length > 0
                ? JsonDocument.Parse(sentBodies[0]).RootElement.GetProperty("questions").GetProperty("can_start_now").GetProperty("instructions").GetString() ?? ""
                : "";
            bool ttlAndSeqOk = sentBodies.Length == 2 &&
                               !firstTranscript.Contains("Open Mail", StringComparison.Ordinal) &&
                               firstTranscript.Contains("search budget", StringComparison.Ordinal) &&
                               firstInstructions.Contains("首步明确即可", StringComparison.Ordinal) &&
                               seqs.SequenceEqual([1L, 2L]);
            check(ttlAndSeqOk,
                $"v1.53 #162/#159: monotonic 15s predecessor TTL prunes stale clause, includes bilingual criteria, and emits monotonic eval_seq (posts={sentBodies.Length}, seqs={string.Join(',', seqs)})");
        }

        // 2. #159 Post-stop in-flight verdict salvage:
        //    - "salvage": in-flight Decision verdict sent BEFORE SpeechStopped returns AFTER SpeechStopped (while deferred prefix
        //      suppressed speech_stopped speculation) -> launches ONE isolated speculative turn (post_stop_salvaged=true) and adopts on matching Final.
        //    - "retracted": explicit empty authoritativePartial "" on SpeechStopped rejects late positive Decision verdict (0 model calls).
        //    - "already_speculated": speech_stopped already launched a speculative turn -> late Decision verdict never launches a 2nd bet.
        //    - "missing_final": salvaged turn discarded on speech_stopped watchdog timeout without adopting "b".
        foreach (string scenario in new[] { "salvage", "retracted", "already_speculated", "missing_final" })
        {
            double now = 0;
            var telemetry = new RecordingTelemetry();
            var desktop = new ControllableDesktop();
            var postStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var decision = ActiveDecision(telemetry, () => Volatile.Read(ref now), async _ =>
            {
                postStarted.TrySetResult();
                await releasePost.Task;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(PositiveDecision) };
            });
            var modelPrompts = new ConcurrentQueue<string>();
            int modelCalls = 0;
            using var terra = new TerraResponsesClient(FakeConnection, new DecisionHandler(async req =>
            {
                int call = Interlocked.Increment(ref modelCalls);
                modelPrompts.Enqueue(await req.Content!.ReadAsStringAsync());
                if (scenario == "salvage" && call == 1)
                {
                    return StaticSseResponse(
                        """{"type":"response.created","response":{"id":"r_salvage"}}""",
                        Delta("press a\ndone\n"),
                        """{"type":"response.completed","response":{"id":"r_salvage","status":"completed"}}""");
                }
                return DecisionReply(call == 1 ? "first" : "done");
            }));
            terra.SyncPictureGeometry(1056, 594, 1.5, CursorSpeedPreset.Balanced);
            using var session = CreateSpeculativeSession(terra, desktop, telemetry, decision: decision);
            session.DesktopControlEnabled = session.ScreenAccessEnabled = true;
            if (scenario == "missing_final")
                session.SpeechStoppedFinalTimeoutSeconds = 0.08;
            session.OnVoiceSessionStarted();

            if (scenario is "salvage" or "missing_final")
            {
                // Deferred prefix "a" suppresses SpeechStopped MaybeLaunchSpeculativeInference so ONLY the salvaged Decision verdict can speculate.
                session.OnVoiceSpeechStarted("a");
                now = 500;
                session.OnVoiceSpeechStopped(Near, "a", "");
                now = 700;
                session.OnVoiceSpeechStarted("b");
                await session.HandleVoiceFinalTranscriptAsync("Open Notes", Near, "a");
            }
            else
            {
                session.OnVoiceSpeechStarted("b");
            }

            now = 1400;
            session.OnVoicePartialTranscript("type hello", "b", Near, identityVerified: true);
            await postStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Stop speech BEFORE Decision HTTP response arrives!
            now = 1600;
            string? stopPartial = scenario == "retracted" ? "" : "type hello";
            session.OnVoiceSpeechStopped(Near, "b", stopPartial);
            if (scenario == "already_speculated")
                await WaitUntilAsync(() => Volatile.Read(ref modelCalls) == 1);

            // Now release the in-flight Decision verdict AFTER SpeechStopped!
            releasePost.SetResult();
            await decision.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));

            if (scenario == "salvage")
            {
                await WaitUntilAsync(() => Volatile.Read(ref modelCalls) == 1);
                bool salvagedPreFinal = session.HasPendingSpeculativeTurnForTesting &&
                                        session.IsSpeechStoppedWatchdogArmedForTesting &&
                                        desktop.ExecutedTools.Count == 0 &&
                                        telemetry.Events.Any(e => e.Type == "voice.early_turn_planning" &&
                                                                  Equals(e.Fields["post_stop_salvaged"], true));
                var report = await session.HandleVoiceFinalTranscriptAsync("type hello", Near, "b").WaitAsync(TimeSpan.FromSeconds(5));
                check(salvagedPreFinal && report is { Completed: true } &&
                      desktop.ExecutedTools.SequenceEqual(["press"]) &&
                      telemetry.Events.Any(e => e.Type == "speculative.outcome" &&
                                                Equals(e.Fields["hit"], true) &&
                                                Equals(e.Fields["trigger_source"], "cloud_decision")),
                    $"v1.53 #159 ({scenario}): post-stop in-flight verdict salvages 1 isolated plan, keeps watchdog armed, and adopts on matching Final");
            }
            else if (scenario == "retracted")
            {
                await Task.Delay(60);
                check(Volatile.Read(ref modelCalls) == 0 && !session.HasPendingSpeculativeTurnForTesting &&
                      desktop.ExecutedTools.Count == 0,
                    "v1.53 #159 (retracted): empty authoritativePartial on SpeechStopped blocks post-stop Decision salvage");
            }
            else if (scenario == "already_speculated")
            {
                await Task.Delay(60);
                var report = await session.HandleVoiceFinalTranscriptAsync("type hello", Near, "b").WaitAsync(TimeSpan.FromSeconds(5));
                check(report is { Completed: true, FinalSay: "first" } && Volatile.Read(ref modelCalls) == 1 &&
                      !telemetry.Events.Any(e => e.Type == "voice.early_turn_planning"),
                    "v1.53 #159 (already_speculated): post-stop Decision verdict never launches a second bet when SpeechStopped already speculated");
            }
            else
            {
                await WaitUntilAsync(() => Volatile.Read(ref modelCalls) >= 1);
                await WaitUntilAsync(() => !session.HasPendingSpeculativeTurnForTesting && !session.IsSpeechStoppedWatchdogArmedForTesting);
                await WaitUntilAsync(() => !session.HasActiveTurn);
                bool cancelledSalvage = telemetry.Events.Any(e => e.Type == "speculative.outcome" &&
                                                                  Equals(e.Fields["hit"], false) &&
                                                                  Equals(e.Fields["reason"], "cancelled") &&
                                                                  Equals(e.Fields["trigger_source"], "cloud_decision"));
                // Watchdog discards "b"'s salvaged plan (never adopting "type hello") and may only flush deferred "a" ("Open Notes").
                bool noUnconfirmedB = !modelPrompts.Skip(1).Any(p => p.Contains("type hello", StringComparison.Ordinal));
                check(cancelledSalvage && noUnconfirmedB && desktop.ExecutedTools.Count == 0,
                    "v1.53 #159 (missing_final): watchdog timeout cancels salvaged post-stop plan without adopting unconfirmed clause");
            }
        }

        // 3. In-flight predecessor expiry + superseded-partial-before-stop must never emit a stale Proposal.
        {
            double now = 0;
            var telemetry = new RecordingTelemetry();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var proposals = new ConcurrentQueue<CloudDecisionSidecar.Proposal>();
            using var sidecar = ActiveDecision(telemetry, () => Volatile.Read(ref now), async _ =>
            {
                started.TrySetResult();
                await release.Task;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(PositiveDecision) };
            });
            sidecar.PlanSuggested += proposals.Enqueue;
            sidecar.Start("a", preempted: false);
            now = 500;
            sidecar.Stop("a");
            now = 700;
            sidecar.Start("b", preempted: true);
            now = 800;
            sidecar.DeferFinal("a", "Open Notes");
            now = 1400;
            sidecar.Partial("b", "type hello");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            now = 17_000; // "a" expires while HTTP POST for "Open Notes type hello" is still in flight
            release.SetResult();
            await sidecar.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            bool abstainedExpired = proposals.IsEmpty &&
                                    telemetry.Events.Any(e => e.Type == "voice.cloud_decision_tick" &&
                                                              Equals(e.Fields["abstain_reason"], "predecessor_expired"));

            // Also verify a newer partial before Stop prevents resurrecting an older in-flight sample.
            var started2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var sidecar2 = ActiveDecision(telemetry, () => Volatile.Read(ref now), async _ =>
            {
                started2.TrySetResult();
                await release2.Task;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(PositiveDecision) };
            });
            sidecar2.PlanSuggested += proposals.Enqueue;
            now = 0;
            sidecar2.Start("c", preempted: false);
            now = 1300;
            sidecar2.Partial("c", "open app");
            await started2.Task.WaitAsync(TimeSpan.FromSeconds(2));
            now = 1400;
            sidecar2.Partial("c", "open app and search"); // supersedes in-flight "open app"
            sidecar2.Stop("c");
            release2.SetResult();
            await sidecar2.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            check(abstainedExpired && proposals.IsEmpty,
                "v1.53 #162/#159: in-flight predecessor expiry abstains and superseded in-flight sample is never resurrected on Stop");
        }

        // 4. R1 P1 fixes: continuous audible partials renew predecessor TTL across 15s up to the 30s hard cap,
        //    and a predecessor expiring while waiting for auth/cadence is NEVER uploaded in the Decision POST.
        {
            double now = 0;
            var telemetry = new RecordingTelemetry();
            var sentTranscripts = new ConcurrentQueue<string>();
            var config = DecisionConfig();
            using var sidecar = CloudDecisionSidecar.Create(FakeConnection, telemetry, () => "TestApp",
                key => config.GetValueOrDefault(key),
                new DecisionHandler(async req =>
                {
                    string body = await req.Content!.ReadAsStringAsync();
                    sentTranscripts.Enqueue(JsonDocument.Parse(body).RootElement.GetProperty("state")
                        .GetProperty("user_partial_transcript").GetString() ?? "");
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(PositiveDecision) };
                }),
                () => Volatile.Read(ref now))!;
            sidecar.Start("a", preempted: false);
            now = 500;
            sidecar.Stop("a");
            now = 800;
            sidecar.Start("b", preempted: true);
            now = 1000;
            sidecar.DeferFinal("a", "Open Mail");
            now = 10_000; // Active speech at 10s renews inactivity anchor (9s <= 15s)
            sidecar.Partial("b", "search");
            await sidecar.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            now = 20_000; // 19s since capture (>15s), but only 10s since activity at 10s -> MUST still keep "Open Mail"!
            sidecar.Partial("b", "search budget");
            await sidecar.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            now = 32_000; // 31s since capture (>30s hard cap!) -> MUST hard-expire "Open Mail" despite activity at 20s!
            sidecar.Partial("b", "search budget report");
            await sidecar.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            var list = sentTranscripts.ToArray();
            bool renewalAndHardCapOk = list.Length == 3 &&
                                       list[0].Contains("Open Mail", StringComparison.Ordinal) &&
                                       list[1].Contains("Open Mail", StringComparison.Ordinal) &&
                                       !list[2].Contains("Open Mail", StringComparison.Ordinal) &&
                                       list[2].Contains("search budget report", StringComparison.Ordinal);

            // Also verify pre-POST auth wait expiry never uploads the expired predecessor text and re-queues live tail.
            var authWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseAuth = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            int authCalls = 0;
            var gatedConnection = new AzureConnection(ct =>
            {
                if (Interlocked.Increment(ref authCalls) == 1)
                {
                    authWaiting.TrySetResult();
                    return new ValueTask<string>(releaseAuth.Task.WaitAsync(ct));
                }
                return ValueTask.FromResult("test-bearer-token");
            });
            var postTranscripts = new ConcurrentQueue<string>();
            using var sidecar2 = CloudDecisionSidecar.Create(gatedConnection, telemetry, () => "TestApp",
                key => config.GetValueOrDefault(key),
                new DecisionHandler(async req =>
                {
                    string body = await req.Content!.ReadAsStringAsync();
                    postTranscripts.Enqueue(JsonDocument.Parse(body).RootElement.GetProperty("state")
                        .GetProperty("user_partial_transcript").GetString() ?? "");
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(PositiveDecision) };
                }),
                () => Volatile.Read(ref now))!;
            now = 0;
            sidecar2.Start("a", preempted: false);
            now = 500;
            sidecar2.Stop("a");
            now = 800;
            sidecar2.Start("b", preempted: true);
            now = 1000;
            sidecar2.DeferFinal("a", "Secret Expired Prefix");
            now = 14_500;
            sidecar2.Partial("b", "live tail");
            await authWaiting.Task.WaitAsync(TimeSpan.FromSeconds(2));
            now = 32_000; // Crosses both 15s inactivity and 30s hard cap WHILE waiting for auth BEFORE HTTP POST!
            releaseAuth.SetResult("test-bearer-token");
            await sidecar2.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            var uploaded = postTranscripts.ToArray();
            bool neverUploadedExpired = uploaded.Length == 1 &&
                                        !uploaded[0].Contains("Secret Expired Prefix", StringComparison.Ordinal) &&
                                        uploaded[0] == "live tail";
            check(renewalAndHardCapOk && neverUploadedExpired,
                $"v1.53 R1 P1: continuous activity renews across 15s up to 30s hard cap, and queued expiry never uploads stale prefix (list={list.Length}, uploaded={string.Join('|', uploaded)})");
        }
    }

    // MARK: - Helpers

    private static AgentSession CreateSpeculativeSession(
        IAgentModelClient model,
        IDesktopEnvironment desktop,
        ITelemetrySink telemetry,
        Func<double>? monotonicNow = null,
        CloudDecisionSidecar? decision = null,
        bool pushToTalk = false) =>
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
                SpeculativePartialAsrEnabled = true,
                VadMinUtterancePeakRms = 0.015
            },
            monotonicNowProvider: monotonicNow, cloudDecision: decision);

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }

    private static string Delta(string text) =>
        $$$"""{"type":"response.output_text.delta","delta":{{{System.Text.Json.JsonSerializer.Serialize(text)}}}}""";

    private static HttpResponseMessage StaticSseResponse(params string[] events)
    {
        var sb = new StringBuilder();
        foreach (string ev in events)
            sb.Append("data: ").Append(ev).Append("\n\n");
        sb.Append("data: [DONE]\n\n");
        var resp = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sb.ToString(), Encoding.UTF8, "text/event-stream")
        };
        return resp;
    }

    private static HttpResponseMessage CreateChannelSseResponse(ChannelReader<string> reader, CancellationToken ct, Action? onReadCancelled = null) =>
        new(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ChannelSseStream(reader, ct, onReadCancelled))
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") }
            }
        };

    private static byte[] MakeSinePcm16(int durationMs, double targetRms)
    {
        int samples = VoiceLive.SampleRate * durationMs / 1000;
        double peak = Math.Clamp(targetRms * Math.Sqrt(2.0), 0.0, 1.0);
        var buf = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            double v = peak * Math.Sin(2.0 * Math.PI * 300.0 * i / VoiceLive.SampleRate);
            short s = (short)Math.Clamp((int)Math.Round(v * 32768.0), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(i * 2, 2), s);
        }
        return buf;
    }

    private sealed class StreamingStubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request, cancellationToken));
    }

    private sealed class ChannelSseStream(ChannelReader<string> reader, CancellationToken ct, Action? onReadCancelled = null) : Stream
    {
        private byte[] _pending = [];
        private int _offset;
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
            if (_offset < _pending.Length)
            {
                int n = Math.Min(buffer.Length, _pending.Length - _offset);
                _pending.AsMemory(_offset, n).CopyTo(buffer);
                _offset += n;
                return n;
            }
            try
            {
                if (!await reader.WaitToReadAsync(linked.Token).ConfigureAwait(false))
                    return 0;
            }
            catch (OperationCanceledException)
            {
                onReadCancelled?.Invoke();
                throw;
            }
            if (!reader.TryRead(out string? ev))
                return 0;
            _pending = Encoding.UTF8.GetBytes($"data: {ev}\n\n");
            _offset = 0;
            int take = Math.Min(buffer.Length, _pending.Length);
            _pending.AsMemory(0, take).CopyTo(buffer);
            _offset = take;
            return take;
        }
    }

    private sealed class RecordingTelemetry : ITelemetrySink
    {
        public sealed record Entry(string Type, int Turn, Dictionary<string, object?> Fields);
        public ConcurrentQueue<Entry> Events { get; } = new();
        public string? TelemetryDirectory => null;
        public void RecordEvent(string eventType, int turn, IReadOnlyDictionary<string, object?>? fields = null) =>
            Events.Enqueue(new Entry(eventType, turn, fields is null ? [] : new Dictionary<string, object?>(fields)));
        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class CapturePromptModel(List<string> prompts) : IAgentModelClient
    {
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            prompts.Add(request.UserText);
            onTextDelta("say \"ok\"\ndone\n");
            return Task.FromResult(new ModelTurnOutcome("say \"ok\"\ndone\n", "r_ok", "completed", true));
        }
        public void ResetConversation() { }
    }

    private sealed class ControllableDesktop : IDesktopEnvironment
    {
        public int ExternalPid { get; set; } = 100;
        public nint ExternalHwnd { get; set; } = 2001;
        public nint DisplayHandle { get; set; } = 101;
        public bool IsInUnstableDisplayTransition { get; set; }
        public int FrameWidth { get; set; } = 1056;
        public int FrameHeight { get; set; } = 594;
        public int CaptureCount { get; private set; }
        public List<string> ExecutedTools { get; } = [];

        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "Window";
        public int ActiveExternalProcessId => ExternalPid;
        public nint ActiveExternalWindowHandle => ExternalHwnd;
        public nint ActiveDisplayHandle => DisplayHandle;
        public IReadOnlyList<string> HeldInputs => [];
        public uint InputTick { get; set; } = 1;
        public bool TakeoverOnObserve { get; set; }
        public bool? TryStartInputObservation(long turnEpoch)
        {
            if (TakeoverOnObserve) InputTick++;
            return null;
        }
        public uint GetLastInputTick() => InputTick;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct)
        {
            CaptureCount++;
            return Task.FromResult(new CapturedFrame(
                CaptureCount,
                DateTimeOffset.UtcNow,
                FakeJpeg,
                FrameWidth,
                FrameHeight,
                new PixelRect(0, 0, 1584, 891),
                DisplayHandle,
                ExternalHwnd,
                "TestApp",
                "Window"));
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
