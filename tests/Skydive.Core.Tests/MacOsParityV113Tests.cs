using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Skydive.Core;

namespace Skydive.Core.Tests;

public static class MacOsParityV113Tests
{
    private static readonly AzureConnection FakeConnection = new(_ => ValueTask.FromResult("offline-entra-token"));
    private static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xFF, 0xD9];

    public static async Task RunAsync(Action<bool, string> check)
    {
        RunPr23InlineSplitAndPromptChecks(check);
        await RunPr23LiveProseSessionChecksAsync(check);
        await RunPr24WatermarkAndVadTelemetryChecksAsync(check);
        await RunPr25InkTextLayoutAndSessionAutoClearChecksAsync(check);
        await RunPr26PreGateAudioMeterOrbCadenceAndDormancyChecksAsync(check);
    }

    // MARK: - PR #23: Inline Prose+Command Split, Negative Prose, Prompt Contract, Streaming Narration

    private static void RunPr23InlineSplitAndPromptChecks(Action<bool, string> check)
    {
        var parser = SkydiveWireProtocol.Default.CreateResilientStreamParser();

        var positiveCases = new (string Line, string ExpectedProse, string ExpectedTool, string ExpectedRaw)[]
        {
            ("我先打开应用。hotkey spotlight", "我先打开应用。", "hotkey", "hotkey spotlight"),
            ("我先打开应用。 hotkey spotlight", "我先打开应用。", "hotkey", "hotkey spotlight"),
            ("Checking now. move 400,200", "Checking now.", "move", "move 400,200"),
            ("Opening now. move 400,200", "Opening now.", "move", "move 400,200"),
            ("Done！stop", "Done！", "done", "stop"),
            ("完成。clear", "完成。", "clear", "clear"),
            ("检查界面：inspect", "检查界面：", "inspect", "inspect"),
            ("松开按键。release", "松开按键。", "release", "release"),
            ("点这里！click", "点这里！", "click", "click"),
            ("正在打开应用 hotkey spotlight", "正在打开应用", "hotkey", "hotkey spotlight"),
            ("Ready! press enter", "Ready!", "press", "press enter"),
            ("Clicking target: click left", "Clicking target:", "click", "click left"),
            ("Waiting briefly. sleep 250", "Waiting briefly.", "sleep", "sleep 250"),
            ("Typing query. text Notes", "Typing query.", "text", "text Notes"),
            ("我先打开应用。text Notes", "我先打开应用。", "text", "text Notes"),
            ("现在输入：text Notes", "现在输入：", "text", "text Notes"),
            ("标注结果。ink text1 white 20 400,200:Done.", "标注结果。", "label", "ink text1 white 20 400,200:Done."),
            ("Highlighting target. box 100,100,400,300 red id target", "Highlighting target.", "draw_shape", "box 100,100,400,300 red id target")
        };

        foreach (var c in positiveCases)
        {
            // Fresh parser per case because `stop` sets _doneSeen.
            var p = SkydiveWireProtocol.Default.CreateResilientStreamParser();
            var items = p.Feed(c.Line + "\n");
            if (c.ExpectedTool == "text")
                items = items.Concat(p.Finish()).ToList();
            bool ok = items.Count == 2 &&
                      items[0].Action is ProseNarrationAction prose && prose.Text == c.ExpectedProse &&
                      items[1].ToolName == c.ExpectedTool && items[1].RawLine == c.ExpectedRaw;
            check(ok, $"PR23 split inline prose+command: '{c.Line}'");
        }

        string[] normalProseLines =
        [
            "Please wait a moment.",
            "Please wait.",
            "Click the button below.",
            "Click here to open.",
            "Press enter to continue.",
            "Please stop here.",
            "I will stop now.",
            "I will stop after this.",
            "I will wait for you.",
            "Checking: text field is empty.",
            "Done. stop",
            "Ready? clear",
            "Step 1. Text me later.",
            "Please click left.",
            "请稍等一下，我来检查。",
            "请点击按钮继续。",
            "正在检查 text 输入框。",
            "未找到 text 字段。",
            "检查一下；text 输入框。"
        ];

        foreach (string line in normalProseLines)
        {
            bool notSplit = !SkydiveWireProtocol.TrySplitInlineProseAndCommand(line, out _, out _);
            var items = parser.Feed(line + "\n");
            bool keptProse = items.Count == 1 && items[0].Action is ProseNarrationAction pa && pa.Text == line;
            check(notSplit && keptProse, $"PR23 negative prose untouched: '{line}'");
        }

        // System prompt contract (PR #23 + PR #167 Action-Before-Reply & unified multiline ink text1)
        string prompt = SkydiveWireProtocol.Default.BuildSystemPrompt(
            SkydiveWireProtocol.Default.SupportedToolNames, 1280, 720);
        bool promptOk =
            prompt.Contains("own separate line followed by a newline", StringComparison.Ordinal) &&
            prompt.Contains("NEVER place a command on the same line as narration", StringComparison.Ordinal) &&
            prompt.Contains("NEVER emit natural-language narration before the first action command", StringComparison.Ordinal) &&
            prompt.Contains("hotkey search" + Environment.NewLine + "sleep 250" + Environment.NewLine + "text Calculator" + Environment.NewLine + "press return" + Environment.NewLine + "sleep 800" + Environment.NewLine + "Opening Calculator.", StringComparison.Ordinal) &&
            !prompt.Contains("Opening Calculator." + Environment.NewLine + "hotkey search", StringComparison.Ordinal) &&
            prompt.Contains("Reserve explicit `platter` + `label` strictly for diagram/canvas layouts", StringComparison.Ordinal) &&
            prompt.Contains(@"ink text1 white 20 400,130:Tomorrow's schedule:\n10:00 Design sync\n14:30 Project review", StringComparison.Ordinal);
        string[] disallowedApps = ["Teams", "Slack", "Outlook", "WeChat", "Messages", "WhatsApp"];
        bool appAgnostic = disallowedApps.All(app => !prompt.Contains(app, StringComparison.OrdinalIgnoreCase));
        check(promptOk && appAgnostic,
            "PR23+PR167 SystemPrompt enforces Action-Before-Reply narration newline contract and unified multiline ink text1 with app-agnostic examples");

        // NarrationCapsuleStateMachine streaming hold + CompleteStream + multi-line preservation
        var sm = new NarrationCapsuleStateMachine(NarrationAutoDismissPolicy.Default);
        sm.ShowOrReplace("First line\nSecond line", hasVisualAnswer: false, isMidTask: true, isStreaming: true);
        sm.Advance(10.0); // Streaming holds visible without expiring
        bool heldWhileStreaming = sm.Phase == NarrationPhase.Visible && sm.IsStreaming && sm.Text == "First line\nSecond line";
        double postDwell = sm.CompleteStream(hasVisualAnswer: true, isMidTask: false);
        bool completedToVisualDwell = !sm.IsStreaming && Math.Abs(postDwell - 2.20) < 1e-6;
        check(heldWhileStreaming && completedToVisualDwell,
            "PR23 NarrationCapsuleStateMachine preserves multi-line text, pauses dwell while streaming, and applies visual dwell on CompleteStream");
    }

    private static async Task RunPr23LiveProseSessionChecksAsync(Action<bool, string> check)
    {
        var narrationEvents = new List<ProseNarrationEvent>();
        var desktop = new SimpleFakeDesktop();
        var overlay = new SimpleFakeOverlay();
        var model = new ScriptedStepModel(
            "我先打开应用。hotkey search\nsleep 250\ntext Notes\npress enter\n",
            "Done！stop\n");

        using var session = new AgentSession(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            overlay,
            NullTelemetrySink.Instance,
            new SimpleFakeArchive(),
            new SimpleFakeMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false });

        session.NarrationUpdated += narrationEvents.Add;
        var report = await session.SubmitTurnAsync("Open Notes", fromVoice: true);

        bool noCommandLeak = narrationEvents.All(e => !e.Text.Contains("hotkey", StringComparison.OrdinalIgnoreCase));
        bool sawChineseProseStreaming = narrationEvents.Any(e => e.Text == "我先打开应用。" && e.IsStreaming);
        bool sawChineseProseCompleted = narrationEvents.Any(e => e.Text == "我先打开应用。" && !e.IsStreaming && e.IsTurnContinuing);
        bool sawFinalProse = narrationEvents.Any(e => e.Text == "Done！" && !e.IsTurnContinuing);
        bool executedOrder = desktop.ExecutedTools.SequenceEqual(["hotkey", "text", "press"]);
        check(report.Completed && noCommandLeak && sawChineseProseStreaming && sawChineseProseCompleted && sawFinalProse && executedOrder,
            "PR23 AgentSession streams inline-split prose narration live without leaking commands and executes trailing hotkey+sleep+text+press+stop");
    }

    // MARK: - PR #24 + PR #62: Watermark 12->4, Env Clamping, Telemetry & Accurate VAD Tag

    private static async Task RunPr24WatermarkAndVadTelemetryChecksAsync(Action<bool, string> check)
    {
        // 1. Default 12->4 batch watermark (updated in PR #62) keeps 11 intact with immutable prefix, prunes 8->4 on 12th, 16->4 on 20th
        var win = new TerraConversationWindow();
        check(win.HighWatermark == 12 && win.TargetAfterPrune == 4 && win.MaxRetainedScreenshots is null,
            "PR24/PR62 TerraConversationWindow defaults to 12->4 batch watermark with sliding disabled");

        string? prefixAt6 = null;
        for (int i = 1; i <= 11; i++)
        {
            bool p = win.AppendUserTurn($"Turn {i}", [new FrameAttachment(FakeJpeg, 640, 360, $"F{i}")]);
            win.CommitAssistantTurn($"Reply {i}", $"resp_{i}");
            if (p) check(false, $"PR24 unexpected early prune at {i}");
            if (i == 6)
                prefixAt6 = JsonSerializer.Serialize(win.BuildPayloadInput(deltaOnly: false).Take(6));
        }

        string prefixAt11 = JsonSerializer.Serialize(win.BuildPayloadInput(deltaOnly: false).Take(6));
        check(win.ImageCount == 11 && win.PrunedScreenshotCount == 0 && prefixAt6 == prefixAt11,
            "PR24/PR62 11 images stay strictly append-only with byte-identical prefix for Prompt Cache warmth");

        bool tripped12 = win.AppendUserTurn("Turn 12", [new FrameAttachment(FakeJpeg, 640, 360, "F12")]);
        win.CommitAssistantTurn("Reply 12", null);
        check(tripped12 && win.ImageCount == 4 && win.PrunedScreenshotCount == 8 && win.PreviousResponseId is null,
            "PR24/PR62 12th image batch-prunes 8 oldest down to 4 newest and invalidates server chain");

        string prefixAfterFirstPrune = JsonSerializer.Serialize(win.BuildPayloadInput(deltaOnly: false).Take(12));
        for (int i = 13; i <= 19; i++)
        {
            bool p = win.AppendUserTurn($"Turn {i}", [new FrameAttachment(FakeJpeg, 640, 360, $"F{i}")]);
            win.CommitAssistantTurn($"Reply {i}", $"resp_{i}");
            if (p) check(false, $"PR24 unexpected prune between watermarks at {i}");
        }
        string prefixBeforeSecondPrune = JsonSerializer.Serialize(win.BuildPayloadInput(deltaOnly: false).Take(12));
        check(win.ImageCount == 11 && win.PrunedScreenshotCount == 8 && prefixAfterFirstPrune == prefixBeforeSecondPrune,
            "PR24/PR62 post-prune prefix stays immutable across turns 13..19 until next watermark");

        bool tripped20 = win.AppendUserTurn("Turn 20", [new FrameAttachment(FakeJpeg, 640, 360, "F20")]);
        check(tripped20 && win.ImageCount == 4 && win.PrunedScreenshotCount == 16,
            "PR24/PR62 20th image hits 12 again and batch-prunes another 8 down to 4 (total pruned 16)");

        // 2. Env overrides & clamping
        var defaultOpts = TerraClientOptions.FromEnvironment(_ => null);
        var customOpts = TerraClientOptions.FromEnvironment(k => k switch
        {
            TerraClientOptions.ImageWatermarkThresholdEnvVar => "24",
            TerraClientOptions.ImageWatermarkRetainEnvVar => "8",
            _ => null
        });
        var clampedOpts = TerraClientOptions.FromEnvironment(k => k switch
        {
            TerraClientOptions.ImageWatermarkThresholdEnvVar => "6",
            TerraClientOptions.ImageWatermarkRetainEnvVar => "10",
            _ => null
        });
        var invalidOpts = TerraClientOptions.FromEnvironment(k => k switch
        {
            TerraClientOptions.ImageWatermarkThresholdEnvVar => "1",
            TerraClientOptions.ImageWatermarkRetainEnvVar => "0",
            _ => null
        });
        check(defaultOpts is { ImageHighWatermark: 12, ImageTargetAfterPrune: 4 } &&
              customOpts is { ImageHighWatermark: 24, ImageTargetAfterPrune: 8 } &&
              clampedOpts is { ImageHighWatermark: 6, ImageTargetAfterPrune: 5 } &&
              invalidOpts is { ImageHighWatermark: 12, ImageTargetAfterPrune: 4 },
            "PR24/PR62 TerraClientOptions.FromEnvironment parses SKYDIVE_TERRA_IMAGE_WATERMARK_THRESHOLD/RETAIN with exact clamping");

        // 3. TerraResponsesClient telemetry for terra.image_watermark_pruned & terra.usage active_image_count
        var recorded = new List<(string Event, Dictionary<string, object?> Fields)>();
        var telemetry = new CapturingTelemetry(recorded);
        int reqCount = 0;
        var handler = new DelegateHttpHandler((_) =>
        {
            int n = ++reqCount;
            string sse =
                $"data: {{\"type\":\"response.created\",\"response\":{{\"id\":\"resp_wm_{n}\"}}}}\r\n\r\n" +
                $"data: {{\"type\":\"response.output_text.delta\",\"delta\":\"say \\\"ok {n}\\\"\\ndone\"}}\r\n\r\n" +
                $"data: {{\"type\":\"response.completed\",\"response\":{{\"id\":\"resp_wm_{n}\",\"status\":\"completed\",\"usage\":{{\"input_tokens\":{1000 * n},\"input_tokens_details\":{{\"cached_tokens\":{500 * n}}},\"output_tokens\":20,\"output_tokens_details\":{{\"reasoning_tokens\":0}}}}}}}}\r\n\r\n";
            var content = new StringContent(sse, Encoding.UTF8, "text/event-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        using (var client = new TerraResponsesClient(FakeConnection, handler, new TerraClientOptions(EnableChaining: true), telemetry))
        {
            var batch11 = Enumerable.Range(1, 11).Select(i => new FrameAttachment(FakeJpeg, 320, 180, $"S{i}")).ToArray();
            await client.StreamTurnAsync(new ModelTurnRequest("inst", "Batch 11", batch11), _ => { }, CancellationToken.None);
            await client.StreamTurnAsync(new ModelTurnRequest("inst", "Image 12", [new FrameAttachment(FakeJpeg, 320, 180, "S12")]), _ => { }, CancellationToken.None);
        }

        var pruneEv = recorded.FirstOrDefault(r => r.Event == "terra.image_watermark_pruned");
        var usageEvs = recorded.Where(r => r.Event == "terra.usage").ToList();
        bool pruneTelemetryOk = pruneEv.Event != null &&
                                (int)pruneEv.Fields["pruned_count"]! == 8 &&
                                (int)pruneEv.Fields["retained_count"]! == 4 &&
                                (int)pruneEv.Fields["total_pruned"]! == 8 &&
                                (int)pruneEv.Fields["threshold"]! == 12 &&
                                (int)pruneEv.Fields["retain_target"]! == 4 &&
                                (string)pruneEv.Fields["mode"]! == "batch_watermark";
        bool usageTelemetryOk = usageEvs.Count == 2 &&
                                (int)usageEvs[0].Fields["active_image_count"]! == 11 &&
                                (int)usageEvs[1].Fields["active_image_count"]! == 4;
        check(pruneTelemetryOk && usageTelemetryOk,
            "PR24/PR62 TerraResponsesClient emits enriched terra.image_watermark_pruned fields and terra.usage active_image_count");

        // 4. Accurate runtime VAD telemetry tag
        check(PersistentVoiceClient.ResolveVadModeTag("client_energy", hasSpeechDetector: true, hasTurnPredictor: false) == "silero_vad" &&
              PersistentVoiceClient.ResolveVadModeTag("client_energy", hasSpeechDetector: true, hasTurnPredictor: true) == "silero_vad+smart_turn" &&
              PersistentVoiceClient.ResolveVadModeTag("client_energy", hasSpeechDetector: false, hasTurnPredictor: false) == "client_energy" &&
              PersistentVoiceClient.ResolveVadModeTag("client_energy", hasSpeechDetector: false, hasTurnPredictor: true) == "client_energy+smart_turn" &&
              PersistentVoiceClient.ResolveVadModeTag("azure_semantic_vad", hasSpeechDetector: true, hasTurnPredictor: false) == "azure_semantic_vad" &&
              PersistentVoiceClient.ResolveVadModeTag("manual", hasSpeechDetector: true, hasTurnPredictor: true) == "manual",
            "PR24 PersistentVoiceClient.ResolveVadModeTag maps runtime detectors accurately");

        var stubSpeechDet = new StubSpeechDetector(0.9f);
        var detSilero = new AcousticTurnDetector(speechDetector: stubSpeechDet, hasTurnPredictor: false);
        var detSileroSmart = new AcousticTurnDetector(speechDetector: stubSpeechDet, hasTurnPredictor: true);
        var detEnergy = new AcousticTurnDetector();

        string? connectedModel = null;
        string? connectedVad = null;
        using (var vc = new PersistentVoiceClient(() => new MinimalVoiceSocket(), turnDetector: detSileroSmart, connectOnStart: true))
        {
            vc.TranscriptionConnected += (m, v) => { connectedModel = m; connectedVad = v; };
            var ch = Channel.CreateUnbounded<byte[]>();
            var runTask = vc.RunAsync(ch.Reader.ReadAllAsync(), CancellationToken.None);
            var dl = DateTime.UtcNow.AddSeconds(3);
            while (connectedVad is null && DateTime.UtcNow < dl)
                await Task.Delay(15);
            ch.Writer.TryComplete();
            await vc.StopAsync();
            await runTask;
        }
        check(detSilero.VadModeTag == "silero_vad" &&
              detSileroSmart.VadModeTag == "silero_vad+smart_turn" &&
              detEnergy.VadModeTag == "client_energy" &&
              connectedModel == AzureConnection.SpeechModel &&
              connectedVad == "silero_vad+smart_turn",
            "PR24 PersistentVoiceClient reports runtime-active VAD mode tag on TranscriptionConnected");
    }

    // MARK: - PR #25: InkTextLayout, AgentSession Auto-Clear & Left-Click Dismissal

    private static async Task RunPr25InkTextLayoutAndSessionAutoClearChecksAsync(Action<bool, string> check)
    {
        // Horizontal overlap detection (matching Issue #16 regression coordinates) vs distinct multi-callout preservation
        var pillA = InkTextLayout.EstimatePictureBounds(315, 530, "用方向键移动方块；相同数字相撞会合并，目标是合成 2048。", 13, true, 1280);
        var pillB = InkTextLayout.EstimatePictureBounds(450, 530, "好的，请说上、下、左或右。", 13, true, 1280);
        var callout1 = InkTextLayout.EstimatePictureBounds(300, 200, "Callout One", 24, true, 1280);
        var callout2 = InkTextLayout.EstimatePictureBounds(300, 260, "Callout Two", 24, true, 1280);
        var callout3 = InkTextLayout.EstimatePictureBounds(700, 200, "Callout Three", 24, true, 1280);
        check(pillA.Intersects(pillB) && !callout1.Intersects(callout2) && !callout1.Intersects(callout3),
            "PR25 InkTextLayout.EstimatePictureBounds detects overlapping pills while keeping distinct multi-callouts separate");

        check(InkTextLayout.IsAttachmentVisible(4101, 4101) &&
              !InkTextLayout.IsAttachmentVisible(4101, 4202) &&
              InkTextLayout.IsAttachmentVisible(null, 4202) &&
              InkTextLayout.IsAttachmentVisible(4101, null),
            "PR25 InkTextLayout.IsAttachmentVisible scopes desktop pills to attached PID while preserving unbound & headless visibility");

        // v1.55 (#151): Pure deterministic ResolvePlatterAvoidingText1Anchor solver across all 6 candidate stages + streaming stability.
        {
            var safe = new OverlayRect(8, 8, 1264, 704);
            var card = new OverlayRect(200, 150, 400, 180); // Bottom = 330

            // 1. Non-overlapping anchor stays untouched.
            var clearPt = InkTextLayout.ResolvePlatterAvoidingText1Anchor(new(700, 200), 120, 32, [card], safePictureRect: safe);
            bool untouched = Math.Abs(clearPt.X - 700) < 0.01 && Math.Abs(clearPt.Y - 200) < 0.01;

            // 2. Overlapping anchor shifts below card (330 + 12 = 342).
            var belowPt = InkTextLayout.ResolvePlatterAvoidingText1Anchor(new(240, 200), 120, 32, [card], safePictureRect: safe);
            bool belowOk = Math.Abs(belowPt.X - 240) < 0.01 && Math.Abs(belowPt.Y - 342) < 0.01;

            // 3. Second pill steps cleanly below first relocated pill (342 + 32 + 12 = 386).
            var pill1Rect = new OverlayRect(belowPt.X, belowPt.Y, 120, 32);
            var stackPt = InkTextLayout.ResolvePlatterAvoidingText1Anchor(new(240, 200), 120, 32, [card],
                additionalObstacleRects: [pill1Rect], safePictureRect: safe);
            bool stackOk = Math.Abs(stackPt.X - 240) < 0.01 && Math.Abs(stackPt.Y - 386) < 0.01;

            // 4. Bottom-edge card (blocked by taskbar rcWork) flips above card (540 - 12 - 32 = 496).
            var lowCard = new OverlayRect(200, 540, 400, 160);
            var abovePt = InkTextLayout.ResolvePlatterAvoidingText1Anchor(new(240, 580), 120, 32, [lowCard], safePictureRect: safe);
            bool aboveOk = Math.Abs(abovePt.X - 240) < 0.01 && Math.Abs(abovePt.Y - 496) < 0.01;

            // 5. Full-height platter falls back to right (600 + 12 = 612), or left when right is full.
            var tallCard = new OverlayRect(200, 10, 400, 690);
            var rightPt = InkTextLayout.ResolvePlatterAvoidingText1Anchor(new(240, 200), 120, 32, [tallCard], safePictureRect: safe);
            var rightEdgeCard = new OverlayRect(860, 10, 400, 690);
            var leftPt = InkTextLayout.ResolvePlatterAvoidingText1Anchor(new(900, 200), 120, 32, [rightEdgeCard], safePictureRect: safe);
            bool sideOk = Math.Abs(rightPt.X - 612) < 0.01 && Math.Abs(leftPt.X - (860 - 12 - 120)) < 0.01;

            // 6. Full-width tall platter with bottom band occupied -> horizontal sibling slot sits side-by-side!
            var wideTallCard = new OverlayRect(12, 50, 1256, 610); // Bottom = 660, bottomRowY = 672 (<= 712-32=680), topRowY = 8
            var occupiedBottom = new OverlayRect(240, 672, 120, 32);
            var siblingPt = InkTextLayout.ResolvePlatterAvoidingText1Anchor(new(240, 200), 120, 32, [wideTallCard],
                additionalObstacleRects: [occupiedBottom], safePictureRect: safe);
            bool siblingOk = Math.Abs(siblingPt.Y - 672) < 0.01 && Math.Abs(siblingPt.X - (360 + 12)) < 0.01;

            // 7. Streaming preferredExistingAnchor stays locked on same side while growing from 2 chars to full sentence!
            var growPt = InkTextLayout.ResolvePlatterAvoidingText1Anchor(new(240, 200), 260, 36, [card],
                preferredExistingAnchor: new OverlayPoint(240, 342), safePictureRect: safe);
            bool streamStableOk = Math.Abs(growPt.X - 240) < 0.01 && Math.Abs(growPt.Y - 342) < 0.01;

            // 8. Forbidden floating canvas below platter pushes pill past canvas (or above platter), never inside canvas!
            var canvasBelow = new OverlayRect(180, 336, 460, 370);
            var avoidCanvasPt = InkTextLayout.ResolvePlatterAvoidingText1Anchor(new(240, 200), 120, 32, [card],
                safePictureRect: safe, forbiddenCanvasRects: [canvasBelow]);
            bool avoidCanvasOk = avoidCanvasPt.Y + 32 <= card.Top - 10; // Flipped cleanly above card instead of entering canvasBelow!

            // 9. Last-resort fallback when platter + full-width canvas fill the screen NEVER enters the forbidden canvas;
            //    and minRightReserve=160 skips a cramped right margin and picks the open left slot instead!
            var fullPlatter = new OverlayRect(1, 1, 1278, 599);
            var fullCanvas = new OverlayRect(1, 610, 1278, 109);
            var fallbackNoCanvas = InkTextLayout.ResolvePlatterAvoidingText1Anchor(new(240, 200), 60, 31, [fullPlatter],
                safePictureRect: safe, forbiddenCanvasRects: [fullCanvas]);
            bool fallbackAvoidedCanvas = fallbackNoCanvas.Y < fullCanvas.Top;

            var nearRightPlatter = new OverlayRect(200, 10, 970, 690); // Right=1170; with 160 reserve maxSafeX=1112 -> must pick left!
            var reserveLeftPt = InkTextLayout.ResolvePlatterAvoidingText1Anchor(new(240, 200), 60, 32, [nearRightPlatter],
                safePictureRect: safe, minRightReserve: 160.0);
            bool reserveChoseLeft = reserveLeftPt.X + 60 <= nearRightPlatter.Left - 10;

            check(untouched && belowOk && stackOk && aboveOk && sideOk && siblingOk && streamStableOk && avoidCanvasOk &&
                  fallbackAvoidedCanvas && reserveChoseLeft,
                $"v1.55 #151: InkTextLayout.ResolvePlatterAvoidingText1Anchor handles below/stack/above/side/horizontal-sibling/streaming-lock/canvas-exclusion/right-reserve (untouched={untouched}, below={belowOk}, stack={stackOk}, above={aboveOk}, side={sideOk}, sibling={siblingOk}, stream={streamStableOk}, canvas={avoidCanvasOk}, fbNoCanvas={fallbackAvoidedCanvas}, resLeft={reserveChoseLeft})");
        }

        // AgentSession calls ClearDesktopInkTexts on new text/voice turns and TryDismissDesktopInkTextAt on plain left click
        var desktop = new SimpleFakeDesktop();
        var overlay = new SimpleFakeOverlay();
        var model = new ScriptedStepModel(
            "move 520,310\nclick left\n",
            "say \"Clicked\"\ndone\n",
            "say \"Voice turn\"\ndone\n");

        using var session = new AgentSession(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            overlay,
            NullTelemetrySink.Instance,
            new SimpleFakeArchive(),
            new SimpleFakeMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false });

        await session.SubmitTurnAsync("Click pill", fromVoice: false);
        await session.SubmitTurnAsync("Next voice turn", fromVoice: true);

        check(overlay.ClearDesktopInkTextsCalls == 2 &&
              overlay.DismissClickCalls.Count == 1 &&
              overlay.DismissClickCalls[0] == (520, 310),
            "PR25 AgentSession auto-clears desktop ink texts on text & voice turns and invokes left-click dismissal on click left");
    }

    // MARK: - PR #26: Cheap RMS Pre-Gate, Dirty Reset, AudioMeterModel, Orb Cadence, Dormancy

    private static async Task RunPr26PreGateAudioMeterOrbCadenceAndDormancyChecksAsync(Action<bool, string> check)
    {
        // 1. Pre-gate pure decision boundaries
        check(Math.Abs(AcousticTurnOptions.DefaultRmsPreGateThreshold - 0.004) < 1e-6 &&
              !AcousticTurnDetector.ShouldRunHeavyDetector(0.0, isSpeaking: false) &&
              !AcousticTurnDetector.ShouldRunHeavyDetector(0.0039, isSpeaking: false) &&
              AcousticTurnDetector.ShouldRunHeavyDetector(0.004, isSpeaking: false) &&
              AcousticTurnDetector.ShouldRunHeavyDetector(0.05, isSpeaking: false) &&
              AcousticTurnDetector.ShouldRunHeavyDetector(0.0, isSpeaking: true) &&
              AcousticTurnDetector.ShouldRunHeavyDetector(0.0, isSpeaking: false, hasPendingOnset: true) &&
              AcousticTurnDetector.ShouldRunHeavyDetector(0.0, isSpeaking: false, hasPendingOnset: false, preGateThreshold: 0.0),
            "PR26 AcousticTurnDetector.ShouldRunHeavyDetector enforces exact 0.004 boundary while always running during speech/onset");

        // 2. End-to-end stateful speech detector: idle bypass, noise floor update, one-shot dirty reset
        var detector = new StubSpeechDetector(
            0.05f, // loud non-speech -> marks dirty
            0.92f, // speech onset -> wakes immediately on frame 1
            0.40f, // quiet pause while speaking (>= stop 0.35 -> stays speaking)
            0.10f, // trailing silence commits (EndSilenceMs = 20ms)
            0.08f);
        var vad = new AcousticTurnDetector(new AcousticTurnOptions
        {
            OnsetWindowFrames = 1,
            OnsetRequiredVoicedFrames = 1,
            EndSilenceMs = 20,
            MinSpeechMs = 20,
            RmsPreGateThreshold = 0.004
        }, speechDetector: detector);

        byte[] roomSilence = Make20msTone(60, 300);   // normalized rms ~= 0.00129 < 0.004
        byte[] loudFrame = Make20msTone(4_000, 300);  // normalized rms ~= 0.0863 >= 0.004

        for (int i = 0; i < 4; i++)
            _ = vad.ProcessFrame(roomSilence);
        bool cleanIdleNoReset = detector.CallCount == 0 && detector.ResetCount == 0 && vad.PreGateBypassCount == 4 && vad.NoiseFloorRms > 0;

        // Loud non-speech marks detector dirty; entering idle resets ONCE (not per silent frame!)
        _ = vad.ProcessFrame(loudFrame);
        int callsAfterLoud = detector.CallCount;
        for (int i = 0; i < 5; i++)
            _ = vad.ProcessFrame(roomSilence);
        bool dirtyResetOnce = callsAfterLoud == 1 && detector.CallCount == 1 && detector.ResetCount == 1 && vad.PreGateBypassCount == 9;

        // Next speech utterance wakes on frame 1, evaluates quiet pause while speaking, then commits and resets ONCE on post-turn silence
        var onset = vad.ProcessFrame(loudFrame);
        var pause = vad.ProcessFrame(roomSilence);
        var ended = vad.ProcessFrame(roomSilence);
        for (int i = 0; i < 4; i++)
            _ = vad.ProcessFrame(roomSilence);

        check(cleanIdleNoReset && dirtyResetOnce &&
              onset.State == AcousticState.SpeechStarted &&
              pause.State == AcousticState.Speaking &&
              ended.State == AcousticState.TurnEnded &&
              detector.CallCount == 4 && detector.ResetCount == 2 && vad.PreGateBypassCount == 13,
            "PR26 AcousticTurnDetector bypasses idle silence (<0.004), tracks noise floor, evaluates quiet pauses during speech, and resets dirty detector once on idle transition");

        // 3. AudioMeterModel & AudioMeterDispatchGate deadband + peak-only suppression
        var meter = new AudioMeterModel();
        int publishes = 0;
        meter.LevelPublished += (_, _) => publishes++;
        foreach (float silentVal in new[] { 0f, 0.0004f, 0.002f, 0.0049f, -0.1f, float.NaN })
            check(!meter.Update(silentVal, silentVal) && meter.AudioRms == 0f, $"PR26 AudioMeterModel deadbands {silentVal}");
        bool zeroSilentPub = publishes == 0;
        bool speechPub = meter.Update(0.24f, 0.48f) && publishes == 1;
        bool subEpsilonDedup = !meter.Update(0.241f, 0.481f) && publishes == 1;
        bool peakOnlySuppressed = !meter.Update(0.24f, 0.96f) && publishes == 1 &&
                                  !AudioMeterModel.EvaluateUpdate(0f, 0f, 0f, 0.42f).ShouldPublish;
        bool fallToZeroOnce = meter.Update(0.003f, 0.004f) && publishes == 2 && meter.AudioRms == 0f &&
                              !meter.Update(0.002f, 0.35f) && publishes == 2;
        check(zeroSilentPub && speechPub && subEpsilonDedup && peakOnlySuppressed && fallToZeroOnce,
            "PR26 AudioMeterModel enforces 0.005 deadband, 0.002 delta, and peak-only jitter suppression");

        var gate = new AudioMeterDispatchGate();
        bool g1 = gate.TryFilter(0.001f, 0.002f, out float gr1, out _); // initial dispatch settles to 0
        bool g2 = !gate.TryFilter(0.002f, 0.50f, out _, out _);        // peak-only spike suppressed
        bool g3 = gate.TryFilter(0.20f, 0.35f, out float gr3, out _);  // live speech passes
        bool g4 = !gate.TryFilter(0.201f, 0.90f, out _, out _);        // sub-delta + peak jitter suppressed
        check(g1 && gr1 == 0f && g2 && g3 && MathF.Abs(gr3 - 0.20f) < 1e-5f && g4,
            "PR26 AudioMeterDispatchGate suppresses silent & peak-only Dispatcher hops");

        // 4. SkydiveOrbRenderCadence across all transitions + paused smoother reset
        var workingCadence = SkydiveOrbRenderCadence.Resolve(SkydiveOrbState.Working, isMuted: true, isHovered: false, audioLevel: 0f, isDormant: true);
        var mutedCadence = SkydiveOrbRenderCadence.Resolve(SkydiveOrbState.Listening, isMuted: true, isHovered: true, audioLevel: 0.5f, isDormant: false);
        var liveSpeechCadence = SkydiveOrbRenderCadence.Resolve(SkydiveOrbState.Listening, isMuted: false, isHovered: false, audioLevel: 0.015f, isDormant: true);
        var hoverCadence = SkydiveOrbRenderCadence.Resolve(SkydiveOrbState.Listening, isMuted: false, isHovered: true, audioLevel: 0f, isDormant: true);
        var quietTailCadence = SkydiveOrbRenderCadence.Resolve(SkydiveOrbState.Listening, isMuted: false, isHovered: false, audioLevel: 0.010f, isDormant: false);
        var silentCadence = SkydiveOrbRenderCadence.Resolve(SkydiveOrbState.Listening, isMuted: false, isHovered: false, audioLevel: 0.0049f, isDormant: false);
        var dormantQuietCadence = SkydiveOrbRenderCadence.Resolve(SkydiveOrbState.Listening, isMuted: false, isHovered: false, audioLevel: 0.010f, isDormant: true);

        var smoother = new SkydiveAudioLevelEma(initial: 0.45, alpha: 0.25);
        double pausedLevel = SkydiveOrbRenderCadence.ResolveSmoothedAudioLevel(smoother, 0.010f, reactsToAudioLevel: true, cadence: dormantQuietCadence);
        double wokenLevel = SkydiveOrbRenderCadence.ResolveSmoothedAudioLevel(smoother, 0.40f, reactsToAudioLevel: true, cadence: liveSpeechCadence);

        check(workingCadence == SkydiveOrbRenderCadence.FromFps(30.0) &&
              mutedCadence.IsPaused &&
              liveSpeechCadence == SkydiveOrbRenderCadence.FromFps(30.0) &&
              hoverCadence == SkydiveOrbRenderCadence.FromFps(30.0) &&
              quietTailCadence == SkydiveOrbRenderCadence.FromFps(8.0) &&
              silentCadence.IsPaused &&
              dormantQuietCadence.IsPaused &&
              pausedLevel == 0.0 &&
              Math.Abs(wokenLevel - 0.10) < 1e-6,
            "PR26 SkydiveOrbRenderCadence resolves 30fps/8fps/0fps transitions and unconditionally resets EMA smoother when paused");

        // 5. PersistentVoiceClient.DormancyChanged enter & wake transitions
        var dormancyTransitions = new List<bool>();
        using (var vc = new PersistentVoiceClient(
            () => new MinimalVoiceSocket(),
            turnOptions: new AcousticTurnOptions { OnsetWindowFrames = 3, OnsetRequiredVoicedFrames = 2, EndSilenceMs = 60, MinSpeechMs = 40 },
            connectOnStart: true)
        {
            IdleDormancyTimeout = TimeSpan.FromMilliseconds(80)
        })
        {
            vc.DormancyChanged += d => { lock (dormancyTransitions) dormancyTransitions.Add(d); };
            var ch = Channel.CreateUnbounded<byte[]>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var runTask = vc.RunAsync(ch.Reader.ReadAllAsync(cts.Token), cts.Token);

            var dl = DateTime.UtcNow.AddSeconds(2);
            while (vc.ConnectionState != VoiceConnectionState.Hibernating && DateTime.UtcNow < dl)
            {
                await ch.Writer.WriteAsync(roomSilence, cts.Token);
                await Task.Delay(20, cts.Token);
            }

            // Wake via speech frames -> notifies dormancy = false
            for (int i = 0; i < 4; i++)
                await ch.Writer.WriteAsync(loudFrame, cts.Token);
            var wakeDl = DateTime.UtcNow.AddSeconds(2);
            while (vc.ConnectionState == VoiceConnectionState.Hibernating && DateTime.UtcNow < wakeDl)
                await Task.Delay(15, cts.Token);

            ch.Writer.TryComplete();
            await vc.StopAsync();
            await runTask;
        }
        check(dormancyTransitions.Count >= 2 && dormancyTransitions[0] == true && dormancyTransitions[1] == false,
            "PR26 PersistentVoiceClient.DormancyChanged notifies silent enter (true) and speech wake (false) transitions");
    }

    private static byte[] Make20msTone(double amplitude, double freqHz)
    {
        var buf = new byte[PersistentVoiceClient.FrameBytes20ms];
        int samples = buf.Length / 2;
        for (int i = 0; i < samples; i++)
        {
            short v = (short)Math.Clamp(amplitude * Math.Sin(2.0 * Math.PI * freqHz * i / PersistentVoiceClient.SampleRate), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(i * 2, 2), v);
        }
        return buf;
    }

    private sealed class StubSpeechDetector(params float[] probs) : ISpeechActivityDetector
    {
        private int _index;
        public int CallCount { get; private set; }
        public int ResetCount { get; private set; }

        public SpeechActivityEvaluation? Evaluate(ReadOnlySpan<byte> pcm24kMono, float startThreshold, float stopThreshold, bool isCurrentlySpeaking)
        {
            CallCount++;
            float p = _index < probs.Length ? probs[_index++] : 0.0f;
            float threshold = isCurrentlySpeaking ? stopThreshold : startThreshold;
            return new SpeechActivityEvaluation(p, p >= threshold);
        }

        public void Reset() => ResetCount++;
    }

    private sealed class CapturingTelemetry(List<(string Event, Dictionary<string, object?> Fields)> list) : ITelemetrySink
    {
        public string? TelemetryDirectory => null;
        public void RecordEvent(string eventType, int turn, IReadOnlyDictionary<string, object?>? fields = null) =>
            list.Add((eventType, fields is null ? [] : new Dictionary<string, object?>(fields)));
        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class ScriptedStepModel(params string[] steps) : IAgentModelClient
    {
        private int _idx;
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            string text = _idx < steps.Length ? steps[_idx++] : "say \"done\"\ndone\n";
            onTextDelta(text);
            return Task.FromResult(new ModelTurnOutcome(text, $"resp_{_idx}", "completed", true));
        }
        public void ResetConversation() { }
    }

    private sealed class SimpleFakeDesktop : IDesktopEnvironment
    {
        public List<string> ExecutedTools { get; } = [];
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "Window";
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, FakeJpeg, 1280, 720, new PixelRect(0, 0, 1280, 720), 1, 1, "TestApp", "Window"));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            ExecutedTools.Add(command.ToolName);
            DesktopPixel? px = command.Action is MoveAction m ? new DesktopPixel((int)m.X, (int)m.Y) : anchoredPixel;
            (double X, double Y)? pt = command.Action is MoveAction m2 ? (m2.X, m2.Y) : anchoredImagePoint;
            return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true, landedPixel: px, landedImagePoint: pt));
        }
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class SimpleFakeOverlay : IOverlayPresenter
    {
        public int ClearDesktopInkTextsCalls { get; private set; }
        public List<(double X, double Y)> DismissClickCalls { get; } = [];
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
        public int ClearDesktopInkTexts() => ++ClearDesktopInkTextsCalls;
        public bool TryDismissDesktopInkTextAt(double imageX, double imageY, CapturedFrame? activeFrame, double tolerance = 8.0)
        {
            DismissClickCalls.Add((imageX, imageY));
            return true;
        }
    }

    private sealed class SimpleFakeArchive : IScreenArchive
    {
        private int _seq;
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => ++_seq;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class SimpleFakeMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => "ok";
    }

    private sealed class MinimalVoiceSocket : IVoiceSocketAdapter
    {
        private readonly Channel<string?> _inbound = Channel.CreateUnbounded<string?>();
        public WebSocketState State { get; private set; } = WebSocketState.None;
        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            State = WebSocketState.Open;
            _inbound.Writer.TryWrite("""{"type":"session.created"}""");
            return Task.CompletedTask;
        }
        public Task SendTextAsync(string json, CancellationToken ct)
        {
            if (json.Contains("session.update", StringComparison.Ordinal))
                _inbound.Writer.TryWrite("""{"type":"session.updated","session":{"type":"transcription","audio":{"input":{"format":{"type":"audio/pcm","rate":24000},"transcription":{"model":"azure-streaming-asr"},"turn_detection":null}}}}""");
            return Task.CompletedTask;
        }
        public async Task<string?> ReceiveTextAsync(CancellationToken ct) =>
            await _inbound.Reader.WaitToReadAsync(ct) && _inbound.Reader.TryRead(out var msg) ? msg : null;
        public Task CloseAsync(WebSocketCloseStatus status, string? statusDescription, CancellationToken ct)
        {
            State = WebSocketState.Closed;
            _inbound.Writer.TryWrite(null);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            State = WebSocketState.Closed;
            _inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
