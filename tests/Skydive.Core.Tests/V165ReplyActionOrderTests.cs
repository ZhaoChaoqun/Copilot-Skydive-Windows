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
        await TestTier1ResetVisualKvSpeculativeAndFormalPromptCacheParityAsync(check);
        await TestCoreDefaultsInheritanceWithoutPrefixSplitAsync(check);
        await TestBudgetSummaryAndIncompleteNarrationSafetyAsync(check);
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
        var defaultTerraOpts = TerraClientOptions.FromEnvironment(envReader: _ => null);
        var activeReplyTerraOpts = TerraClientOptions.FromEnvironment(envReader: k =>
            k == SkydiveEnvConfig.ReplyActionOrderEnvVar ? "reply_first" :
            k == SkydiveEnvConfig.SpeakerAdmissionModeEnvVar ? "active" : null);
        bool terraEnvOk =
            defaultTerraOpts.ReplyActionOrder == ReplyActionOrder.ActionBeforeReply &&
            !defaultTerraOpts.IncludeVoiceAdmissionRules &&
            activeReplyTerraOpts.ReplyActionOrder == ReplyActionOrder.ReplyBeforeAction &&
            activeReplyTerraOpts.IncludeVoiceAdmissionRules;

        check(replyOk && actionOk && fallbackOk && wireOk && terraEnvOk,
            "v1.65 #175: SKYDIVE_REPLY_ACTION_ORDER parses all 10 aliases, handles case/whitespace, falls back safely, and wires TerraClientOptions.FromEnvironment (including Active voice admission)");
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
            replyPrompt.Contains("ink text1 white 400,130:Tomorrow's schedule:\\n10:00 Design sync\\n14:30 Project review", StringComparison.Ordinal) &&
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

    private static async Task TestTier1ResetVisualKvSpeculativeAndFormalPromptCacheParityAsync(Action<bool, string> check)
    {
        var fakeConn = new AzureConnection(
            _ => ValueTask.FromResult("token"),
            k => k == SkydiveEnvConfig.AzureEndpointEnvVar ? "https://myres.openai.azure.com" : null);

        var cases = new[]
        {
            (Order: ReplyActionOrder.ActionBeforeReply, Admission: SpeakerAdmissionRuntimeMode.Shadow, Label: "action_before_reply/shadow"),
            (Order: ReplyActionOrder.ReplyBeforeAction, Admission: SpeakerAdmissionRuntimeMode.Shadow, Label: "reply_before_action/shadow"),
            (Order: ReplyActionOrder.ReplyBeforeAction, Admission: SpeakerAdmissionRuntimeMode.Active, Label: "reply_before_action/active")
        };

        int defaultWidth = SkydiveEnvConfig.DefaultCaptureMaxWidth;
        int defaultHeight = (int)Math.Round(defaultWidth * 9.0 / 16.0);

        foreach (var tc in cases)
        {
            // Isolated per-case VFS directory so memory mutations never collide across matrix cases.
            string tempVfsDir = Path.Combine(Path.GetTempPath(), $"skydive-v165-vfs-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempVfsDir);
            try
            {
                bool includeVoiceRules = tc.Admission == SpeakerAdmissionRuntimeMode.Active;
                var vfs = new VFSMemoryStore(tempVfsDir);
                vfs.PatchMemory("memory.md", $"Initial memory for {tc.Label}.", "replace");

                var captured = new ConcurrentQueue<CapturedModelRequest>();
                var handler = new InstructionCapturingSseHandler(captured);
                using var terra = new TerraResponsesClient(
                    fakeConn,
                    handler,
                    new TerraClientOptions(
                        EnableChaining: true,
                        KvWarmupEnabled: true,
                        VisualKvWarmupEnabled: true,
                        ReplyActionOrder: tc.Order,
                        IncludeVoiceAdmissionRules: includeVoiceRules),
                    NullTelemetrySink.Instance,
                    vfsMemory: vfs,
                    allowKvWarmupWithCustomHandler: true);

                // 1. Cold Tier-1 KV warmup at default geometry with initial memory.
                TerraKvWarmupOutcome w1 = await terra.PrewarmKvCacheAsync();
                string expectedInit = SkydiveWireProtocol.Default.BuildSystemPrompt(
                    SkydiveWireProtocol.Default.SupportedToolNames,
                    defaultWidth,
                    defaultHeight,
                    visibleOverlaysSummary: null,
                    memorySnapshot: vfs.ReadLongTermMemorySnapshotSync(),
                    userCustomInstructions: null,
                    includeVoiceAdmissionRules: includeVoiceRules,
                    replyActionOrder: tc.Order);

                // 2. Mutate VFS memory and call ResetConversation BEFORE SyncPictureGeometry ->
                //    proves ResetConversation itself preserves ReplyActionOrder and IncludeVoiceAdmissionRules!
                vfs.PatchMemory("memory.md", $"Updated memory for {tc.Label}.", "replace");
                terra.ResetConversation();
                TerraKvWarmupOutcome w2 = await terra.PrewarmKvCacheAsync(maxIdleSeconds: 0.0);
                string expectedAfterReset = SkydiveWireProtocol.Default.BuildSystemPrompt(
                    SkydiveWireProtocol.Default.SupportedToolNames,
                    defaultWidth,
                    defaultHeight,
                    visibleOverlaysSummary: null,
                    memorySnapshot: vfs.ReadLongTermMemorySnapshotSync(),
                    userCustomInstructions: null,
                    includeVoiceAdmissionRules: includeVoiceRules,
                    replyActionOrder: tc.Order);

                // 3. Sync picture geometry to 1600x900 and verify post-sync Tier-1 KV warmup.
                bool geomChanged = terra.SyncPictureGeometryCheckingChange(1600, 900, 1.0, CursorSpeedPreset.Balanced, out _);
                TerraKvWarmupOutcome w3 = await terra.PrewarmKvCacheAsync(maxIdleSeconds: 0.0);
                string expected1600 = SkydiveWireProtocol.Default.BuildSystemPrompt(
                    SkydiveWireProtocol.Default.SupportedToolNames,
                    1600,
                    900,
                    visibleOverlaysSummary: null,
                    memorySnapshot: vfs.ReadLongTermMemorySnapshotSync(),
                    userCustomInstructions: null,
                    includeVoiceAdmissionRules: includeVoiceRules,
                    replyActionOrder: tc.Order);

                // 4. Construct real AgentSession OMITTING ReplyActionOrder (inherits from TerraClientOptions!)
                //    and exercise real Visual KV warmup (OnVoiceSpeechStarted), real Speculative turn
                //    (OnVoiceStablePartialTranscript + OnVoiceSpeechStopped + HandleVoiceFinalTranscriptAsync),
                //    and real Formal turn (SubmitTurnAsync).
                var desktop = new StubDesktop(frameWidth: 1600, frameHeight: 900);
                double monoNow = 100.0;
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
                        SpeculativePartialAsrEnabled = true,
                        SpeakerAdmissionMode = tc.Admission
                    },
                    monotonicNowProvider: () => monoNow);

                session.OnVoiceSessionStarted();
                long? onsetRev = session.OnVoiceSpeechStarted("u_v165");
                await session.PreFetchVoiceFrameAsync(onsetRevision: onsetRev);
                bool visualWarmupDispatched = await WaitUntilAsync(() => captured.Count >= 4, 2000);

                var metrics = new SpeechUtteranceMetrics(0.08, 0.04, 450, 15);
                session.OnVoiceStablePartialTranscript("Check screen", metrics, "u_v165");
                session.OnVoiceSpeechStopped(metrics, "u_v165");
                bool preFinalSpeculationMatchesMode;
                bool finalAdoptedWithoutExtraRequest;
                if (!includeVoiceRules)
                {
                    // Shadow mode MUST dispatch speculative request BEFORE Final arrives, and Final must adopt it (count stays 5).
                    preFinalSpeculationMatchesMode = await WaitUntilAsync(() => captured.Count >= 5, 2000);
                    var voiceReportShadow = await session.HandleVoiceFinalTranscriptAsync("Check screen", metrics, "u_v165");
                    finalAdoptedWithoutExtraRequest = voiceReportShadow is { Completed: true } && captured.Count == 5;
                }
                else
                {
                    // Active speaker admission intentionally suppresses pre-Final speculation until speaker admission completes at Final.
                    await Task.Delay(80);
                    preFinalSpeculationMatchesMode = captured.Count == 4;
                    var voiceReportActive = await session.HandleVoiceFinalTranscriptAsync("Check screen", metrics, "u_v165");
                    finalAdoptedWithoutExtraRequest = voiceReportActive is { Completed: true } && captured.Count == 5;
                }

                var formalReport = await session.SubmitTurnAsync("Check screen again", fromVoice: false);

                CapturedModelRequest[] sent = captured.ToArray();
                bool ok =
                    w1 == TerraKvWarmupOutcome.Warmed &&
                    w2 == TerraKvWarmupOutcome.Warmed &&
                    !geomChanged &&
                    string.Equals(expectedAfterReset, expected1600, StringComparison.Ordinal) &&
                    w3 == TerraKvWarmupOutcome.Warmed &&
                    session.ReplyActionOrder == tc.Order &&
                    visualWarmupDispatched &&
                    preFinalSpeculationMatchesMode &&
                    finalAdoptedWithoutExtraRequest &&
                    formalReport.Completed &&
                    sent.Length == 6 &&
                    !sent[0].IsStreaming && string.Equals(sent[0].Instructions, expectedInit, StringComparison.Ordinal) &&
                    !sent[1].IsStreaming && string.Equals(sent[1].Instructions, expectedAfterReset, StringComparison.Ordinal) &&
                    !sent[2].IsStreaming && string.Equals(sent[2].Instructions, expected1600, StringComparison.Ordinal) &&
                    !sent[3].IsStreaming && sent[3].HasImage && string.Equals(sent[3].Instructions, expected1600, StringComparison.Ordinal) &&
                    sent[4].IsStreaming && string.Equals(sent[4].Instructions, expected1600, StringComparison.Ordinal) &&
                    sent[5].IsStreaming && string.Equals(sent[5].Instructions, expected1600, StringComparison.Ordinal);

                check(ok,
                    $"v1.65 #175: Real end-to-end Prompt Cache prefix parity across Tier-1/Reset/GeomSync/Visual-KV/Voice/Formal ({tc.Label}; sent={sent.Length}, visDispatched={visualWarmupDispatched}, preFinalOk={preFinalSpeculationMatchesMode}, finalOk={finalAdoptedWithoutExtraRequest}, eq0={(sent.Length > 0 && sent[0].Instructions == expectedInit)}, eq1={(sent.Length > 1 && sent[1].Instructions == expectedAfterReset)}, eq2={(sent.Length > 2 && sent[2].Instructions == expected1600)}, vis3={(sent.Length > 3 && !sent[3].IsStreaming && sent[3].HasImage && sent[3].Instructions == expected1600)}, voice4={(sent.Length > 4 && sent[4].IsStreaming && sent[4].Instructions == expected1600)}, formal5={(sent.Length > 5 && sent[5].IsStreaming && sent[5].Instructions == expected1600)})");
            }
            finally
            {
                try { Directory.Delete(tempVfsDir, recursive: true); } catch { }
            }
        }
    }

    private static async Task TestCoreDefaultsInheritanceWithoutPrefixSplitAsync(Action<bool, string> check)
    {
        string? priorOrderEnv = Environment.GetEnvironmentVariable(SkydiveEnvConfig.ReplyActionOrderEnvVar);
        string? priorAdmissionEnv = Environment.GetEnvironmentVariable(SkydiveEnvConfig.SpeakerAdmissionModeEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(SkydiveEnvConfig.ReplyActionOrderEnvVar, "reply_before_action");
            Environment.SetEnvironmentVariable(SkydiveEnvConfig.SpeakerAdmissionModeEnvVar, "active");
            var fakeConn = new AzureConnection(
                _ => ValueTask.FromResult("token"),
                k => k == SkydiveEnvConfig.AzureEndpointEnvVar ? "https://myres.openai.azure.com" : null);
            var captured = new ConcurrentQueue<CapturedModelRequest>();
            var handler = new InstructionCapturingSseHandler(captured);
            using var terra = new TerraResponsesClient(
                fakeConn,
                handler,
                options: null,
                telemetry: NullTelemetrySink.Instance,
                allowKvWarmupWithCustomHandler: true);
            using var session = new AgentSession(
                terra,
                SkydiveWireProtocol.Default,
                new StubDesktop(),
                new StubOverlay(),
                NullTelemetrySink.Instance,
                new StubArchive(),
                new StubMemory(),
                options: null);

            TerraKvWarmupOutcome w = await terra.PrewarmKvCacheAsync();
            var report = await session.SubmitTurnAsync("Ping", fromVoice: false);
            CapturedModelRequest[] sent = captured.ToArray();
            bool dualDefaultOk = w == TerraKvWarmupOutcome.Warmed &&
                      report.Completed &&
                      session.ReplyActionOrder == ReplyActionOrder.ReplyBeforeAction &&
                      session.IsActiveSpeakerAdmissionEnabled &&
                      sent.Length == 2 &&
                      sent[0].Instructions.Contains("- Brief progress narration:", StringComparison.Ordinal) &&
                      sent[0].Instructions.Contains("Voice admission", StringComparison.Ordinal) &&
                      string.Equals(sent[0].Instructions, sent[1].Instructions, StringComparison.Ordinal);

            // Codex R4 P1: Partial TerraClientOptions (e.g. MaxOutputTokens: 512) MUST NOT downgrade env Active or ReplyBeforeAction,
            // and reusing an explicit TerraResponsesClient across sessions MUST NOT leak Session A's override into Session B!
            var partialCaptured = new ConcurrentQueue<CapturedModelRequest>();
            using var partialTerra = new TerraResponsesClient(
                fakeConn,
                new InstructionCapturingSseHandler(partialCaptured),
                options: new TerraClientOptions(MaxOutputTokens: 512),
                telemetry: NullTelemetrySink.Instance,
                allowKvWarmupWithCustomHandler: true);
            using var partialSession = new AgentSession(
                partialTerra,
                SkydiveWireProtocol.Default,
                new StubDesktop(),
                new StubOverlay(),
                NullTelemetrySink.Instance,
                new StubArchive(),
                new StubMemory(),
                options: null);
            TerraKvWarmupOutcome wp = await partialTerra.PrewarmKvCacheAsync();
            var partialReport = await partialSession.SubmitTurnAsync("Ping partial", fromVoice: false);
            CapturedModelRequest[] pSent = partialCaptured.ToArray();
            bool partialOptionsOk =
                wp == TerraKvWarmupOutcome.Warmed &&
                partialReport.Completed &&
                partialSession.ReplyActionOrder == ReplyActionOrder.ReplyBeforeAction &&
                partialSession.IsActiveSpeakerAdmissionEnabled &&
                pSent.Length == 2 &&
                pSent[0].Instructions.Contains("- Brief progress narration:", StringComparison.Ordinal) &&
                pSent[0].Instructions.Contains("Voice admission", StringComparison.Ordinal) &&
                string.Equals(pSent[0].Instructions, pSent[1].Instructions, StringComparison.Ordinal);

            var sharedCaptured = new ConcurrentQueue<CapturedModelRequest>();
            using var sharedTerra = new TerraResponsesClient(
                fakeConn,
                new InstructionCapturingSseHandler(sharedCaptured),
                options: new TerraClientOptions(
                    ReplyActionOrder: ReplyActionOrder.ReplyBeforeAction,
                    IncludeVoiceAdmissionRules: true),
                telemetry: NullTelemetrySink.Instance,
                allowKvWarmupWithCustomHandler: true);
            using (var sessionA = new AgentSession(
                sharedTerra,
                SkydiveWireProtocol.Default,
                new StubDesktop(),
                new StubOverlay(),
                NullTelemetrySink.Instance,
                new StubArchive(),
                new StubMemory(),
                new AgentSessionOptions
                {
                    ReplyActionOrder = ReplyActionOrder.ActionBeforeReply,
                    SpeakerAdmissionMode = SpeakerAdmissionRuntimeMode.Shadow
                }))
            {
                _ = await sessionA.SubmitTurnAsync("Session A override", fromVoice: false);
            }
            using var sessionB = new AgentSession(
                sharedTerra,
                SkydiveWireProtocol.Default,
                new StubDesktop(),
                new StubOverlay(),
                NullTelemetrySink.Instance,
                new StubArchive(),
                new StubMemory(),
                options: null);
            TerraKvWarmupOutcome wb = await sharedTerra.PrewarmKvCacheAsync(maxIdleSeconds: 0.0);
            var repB = await sessionB.SubmitTurnAsync("Session B clean", fromVoice: false);
            CapturedModelRequest[] sSent = sharedCaptured.ToArray();
            bool noCrossSessionPollution =
                wb == TerraKvWarmupOutcome.Warmed &&
                repB.Completed &&
                sessionB.ReplyActionOrder == ReplyActionOrder.ReplyBeforeAction &&
                sessionB.IsActiveSpeakerAdmissionEnabled &&
                sSent.Length == 3 &&
                sSent[1].Instructions.Contains("- Brief progress narration:", StringComparison.Ordinal) &&
                sSent[1].Instructions.Contains("Voice admission", StringComparison.Ordinal) &&
                string.Equals(sSent[1].Instructions, sSent[2].Instructions, StringComparison.Ordinal);

            check(dualDefaultOk && partialOptionsOk && noCrossSessionPollution,
                $"v1.65 #175: Core dual-default, partial TerraClientOptions, and cross-session reuse preserve env/explicit ReplyActionOrder + Active admission without prefix split (dual={dualDefaultOk}, partial={partialOptionsOk}, noLeak={noCrossSessionPollution})");
        }
        finally
        {
            Environment.SetEnvironmentVariable(SkydiveEnvConfig.ReplyActionOrderEnvVar, priorOrderEnv);
            Environment.SetEnvironmentVariable(SkydiveEnvConfig.SpeakerAdmissionModeEnvVar, priorAdmissionEnv);
        }
    }

    private static async Task TestBudgetSummaryAndIncompleteNarrationSafetyAsync(Action<bool, string> check)
    {
        // 1. Budget exhaustion summary preserves ReplyActionOrder.ReplyBeforeAction.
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

        // 2. Prose-only response.incomplete safety (Codex P1 #1/#2, P2 #3 + Grok P2 #1):
        //    (a) Mid-command truncation retries, finalizes streaming narration pill (IsStreaming: true -> false, IsTurnContinuing: true), and recovers!
        int incCalls = 0;
        var incDesktop = new StubDesktop();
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

        var narrationEvents = new List<ProseNarrationEvent>();
        bool recoveredContinuationOk;
        bool narrationFinalizedBeforeRetry;
        string diagInc;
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
            recSession.NarrationUpdated += ev => narrationEvents.Add(ev);
            var r = await recSession.SubmitTurnAsync("Launch calc", fromVoice: false);
            recoveredContinuationOk = r.Completed && r.FinalSay == "Recovered" && incCalls == 3 && incDesktop.ExecutedTools.Contains("click");
            narrationFinalizedBeforeRetry =
                narrationEvents.Any(e => e.Text == "Opening Calculator." && e.IsStreaming && e.IsTurnContinuing) &&
                narrationEvents.Any(e => e.Text == "Opening Calculator." && !e.IsStreaming && e.IsTurnContinuing);
            diagInc = $"r1=({r.Completed},{r.FinalSay},{r.StopReason},calls={incCalls},nar={narrationEvents.Count})";
        }

        //    (b) Newline-boundary truncation ("Opening Calculator.\n") on final step fails closed with finalized narration (IsStreaming: false, IsTurnContinuing: false)!
        var nlNarration = new List<ProseNarrationEvent>();
        bool newlineBoundaryFailedClosed;
        using (var nlSession = new AgentSession(
            new ScriptedOutcomeModel((_, _) => Task.FromResult(new ModelTurnOutcome("Opening Calculator.\n", null, "incomplete", false, null, 1))),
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
            nlSession.NarrationUpdated += ev => nlNarration.Add(ev);
            var r = await nlSession.SubmitTurnAsync("Launch calc newline", fromVoice: false);
            newlineBoundaryFailedClosed =
                !r.Completed &&
                r.StopReason == "incomplete_response" &&
                nlNarration.Any(e => e.Text == "Opening Calculator." && !e.IsStreaming && !e.IsTurnContinuing);
            diagInc += $", r2=({r.Completed},{r.StopReason},nlNar={nlNarration.Count})";
        }

        //    (c) Codex P2 #3: Repeated prose-only response.incomplete with MaxStepsPerTurn = 0 (unlimited) is strictly bounded (3 calls max: 1 + 2 retries)!
        int loopCalls = 0;
        bool boundedRetryOk;
        using (var capSession = new AgentSession(
            new ScriptedOutcomeModel(
                (_, _) => { loopCalls++; return Task.FromResult(new ModelTurnOutcome("Still working.\n", null, "incomplete", false, null, 1)); },
                (_, _) => { loopCalls++; return Task.FromResult(new ModelTurnOutcome("Still working.\n", null, "incomplete", false, null, 2)); },
                (_, _) => { loopCalls++; return Task.FromResult(new ModelTurnOutcome("Still working.\n", null, "incomplete", false, null, 3)); },
                (_, _) => { loopCalls++; return Task.FromResult(new ModelTurnOutcome("say \"Should not reach\"\ndone\n", null, "completed", true, null, 4)); }),
            SkydiveWireProtocol.Default,
            new StubDesktop(),
            new StubOverlay(),
            NullTelemetrySink.Instance,
            new StubArchive(),
            new StubMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                MaxStepsPerTurn = 0, // unlimited step budget!
                ReplyActionOrder = ReplyActionOrder.ReplyBeforeAction
            }))
        {
            var r = await capSession.SubmitTurnAsync("Unlimited budget truncation", fromVoice: false);
            boundedRetryOk = !r.Completed && r.StopReason == "incomplete_response" && loopCalls == 3;
            diagInc += $", cap=({r.Completed},{r.StopReason},calls={loopCalls})";
        }

        //    (d) Codex P1 #2: Held inputs (e.g. ctrl held from step 1) are released BEFORE retrying truncated step 2,
        //        and if release fails, turn fails closed with held_input_release_failed without retrying!
        var heldDesktop = new StubDesktop();
        bool heldReleasedBeforeRetry = false;
        int heldCalls = 0;
        using (var heldSession = new AgentSession(
            new ScriptedOutcomeModel(
                (_, _) => { heldCalls++; return Task.FromResult(new ModelTurnOutcome("hold ctrl\n", null, "completed", true, null, 1)); },
                (_, _) => { heldCalls++; return Task.FromResult(new ModelTurnOutcome("Working.\nrelea", null, "incomplete", false, null, 2)); },
                (_, _) =>
                {
                    heldCalls++;
                    heldReleasedBeforeRetry = heldDesktop.HeldInputs.Count == 0 && heldDesktop.ReleaseCalls > 0;
                    return Task.FromResult(new ModelTurnOutcome("say \"Released\"\ndone\n", null, "completed", true, null, 3));
                }),
            SkydiveWireProtocol.Default,
            heldDesktop,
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
            var r = await heldSession.SubmitTurnAsync("Hold then truncate", fromVoice: false);
            heldReleasedBeforeRetry = heldReleasedBeforeRetry && r.Completed && heldCalls == 3;
        }

        var stuckDesktop = new StubDesktop { FailReleaseHeldInputs = true };
        int stuckCalls = 0;
        bool stuckFailedClosed;
        using (var stuckSession = new AgentSession(
            new ScriptedOutcomeModel(
                (_, _) => { stuckCalls++; return Task.FromResult(new ModelTurnOutcome("hold ctrl\n", null, "completed", true, null, 1)); },
                (_, _) => { stuckCalls++; return Task.FromResult(new ModelTurnOutcome("Working.\nrelea", null, "incomplete", false, null, 2)); },
                (_, _) => { stuckCalls++; return Task.FromResult(new ModelTurnOutcome("say \"Should not retry\"\ndone\n", null, "completed", true, null, 3)); }),
            SkydiveWireProtocol.Default,
            stuckDesktop,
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
            int errorHudEvents = 0;
            bool finallyHudThrew = false;
            stuckSession.SnapshotChanged += snap =>
            {
                if (snap.State == AgentSessionState.Error && ++errorHudEvents == 2)
                {
                    finallyHudThrew = true;
                    throw new InvalidOperationException("Simulated finally HUD callback failure");
                }
            };
            var r = await stuckSession.SubmitTurnAsync("Hold then stuck release", fromVoice: false);
            bool stuckReportOk =
                !r.Completed &&
                r.StopReason == "held_input_release_failed" &&
                stuckCalls == 2 &&
                stuckSession.Snapshot.State == AgentSessionState.Error &&
                stuckSession.Snapshot.HeldInputs.Contains("ctrl");
            // Codex R4 P2: Even when the second Error HUD notification in finally throws, _turnExecutionLock MUST be released
            // so a subsequent turn runs immediately without deadlocking!
            stuckDesktop.FailReleaseHeldInputs = false;
            var followUpTask = stuckSession.SubmitTurnAsync("Follow-up after throwing finally HUD", fromVoice: false);
            bool followUpCompleted = await Task.WhenAny(followUpTask, Task.Delay(2000)) == followUpTask &&
                                     (await followUpTask).Completed;
            stuckFailedClosed =
                stuckReportOk &&
                finallyHudThrew &&
                stuckCalls == 3 &&
                followUpCompleted;
        }

        //    (e) Codex P1 #1: Late steering enqueued during final-step response.incomplete (in the window after line 3938
        //        before CompleteTurn) is NOT dropped; it yields to the grace step and completes!
        var steerDesktop = new StubDesktop();
        steerDesktop.SimulatePreHeldKey("ctrl");
        bool lateSteerEnqueued = false;
        int steerCalls = 0;
        bool lateSteerHonored = false;
        AgentSession? steerSessionRef = null;
        steerDesktop.OnReleaseHeldInputs = () =>
        {
            if (steerSessionRef is not null && !lateSteerEnqueued)
                lateSteerEnqueued = steerSessionRef.EnqueueSteering("Actually open Notepad instead", "u_late_steer");
        };
        using (var steerSession = new AgentSession(
            new ScriptedOutcomeModel(
                (_, _) => { steerCalls++; return Task.FromResult(new ModelTurnOutcome("Opening Calculator.\nhotkey sea", null, "incomplete", false, null, 1)); },
                (req, _) =>
                {
                    steerCalls++;
                    bool hasSteer = req.UserText.Contains("Actually open Notepad instead", StringComparison.Ordinal);
                    return Task.FromResult(new ModelTurnOutcome(
                        hasSteer ? "say \"Steered\"\ndone\n" : "say \"LostSteer\"\ndone\n",
                        null, "completed", true, null, 2));
                }),
            SkydiveWireProtocol.Default,
            steerDesktop,
            new StubOverlay(),
            NullTelemetrySink.Instance,
            new StubArchive(),
            new StubMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                MaxStepsPerTurn = 1, // final step!
                JevMode = JevMode.Off,
                ReplyActionOrder = ReplyActionOrder.ReplyBeforeAction
            }))
        {
            steerSessionRef = steerSession;
            var r = await steerSession.SubmitTurnAsync("Open calculator", fromVoice: false);
            lateSteerHonored = lateSteerEnqueued && r.Completed && r.FinalSay == "Steered" && steerCalls == 2;
            diagInc += $", steer=(enq={lateSteerEnqueued},{r.Completed},{r.FinalSay},calls={steerCalls})";
        }

        //    (f) Codex R2 P1 #1: Early steering enqueued during response.incomplete_trailing_discarded telemetry
        //        MUST still finalize streamed narration pill AND fail closed when held-input release fails!
        var earlySteerDesktop = new StubDesktop { FailReleaseHeldInputs = true };
        earlySteerDesktop.SimulatePreHeldKey("ctrl");
        var earlySteerNarration = new List<ProseNarrationEvent>();
        int earlySteerCalls = 0;
        AgentSession? earlySteerSessionRef = null;
        bool earlySteerEnqueued = false;
        var callbackTelemetry = new CallbackTelemetrySink((eventType, _) =>
        {
            if (eventType == "response.incomplete_trailing_discarded" && earlySteerSessionRef is not null && !earlySteerEnqueued)
                earlySteerEnqueued = earlySteerSessionRef.EnqueueSteering("Switch to Edge", "u_early_steer");
        });
        bool earlySteerSafeOk;
        using (var earlySteerSession = new AgentSession(
            new ScriptedOutcomeModel(
                (_, _) => { earlySteerCalls++; return Task.FromResult(new ModelTurnOutcome("Working.\nrelea", null, "incomplete", false, null, 1)); },
                (_, _) => { earlySteerCalls++; return Task.FromResult(new ModelTurnOutcome("say \"Should not reach\"\ndone\n", null, "completed", true, null, 2)); }),
            SkydiveWireProtocol.Default,
            earlySteerDesktop,
            new StubOverlay(),
            callbackTelemetry,
            new StubArchive(),
            new StubMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                MaxStepsPerTurn = 4,
                JevMode = JevMode.Off,
                ReplyActionOrder = ReplyActionOrder.ReplyBeforeAction
            }))
        {
            earlySteerSessionRef = earlySteerSession;
            earlySteerSession.NarrationUpdated += ev => earlySteerNarration.Add(ev);
            var r = await earlySteerSession.SubmitTurnAsync("Early steer held stuck", fromVoice: false);
            earlySteerSafeOk =
                earlySteerEnqueued &&
                !r.Completed &&
                r.StopReason == "held_input_release_failed" &&
                earlySteerCalls == 1 &&
                earlySteerNarration.Any(e => e.Text == "Working." && !e.IsStreaming && e.IsTurnContinuing);
            diagInc += $", earlySteer=(enq={earlySteerEnqueued},{r.Completed},{r.StopReason},calls={earlySteerCalls})";
        }

        //    (g) Codex R2 P2 #2: Interrupt/Reset during incomplete narration finalization MUST NOT let stale turn overwrite HUD with Thinking!
        bool resetDuringFinalizeSafe;
        AgentSession? resetSessionRef = null;
        bool triggeredReset = false;
        using (var resetSession = new AgentSession(
            new ScriptedOutcomeModel(
                (_, _) => Task.FromResult(new ModelTurnOutcome("Opening Calculator.\nhotkey sea", null, "incomplete", false, null, 1)),
                (_, _) => Task.FromResult(new ModelTurnOutcome("say \"Should not run\"\ndone\n", null, "completed", true, null, 2))),
            SkydiveWireProtocol.Default,
            new StubDesktop(),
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
            resetSessionRef = resetSession;
            resetSession.NarrationUpdated += ev =>
            {
                if (!ev.IsStreaming && !triggeredReset && resetSessionRef is not null)
                {
                    triggeredReset = true;
                    resetSessionRef.ResetSession();
                }
            };
            var r = await resetSession.SubmitTurnAsync("Reset during incomplete finalize", fromVoice: false);
            resetDuringFinalizeSafe =
                triggeredReset &&
                r.Interrupted &&
                resetSession.Snapshot.State == AgentSessionState.Idle;
            diagInc += $", resetHud=({triggeredReset},{r.Interrupted},{resetSession.Snapshot.State})";
        }

        //    (h) Codex R3 P2 #3: Reset triggered inside model.turn telemetry callback (no held inputs) MUST NOT
        //        re-emit stale prose narration from the obsolete turn!
        bool noStaleNarrationAfterModelTurnReset;
        AgentSession? modelTurnResetRef = null;
        bool resetFiredOnModelTurn = false;
        int narrationAfterResetCount = 0;
        var modelTurnResetTelemetry = new CallbackTelemetrySink((eventType, _) =>
        {
            if (eventType == "model.turn" && !resetFiredOnModelTurn && modelTurnResetRef is not null)
            {
                resetFiredOnModelTurn = true;
                modelTurnResetRef.ResetSession();
            }
        });
        using (var mtResetSession = new AgentSession(
            new ScriptedOutcomeModel(
                (_, _) => Task.FromResult(new ModelTurnOutcome("Opening Calculator.\n", null, "incomplete", false, null, 1))),
            SkydiveWireProtocol.Default,
            new StubDesktop(),
            new StubOverlay(),
            modelTurnResetTelemetry,
            new StubArchive(),
            new StubMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                MaxStepsPerTurn = 1,
                ReplyActionOrder = ReplyActionOrder.ReplyBeforeAction
            }))
        {
            modelTurnResetRef = mtResetSession;
            mtResetSession.NarrationUpdated += _ =>
            {
                if (resetFiredOnModelTurn)
                    narrationAfterResetCount++;
            };
            var r = await mtResetSession.SubmitTurnAsync("Reset in model.turn callback", fromVoice: false);
            noStaleNarrationAfterModelTurnReset =
                resetFiredOnModelTurn &&
                r.Interrupted &&
                narrationAfterResetCount == 0 &&
                mtResetSession.Snapshot.State == AgentSessionState.Idle;
            diagInc += $", mtReset=({resetFiredOnModelTurn},{r.Interrupted},postNar={narrationAfterResetCount})";
        }

        check(recoveredContinuationOk &&
              narrationFinalizedBeforeRetry &&
              newlineBoundaryFailedClosed &&
              boundedRetryOk &&
              heldReleasedBeforeRetry &&
              stuckFailedClosed &&
              lateSteerHonored &&
              earlySteerSafeOk &&
              resetDuringFinalizeSafe &&
              noStaleNarrationAfterModelTurnReset,
            $"v1.65 #175: response.incomplete prose-only safety (retry/narration-finalize/cap/held-release/late+early-steering/reset-HUD+narration) ({diagInc}, heldOk={heldReleasedBeforeRetry}, stuckOk={stuckFailedClosed})");
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(15).ConfigureAwait(false);
        return predicate();
    }

    private sealed class CallbackTelemetrySink(Action<string, int> onEvent) : ITelemetrySink
    {
        private int _seq;
        public string TelemetryDirectory => string.Empty;
        public int AllocateTurnId() => Interlocked.Increment(ref _seq);
        public string AllocateUtteranceId() => $"u_{Interlocked.Increment(ref _seq)}";
        public void RecordEvent(string eventType, int turnId, IReadOnlyDictionary<string, object?>? fields = null) =>
            onEvent(eventType, turnId);
        public string SaveFrame(int turnId, int step, string label, byte[] jpeg) => string.Empty;
        public string? GenerateHtmlReport() => null;
    }

    private sealed record CapturedModelRequest(string Instructions, bool IsStreaming, bool HasImage);

    private sealed class InstructionCapturingSseHandler(ConcurrentQueue<CapturedModelRequest> captured) : HttpMessageHandler
    {
        private int _seq;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            bool isStreaming = true;
            string instructions = string.Empty;
            bool hasImage = body.Contains("\"input_image\"", StringComparison.Ordinal);
            using (var doc = JsonDocument.Parse(body))
            {
                if (doc.RootElement.TryGetProperty("instructions", out var instEl) && instEl.ValueKind == JsonValueKind.String)
                    instructions = instEl.GetString() ?? string.Empty;
                if (doc.RootElement.TryGetProperty("stream", out var streamEl) && streamEl.ValueKind == JsonValueKind.False)
                    isStreaming = false;
            }
            captured.Enqueue(new CapturedModelRequest(instructions, isStreaming, hasImage));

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

    private sealed class StubDesktop(int frameWidth = 1056, int frameHeight = 594) : IDesktopEnvironment
    {
        private readonly List<string> _heldInputs = [];
        private uint _inputTick = 1;
        public IActionReviewHost? ReviewHost { get; } = new StubReviewHost();
        public ConcurrentQueue<string> ExecutedTools { get; } = new();
        public bool FailReleaseHeldInputs { get; set; }
        public int ReleaseCalls { get; private set; }
        public Action? OnReleaseHeldInputs { get; set; }
        public void SimulatePreHeldKey(string key) => _heldInputs.Add(key);
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWin";
        public IReadOnlyList<string> HeldInputs => _heldInputs;
        public uint GetLastInputTick() => _inputTick;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], frameWidth, frameHeight, new PixelRect(0, 0, 1920, 1080), 1, 10, "TestApp", "TestWin"));
        public async Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            (await CaptureScreenAsync(false, null, ct), false, true);
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            ExecutedTools.Enqueue(command.ToolName);
            if (command.Action is HoldAction ha)
                _heldInputs.Add(ha.Target);
            else if (command.Action is ReleaseAction)
                _heldInputs.Clear();
            _inputTick++;
            return Task.FromResult(ToolExecutionResult.Success("ok"));
        }
        public Task<int> ReleaseAllHeldInputsAsync()
        {
            ReleaseCalls++;
            OnReleaseHeldInputs?.Invoke();
            if (FailReleaseHeldInputs)
                return Task.FromResult(0);
            int count = _heldInputs.Count;
            _heldInputs.Clear();
            _inputTick++;
            return Task.FromResult(count);
        }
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
