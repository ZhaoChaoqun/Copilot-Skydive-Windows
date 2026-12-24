using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Skydive.Core;

namespace Skydive.Core.Tests;

public static class MacOsParityV19Tests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        RunWireAndPromptChecks(check);
        RunTerraItemPruningChecks(check);
        await RunAgentSessionPacingAndCapChecksAsync(check);
        await RunVoiceDormancyAndShortBurstChecksAsync(check);
        RunNarrationPolicyAndStateMachineChecks(check);
        await RunV110LiveFixChecksAsync(check);
    }

    private static void RunWireAndPromptChecks(Action<bool, string> check)
    {
        // 1. Retired `drag` verb rejected with actionable move -> hold left -> move -> release hint
        bool dragThrew = !SkydiveWireProtocol.TryParseLine("drag 10,10 100,100", out _, out string? dragErr);
        var resilient = SkydiveWireProtocol.Default.CreateResilientStreamParser();
        var dragCmds = resilient.Feed("drag 10,10 100,100\n");
        check(dragThrew && dragErr!.Contains("Deprecated", StringComparison.OrdinalIgnoreCase) &&
              dragCmds.Count == 1 && dragCmds[0].Action is InvalidCommandAction inv &&
              inv.UsageHint.Contains("hold left", StringComparison.OrdinalIgnoreCase) &&
              inv.UsageHint.Contains("release", StringComparison.OrdinalIgnoreCase),
            "Protocol32: drag verb retired with actionable move -> hold left -> move -> release hint");

        // 2. `ink bg on [COLOR]` / `ink bg off` / `bg off`
        var bgOn = SkydiveWireProtocol.ParseLine("ink bg on");
        var bgColor = SkydiveWireProtocol.ParseLine("ink bg on navy");
        var bgOff = SkydiveWireProtocol.ParseLine("ink bg off");
        var bgShortOff = SkydiveWireProtocol.ParseLine("bg off");
        check(bgOn.ToolName == "ink_bg" && bgOn.Action is InkBackgroundAction { Enabled: true, Color: null } &&
              bgColor.Action is InkBackgroundAction { Enabled: true, Color: "navy" } &&
              bgOff.Action is InkBackgroundAction { Enabled: false, Color: null } &&
              bgShortOff.Action is InkBackgroundAction { Enabled: false, Color: null },
            "Wire: ink bg on [COLOR] and ink bg off parse cleanly");

        // 3. `ink text1` & `label` HasExplicitPixelSize rules (PR #8)
        var text1 = SkydiveWireProtocol.ParseLine("ink text1 black 24 640,360:Hello World");
        var text1Default = SkydiveWireProtocol.ParseLine("ink text1 120,80:Auto Size");
        var bareLabel = SkydiveWireProtocol.ParseLine("label 100,200 : Bare Native");
        var sizedLabel = SkydiveWireProtocol.ParseLine("label 100,200 size 36 : Explicit Px");
        var styledLabel = SkydiveWireProtocol.ParseLine("label 100,200 style title2 size 36 : Named Style");
        check(text1.Action is LabelAction { IsInkText: true, HasExplicitPixelSize: true, Color: "black", Size: 24, X: 640, Y: 360, Text: "Hello World" } &&
              text1Default.Action is LabelAction { IsInkText: true, HasExplicitPixelSize: false, Size: null, X: 120, Y: 80, Text: "Auto Size" } &&
              bareLabel.Action is LabelAction { IsInkText: false, HasExplicitPixelSize: false } &&
              sizedLabel.Action is LabelAction { IsInkText: false, HasExplicitPixelSize: true, Size: 36 } &&
              styledLabel.Action is LabelAction { IsInkText: false, HasExplicitPixelSize: false, Style: "title2" },
            "Wire: ink text1 & label HasExplicitPixelSize semantics match macOS PR #8");

        // 4. Tier-1 system prompt includes Pinyin rule, voice awareness, auto-pacing, stop contract, contrast & narration
        string prompt = SkydiveWireProtocol.Default.BuildSystemPrompt(
            SkydiveWireProtocol.Default.SupportedToolNames, 1024, 682);
        check(prompt.Contains("romanized Pinyin", StringComparison.Ordinal) &&
              prompt.Contains("Given Family", StringComparison.Ordinal) &&
              prompt.Contains("Input: voice", StringComparison.Ordinal) &&
              prompt.Contains("~30ms", StringComparison.Ordinal) &&
              prompt.Contains("drag", StringComparison.Ordinal) &&
              prompt.Contains("bottom narration capsule", StringComparison.Ordinal) &&
              prompt.Contains("ink text1 black", StringComparison.Ordinal),
            "SystemPrompt: includes Pinyin fallback, voice modality, auto-pacing, retired drag, auto-contrast & narration capsule guidance");

        // 5. Tier-2 TurnHeader includes voice/text modality, Composer rect, and multi-display summary
        string voiceHeader = SkydiveWireProtocol.Default.BuildTurnHeader(
            DateTimeOffset.UtcNow, 12.345, 1.25, 1024, 682,
            heldInputs: null,
            focusedUiSummary: null,
            activeTaskSummary: null,
            inputSource: "voice",
            composerPictureRect: new PixelRect(400, 8, 224, 44),
            multiDisplaySummary: "#1 (0,0,2880x1920) [primary]; #2 (2880,0,1920x1080)");
        string textHeader = SkydiveWireProtocol.Default.BuildTurnHeader(
            DateTimeOffset.UtcNow, 12.345, null, 1024, 682,
            inputSource: "text");
        check(voiceHeader.Contains("Input: voice (live microphone transcript)", StringComparison.Ordinal) &&
              voiceHeader.Contains("Composer rect: (400,8,224,44)", StringComparison.Ordinal) &&
              voiceHeader.Contains("Displays: #1 (0,0,2880x1920) [primary]; #2 (2880,0,1920x1080)", StringComparison.Ordinal) &&
              textHeader.Contains("Input: text", StringComparison.Ordinal),
            "TurnHeader: emits Input modality, Composer exclusion rect, and multi-display summary");
    }

    private static void RunTerraItemPruningChecks(Action<bool, string> check)
    {
        var window = new TerraConversationWindow(highWatermark: 40, targetAfterPrune: 15, itemHighWatermark: 160, itemTargetAfterPrune: 80);
        for (int i = 0; i < 79; i++)
        {
            window.AppendUserTurn($"user-{i}");
            window.CommitAssistantTurn($"assistant-{i}", $"resp-{i}");
        }
        // 158 items committed, no item pruning yet
        check(window.ItemCount == 158 && window.PrunedItemCount == 0 && window.PreviousResponseId == "resp-78",
            "TerraConversationWindow: stays below 160-item watermark without breaking server chain");

        // Next user+assistant -> 159 -> next user hits 160 -> prunes to [head, marker] + 80 = 82 items!
        window.AppendUserTurn("user-79");
        window.CommitAssistantTurn("assistant-79", "resp-79"); // now 160 committed, next user append hits >=160
        bool prunedOnAppend = window.AppendUserTurn("user-80");
        var msgs = window.GetMessages();
        check(prunedOnAppend &&
              window.ItemCount == 82 &&
              window.PrunedItemCount == 80 &&
              window.ChainInvalidated &&
              window.PreviousResponseId == null &&
              msgs[0].TextParts[0] == "user-0" &&
              msgs[1].TextParts[0].Contains("archived to stay within context window", StringComparison.Ordinal) &&
              msgs[^1].TextParts[0] == "user-80",
            "TerraConversationWindow: 160-item watermark prunes to [head, marker] + 80 tail and invalidates server chain");

        // Rollback of the pruning turn restores exact pre-prune items, PreviousResponseId, and PrunedItemCount!
        bool rolledBack = window.RollbackIncompleteTurn();
        check(rolledBack &&
              window.ItemCount == 160 &&
              window.PrunedItemCount == 0 &&
              !window.ChainInvalidated &&
              window.PreviousResponseId == "resp-79",
            "TerraConversationWindow: RollbackIncompleteTurn cleanly restores pre-item-prune checkpoint");
    }

    private static async Task RunAgentSessionPacingAndCapChecksAsync(Action<bool, string> check)
    {
        var opts = new AgentSessionOptions();
        check(opts.MaxStepsPerTurn == 60 && opts.MaxCommandsPerBatch == 100 &&
              opts.ClickOrHotkeySettleMs == 80 && opts.KeystrokeSettleMs == 30,
            "AgentSessionOptions: defaults align with macOS (60 turns, 100 batch cap, 80ms/30ms pacing)");

        var events = new List<(string EventType, IReadOnlyDictionary<string, object?>? Fields)>();
        var telemetry = new RecordingTelemetry(events);
        var model = new ScriptedModel(
            // Step 1: emits 6 commands when MaxCommandsPerBatch is 3 -> must abort fail-fast on #4!
            "press a\npress b\npress c\npress d\npress e\npress f\n",
            // Step 2: continuation finishes cleanly
            "say \"Recovered after batch cap.\"\ndone\n");
        var desktop = new FakeDesktopEnv();
        using var session = new AgentSession(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            new FakeOverlay(),
            telemetry,
            new FakeArchive(),
            new FakeMemory(),
            new AgentSessionOptions
            {
                MaxStepsPerTurn = 10,
                MaxCommandsPerBatch = 3,
                EnableInterCommandPacing = true,
                ClickOrHotkeySettleMs = 80,
                KeystrokeSettleMs = 30
            });

        // Verify ComputeInterCommandPacingMs rules directly (updated per macOS PR #36: rapid unmodified press->press
        // deduplicates to 0ms here because DesktopActions enforces ~25ms/key; boundary keys, modified chords, and
        // press<->text preserve full 30ms keyboard pacing).
        check(session.ComputeInterCommandPacingMs(new ClickAction(), new TextAction("x")) == 80 &&
              session.ComputeInterCommandPacingMs(new HotkeyAction("ctrl+c"), new PressKeysAction("v")) == 80 &&
              session.ComputeInterCommandPacingMs(new PressKeysAction("a"), new PressKeysAction("b")) == 0 &&
              session.ComputeInterCommandPacingMs(new PressKeysAction("return"), new PressKeysAction("b")) == 30 &&
              session.ComputeInterCommandPacingMs(new PressKeysAction("a"), new PressKeysAction("b"), heldInputs: ["ctrl"]) == 30 &&
              session.ComputeInterCommandPacingMs(new TextAction("hi"), new PressKeysAction("return")) == 30 &&
              session.ComputeInterCommandPacingMs(new MoveAction(10, 10, false, false, false), new ClickAction()) == 0 &&
              session.ComputeInterCommandPacingMs(new ClickAction(), new SleepAction(100)) == 0 &&
              session.ComputeInterCommandPacingMs(new ClickAction(), new SleepAction(1000, Hard: true)) == 0,
            "AgentSession: inter-command pacing applies 80ms after click/hotkey, 0ms rapid unmodified press, 30ms boundary/modified/text, 0ms pointer/sleep");

        // Run batch cap test
        var report = await session.SubmitTurnAsync("test batch cap", fromVoice: true);
        bool loggedCap = events.Any(e => e.EventType == "batch.cap_exceeded");
        check(report.Completed &&
              desktop.ExecutedTools.Count == 3 &&
              loggedCap &&
              desktop.WaitForSettleCalls == 0 &&
              model.ReceivedUserTexts[0].Contains("Input: voice (live microphone transcript)", StringComparison.Ordinal) &&
              model.ReceivedUserTexts[0].Contains("Composer rect: (400,10,200,40)", StringComparison.Ordinal),
            "AgentSession: per-batch cap aborts fail-fast without post-action settle and injects voice modality + composer rect");

        // HandleEmptyVoiceTranscript recovery + telemetry
        await session.PreFetchVoiceFrameAsync();
        session.HandleEmptyVoiceTranscript(rawLength: 0, voiceActive: true);
        bool loggedEmpty = events.Any(e => e.EventType == "transcription.empty_completed");
        check(loggedEmpty && session.Snapshot.State == AgentSessionState.Listening,
            "AgentSession: HandleEmptyVoiceTranscript logs telemetry, clears prefetch, and restores Listening state");
    }

    private static async Task RunVoiceDormancyAndShortBurstChecksAsync(Action<bool, string> check)
    {
        // 1. AcousticTurnDetector MinSpeechMs=120 short-burst discard
        byte[] silence = new byte[PersistentVoiceClient.FrameBytes20ms];
        byte[] tone = Make20msTone(4_000, 300);
        var det = new AcousticTurnDetector(new AcousticTurnOptions
        {
            OnsetWindowFrames = 5,
            OnsetRequiredVoicedFrames = 3, // 60ms onset (< 120ms MinSpeechMs)
            EndSilenceMs = 100,
            MinSpeechMs = 120
        });
        AcousticFrameDecision? discarded = null;
        for (int i = 0; i < 3; i++) det.ProcessFrame(tone); // SpeechStarted at 60ms
        for (int i = 0; i < 10; i++)
        {
            var d = det.ProcessFrame(silence);
            if (d.DiscardedSpeechMs > 0) discarded = d;
        }
        check(discarded is { State: AcousticState.Silence, DiscardedSpeechMs: 60, MinSpeechThresholdMs: 120 },
            "AcousticTurnDetector: discards short noise bursts (<120ms) with DiscardedSpeechMs/MinSpeechThresholdMs telemetry");

        // 2. PersistentVoiceClient proactive local idle dormancy -> Hibernating + wake-up + EmptyTranscriptCompleted
        int socketsCreated = 0;
        var createdSockets = new List<StubVoiceSocket>();
        var states = new List<VoiceConnectionState>();
        var emptyRawLengths = new List<int>();

        using var client = new PersistentVoiceClient(
            () =>
            {
                socketsCreated++;
                var s = new StubVoiceSocket(emitEmptyFinal: socketsCreated == 2);
                createdSockets.Add(s);
                return s;
            },
            turnOptions: new AcousticTurnOptions
            {
                OnsetWindowFrames = 8,
                OnsetRequiredVoicedFrames = 6,
                EndSilenceMs = 120,
                MinSpeechMs = 120
            },
            connectOnStart: true)
        {
            IdleDormancyTimeout = TimeSpan.FromMilliseconds(90)
        };

        client.ConnectionStateChanged += s => { lock (states) states.Add(s); };
        client.EmptyTranscriptCompleted += rawLen => { lock (emptyRawLengths) emptyRawLengths.Add(rawLen); };

        var audioChannel = Channel.CreateUnbounded<byte[]>();
        using var runCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task runTask = client.RunAsync(ReadChannelAsync(audioChannel.Reader, runCts.Token), runCts.Token);

        // Feed silence until idle auto-dormancy transitions Ready -> Hibernating
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline && client.ConnectionState != VoiceConnectionState.Hibernating)
        {
            await audioChannel.Writer.WriteAsync(silence, runCts.Token);
            await Task.Delay(20, runCts.Token);
        }
        bool enteredDormancy = client.ConnectionState == VoiceConnectionState.Hibernating && socketsCreated == 1;

        // Now speak to wake from Hibernating with pre-roll + trigger EmptyTranscriptCompleted on socket #2!
        for (int i = 0; i < 8; i++)
            await audioChannel.Writer.WriteAsync(tone, runCts.Token);
        for (int i = 0; i < 10; i++)
            await audioChannel.Writer.WriteAsync(silence, runCts.Token);

        audioChannel.Writer.Complete();
        await runTask;

        check(enteredDormancy && socketsCreated == 2 && emptyRawLengths.Count == 1 && emptyRawLengths[0] == 3,
            "PersistentVoiceClient: proactive local idle dormancy hibernates, wakes cleanly with pre-roll, and fires EmptyTranscriptCompleted");
    }

    private static void RunNarrationPolicyAndStateMachineChecks(Action<bool, string> check)
    {
        var policy = NarrationAutoDismissPolicy.Default;
        check(Math.Abs(policy.VisualAnswerDwellSeconds - 2.20) < 1e-6 &&
              Math.Abs(policy.ActionOnlyDwellSeconds(0) - 2.50) < 1e-6 &&
              Math.Abs(policy.ActionOnlyDwellSeconds(25) - 3.50) < 1e-6 &&
              Math.Abs(policy.ActionOnlyDwellSeconds(200) - 4.50) < 1e-6 &&
              Math.Abs(policy.ResolveDwellSeconds(200, hasVisualAnswer: false, isMidTask: true) - 4.50) < 1e-6,
            "NarrationAutoDismissPolicy: dwell timing matches 2.20s visual, clamp(2.5+0.04*chars,2.5,4.5) action, and 4.5s mid-task cap");

        // Natural timeout 220ms exit snapshot
        var natMid = policy.EvaluateExitSnapshot(NarrationExitKind.NaturalTimeout, 110);
        var natEnd = policy.EvaluateExitSnapshot(NarrationExitKind.NaturalTimeout, 220);
        check(Math.Abs(natMid.Opacity - 0.5) < 1e-6 &&
              Math.Abs(natMid.BlurRadius - 2.0) < 1e-6 &&
              Math.Abs(natMid.Scale - 0.98) < 1e-6 &&
              !natMid.IsComplete &&
              natEnd.IsComplete && natEnd.Opacity == 0.0 &&
              Math.Abs(natEnd.BlurRadius - 4.0) < 1e-6 &&
              Math.Abs(natEnd.Scale - 0.96) < 1e-6,
            "NarrationAutoDismissPolicy: 220ms NaturalTimeout smoothly animates opacity, 4pt blur, and 0.96x scale");

        // Active interrupt 67ms L-to-R wipe snapshot
        var intMid = policy.EvaluateExitSnapshot(NarrationExitKind.ActiveInterrupt, 33.5);
        var intEnd = policy.EvaluateExitSnapshot(NarrationExitKind.ActiveInterrupt, 67.0);
        check(Math.Abs(intMid.WipeProgress - 0.5) < 1e-6 &&
              intMid.BlurRadius == 0.0 && intMid.Scale == 1.0 && !intMid.IsComplete &&
              intEnd.IsComplete && intEnd.WipeProgress == 1.0,
            "NarrationAutoDismissPolicy: 67ms ActiveInterrupt produces crisp L-to-R wipe without blur or scale");

        // State machine: in-place replacement, hover pause + 0.80s resume grace, natural timeout, and active interrupt
        var sm = new NarrationCapsuleStateMachine(policy);
        double d1 = sm.ShowOrReplace("Opening Calculator", hasVisualAnswer: false, isMidTask: true);
        sm.Advance(1.5);
        // Hover pauses timer
        sm.SetHovered(true);
        double remWhileHovered = sm.RemainingDwellSeconds;
        sm.Advance(5.0);
        bool pausedWhileHovered = Math.Abs(sm.RemainingDwellSeconds - remWhileHovered) < 1e-6 && sm.Phase == NarrationPhase.Visible;
        // Replace in place resets timer without stacking; unhover, advance down to 0.2s, hover then unhover -> >= 0.80s grace!
        sm.SetHovered(false);
        double d2 = sm.ShowOrReplace("Done", hasVisualAnswer: true, isMidTask: false);
        sm.Advance(2.0); // 0.2s left (< 0.8s grace)
        sm.SetHovered(true);
        sm.SetHovered(false); // pointer exit ensures >= 0.80s grace!
        bool graceApplied = sm.RemainingDwellSeconds >= 0.80 - 1e-6;
        // Advance past grace (0.80s) into 220ms natural exit -> Exiting(NaturalTimeout), then Hidden
        sm.Advance(0.85);
        bool inNaturalExit = sm.Phase == NarrationPhase.Exiting && sm.ActiveExitKind == NarrationExitKind.NaturalTimeout;
        sm.Advance(0.25);
        bool hiddenAfterNatural = sm.Phase == NarrationPhase.Hidden;

        // Show again and actively interrupt with NewVoiceTurn -> 67ms wipe
        sm.ShowOrReplace("Searching...", hasVisualAnswer: false, isMidTask: true);
        bool interrupted = sm.Interrupt(NarrationInterruptReason.NewVoiceTurn);
        bool inInterruptExit = sm.Phase == NarrationPhase.Exiting &&
                               sm.ActiveExitKind == NarrationExitKind.ActiveInterrupt &&
                               sm.LastInterruptReason == NarrationInterruptReason.NewVoiceTurn;
        sm.Advance(0.07);
        check(d1 > 2.5 && Math.Abs(d2 - 2.20) < 1e-6 && pausedWhileHovered && graceApplied &&
              inNaturalExit && hiddenAfterNatural && interrupted && inInterruptExit && sm.Phase == NarrationPhase.Hidden,
            "NarrationCapsuleStateMachine: handles in-place replace, hover pause/0.8s grace, natural timeout, and active interrupt wipe");
    }

    private static async Task RunV110LiveFixChecksAsync(Action<bool, string> check)
    {
        // 1. VoiceBargeInPolicy: reject empty/punctuation/fillers; accept real short & long commands
        string?[] rejected = [null, "", "   ", "...", "。", "Uh.", "uh", "um", "erm", "er", "ah", "eh", "hm", "hmm", "mm", "mhm", "huh", "oh", "嗯", "呃", "啊", "哦", "唔", "额", "嗯...", " . Uh . "];
        bool allRejected = rejected.All(t =>
            !VoiceBargeInPolicy.ShouldInterruptActiveTurn(t, isFinal: false) &&
            !VoiceBargeInPolicy.ShouldInterruptActiveTurn(t, isFinal: true));

        string[] accepted = ["up.", "停", "stop", "说明天见吧", "much, much faster", "much faster", "wait", "Uh, stop"];
        bool allAccepted = accepted.All(t =>
            VoiceBargeInPolicy.ShouldInterruptActiveTurn(t, isFinal: false) &&
            VoiceBargeInPolicy.ShouldInterruptActiveTurn(t, isFinal: true));

        bool dropSemanticsOk =
            VoiceBargeInPolicy.ShouldDropNoiseFinalTranscript("", hasActiveTurn: false) &&
            VoiceBargeInPolicy.ShouldDropNoiseFinalTranscript("...", hasActiveTurn: false) &&
            VoiceBargeInPolicy.ShouldDropNoiseFinalTranscript("Uh.", hasActiveTurn: true) &&
            VoiceBargeInPolicy.ShouldDropNoiseFinalTranscript("嗯。", hasActiveTurn: true) &&
            !VoiceBargeInPolicy.ShouldDropNoiseFinalTranscript("嗯", hasActiveTurn: false) &&
            !VoiceBargeInPolicy.ShouldDropNoiseFinalTranscript("up.", hasActiveTurn: true) &&
            !VoiceBargeInPolicy.ShouldDropNoiseFinalTranscript("停", hasActiveTurn: true);

        check(allRejected && allAccepted && dropSemanticsOk,
            "VoiceBargeInPolicy: filters empty/punctuation/filler interjections while passing real commands");

        // 2. AgentSession: restores external focus on voice turn ONLY when IsForegroundSelf == true
        var selfFgDesktop = new FakeDesktopEnv { IsForegroundSelfValue = true };
        using (var sessionSelfFg = new AgentSession(
            new ScriptedModel("say \"ok\"\ndone\n"),
            SkydiveWireProtocol.Default,
            selfFgDesktop,
            new FakeOverlay(),
            NullTelemetrySink.Instance,
            new FakeArchive(),
            new FakeMemory()))
        {
            var r = await sessionSelfFg.SubmitTurnAsync("open notepad", fromVoice: true);
            check(r.Completed && selfFgDesktop.RestoreExternalFocusCalls == 1,
                "AgentSession: restores external focus on voice turn when IsForegroundSelf is true");
        }

        var externalFgDesktop = new FakeDesktopEnv { IsForegroundSelfValue = false };
        using (var sessionExternalFg = new AgentSession(
            new ScriptedModel("say \"ok\"\ndone\n", "say \"ok2\"\ndone\n"),
            SkydiveWireProtocol.Default,
            externalFgDesktop,
            new FakeOverlay(),
            NullTelemetrySink.Instance,
            new FakeArchive(),
            new FakeMemory()))
        {
            var rVoice = await sessionExternalFg.SubmitTurnAsync("scroll down", fromVoice: true);
            int callsAfterVoice = externalFgDesktop.RestoreExternalFocusCalls;
            var rText = await sessionExternalFg.SubmitTurnAsync("type hello", fromVoice: false);
            int callsAfterText = externalFgDesktop.RestoreExternalFocusCalls;
            check(rVoice.Completed && rText.Completed && callsAfterVoice == 0 && callsAfterText == 1,
                "AgentSession: skips focus restore on voice turn when IsForegroundSelf is false, still restores on text turn");
        }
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

    private static async IAsyncEnumerable<byte[]> ReadChannelAsync(
        ChannelReader<byte[]> reader,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var item in reader.ReadAllAsync(ct))
            yield return item;
    }

    private sealed class RecordingTelemetry(List<(string EventType, IReadOnlyDictionary<string, object?>? Fields)> events) : ITelemetrySink
    {
        public string? TelemetryDirectory => null;
        public void RecordEvent(string eventType, int turn, IReadOnlyDictionary<string, object?>? fields = null) =>
            events.Add((eventType, fields));
        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class ScriptedModel(params string[] outputs) : IAgentModelClient
    {
        private int _idx;
        public List<string> ReceivedUserTexts { get; } = [];
        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            ReceivedUserTexts.Add(request.UserText);
            string text = _idx < outputs.Length ? outputs[_idx++] : "say \"done\"\ndone\n";
            onTextDelta(text);
            return Task.FromResult(new ModelTurnOutcome(text, $"resp-{_idx}", "completed", true));
        }
        public void ResetConversation() { }
    }

    private sealed class FakeDesktopEnv : IDesktopEnvironment
    {
        public List<string> ExecutedTools { get; } = [];
        public int WaitForSettleCalls { get; private set; }
        public int RestoreExternalFocusCalls { get; private set; }
        public bool IsForegroundSelfValue { get; set; }
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "Main";
        public bool IsForegroundSelf => IsForegroundSelfValue;
        public IReadOnlyList<string> HeldInputs => [];
        public PixelRect? GetComposerExclusionRect() => new PixelRect(400, 10, 200, 40);
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct)
        {
            RestoreExternalFocusCalls++;
            return Task.FromResult(true);
        }
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, [1, 2, 3], 1000, 600, new PixelRect(0, 0, 1000, 600), 1, 1, "TestApp", "Main"));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct)
        {
            WaitForSettleCalls++;
            return Task.FromResult((baseline, true, true));
        }
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            ExecutedTools.Add(command.ToolName);
            return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true));
        }
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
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
        private int _seq;
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => ++_seq;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class FakeMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => "ok";
    }

    private sealed class StubVoiceSocket(bool emitEmptyFinal) : IVoiceSocketAdapter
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
            {
                _inbound.Writer.TryWrite("""{"type":"session.updated","session":{"type":"transcription","audio":{"input":{"format":{"type":"audio/pcm","rate":24000},"transcription":{"model":"mai-transcribe-2-streaming"},"turn_detection":null}}}}""");
            }
            else if (json.Contains("input_audio_buffer.commit", StringComparison.Ordinal))
            {
                _inbound.Writer.TryWrite("""{"type":"input_audio_buffer.committed","item_id":"item-1"}""");
                if (emitEmptyFinal)
                    _inbound.Writer.TryWrite("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item-1","status":"completed","transcript":"   "}""");
                else
                    _inbound.Writer.TryWrite("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item-1","status":"completed","transcript":"hello"}""");
            }
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken ct)
        {
            if (await _inbound.Reader.WaitToReadAsync(ct) && _inbound.Reader.TryRead(out var msg))
                return msg;
            return null;
        }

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
