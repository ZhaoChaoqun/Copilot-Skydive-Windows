using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Skydive.Core.Tests;

internal static class V165ReplyActionOrderTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestEnvParsingAllAliasesAndWireValues(check);
        TestDualModeSystemPromptContractsAndExampleParseability(check);
        await TestTier1VisualAndRealTurnPromptCachePrefixParityAsync(check);
        await TestSpeculativeBudgetSummaryAndIncompleteNarrationTruncationAsync(check);
    }

    private static void TestEnvParsingAllAliasesAndWireValues(Action<bool, string> check)
    {
        string[] replyAliases = ["reply_before_action", "reply-before-action", "reply_first", "reply-first", "reply", "  REPLY-FIRST  "];
        string[] actionAliases = ["action_before_reply", "action-before-reply", "action_first", "action-first", "action", "  Action_Before_Reply "];
        string?[] fallbacks = [null, "", "   ", "invalid_order", "true", "1"];

        bool replyOk = replyAliases.All(a =>
            SkydiveEnvConfig.ResolveReplyActionOrder(k => k == SkydiveEnvConfig.ReplyActionOrderEnvVar ? a : null) ==
            ReplyActionOrder.ReplyBeforeAction);
        bool actionOk = actionAliases.All(a =>
            SkydiveEnvConfig.ResolveReplyActionOrder(k => k == SkydiveEnvConfig.ReplyActionOrderEnvVar ? a : null) ==
            ReplyActionOrder.ActionBeforeReply);
        bool fallbackOk = fallbacks.All(a =>
            SkydiveEnvConfig.ResolveReplyActionOrder(k => k == SkydiveEnvConfig.ReplyActionOrderEnvVar ? a : null) ==
            ReplyActionOrder.ActionBeforeReply);
        bool wireOk = ReplyActionOrder.ActionBeforeReply.ToWireValue() == "action_before_reply" &&
                      ReplyActionOrder.ReplyBeforeAction.ToWireValue() == "reply_before_action";
        bool terraEnvOk =
            TerraClientOptions.FromEnvironment(envReader: _ => null).ReplyActionOrder == ReplyActionOrder.ActionBeforeReply &&
            TerraClientOptions.FromEnvironment(envReader: k => k == SkydiveEnvConfig.ReplyActionOrderEnvVar ? "reply_first" : null).ReplyActionOrder == ReplyActionOrder.ReplyBeforeAction;

        check(replyOk && actionOk && fallbackOk && wireOk && terraEnvOk,
            "v1.65 #175: SKYDIVE_REPLY_ACTION_ORDER parses all 10 aliases, handles case/whitespace, falls back safely, and wires TerraClientOptions.FromEnvironment");
    }

    private static void TestDualModeSystemPromptContractsAndExampleParseability(Action<bool, string> check)
    {
        var wire = SkydiveWireProtocol.Default;
        string omitted = wire.BuildSystemPrompt(wire.SupportedToolNames, 1056, 594);
        string actionPrompt = wire.BuildSystemPrompt(
            wire.SupportedToolNames, 1056, 594, null, null, null, false, ReplyActionOrder.ActionBeforeReply);
        string replyPrompt = wire.BuildSystemPrompt(
            wire.SupportedToolNames, 1056, 594, null, null, null, false, ReplyActionOrder.ReplyBeforeAction);

        bool defaultByteIdentical = string.Equals(omitted, actionPrompt, StringComparison.Ordinal);

        string actionExamples = actionPrompt[actionPrompt.IndexOf("Examples:", StringComparison.Ordinal)..];
        string replyExamples = replyPrompt[replyPrompt.IndexOf("Examples:", StringComparison.Ordinal)..];

        // Action-before-reply checks
        bool actionModeOk =
            actionPrompt.Contains("- Action-first & brief progress narration:", StringComparison.Ordinal) &&
            actionExamples.Contains("Launch Calculator (actions first, optional narration on its own line after batch, continue — no `done`):", StringComparison.Ordinal) &&
            actionExamples.IndexOf("hotkey search", StringComparison.Ordinal) < actionExamples.IndexOf("Opening Calculator.", StringComparison.Ordinal);

        // Reply-before-action checks (uses Windows `done`, preserves #167 multiline `ink text1` and Direct action first!)
        bool replyModeOk =
            replyPrompt.Contains("- Brief progress narration: put any brief natural-language progress narration on its own separate line followed by a newline (\\n) before the first command", StringComparison.Ordinal) &&
            !replyPrompt.Contains("- Action-first & brief progress narration:", StringComparison.Ordinal) &&
            replyExamples.Contains("Launch Calculator (continue — no `done`):", StringComparison.Ordinal) &&
            replyExamples.IndexOf("Opening Calculator.", StringComparison.Ordinal) < replyExamples.IndexOf("hotkey search", StringComparison.Ordinal) &&
            replyPrompt.Contains("ink text1 white 20 400,130:Tomorrow's schedule:\\n10:00 Design sync\\n14:30 Project review", StringComparison.Ordinal) &&
            replyPrompt.Contains("- Direct action first:", StringComparison.Ordinal);

        // Both Launch Calculator examples parse cleanly through SkydiveWireStreamParser!
        var pAction = wire.CreateResilientStreamParser();
        var actionCmds = pAction.Feed("hotkey search\nsleep 250\ntext Calculator\npress return\nsleep 800\nOpening Calculator.\n").Concat(pAction.Finish()).ToList();
        var pReply = wire.CreateResilientStreamParser();
        var replyCmds = pReply.Feed("Opening Calculator.\nhotkey search\nsleep 250\ntext Calculator\npress return\nsleep 800\n").Concat(pReply.Finish()).ToList();

        bool examplesParseOk =
            actionCmds.Count == 6 &&
            actionCmds[0].Action is HotkeyAction &&
            actionCmds[^1].Action is ProseNarrationAction &&
            replyCmds.Count == 6 &&
            replyCmds[0].Action is ProseNarrationAction &&
            replyCmds[1].Action is HotkeyAction;

        check(defaultByteIdentical && actionModeOk && replyModeOk && examplesParseOk,
            "v1.65 #175: Default action_before_reply is byte-identical, reply_before_action toggles only narration bullet & example while preserving #167/#173 and parser compatibility");
    }

    private static async Task TestTier1VisualAndRealTurnPromptCachePrefixParityAsync(Action<bool, string> check)
    {
        string tempVfsDir = Path.Combine(Path.GetTempPath(), $"skydive-v165-vfs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempVfsDir);
        try
        {
            var vfs = new VFSMemoryStore(tempVfsDir);
            vfs.PatchMemory("memory.md", "Prefers dark mode.", "replace");
            var fakeConn = new AzureConnection(
                _ => ValueTask.FromResult("token"),
                k => k == SkydiveEnvConfig.AzureEndpointEnvVar ? "https://myres.openai.azure.com" : null);

            foreach (ReplyActionOrder order in new[] { ReplyActionOrder.ActionBeforeReply, ReplyActionOrder.ReplyBeforeAction })
            {
                var capturedInstructions = new ConcurrentQueue<string>();
                var handler = new InstructionCapturingSseHandler(capturedInstructions);
                using var terra = new TerraResponsesClient(
                    fakeConn,
                    handler,
                    new TerraClientOptions(
                        EnableChaining: true,
                        KvWarmupEnabled: true,
                        VisualKvWarmupEnabled: true,
                        ReplyActionOrder: order),
                    NullTelemetrySink.Instance,
                    vfsMemory: vfs,
                    allowKvWarmupWithCustomHandler: true);

                // Sync geometry to match 1056x594 frame
                _ = terra.SyncPictureGeometry(1056, 594, 1.0, CursorSpeedPreset.Balanced);
                // 1. Tier-1 KV warmup
                TerraKvWarmupOutcome warmup1 = await terra.PrewarmKvCacheAsync();
                // 2. Refresh memory via ResetConversation -> must preserve ReplyActionOrder!
                vfs.PatchMemory("memory.md", "Prefers concise replies.", "replace");
                terra.ResetConversation();
                _ = terra.SyncPictureGeometry(1056, 594, 1.0, CursorSpeedPreset.Balanced);
                TerraKvWarmupOutcome warmup2 = await terra.PrewarmKvCacheAsync(maxIdleSeconds: 0.0);

                string expectedInstructions = SkydiveWireProtocol.Default.BuildSystemPrompt(
                    SkydiveWireProtocol.Default.SupportedToolNames,
                    1056,
                    594,
                    visibleOverlaysSummary: null,
                    memorySnapshot: vfs.ReadLongTermMemorySnapshotSync(),
                    userCustomInstructions: null,
                    includeVoiceAdmissionRules: false,
                    replyActionOrder: order);

                // 3. Visual KV warmup + real turn through AgentSession with exact same ReplyActionOrder
                var desktop = new StubDesktop();
                using var session = new AgentSession(
                    terra,
                    SkydiveWireProtocol.Default,
                    desktop,
                    new StubOverlay(),
                    NullTelemetrySink.Instance,
                    new StubArchive(),
                    vfs,
                    new AgentSessionOptions
                    {
                        EnableInterCommandPacing = false,
                        EnableAutoCaptureOnTurnStart = true,
                        VisualKvWarmupEnabled = true,
                        ReplyActionOrder = order,
                        SpeakerAdmissionMode = SpeakerAdmissionRuntimeMode.Shadow
                    });
                TerraKvWarmupOutcome visualWarmup = await terra.PrewarmVisualKvCacheAsync(
                    [0xFF, 0xD8, 0xFF, 0xD9],
                    frameHash: "h1",
                    instructions: expectedInstructions);
                var turnReport = await session.SubmitTurnAsync("Check screen", fromVoice: false);

                string[] sent = capturedInstructions.ToArray();
                // sent[0] = first Tier-1 warmup (old memory), sent[1] = post-reset Tier-1 warmup (new memory),
                // sent[2] = visual KV warmup, sent[3] = real turn!
                bool prefixParity =
                    warmup1 == TerraKvWarmupOutcome.Warmed &&
                    warmup2 == TerraKvWarmupOutcome.Warmed &&
                    visualWarmup == TerraKvWarmupOutcome.Warmed &&
                    turnReport.Completed &&
                    sent.Length >= 4 &&
                    string.Equals(sent[1], expectedInstructions, StringComparison.Ordinal) &&
                    string.Equals(sent[2], expectedInstructions, StringComparison.Ordinal) &&
                    string.Equals(sent[3], expectedInstructions, StringComparison.Ordinal);

                check(prefixParity,
                    $"v1.65 #175: Byte-for-byte Prompt Cache instructions parity across Tier-1 warmup, ResetConversation refresh, Visual KV warmup, and real turn ({order.ToWireValue()}; w1={warmup1}, w2={warmup2}, vis={visualWarmup}, sent={sent.Length}, eq1={(sent.Length > 1 && sent[1] == expectedInstructions)}, eq2={(sent.Length > 2 && sent[2] == expectedInstructions)}, eq3={(sent.Length > 3 && sent[3] == expectedInstructions)})");
            }
        }
        finally
        {
            try { Directory.Delete(tempVfsDir, recursive: true); } catch { }
        }
    }

    private static async Task TestSpeculativeBudgetSummaryAndIncompleteNarrationTruncationAsync(Action<bool, string> check)
    {
        // 1. Speculative turn & budget summary both preserve ReplyActionOrder.ReplyBeforeAction!
        var seenInstructions = new ConcurrentQueue<string>();
        var budgetModel = new ScriptedOutcomeModel(
            (req, _) =>
            {
                seenInstructions.Enqueue(req.Instructions);
                return Task.FromResult(new ModelTurnOutcome("Opening window.\nmove 10,10\nclick\n", null, "completed", true, null, 1));
            },
            (req, _) =>
            {
                seenInstructions.Enqueue(req.Instructions);
                return Task.FromResult(new ModelTurnOutcome("say \"Summary\"\ndone\n", null, "completed", true, null, 2));
            });

        using (var budgetSession = new AgentSession(
            budgetModel,
            SkydiveWireProtocol.Default,
            new StubDesktop(),
            new StubOverlay(),
            NullTelemetrySink.Instance,
            new StubArchive(),
            new StubMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                MaxStepsPerTurn = 1,
                ReplyActionOrder = ReplyActionOrder.ReplyBeforeAction
            }))
        {
            var budgetReport = await budgetSession.SubmitTurnAsync("Do multi-step", fromVoice: false);
            string[] insts = seenInstructions.ToArray();
            bool budgetOrderPreserved =
                budgetReport.BudgetExhausted &&
                insts.Length == 2 &&
                insts.All(i => i.Contains("- Brief progress narration:", StringComparison.Ordinal) &&
                               !i.Contains("- Action-first & brief progress narration:", StringComparison.Ordinal));
            check(budgetOrderPreserved,
                "v1.65 #175: Real turns and budget-exhaustion summary both preserve ReplyActionOrder.ReplyBeforeAction");
        }

        // 2. Playbook C Codex #4: Under reply_before_action, response.incomplete truncated right after a leading
        //    narration line ("Opening Calculator.\nhotkey sea") MUST NOT falsely return Completed=true!
        //    (a) When continuation budget remains: continues and executes recovered command cleanly!
        var incDesktop = new StubDesktop();
        int incCalls = 0;
        var incRecoverModel = new ScriptedOutcomeModel(
            (_, _) =>
            {
                incCalls++;
                return Task.FromResult(new ModelTurnOutcome("Opening Calculator.\nhotkey sea", null, "incomplete", false, null, 1));
            },
            (req, _) =>
            {
                incCalls++;
                return Task.FromResult(new ModelTurnOutcome(
                    req.UserText.Contains("[INCOMPLETE_RESPONSE]", StringComparison.Ordinal)
                        ? "move 10,10\nclick\n"
                        : "say \"Missing marker\"\ndone\n",
                    null, "completed", true, null, 2));
            },
            (_, _) =>
            {
                incCalls++;
                return Task.FromResult(new ModelTurnOutcome("say \"Recovered\"\ndone\n", null, "completed", true, null, 3));
            });

        bool recoveredContinuationOk;
        string diagInc = string.Empty;
        using (var recSession = new AgentSession(
            incRecoverModel,
            SkydiveWireProtocol.Default,
            incDesktop,
            new StubOverlay(),
            NullTelemetrySink.Instance,
            new StubArchive(),
            new StubMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                MaxStepsPerTurn = 4,
                ReplyActionOrder = ReplyActionOrder.ReplyBeforeAction
            }))
        {
            var r = await recSession.SubmitTurnAsync("Launch calc", fromVoice: false);
            recoveredContinuationOk = r.Completed && r.FinalSay == "Recovered" && incCalls == 3 && incDesktop.ExecutedTools.Contains("click");
            diagInc = $"r1=({r.Completed},{r.FinalSay},{r.StopReason},calls={incCalls},tools={string.Join(',', incDesktop.ExecutedTools)})";
        }

        //    (b) When on final step (MaxStepsPerTurn = 1): fails closed with Completed=false, StopReason="incomplete_response"!
        var incLastStepModel = new ScriptedOutcomeModel(
            (_, _) => Task.FromResult(new ModelTurnOutcome("Opening Calculator.\nhotkey sea", null, "incomplete", false, null, 1)));
        bool finalStepIncompleteFailedClosed;
        using (var lastSession = new AgentSession(
            incLastStepModel,
            SkydiveWireProtocol.Default,
            new StubDesktop(),
            new StubOverlay(),
            NullTelemetrySink.Instance,
            new StubArchive(),
            new StubMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                MaxStepsPerTurn = 1,
                ReplyActionOrder = ReplyActionOrder.ReplyBeforeAction
            }))
        {
            var r = await lastSession.SubmitTurnAsync("Launch calc single step", fromVoice: false);
            finalStepIncompleteFailedClosed = !r.Completed && r.StopReason == "incomplete_response";
            diagInc += $", r2=({r.Completed},{r.StopReason})";
        }

        //    (c) Newline-boundary truncation right after leading narration ("Opening Calculator.\n", empty trailing buffer):
        //        MUST ALSO fail closed / continue rather than falsely completing!
        var incNewlineBoundaryModel = new ScriptedOutcomeModel(
            (_, _) => Task.FromResult(new ModelTurnOutcome("Opening Calculator.\n", null, "incomplete", false, null, 1)));
        bool newlineBoundaryFailedClosed;
        using (var nlSession = new AgentSession(
            incNewlineBoundaryModel,
            SkydiveWireProtocol.Default,
            new StubDesktop(),
            new StubOverlay(),
            NullTelemetrySink.Instance,
            new StubArchive(),
            new StubMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                MaxStepsPerTurn = 1,
                ReplyActionOrder = ReplyActionOrder.ReplyBeforeAction
            }))
        {
            var r = await nlSession.SubmitTurnAsync("Launch calc newline boundary", fromVoice: false);
            newlineBoundaryFailedClosed = !r.Completed && r.StopReason == "incomplete_response";
            diagInc += $", r3=({r.Completed},{r.StopReason})";
        }

        check(recoveredContinuationOk && finalStepIncompleteFailedClosed && newlineBoundaryFailedClosed,
            $"v1.65 #175: response.incomplete with leading narration (mid-command or newline-boundary) never falsely completes ({diagInc})");
    }

    private sealed class InstructionCapturingSseHandler(ConcurrentQueue<string> captured) : HttpMessageHandler
    {
        private int _seq;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            bool isStreaming = true;
            using (var doc = JsonDocument.Parse(body))
            {
                if (doc.RootElement.TryGetProperty("instructions", out var instEl) && instEl.ValueKind == JsonValueKind.String)
                    captured.Enqueue(instEl.GetString() ?? string.Empty);
                if (doc.RootElement.TryGetProperty("stream", out var streamEl) && streamEl.ValueKind == JsonValueKind.False)
                    isStreaming = false;
            }

            int n = Interlocked.Increment(ref _seq);
            if (!isStreaming)
            {
                string json = $"{{\"id\":\"resp_v165_{n}\",\"status\":\"completed\",\"usage\":{{\"input_tokens\":100,\"output_tokens\":1,\"input_tokens_details\":{{\"cached_tokens\":80}}}},\"output\":[]}}";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }

            const string sse =
                "event: response.output_text.delta\n" +
                "data: {\"type\":\"response.output_text.delta\",\"delta\":\"say \\\"OK\\\"\\ndone\\n\"}\n\n" +
                "event: response.completed\n" +
                "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_v165_1\",\"status\":\"completed\",\"usage\":{\"input_tokens\":100,\"output_tokens\":4,\"input_tokens_details\":{\"cached_tokens\":80}},\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"say \\\"OK\\\"\\ndone\\n\"}]}]}}\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse.Replace("resp_v165_1", $"resp_v165_{n}", StringComparison.Ordinal), Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class ScriptedOutcomeModel(params Func<ModelTurnRequest, CancellationToken, Task<ModelTurnOutcome>>[] steps) : IAgentModelClient
    {
        private int _idx;
        public void ResetConversation() { }
        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            int i = Interlocked.Increment(ref _idx) - 1;
            var outcome = i < steps.Length
                ? await steps[i](request, ct).ConfigureAwait(false)
                : new ModelTurnOutcome("done\n", null, "completed", true, null, (ulong)(i + 1));
            onTextDelta(outcome.FullText);
            return outcome;
        }
    }

    private sealed class StubReviewHost : IActionReviewHost
    {
        public Task<ActionReviewTarget?> InspectAsync(WireAction action, CapturedFrame frame, DesktopPixel? clickPixel, LiveFocusIdentity focus, CancellationToken ct) =>
            Task.FromResult<ActionReviewTarget?>(null);
        public Task<bool> ShowAsync(ActionReviewPrompt prompt, Action<Guid, bool> onDecision, CancellationToken ct) => Task.FromResult(true);
        public Task HideAsync(Guid promptId) => Task.CompletedTask;
    }

    private sealed class StubDesktop : IDesktopEnvironment
    {
        public IActionReviewHost? ReviewHost { get; } = new StubReviewHost();
        public ConcurrentQueue<string> ExecutedTools { get; } = new();
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWin";
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1056, 594, new PixelRect(0, 0, 1920, 1080), 1, 10, "TestApp", "TestWin"));
        public async Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            (await CaptureScreenAsync(false, null, ct), false, true);
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            ExecutedTools.Enqueue(command.ToolName);
            return Task.FromResult(ToolExecutionResult.Success("ok"));
        }
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class StubOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) => Task.FromResult(ToolExecutionResult.Success("ok"));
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
        public string PatchMemory(string fileName, string content, string mode) => string.Empty;
    }
}
