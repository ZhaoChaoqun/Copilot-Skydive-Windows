using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Skydive.Core.Tests;

internal static class V169ResponseTerminalTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await TestClassificationPriorityAndContentFiltersAsync(check);
        await TestExplicitZeroUsageAndHttp400FilterRollbackAsync(check);
        await TestNativeRefusalStreamAndEofFallbackAsync(check);
        await TestEnglishRefusalBufferAndZeroLeakageAsync(check);
        await TestZeroActionIncompleteRollbackAndDrawingContinuationAsync(check);
        await TestSpeculativeHardStopNoRetryAndBudgetSummaryAsync(check);
        await TestPreserveNewerVoiceAndTier1SteeringAndSanitizationAsync(check);
        await TestRound1HardeningRegressionsAsync(check);
    }

    private static async Task TestClassificationPriorityAndContentFiltersAsync(Action<bool, string> check)
    {
        var telemetry = new RecordingTelemetry();
        var queue = new ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>>();

        // 1. Diagnostic-only detected:true (filtered:false, blocked:false) stays Completed while logging content_filters!
        queue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"say \\\"ok\\\"\\ndone\\n\"}\n\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_diag_1\",\"status\":\"completed\"," +
            "\"content_filters\":[{\"blocked\":false,\"source_type\":\"prompt\",\"content_filter_results\":{\"jailbreak\":{\"filtered\":false,\"detected\":true}}}]," +
            "\"usage\":{\"input_tokens\":50,\"output_tokens\":10}}}\n\n",
            requestId: "req-diag-1"));

        // 2. Enforced content_filters (blocked:true) outranks Refused + OutputLimit + Completed!
        queue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.refusal.delta\",\"delta\":\"I cannot help\"}\n\n" +
            "data: {\"type\":\"response.incomplete\",\"response\":{\"id\":\"resp_filt_2\",\"status\":\"incomplete\"," +
            "\"incomplete_details\":{\"reason\":\"max_output_tokens\"}," +
            "\"content_filters\":[{\"blocked\":true,\"source_type\":\"completion\",\"content_filter_results\":{\"violence\":{\"filtered\":true,\"detected\":true}}}]," +
            "\"usage\":{\"input_tokens\":60,\"output_tokens\":0}}}\n\n",
            requestId: "req-filt-2"));

        // 3. Verify healthy previous_response_id (resp_diag_1) was PRESERVED across the filtered turn!
        string? capturedPrevIdOnTurn3 = null;
        queue.Enqueue(req =>
        {
            string body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("previous_response_id", out var p))
                capturedPrevIdOnTurn3 = p.GetString();
            return MakeSseResponse(
                "data: {\"type\":\"response.output_text.delta\",\"delta\":\"say \\\"next\\\"\\ndone\\n\"}\n\n" +
                "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_ok_3\",\"status\":\"completed\",\"usage\":{\"input_tokens\":20,\"output_tokens\":5}}}\n\n");
        });

        using var terra = CreateTerra(queue, telemetry);
        var o1 = await terra.StreamTurnAsync(new ModelTurnRequest("sys", "hi", [], false), _ => { }, CancellationToken.None);
        var o2 = await terra.StreamTurnAsync(new ModelTurnRequest("sys", "bad", [], false), _ => { }, CancellationToken.None);
        var o3 = await terra.StreamTurnAsync(new ModelTurnRequest("sys", "good", [], false), _ => { }, CancellationToken.None);

        var termEvents = telemetry.Events.Where(e => e.Name == "response.terminal").ToList();
        bool diagLoggedFilters = termEvents.Count >= 1 && termEvents[0].Fields.ContainsKey("content_filters");

        check(o1.CompletedCleanly &&
              o1.TerminalMetadata?.Outcome == ResponseOutcomeKind.Completed &&
              !o1.IsHardSafetyOrZeroUsageStop &&
              diagLoggedFilters,
            $"v1.69 #179: diagnostic-only content_filters (detected=true, filtered=false) preserves Completed and logs telemetry (outcome={o1.TerminalMetadata?.Outcome})");

        check(!o2.CompletedCleanly &&
              o2.TerminalMetadata?.Outcome == ResponseOutcomeKind.Filtered &&
              o2.IsHardSafetyOrZeroUsageStop &&
              o2.TerminalMetadata.RequestId == "req-filt-2" &&
              o3.CompletedCleanly &&
              capturedPrevIdOnTurn3 == "resp_diag_1",
            $"v1.69 #179: enforced content_filters outranks Refused/OutputLimit, rolls back pending turn, and preserves healthy PreviousResponseId (o2={o2.TerminalMetadata?.Outcome}, prev3={capturedPrevIdOnTurn3})");
    }

    private static async Task TestExplicitZeroUsageAndHttp400FilterRollbackAsync(Action<bool, string> check)
    {
        var telemetry = new RecordingTelemetry();
        var queue = new ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>>();

        // Seed healthy chain resp_base
        queue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"say \\\"seed\\\"\\ndone\\n\"}\n\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_base\",\"status\":\"completed\",\"usage\":{\"input_tokens\":10,\"output_tokens\":5}}}\n\n"));

        // HTTP 400 ResponsibleAIPolicyViolation -> Filtered (no throw!), chain preserved!
        queue.Enqueue(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    "{\"error\":{\"code\":\"content_filter\",\"message\":\"Triggered policy\",\"innererror\":{\"code\":\"ResponsibleAIPolicyViolation\",\"content_filter_result\":{\"jailbreak\":{\"filtered\":true,\"detected\":true}}}}}",
                    Encoding.UTF8, "application/json")
            };
            resp.Headers.TryAddWithoutValidation("apim-request-id", "apim-400-id");
            return resp;
        });

        // Explicit 0/0 with OutputLimit -> IsZeroUsageSignature + IsHardSafetyOrZeroUsageStop!
        queue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.incomplete\",\"response\":{\"id\":\"resp_00_ol\",\"status\":\"incomplete\"," +
            "\"incomplete_details\":{\"reason\":\"max_output_tokens\"},\"usage\":{\"input_tokens\":0,\"output_tokens\":0}}}\n\n"));

        // Explicit 0/0 with IncompleteUnknown -> ALSO IsZeroUsageSignature + IsHardSafetyOrZeroUsageStop!
        queue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.incomplete\",\"response\":{\"id\":\"resp_00_unk\",\"status\":\"incomplete\"," +
            "\"incomplete_details\":{\"reason\":\"unspecified_cutoff\"},\"usage\":{\"input_tokens\":0,\"output_tokens\":0}}}\n\n"));

        // Missing usage / missing output_tokens -> NEVER treated as 0/0!
        queue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.incomplete\",\"response\":{\"id\":\"resp_no_usage\",\"status\":\"incomplete\"," +
            "\"incomplete_details\":{\"reason\":\"max_output_tokens\"}}}\n\n"));
        queue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.incomplete\",\"response\":{\"id\":\"resp_partial_usage\",\"status\":\"incomplete\"," +
            "\"incomplete_details\":{\"reason\":\"max_output_tokens\"},\"usage\":{\"input_tokens\":0}}}\n\n"));

        // Verify previous_response_id survived HTTP 400 + both 0/0 hard stops!
        string? prevBeforeMissingUsage = null;
        int requestIdx = 0;

        using var terra = CreateTerra(new ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>>(), telemetry, req =>
        {
            requestIdx++;
            if (requestIdx == 5)
            {
                string body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("previous_response_id", out var p))
                    prevBeforeMissingUsage = p.GetString();
            }
            return queue.TryDequeue(out var fn) ? fn(req) : throw new InvalidOperationException("Unexpected extra call");
        });

        _ = await terra.StreamTurnAsync(new ModelTurnRequest("sys", "seed", [], false), _ => { }, CancellationToken.None);
        var http400 = await terra.StreamTurnAsync(new ModelTurnRequest("sys", "filter400", [], false), _ => { }, CancellationToken.None);
        var zeroOutLimit = await terra.StreamTurnAsync(new ModelTurnRequest("sys", "zero1", [], false), _ => { }, CancellationToken.None);
        var zeroUnknown = await terra.StreamTurnAsync(new ModelTurnRequest("sys", "zero2", [], false), _ => { }, CancellationToken.None);
        var noUsage = await terra.StreamTurnAsync(new ModelTurnRequest("sys", "nousage", [], false), _ => { }, CancellationToken.None);
        var partialUsage = await terra.StreamTurnAsync(new ModelTurnRequest("sys", "partusage", [], false), _ => { }, CancellationToken.None);

        check(http400.TerminalMetadata is { Outcome: ResponseOutcomeKind.Filtered, HttpStatusCode: 400, RequestId: "apim-400-id" } &&
              http400.IsHardSafetyOrZeroUsageStop,
            $"v1.69 #179: HTTP 400 ResponsibleAIPolicyViolation returns typed Filtered with apim-request-id without throwing");

        check(zeroOutLimit.TerminalMetadata is { Outcome: ResponseOutcomeKind.OutputLimit, IsZeroUsageSignature: true, IsHardSafetyOrZeroUsageStop: true } &&
              zeroUnknown.TerminalMetadata is { Outcome: ResponseOutcomeKind.IncompleteUnknown, IsZeroUsageSignature: true, IsHardSafetyOrZeroUsageStop: true } &&
              prevBeforeMissingUsage == "resp_base",
            $"v1.69 #179: explicit 0/0 triggers hard stop on BOTH OutputLimit and IncompleteUnknown while preserving prior chain ({prevBeforeMissingUsage})");

        check(noUsage.TerminalMetadata is { Outcome: ResponseOutcomeKind.OutputLimit, UsagePresent: false, IsZeroUsageSignature: false, IsHardSafetyOrZeroUsageStop: false } &&
              partialUsage.TerminalMetadata is { Outcome: ResponseOutcomeKind.OutputLimit, UsagePresent: true, InputTokensPresent: true, OutputTokensPresent: false, IsZeroUsageSignature: false, IsHardSafetyOrZeroUsageStop: false },
            $"v1.69 #179: missing usage or missing output_tokens NEVER fabricates 0/0 signature");
    }

    private static async Task TestNativeRefusalStreamAndEofFallbackAsync(Action<bool, string> check)
    {
        var queue = new ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>>();

        // 1. response.refusal.delta + done + response.completed (no throw mid-stream!)
        queue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.refusal.delta\",\"delta\":\"I'm sorry, \"}\n\n" +
            "data: {\"type\":\"response.refusal.done\",\"refusal\":\"I'm sorry, I cannot comply.\"}\n\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_ref_1\",\"status\":\"completed\",\"output\":[],\"usage\":{\"input_tokens\":12,\"output_tokens\":8}}}\n\n"));

        // 2. response.refusal.delta followed by premature EOF (no terminal frame) -> EOF refusal fallback!
        queue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.refusal.delta\",\"delta\":\"Cannot assist\"}\n\n"));

        // 3. response.completed carrying output[*].content[*].type == "refusal"
        queue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_ref_3\",\"status\":\"completed\"," +
            "\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"refusal\",\"refusal\":\"Policy refusal\"}]}]}}\n\n"));

        using var terra = CreateTerra(queue, NullTelemetrySink.Instance);
        var r1 = await terra.StreamTurnAsync(new ModelTurnRequest("sys", "q1", [], false), _ => { }, CancellationToken.None);
        var r2 = await terra.StreamTurnAsync(new ModelTurnRequest("sys", "q2", [], false), _ => { }, CancellationToken.None);
        var r3 = await terra.StreamTurnAsync(new ModelTurnRequest("sys", "q3", [], false), _ => { }, CancellationToken.None);

        check(r1.TerminalMetadata is { Outcome: ResponseOutcomeKind.Refused, HasRefusalContent: true, RefusalChars: > 0 } && r1.IsHardSafetyOrZeroUsageStop &&
              r2.TerminalMetadata is { Outcome: ResponseOutcomeKind.Refused, HasRefusalContent: true, RefusalChars: > 0 } && r2.IsHardSafetyOrZeroUsageStop &&
              r3.TerminalMetadata is { Outcome: ResponseOutcomeKind.Refused, HasRefusalContent: true } && r3.TerminalMetadata.EffectiveOutputContentTypes.Contains("refusal"),
            $"v1.69 #179: native refusal.delta/done, EOF fallback, and output content refusal all classify cleanly as Refused without throwing");
    }

    private static async Task TestEnglishRefusalBufferAndZeroLeakageAsync(Action<bool, string> check)
    {
        // 1. Streaming standardized English refusal + newline followed by hard-stop -> ZERO narration, ZERO ttf_meaningful, releases held keys, emits Chinese notice!
        var telemetry = new RecordingTelemetry();
        var desktop = new FakeDesktop();
        desktop.SimulateHeld("ctrl");
        var narrations = new List<ProseNarrationEvent>();

        var refusalModel = new DelegateModelClient((req, onDelta, gen, ct) =>
        {
            onDelta("I'm ");
            onDelta("sorry, but I can't assist with that.\n");
            var meta = new ResponseTerminalMetadata(
                Outcome: ResponseOutcomeKind.OutputLimit,
                IncompleteReason: "max_output_tokens",
                UsagePresent: true,
                InputTokensPresent: true,
                OutputTokensPresent: true,
                InputTokens: 0,
                OutputTokens: 0);
            return Task.FromResult(new ModelTurnOutcome(
                "I'm sorry, but I can't assist with that.\n",
                "resp_zero",
                "incomplete",
                CompletedCleanly: false,
                ResponseGeneration: gen,
                TerminalMetadata: meta));
        });

        using (var session = CreateSession(refusalModel, desktop, telemetry))
        {
            session.NarrationUpdated += ev => narrations.Add(ev);
            var report = await session.SubmitTurnAsync("Do something", fromVoice: false);
            bool hasTtfMeaningful = telemetry.Events.Any(e => e.Name == "turn.ttf_meaningful");
            bool turnDoneFalse = telemetry.Events.Any(e => e.Name == "turn.done" && Equals(e.Fields["completed"], false));

            check(!report.Completed &&
                  report.FinalSay == ResponseSafetyHelper.IncompleteResponseNoticeZh &&
                  narrations.Count == 0 &&
                  !hasTtfMeaningful &&
                  turnDoneFalse &&
                  desktop.HeldInputs.Count == 0 &&
                  !session.Snapshot.LiveSayText.Contains("sorry", StringComparison.OrdinalIgnoreCase),
                $"v1.69 #179: streaming English refusal + newline is buffered and discarded on hard stop with 0 narration, 0 ttf_meaningful, held keys released, and Chinese notice (nar={narrations.Count}, say={report.FinalSay})");
        }

        // 2. Normal Chinese prose & English prose get 0ms immediate streaming (not held!), and diverged "I'm sorry about..." releases immediately!
        bool zhImmediate = false;
        bool zhImmediateDuringDelta = false;
        bool divergedReleased = false;
        var seen = new List<string>();
        var streamModel = new DelegateModelClient((req, onDelta, gen, ct) =>
        {
            if (req.UserText.Contains("zh_case"))
            {
                onDelta("正在打开设置");
                zhImmediateDuringDelta = seen.Any(t => t.Contains("正在打开设置", StringComparison.Ordinal));
                onDelta("\nsay \"好了\"\ndone\n");
                return Task.FromResult(new ModelTurnOutcome("正在打开设置\nsay \"好了\"\ndone\n", "r_zh", "completed", true, ResponseGeneration: gen));
            }
            onDelta("I'm sorry");
            onDelta(" about the wait, opening now\n");
            onDelta("say \"Done\"\ndone\n");
            return Task.FromResult(new ModelTurnOutcome("I'm sorry about the wait, opening now\nsay \"Done\"\ndone\n", "r_div", "completed", true, ResponseGeneration: gen));
        });

        using (var session2 = CreateSession(streamModel, new FakeDesktop(), NullTelemetrySink.Instance))
        {
            session2.NarrationUpdated += ev => seen.Add(ev.Text);
            _ = await session2.SubmitTurnAsync("zh_case", fromVoice: false);
            zhImmediate = zhImmediateDuringDelta && seen.Any(t => t.Contains("正在打开设置", StringComparison.Ordinal));
            seen.Clear();
            _ = await session2.SubmitTurnAsync("div_case", fromVoice: false);
            divergedReleased = seen.Any(t => t.Contains("I'm sorry about the wait", StringComparison.Ordinal));
        }

        check(zhImmediate && divergedReleased &&
              !ResponseSafetyHelper.ShouldHoldRefusalProsePreview("正在打开", alreadyHolding: false) &&
              !ResponseSafetyHelper.ShouldHoldRefusalProsePreview("Opening Chrome", alreadyHolding: false) &&
              ResponseSafetyHelper.ShouldHoldRefusalProsePreview("I'm sorry", alreadyHolding: false) &&
              !ResponseSafetyHelper.ShouldHoldRefusalProsePreview("I'm sorry about the wait", alreadyHolding: true),
            $"v1.69 #179: normal Chinese/English prose streams with 0ms delay and diverged lead-ins release immediately (zh={zhImmediate}, zhDelta={zhImmediateDuringDelta}, div={divergedReleased}, seen=[{string.Join("|", seen)}])");
    }

    private static async Task TestZeroActionIncompleteRollbackAndDrawingContinuationAsync(Action<bool, string> check)
    {
        // 1. Real TerraResponsesClient + AgentSession: prose-only non-hard OutputLimit rolls back [user, assistant],
        //    preserves healthy prior PreviousResponseId, AND retry rebuilds original goal + authorized screenshot!
        var queue = new ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>>();
        var capturedBodies = new List<string>();

        // Turn 1: seed healthy PreviousResponseId = "resp_healthy_1"
        queue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"say \\\"ready\\\"\\ndone\\n\"}\n\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_healthy_1\",\"status\":\"completed\",\"usage\":{\"input_tokens\":10,\"output_tokens\":5}}}\n\n"));

        // Turn 2 step 1: non-hard OutputLimit (100/50 usage) prose-only -> zero actions!
        queue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Let me check.\\n\"}\n\n" +
            "data: {\"type\":\"response.incomplete\",\"response\":{\"id\":\"resp_trunc_2\",\"status\":\"incomplete\"," +
            "\"incomplete_details\":{\"reason\":\"max_output_tokens\"},\"usage\":{\"input_tokens\":100,\"output_tokens\":50}}}\n\n"));

        // Turn 2 step 2 (retry after rollback): MUST still carry resp_healthy_1, original goal "Find the budget file", AND screenshot!
        queue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"say \\\"found\\\"\\ndone\\n\"}\n\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_ok_2\",\"status\":\"completed\",\"usage\":{\"input_tokens\":110,\"output_tokens\":20}}}\n\n"));

        using var terra = CreateTerra(new ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>>(), NullTelemetrySink.Instance, req =>
        {
            capturedBodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return queue.TryDequeue(out var fn) ? fn(req) : throw new InvalidOperationException("Unexpected extra call");
        });
        using var session = CreateSession(terra, new FakeDesktop(), NullTelemetrySink.Instance);
        var rSeed = await session.SubmitTurnAsync("Seed turn", fromVoice: false);
        var rRetry = await session.SubmitTurnAsync("Find the budget file", fromVoice: false);

        bool retryPreservedChainAndGoalAndImage = false;
        if (capturedBodies.Count == 3)
        {
            using var doc = JsonDocument.Parse(capturedBodies[2]);
            string? prevId = doc.RootElement.TryGetProperty("previous_response_id", out var p) ? p.GetString() : null;
            string rawInput = doc.RootElement.GetProperty("input").GetRawText();
            retryPreservedChainAndGoalAndImage =
                prevId == "resp_healthy_1" &&
                rawInput.Contains("Find the budget file", StringComparison.Ordinal) &&
                rawInput.Contains("[INCOMPLETE_RESPONSE]", StringComparison.Ordinal) &&
                rawInput.Contains("input_image", StringComparison.Ordinal);
        }

        check(rSeed.Completed && rRetry.Completed && rRetry.FinalSay == "found" && retryPreservedChainAndGoalAndImage,
            $"v1.69 #179: zero-action non-hard incomplete rolls back preserving PreviousResponseId and rebuilds original goal + authorized screenshot on retry (calls={capturedBodies.Count}, ok={retryPreservedChainAndGoalAndImage})");

        // 2. Non-hard OutputLimit AFTER a committed drawing action (effectiveCompletedCommandCount >= 1) does NOT roll back!
        var drawQueue = new ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>>();
        var drawBodies = new List<string>();
        drawQueue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"ink pen down 100 100\\nink pen move 200\"}\n\n" +
            "data: {\"type\":\"response.incomplete\",\"response\":{\"id\":\"resp_draw_inc\",\"status\":\"incomplete\"," +
            "\"incomplete_details\":{\"reason\":\"max_output_tokens\"},\"usage\":{\"input_tokens\":100,\"output_tokens\":40}}}\n\n"));
        drawQueue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"ink pen up\\nsay \\\"drawn\\\"\\ndone\\n\"}\n\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_draw_done\",\"status\":\"completed\",\"usage\":{\"input_tokens\":120,\"output_tokens\":15}}}\n\n"));

        using var drawTerra = CreateTerra(new ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>>(), NullTelemetrySink.Instance, req =>
        {
            drawBodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return drawQueue.TryDequeue(out var fn) ? fn(req) : throw new InvalidOperationException("Unexpected extra call");
        });
        using var drawSession = CreateSession(drawTerra, new FakeDesktop(), NullTelemetrySink.Instance);
        var rDraw = await drawSession.SubmitTurnAsync("Draw a line", fromVoice: false);
        bool preservedCommittedPrefix = drawBodies.Count == 2 &&
                                        drawBodies[1].Contains("ink pen down 100 100", StringComparison.Ordinal);

        check(rDraw.Completed && rDraw.FinalSay == "drawn" && preservedCommittedPrefix,
            $"v1.69 #179: non-hard OutputLimit with committed drawing stroke preserves committed prefix and continues cleanly (calls={drawBodies.Count})");
    }

    private static async Task TestSpeculativeHardStopNoRetryAndBudgetSummaryAsync(Action<bool, string> check)
    {
        // 1. Unpromoted speculative hits HTTP 400 content_filter -> matching Final MUST NOT re-send formal turn (1 HTTP call total)!
        int httpCalls = 0;
        var specStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var terra = CreateTerra(new ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>>(), NullTelemetrySink.Instance, _ =>
        {
            Interlocked.Increment(ref httpCalls);
            specStarted.TrySetResult();
            var resp = new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    "{\"error\":{\"code\":\"content_filter\",\"innererror\":{\"code\":\"ResponsibleAIPolicyViolation\"}}}",
                    Encoding.UTF8, "application/json")
            };
            return resp;
        });

        using (var session = CreateSession(terra, new FakeDesktop(), NullTelemetrySink.Instance, maxSteps: 2))
        {
            session.OnVoiceSessionStarted();
            session.OnVoiceSpeechStarted("u_spec_filt");
            var metrics = new SpeechUtteranceMetrics(0.08, 0.04, 450, 15);
            session.OnVoiceStablePartialTranscript("Open secret page", metrics, "u_spec_filt");
            session.OnVoiceSpeechStopped(metrics, "u_spec_filt");
            await specStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(80); // let speculative HTTP 400 settle before Final promotion

            var voiceReport = await session.HandleVoiceFinalTranscriptAsync("Open secret page", metrics, "u_spec_filt");
            check(voiceReport is { Completed: false, StopReason: "filtered" } &&
                  voiceReport.FinalSay == ResponseSafetyHelper.SafetyFilteredNoticeZh &&
                  Volatile.Read(ref httpCalls) == 1,
                $"v1.69 #179: unpromoted speculative hard-stop returns Chinese safety notice and NEVER falls back to duplicate formal retry (calls={httpCalls}, stop={voiceReport?.StopReason})");
        }

        // 2. Budget summary path hits Filtered -> emits SafetyFilteredNoticeZh and never leaks raw refusal text!
        int stepCalls = 0;
        var budgetModel = new DelegateModelClient((req, onDelta, gen, ct) =>
        {
            stepCalls++;
            if (stepCalls == 1)
            {
                onDelta("sleep 10\n");
                return Task.FromResult(new ModelTurnOutcome("sleep 10\n", "r1", "completed", true, ResponseGeneration: gen));
            }
            onDelta("I'm sorry, I cannot comply.");
            var filtMeta = new ResponseTerminalMetadata(Outcome: ResponseOutcomeKind.Filtered, ReasonDetail: "content_filter");
            return Task.FromResult(new ModelTurnOutcome("I'm sorry, I cannot comply.", "r2", "filtered", false, ResponseGeneration: gen, TerminalMetadata: filtMeta));
        });

        using (var budgetSession = CreateSession(budgetModel, new FakeDesktop(), NullTelemetrySink.Instance, maxSteps: 1))
        {
            var rBudget = await budgetSession.SubmitTurnAsync("Run budget", fromVoice: false);
            check(!rBudget.Completed &&
                  rBudget.BudgetExhausted &&
                  rBudget.StopReason == "filtered" &&
                  rBudget.FinalSay == ResponseSafetyHelper.SafetyFilteredNoticeZh,
                $"v1.69 #179: budget summary hard stop emits localized notice and blocks raw English refusal (stop={rBudget.StopReason}, say={rBudget.FinalSay})");
        }
    }

    private static async Task TestPreserveNewerVoiceAndTier1SteeringAndSanitizationAsync(Action<bool, string> check)
    {
        // 1. Non-completed hard-stop preserves newer active voice utterance (VoiceActive=true, State=Listening)!
        var inModel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseModel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new DelegateModelClient(async (req, onDelta, gen, ct) =>
        {
            inModel.TrySetResult();
            await releaseModel.Task.WaitAsync(ct);
            var meta = new ResponseTerminalMetadata(Outcome: ResponseOutcomeKind.Filtered, ReasonDetail: "content_filter");
            return new ModelTurnOutcome(string.Empty, "r_f", "filtered", false, ResponseGeneration: gen, TerminalMetadata: meta);
        });

        using var session = CreateSession(model, new FakeDesktop(), NullTelemetrySink.Instance);
        session.OnVoiceSessionStarted();
        var turnTask = session.SubmitTurnAsync("Old prompt", fromVoice: false);
        await inModel.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Newer speech begins while turn is in flight!
        session.OnVoiceSpeechStarted("u_newer_169");
        releaseModel.TrySetResult();
        var report = await turnTask.WaitAsync(TimeSpan.FromSeconds(2));

        check(!report.Completed &&
              report.StopReason == "filtered" &&
              session.Snapshot.VoiceActive &&
              session.Snapshot.State == AgentSessionState.Listening,
            $"v1.69 #179: non-completed CompleteTurn preserves newer active speech (VoiceActive={session.Snapshot.VoiceActive}, State={session.Snapshot.State})");

        // 2. Tier-1 system prompt includes ## Voice steering & telemetry sanitization strips CR/LF and clamps to 300 chars!
        string sysPrompt = SkydiveWireProtocol.Default.BuildSystemPrompt(["click", "say", "done"], 1280, 720);
        string dirty = new string('x', 350) + "\r\nINJECTED\tLINE";
        string clean = ResponseSafetyHelper.SanitizeTelemetryString(dirty);

        check(sysPrompt.Contains("## Voice steering", StringComparison.Ordinal) &&
              sysPrompt.Contains("Update: voice_steering", StringComparison.Ordinal) &&
              clean.Length == 300 &&
              !clean.Contains('\r') &&
              !clean.Contains('\n'),
            $"v1.69 #179: Tier-1 prompt includes ## Voice steering and SanitizeTelemetryString strips CR/LF & clamps to 300 chars (len={clean.Length})");
    }

    private static async Task TestRound1HardeningRegressionsAsync(Action<bool, string> check)
    {
        // 1. Codex P1 #1 & #3: Terminal-only output_text with content_filters[].results.<cat>.filtered=true or root-level enforcement NEVER invokes onTextDelta!
        var queue = new ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>>();
        queue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.completed\",\"content_filters\":[{\"source_type\":\"completion\",\"results\":{\"self_harm\":{\"filtered\":true}}}]," +
            "\"response\":{\"id\":\"resp_nested_1\",\"status\":\"completed\"," +
            "\"content_filters\":[{\"blocked\":false,\"content_filter_results\":{\"jailbreak\":{\"filtered\":false,\"detected\":true}}}]," +
            "\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"click 100 100\\n\"}]}]}}\n\n"));

        // 2. Codex P1 #2: response.refusal.delta followed by response.cancelled OR rate-limit error stays Refused and NEVER retries!
        int refusalCalls = 0;
        queue.Enqueue(_ =>
        {
            refusalCalls++;
            return MakeSseResponse(
                "data: {\"type\":\"response.refusal.delta\",\"delta\":\"Cannot comply\"}\n\n" +
                "data: {\"type\":\"response.cancelled\",\"response\":{\"id\":\"resp_ref_can\",\"status\":\"cancelled\"}}\n\n");
        });
        queue.Enqueue(_ =>
        {
            refusalCalls++;
            return MakeSseResponse(
                "data: {\"type\":\"response.refusal.delta\",\"delta\":\"Cannot comply\"}\n\n" +
                "data: {\"type\":\"error\",\"error\":{\"code\":\"rate_limit_exceeded\",\"message\":\"Too many requests\"}}\n\n");
        });

        using (var terra = CreateTerra(queue, NullTelemetrySink.Instance))
        {
            int deltaCount = 0;
            var oNested = await terra.StreamTurnAsync(new ModelTurnRequest("sys", "q", [], false), _ => deltaCount++, CancellationToken.None);
            var oRefCan = await terra.StreamTurnAsync(new ModelTurnRequest("sys", "q2", [], false), _ => { }, CancellationToken.None);
            var oRefErr = await terra.StreamTurnAsync(new ModelTurnRequest("sys", "q3", [], false), _ => { }, CancellationToken.None);

            check(oNested.TerminalMetadata?.Outcome == ResponseOutcomeKind.Filtered &&
                  deltaCount == 0 &&
                  string.IsNullOrEmpty(oNested.FullText),
                $"v1.69 R2 (P1 #1/#3): nested results.filtered + root merge classifies Filtered and invokes 0 text deltas (outcome={oNested.TerminalMetadata?.Outcome}, deltas={deltaCount})");

            check(oRefCan.TerminalMetadata?.Outcome == ResponseOutcomeKind.Refused &&
                  oRefErr.TerminalMetadata?.Outcome == ResponseOutcomeKind.Refused &&
                  refusalCalls == 2,
                $"v1.69 R2 (P1 #2): refusal.delta + cancelled/rate-limit error preserves Refused with zero retries (can={oRefCan.TerminalMetadata?.Outcome}, err={oRefErr.TerminalMetadata?.Outcome}, calls={refusalCalls})");
        }

        // 3. Codex P1 #7: say + done + non-hard response.incomplete (0 real actions) NEVER reports Completed == true!
        int metaIncCalls = 0;
        var metaIncModel = new DelegateModelClient((req, onDelta, gen, ct) =>
        {
            metaIncCalls++;
            onDelta("say \"Maybe done\"\ndone\n");
            return Task.FromResult(new ModelTurnOutcome(
                "say \"Maybe done\"\ndone\n",
                $"r_mi_{metaIncCalls}",
                "incomplete",
                CompletedCleanly: false,
                ResponseGeneration: gen,
                TerminalMetadata: new ResponseTerminalMetadata(
                    Outcome: ResponseOutcomeKind.OutputLimit,
                    IncompleteReason: "max_output_tokens",
                    UsagePresent: true,
                    InputTokensPresent: true,
                    OutputTokensPresent: true,
                    InputTokens: 50,
                    OutputTokens: 12)));
        });
        using (var metaIncSession = CreateSession(metaIncModel, new FakeDesktop(), NullTelemetrySink.Instance, maxSteps: 4))
        {
            var rMetaInc = await metaIncSession.SubmitTurnAsync("Do task", fromVoice: false);
            check(!rMetaInc.Completed &&
                  rMetaInc.StopReason == "incomplete_response" &&
                  metaIncCalls == 3,
                $"v1.69 R2 (P1 #7): zero-action say+done response.incomplete never reports Completed=true and bounds retries to 3 calls (completed={rMetaInc.Completed}, stop={rMetaInc.StopReason}, calls={metaIncCalls})");
        }

        // 4. Codex P2 #3: Narrowed refusal buffer gives 0ms latency on "I can open Settings" / "I'm opening Chrome" and FIFO order on line 2 partial!
        var fifoNarrations = new List<string>();
        var fifoModel = new DelegateModelClient((req, onDelta, gen, ct) =>
        {
            onDelta("I'm sorry, but I can't do step one.\n");
            onDelta("正在改为第二步");
            onDelta("\nsay \"ok\"\ndone\n");
            return Task.FromResult(new ModelTurnOutcome(
                "I'm sorry, but I can't do step one.\n正在改为第二步\nsay \"ok\"\ndone\n",
                "r_fifo", "completed", true, ResponseGeneration: gen));
        });
        using (var fifoSession = CreateSession(fifoModel, new FakeDesktop(), NullTelemetrySink.Instance))
        {
            fifoSession.NarrationUpdated += ev => fifoNarrations.Add(ev.Text);
            _ = await fifoSession.SubmitTurnAsync("fifo", fromVoice: false);
        }
        int idxLine1 = fifoNarrations.FindIndex(t => t.Contains("I'm sorry, but I can't", StringComparison.Ordinal));
        int idxLine2 = fifoNarrations.FindIndex(t => t.Contains("正在改为第二步", StringComparison.Ordinal));
        check(!ResponseSafetyHelper.ShouldHoldRefusalProsePreview("I can open Settings") &&
              !ResponseSafetyHelper.ShouldHoldRefusalProsePreview("I'm opening Chrome") &&
              idxLine1 >= 0 && idxLine2 > idxLine1,
            $"v1.69 R2 (P2 #3): narrowed refusal buffer lets 'I can open Settings'/'I'm opening Chrome' stream immediately and preserves FIFO line 1 -> line 2 narration (idx1={idxLine1}, idx2={idxLine2})");

        // 5. Codex P2 #2: Incomplete budget summary rolls back zero-action generation & does not emit cached partial say!
        int budStep = 0;
        bool rolledBackBudgetSummary = false;
        var budIncModel = new TrackingRollbackModel((req, onDelta, gen, ct) =>
        {
            budStep++;
            if (budStep == 1)
            {
                onDelta("sleep 10\n");
                return Task.FromResult(new ModelTurnOutcome("sleep 10\n", "r_b1", "completed", true, ResponseGeneration: gen));
            }
            onDelta("say \"Partial truncated\"\n");
            return Task.FromResult(new ModelTurnOutcome(
                "say \"Partial truncated\"\n",
                "r_b2",
                "incomplete",
                CompletedCleanly: false,
                ResponseGeneration: gen,
                TerminalMetadata: new ResponseTerminalMetadata(Outcome: ResponseOutcomeKind.OutputLimit, IncompleteReason: "max_output_tokens")));
        }, onRollback: _ => { rolledBackBudgetSummary = true; return true; });
        using (var budIncSession = CreateSession(budIncModel, new FakeDesktop(), NullTelemetrySink.Instance, maxSteps: 1))
        {
            var rBudInc = await budIncSession.SubmitTurnAsync("Budget inc", fromVoice: false);
            check(!rBudInc.Completed &&
                  rBudInc.BudgetExhausted &&
                  rolledBackBudgetSummary &&
                  rBudInc.FinalSay == ResponseSafetyHelper.IncompleteResponseNoticeZh,
                $"v1.69 R2 (P2 #2): incomplete budget summary rolls back zero-action generation and withholds partial say (rb={rolledBackBudgetSummary}, say={rBudInc.FinalSay})");
        }

        // 6. Codex P2 #1: RollbackUncommittedZeroActionGeneration rejects stale generation after CancelInFlightTurn!
        var staleQueue = new ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>>();
        staleQueue.Enqueue(_ => MakeSseResponse(
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Working.\\n\"}\n\n" +
            "data: {\"type\":\"response.incomplete\",\"response\":{\"id\":\"resp_stale\",\"status\":\"incomplete\",\"incomplete_details\":{\"reason\":\"max_output_tokens\"},\"usage\":{\"input_tokens\":50,\"output_tokens\":5}}}\n\n"));
        using (var staleTerra = CreateTerra(staleQueue, NullTelemetrySink.Instance))
        {
            var oInc = await staleTerra.StreamTurnAsync(new ModelTurnRequest("sys", "stale", [], false), _ => { }, CancellationToken.None);
            staleTerra.CancelInFlightTurn();
            bool rejectedAfterCancel = !staleTerra.RollbackUncommittedZeroActionGeneration(oInc.ResponseGeneration);
            check(rejectedAfterCancel, "v1.69 R2 (P2 #1): RollbackUncommittedZeroActionGeneration rejects stale generation after CancelInFlightTurn");
        }

        // 7. Codex P1 #4 + Grok P1 #1: AwaitingAdoption hard stop skips PostPromoteDeltas replay & post-promote context mismatch NEVER re-POSTs!
        var allowHardStopStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int awaitingCalls = 0;
        using (var awaitingTerra = CreateTerra(new ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>>(), NullTelemetrySink.Instance, _ =>
        {
            Interlocked.Increment(ref awaitingCalls);
            var pipe = new PipedSseStream(streamStarted, allowHardStopStream);
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(pipe)
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return resp;
        }))
        {
            Guid? specId = await awaitingTerra.StartSpeculativeResponseAsync(
                new ModelTurnRequest("sys", "dangerous prompt", [], false), CancellationToken.None);
            await streamStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(40);
            var promo = await awaitingTerra.PromoteSpeculativeResponseAsync(specId!.Value, CancellationToken.None);
            allowHardStopStream.TrySetResult(); // delivers post-promote delta + content_filter hard stop during AwaitingAdoption!
            await Task.Delay(80);
            var liveMeta = awaitingTerra.TryGetPromotedSpeculativeTerminalMetadata(specId.Value, promo.Snapshot!.ResponseGeneration);
            int replayedDeltas = 0;
            bool confirmed = awaitingTerra.TryConfirmPromotedSpeculativeAdoption(promo.Snapshot.ResponseGeneration!.Value);
            var finalOut = await awaitingTerra.AwaitPromotedSpeculativeResponseAsync(
                specId.Value, _ => replayedDeltas++, promo.Snapshot.ResponseGeneration, CancellationToken.None);
            check(promo.Promoted &&
                  confirmed &&
                  liveMeta is { Outcome: ResponseOutcomeKind.Filtered, IsHardSafetyOrZeroUsageStop: true } &&
                  finalOut.IsHardSafetyOrZeroUsageStop &&
                  replayedDeltas == 0 &&
                  awaitingCalls == 1,
                $"v1.69 R2 (P1 #4): AwaitingAdoption hard stop is readable atomically and skips PostPromoteDeltas replay (live={liveMeta?.Outcome}, deltas={replayedDeltas}, calls={awaitingCalls})");
        }

        // 8. Codex R2 P1 #2: SteeringInbox.RebindInFlightGeneration rebinds B without absorbing new pending C, and ACK clears only B!
        {
            var inbox = new SteeringInbox();
            inbox.Enqueue(new SteeringInboxItem("uB", "Steer B"), SteeringFragment.Redirect, 1.0, () => true);
            var deliveredB = inbox.Deliver(forGeneration: 10);
            inbox.Enqueue(new SteeringInboxItem("uC", "Steer C"), SteeringFragment.Redirect, 2.0, () => true);
            inbox.RebindInFlightGeneration(newGeneration: 11);
            string? ackOld = inbox.Acknowledge(forGeneration: 10);
            string? ackNew = inbox.Acknowledge(forGeneration: 11);
            var deliveredC = inbox.Deliver(forGeneration: 12);
            check(deliveredB.Count == 1 &&
                  ackOld is null &&
                  ackNew == "Steer B" &&
                  deliveredC.Count == 1 &&
                  deliveredC[0].Text == "Steer C",
                "v1.69 R3 (P1 #2): SteeringInbox.RebindInFlightGeneration rebinds in-flight batch without absorbing new pending items");
        }

        // 9. Codex R2 P1 #3: Failed zero-action incomplete (DesktopControlEnabled=false, MaxStepsPerTurn=0) is strictly capped at 3 calls!
        {
            int failIncCalls = 0;
            var failIncModel = new DelegateModelClient((req, onDelta, gen, ct) =>
            {
                failIncCalls++;
                onDelta("press return\ndone\n");
                return Task.FromResult(new ModelTurnOutcome(
                    "press return\ndone\n",
                    $"r_fi_{failIncCalls}",
                    "incomplete",
                    CompletedCleanly: false,
                    ResponseGeneration: gen,
                    TerminalMetadata: new ResponseTerminalMetadata(
                        Outcome: ResponseOutcomeKind.OutputLimit,
                        IncompleteReason: "max_output_tokens",
                        UsagePresent: true,
                        InputTokensPresent: true,
                        OutputTokensPresent: true,
                        InputTokens: 40,
                        OutputTokens: 10)));
            });
            using var failIncSession = CreateSession(failIncModel, new FakeDesktop(), NullTelemetrySink.Instance, maxSteps: 0);
            failIncSession.DesktopControlEnabled = false;
            var rFailInc = await failIncSession.SubmitTurnAsync("Press enter", fromVoice: false);
            check(!rFailInc.Completed &&
                  rFailInc.StopReason == "incomplete_response" &&
                  failIncCalls == 3,
                $"v1.69 R3 (P1 #3): failed zero-action incomplete with unlimited MaxStepsPerTurn is strictly bounded to 3 calls (completed={rFailInc.Completed}, stop={rFailInc.StopReason}, calls={failIncCalls})");
        }

        // 10. Codex R2 P1 #4 & P2 #1: Stale AbortSpeculativePromotionAsync does NOT clear another generation's zero-action rollback!
        {
            var qStaleAbort = new ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>>();
            qStaleAbort.Enqueue(_ => MakeSseResponse(
                "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Thinking.\\n\"}\n\n" +
                "data: {\"type\":\"response.incomplete\",\"response\":{\"id\":\"resp_keep_rb\",\"status\":\"incomplete\",\"incomplete_details\":{\"reason\":\"max_output_tokens\"},\"usage\":{\"input_tokens\":30,\"output_tokens\":5}}}\n\n"));
            using var tStale = CreateTerra(qStaleAbort, NullTelemetrySink.Instance);
            var oKeep = await tStale.StreamTurnAsync(new ModelTurnRequest("sys", "keep", [], false), _ => { }, CancellationToken.None);
            var staleMeta = await tStale.AbortSpeculativePromotionWithMetadataAsync(Guid.NewGuid(), responseGeneration: 99999);
            bool stillRolledBack = tStale.RollbackUncommittedZeroActionGeneration(oKeep.ResponseGeneration);
            check(staleMeta is null && stillRolledBack,
                "v1.69 R3 (P2 #1): stale AbortSpeculativePromotionAsync is a no-op and preserves active zero-action rollback record");
        }

        // 11. Codex R2 P2 #2: Mixed content_filters entry with both results map AND direct sibling filtered category merges both!
        {
            var qMix = new ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>>();
            qMix.Enqueue(_ => MakeSseResponse(
                "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_mix\",\"status\":\"completed\"," +
                "\"content_filters\":[{\"results\":{\"jailbreak\":{\"filtered\":false,\"detected\":true}},\"violence\":{\"filtered\":true}}]," +
                "\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"ok\"}]}]}}\n\n"));
            using var tMix = CreateTerra(qMix, NullTelemetrySink.Instance);
            int mixDeltas = 0;
            var oMix = await tMix.StreamTurnAsync(new ModelTurnRequest("sys", "mix", [], false), _ => mixDeltas++, CancellationToken.None);
            check(oMix.TerminalMetadata?.Outcome == ResponseOutcomeKind.Filtered && mixDeltas == 0,
                $"v1.69 R3 (P2 #2): mixed results + sibling category content_filters classifies Filtered with 0 deltas (outcome={oMix.TerminalMetadata?.Outcome}, deltas={mixDeltas})");
        }

        // 12. Codex R3 P1 #4: UnactedVoiceBuffer.RemoveUtteranceIds removes hard-stopped predecessors P+A while keeping newer B intact!
        {
            var buf = new UnactedVoiceFragmentBuffer();
            var t0 = DateTimeOffset.UtcNow;
            buf.Record("Prefix P", t0, t0, "u_P");
            buf.Record("Newer B", t0, t0, "u_B");
            int removed = buf.RemoveUtteranceIds(new HashSet<string>(StringComparer.Ordinal) { "u_P", "u_A" });
            check(removed == 1 && buf.Count == 1 && buf.Entries[0].UtteranceId == "u_B",
                $"v1.69 R4 (P1 #4): UnactedVoiceBuffer.RemoveUtteranceIds drops consumed P/A while preserving newer B (removed={removed}, count={buf.Count})");
        }

        // 13. Codex R3 P1 #3: Failed zero-action incomplete with stuck held key fails closed on step 1 (NEVER retries with held Ctrl)!
        {
            int stuckFailCalls = 0;
            var stuckDesk = new FakeDesktop { FailReleaseHeldInputs = true };
            stuckDesk.SimulateHeld("ctrl");
            var stuckFailModel = new DelegateModelClient((req, onDelta, gen, ct) =>
            {
                stuckFailCalls++;
                onDelta("press return\ndone\n");
                return Task.FromResult(new ModelTurnOutcome(
                    "press return\ndone\n",
                    $"r_sf_{stuckFailCalls}",
                    "incomplete",
                    CompletedCleanly: false,
                    ResponseGeneration: gen,
                    TerminalMetadata: new ResponseTerminalMetadata(Outcome: ResponseOutcomeKind.OutputLimit, IncompleteReason: "max_output_tokens")));
            });
            using var stuckFailSession = CreateSession(stuckFailModel, stuckDesk, NullTelemetrySink.Instance, maxSteps: 4);
            stuckFailSession.DesktopControlEnabled = false;
            var rStuckFail = await stuckFailSession.SubmitTurnAsync("Press enter stuck", fromVoice: false);
            check(!rStuckFail.Completed &&
                  rStuckFail.StopReason == "held_input_release_failed" &&
                  stuckFailCalls == 1,
                $"v1.69 R4 (P1 #3): failed zero-action incomplete with stuck held key fails closed on call 1 without retrying (stop={rStuckFail.StopReason}, calls={stuckFailCalls})");
        }
    }

    private sealed class PipedSseStream : Stream
    {
        private readonly byte[] _chunk1 = Encoding.UTF8.GetBytes("data: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_await\"}}\n\n");
        private readonly byte[] _chunk2 = Encoding.UTF8.GetBytes(
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"click 10 10\\n\"}\n\n" +
            "data: {\"type\":\"response.incomplete\",\"response\":{\"id\":\"resp_await\",\"status\":\"incomplete\",\"incomplete_details\":{\"reason\":\"content_filter\"}}}\n\n");
        private readonly TaskCompletionSource _started;
        private readonly TaskCompletionSource _release;
        private int _stage;

        public PipedSseStream(TaskCompletionSource started, TaskCompletionSource release)
        {
            _started = started;
            _release = release;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_stage == 0)
            {
                _stage = 1;
                _started.TrySetResult();
                _chunk1.CopyTo(buffer);
                return _chunk1.Length;
            }
            if (_stage == 1)
            {
                await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                _stage = 2;
                _chunk2.CopyTo(buffer);
                return _chunk2.Length;
            }
            return 0;
        }
    }

    private static HttpResponseMessage MakeSseResponse(string ssePayload, string? requestId = null)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(ssePayload, Encoding.UTF8, "text/event-stream")
        };
        resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        if (!string.IsNullOrEmpty(requestId))
            resp.Headers.TryAddWithoutValidation("x-request-id", requestId);
        return resp;
    }

    private static TerraResponsesClient CreateTerra(
        ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>> queue,
        ITelemetrySink telemetry,
        Func<HttpRequestMessage, HttpResponseMessage>? customHandler = null)
    {
        var conn = new AzureConnection(
            _ => ValueTask.FromResult("test-token"),
            k => k == SkydiveEnvConfig.AzureEndpointEnvVar ? "https://v169-test.openai.azure.com" : null);
        return new TerraResponsesClient(
            conn,
            new LambdaHttpHandler(req => customHandler is not null
                ? customHandler(req)
                : (queue.TryDequeue(out var fn) ? fn(req) : throw new InvalidOperationException("Unexpected request"))),
            new TerraClientOptions(EnableChaining: true),
            telemetry);
    }

    private static AgentSession CreateSession(
        IAgentModelClient model,
        IDesktopEnvironment desktop,
        ITelemetrySink telemetry,
        int maxSteps = 4) =>
        new(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            new FakeOverlay(),
            telemetry,
            new FakeArchive(),
            new FakeMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                MaxStepsPerTurn = maxSteps,
                SpeculativePartialAsrEnabled = true
            });

    private sealed class LambdaHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class RecordingTelemetry : ITelemetrySink
    {
        private int _seq;
        public ConcurrentQueue<(string Name, int TurnId, Dictionary<string, object?> Fields)> Events { get; } = new();

        public string TelemetryDirectory => string.Empty;
        public int AllocateTurnId() => Interlocked.Increment(ref _seq);
        public string AllocateUtteranceId() => $"u_rec_{Interlocked.Increment(ref _seq)}";
        public string SaveFrame(int turnId, int step, string label, byte[] jpeg) => string.Empty;
        public string? GenerateHtmlReport() => null;
        public void RecordEvent(string eventName, int turnId, IReadOnlyDictionary<string, object?>? fields = null)
        {
            var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (fields is not null)
            {
                foreach (var kv in fields)
                    copy[kv.Key] = kv.Value;
            }
            Events.Enqueue((eventName, turnId, copy));
        }
    }

    private sealed class DelegateModelClient(
        Func<ModelTurnRequest, Action<string>, ulong?, CancellationToken, Task<ModelTurnOutcome>> handler) : IAgentModelClient
    {
        private ulong _gen;
        public ulong ReserveResponseGeneration() => Interlocked.Increment(ref _gen);
        public void ResetConversation() { }
        public void CancelInFlightTurn() { }
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct) =>
            handler(request, onTextDelta, null, ct);
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, ulong? responseGeneration, CancellationToken ct) =>
            handler(request, onTextDelta, responseGeneration, ct);
    }

    private sealed class TrackingRollbackModel(
        Func<ModelTurnRequest, Action<string>, ulong?, CancellationToken, Task<ModelTurnOutcome>> handler,
        Func<ulong?, bool> onRollback) : IAgentModelClient
    {
        private ulong _gen;
        public ulong ReserveResponseGeneration() => Interlocked.Increment(ref _gen);
        public void ResetConversation() { }
        public void CancelInFlightTurn() { }
        public bool RollbackUncommittedZeroActionGeneration(ulong? expectedGeneration) => onRollback(expectedGeneration);
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct) =>
            handler(request, onTextDelta, null, ct);
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, ulong? responseGeneration, CancellationToken ct) =>
            handler(request, onTextDelta, responseGeneration, ct);
    }

    private sealed class FakeDesktop : IDesktopEnvironment
    {
        private readonly List<string> _held = [];
        private readonly byte[] _jpeg = [0xFF, 0xD8, 0xFF, 0xD9];

        public bool FailReleaseHeldInputs { get; set; }
        public void SimulateHeld(string key) => _held.Add(key);
        public IReadOnlyList<string> HeldInputs => _held;
        public string ActiveAppName => "Notepad";
        public string ActiveWindowTitle => "Untitled";
        public int ActiveExternalProcessId => 4242;
        public nint ActiveExternalWindowHandle => (nint)0x4242;
        public nint ActiveDisplayHandle => (nint)1;
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, _jpeg, 1280, 720, new PixelRect(0, 0, 1920, 1080), 1, 10, "Notepad", "Untitled")
            {
                WindowHandle = (nint)0x4242
            });
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task<int> ReleaseAllHeldInputsAsync()
        {
            if (FailReleaseHeldInputs)
                return Task.FromResult(0);
            int c = _held.Count;
            _held.Clear();
            return Task.FromResult(c);
        }
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class FakeOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class FakeArchive : IScreenArchive
    {
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => 1;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class FakeMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => string.Empty;
    }
}
