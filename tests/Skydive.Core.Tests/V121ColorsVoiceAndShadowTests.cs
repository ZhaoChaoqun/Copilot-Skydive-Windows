using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Focused v1.21 Wave 1 regression suite covering:
/// - PR #89: Bounded Idle/Composing capsule, focus glow, and error card 3σ shadow-in-bounds invariants;
/// - PR #93: Single-source-of-truth SkydiveNamedColors (all 148 CSS3/CSS4 keywords, theme swatches, Chinese
///   aliases, hyphen/underscore normalization, grey->gray canonicalization, #RGB/#RRGGBB/#RRGGBBAA hex,
///   transparent rejection for text), `ink pen up [COLOR] [SIZE] [@SPEED] [X,Y]` alignment, and bounded
///   1-per-turn `done` error self-heal (excluding hangup and explicit cancel);
/// - PR #86: Smart-Turn 380ms/0.95/480ms defaults + `SKYDIVE_SMART_TURN_PROBE_SILENCE_MS`, preempted ASR
///   final deferral &amp; coalescing without launching doomed turns, bare-partial speculation skip while deferred,
///   immediate flush on empty newer final / watchdog timeout, and late empty final protection.
/// </summary>
internal static class V121ColorsVoiceAndShadowTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestHudCapsuleShadowInvariants(check);
        TestSkydiveNamedColorsAndInkPenUp(check);
        await TestBoundedStopErrorSelfHealAsync(check);
        await TestPreemptedVoiceFinalDeferralAndFlushAsync(check);
        await TestLateFinalIsolationAsync(check);
        await TestDeferredReplayDoesNotRefreshLifetimeAsync(check);
        await TestVoiceAdmissionBoundariesAsync(check);
    }

    private static void TestHudCapsuleShadowInvariants(Action<bool, string> check)
    {
        check(
            HudCapsuleShadowLayout.AreAllHudShadowsWithinPadding() &&
            HudCapsuleShadowLayout.CapsuleHorizontalReach < HudCapsuleShadowLayout.PanelPadX &&
            HudCapsuleShadowLayout.CapsuleTopReach < HudCapsuleShadowLayout.PanelPadTop &&
            HudCapsuleShadowLayout.CapsuleBottomReach < HudCapsuleShadowLayout.PanelPadBottom &&
            HudCapsuleShadowLayout.FocusHorizontalReach < HudCapsuleShadowLayout.PanelPadX &&
            HudCapsuleShadowLayout.FocusTopReach < HudCapsuleShadowLayout.PanelPadTop &&
            HudCapsuleShadowLayout.FocusBottomReach < HudCapsuleShadowLayout.PanelPadBottom &&
            HudCapsuleShadowLayout.ErrorCardHorizontalReach < HudCapsuleShadowLayout.PanelPadX &&
            HudCapsuleShadowLayout.ErrorCardBottomReach < HudCapsuleShadowLayout.PanelPadBottom &&
            !HudCapsuleShadowLayout.AreAllHudShadowsWithinPadding(padX: 10.0, padTop: 20.0, padBottom: 24.0),
            "v1.21 PR89: HudCapsuleShadowLayout bounds Idle/Composing capsule, focus glow, and error card 3σ shadows strictly inside HUD padding");
    }

    private static void TestSkydiveNamedColorsAndInkPenUp(Action<bool, string> check)
    {
        // All 148 W3C CSS3/CSS4 named colors exist and resolve
        bool all148 = SkydiveNamedColors.CssNamedColorNames.Count == SkydiveNamedColors.CssNamedColorCount &&
                      SkydiveNamedColors.CssNamedColorNames.All(n => SkydiveNamedColors.Resolve(n) is not null);

        var rebecca = SkydiveNamedColors.Resolve("rebeccapurple");
        var hyphenBlue = SkydiveNamedColors.Resolve("light-blue");
        var underscoreGrey = SkydiveNamedColors.Resolve("dark_grey");
        var chineseRed = SkydiveNamedColors.Resolve("红色");
        var hex8 = SkydiveNamedColors.Resolve("#00000080");
        var hex3 = SkydiveNamedColors.Resolve("#f0a");
        var clearAllowed = SkydiveNamedColors.Resolve("transparent", allowTransparent: true);
        var clearRejected = SkydiveNamedColors.Resolve("transparent", allowTransparent: false);
        var hex8ZeroAlphaRejected = SkydiveNamedColors.Resolve("#11223300", allowTransparent: false);
        var bogusRejected = SkydiveNamedColors.Resolve("notacolorname");

        check(
            all148 &&
            rebecca is { Canonical: "rebeccapurple", Red: 102, Green: 51, Blue: 153, Alpha: 255 } &&
            hyphenBlue is { Canonical: "lightblue", Red: 173, Green: 216, Blue: 230 } &&
            underscoreGrey is { Canonical: "darkgray", Red: 169, Green: 169, Blue: 169 } &&
            chineseRed is { Canonical: "red", Alpha: 255 } &&
            hex8 is { Red: 0, Green: 0, Blue: 0, Alpha: 0x80 } &&
            hex3 is { Red: 255, Green: 0, Blue: 170, Alpha: 255 } &&
            clearAllowed is { Canonical: "clear", Alpha: 0 } &&
            clearRejected is null &&
            hex8ZeroAlphaRejected is null &&
            bogusRejected is null,
            "v1.21 PR93: SkydiveNamedColors resolves all 148 CSS3 colors, hyphen/underscore/grey normalization, Chinese aliases, #RGB/#RRGGBBAA hex, and transparent rejection");

        // `ink pen up [COLOR] [SIZE] [@SPEED] [X,Y]` in any order before endpoint
        var upWithAll = (DrawShapeAction)SkydiveWireProtocol.ParseLine("ink pen up rebeccapurple 4 @1200 500,300").Action;
        var upReordered = (DrawShapeAction)SkydiveWireProtocol.ParseLine("ink pen up @600 6 light-blue 200,150").Action;
        var upBare = (DrawShapeAction)SkydiveWireProtocol.ParseLine("ink pen up").Action;
        var resilient = SkydiveWireProtocol.Default.CreateResilientStreamParser();
        var upBadColorCmds = resilient.Feed("ink pen up boguscolor 100,100\n").ToList();
        var resilient2 = SkydiveWireProtocol.Default.CreateResilientStreamParser();
        var upAfterPointCmds = resilient2.Feed("ink pen up 100,100 red\n").ToList();

        check(
            upWithAll is { Gesture: InkGestureKind.Up, Color: "rebeccapurple", StrokeWidth: 4, Speed: 1200 } &&
            upWithAll.Points.Count == 1 &&
            upReordered is { Gesture: InkGestureKind.Up, Color: "light-blue", StrokeWidth: 6, Speed: 600 } &&
            upBare is { Gesture: InkGestureKind.Up } && upBare.Points.Count == 0 &&
            upBadColorCmds.Count == 1 && upBadColorCmds[0].Action is InvalidCommandAction invColor && invColor.ErrorMessage.Contains("Unexpected ink color", StringComparison.Ordinal) &&
            upAfterPointCmds.Count == 1 && upAfterPointCmds[0].Action is InvalidCommandAction invStruct && invStruct.ErrorMessage.Contains("Invalid ink up syntax", StringComparison.Ordinal),
            "v1.21 PR93: ink pen up accepts optional [COLOR] [SIZE] [@SPEED] before optional X,Y and distinguishes unknown colors from syntax errors");
    }

    private static async Task TestBoundedStopErrorSelfHealAsync(Action<bool, string> check)
    {
        // Pure contract: allowStopErrorSelfHeal gates done-with-error continuation, while hangup always terminates.
        WireCommand[] errPlusDone =
        [
            new(1, "ink pen up bogus", "invalid", new InvalidCommandAction("ink pen up bogus", "Unexpected ink color")),
            new(2, "done", "done", new DoneAction(IsHangup: false))
        ];
        WireCommand[] errPlusHangup =
        [
            new(1, "ink pen up bogus", "invalid", new InvalidCommandAction("ink pen up bogus", "Unexpected ink color")),
            new(2, "hangup", "done", new DoneAction(IsHangup: true))
        ];
        bool pureAllowsOnce = AgentSession.ShouldContinueAfterResponse(
            errPlusDone, SkydiveWireProtocol.Default, anyFailed: true, batchTruncated: false, allowStopErrorSelfHeal: true);
        bool pureStopsWhenExhausted = !AgentSession.ShouldContinueAfterResponse(
            errPlusDone, SkydiveWireProtocol.Default, anyFailed: true, batchTruncated: false, allowStopErrorSelfHeal: false);
        bool pureHangupAlwaysStops = !AgentSession.ShouldContinueAfterResponse(
            errPlusHangup, SkydiveWireProtocol.Default, anyFailed: true, batchTruncated: false, allowStopErrorSelfHeal: true);

        // End-to-end: model emits invalid ink color + done twice -> self-heals ONCE (2 total model calls), then terminates cleanly!
        var events = new List<(string Event, Dictionary<string, object?> Fields)>();
        var model = new V121Model(
            (_, _) => Task.FromResult("ink pen up boguscolor\ndone\n"),
            (_, _) => Task.FromResult("ink pen up anotherbogus\ndone\n"),
            (_, _) => Task.FromResult("say \"Should not reach turn 3\"\ndone\n"));
        using var session = CreateSession(model, new V121Desktop(), new V121Telemetry(events));
        var report = await session.SubmitTurnAsync("Draw a stroke", fromVoice: false);

        int selfHealCount = events.Count(e => e.Event == "turn.stop_error_self_heal");
        bool gotSelfHealPrompt = model.UserTexts.Count == 2 &&
                                 model.UserTexts[1].Contains("[Self-heal after command errors]", StringComparison.Ordinal);
        check(
            pureAllowsOnce && pureStopsWhenExhausted && pureHangupAlwaysStops &&
            report.Completed && model.UserTexts.Count == 2 && selfHealCount == 1 && gotSelfHealPrompt,
            "v1.21 PR93: bounded stop error self-heal allows at most 1 self-heal continuation per user turn and always honors hangup");
    }

    private static async Task TestPreemptedVoiceFinalDeferralAndFlushAsync(Action<bool, string> check)
    {
        // 1. Utterance A stops -> user resumes speaking (Utterance B starts before A's Final arrives)
        //    -> A's Final is deferred into UnactedVoiceFragmentBuffer (0 doomed LLM turns!)
        //    -> B's Final arrives -> ONE coalesced turn containing both A and B!
        var events = new List<(string Event, Dictionary<string, object?> Fields)>();
        var model = new V121Model((_, _) => Task.FromResult("say \"All set\"\ndone\n"));
        using (var session = CreateSession(model, new V121Desktop(), new V121Telemetry(events)))
        {
            session.OnVoiceSessionStarted();
            session.OnVoiceSpeechStarted("utt-a");
            session.OnVoicePartialTranscript("Open Chrome", itemId: "utt-a");
            session.OnVoiceSpeechStopped(itemId: "utt-a");

            // User pauses ~450ms at a comma then continues speaking (Utterance B starts BEFORE A's Final arrives)
            session.OnVoiceSpeechStarted("utt-b");
            session.OnVoicePartialTranscript("and go to 2048", itemId: "utt-b");

            // A's Final arrives late while B is actively speaking -> MUST defer, ZERO LLM turns yet!
            var resA = await session.HandleVoiceFinalTranscriptAsync("Open Chrome", itemId: "utt-a");
            bool deferredWithoutTurn = resA is null &&
                                       model.UserTexts.Count == 0 &&
                                       session.HasDeferredPreemptedVoiceFragmentsForTesting &&
                                       events.Any(e => e.Event == "voice.fragment_deferred_while_speaking");

            // B finishes -> single coalesced turn containing BOTH "Open Chrome" and "and go to 2048"!
            session.OnVoiceSpeechStopped(itemId: "utt-b");
            var resB = await session.HandleVoiceFinalTranscriptAsync("and go to 2048", itemId: "utt-b");
            bool coalescedSingleTurn = resB is { Completed: true } &&
                                       model.UserTexts.Count == 1 &&
                                       model.UserTexts[0].Contains("Open Chrome", StringComparison.Ordinal) &&
                                       model.UserTexts[0].Contains("and go to 2048", StringComparison.Ordinal) &&
                                       events.Any(e => e.Event == "voice.unacted_coalesced" && Equals(e.Fields["deferred_before_submit"], true));

            check(deferredWithoutTurn && coalescedSingleTurn,
                "v1.21 PR86: preempted utterance A Final defers while B is speaking (0 doomed turns) and coalesces into 1 turn when B finishes");
        }

        // 2. Safety net: if newer utterance B completes EMPTY after A was deferred, flush A immediately so user speech is never lost!
        var flushEvents = new List<(string Event, Dictionary<string, object?> Fields)>();
        var flushModel = new V121Model((_, _) => Task.FromResult("say \"Flushed A\"\ndone\n"));
        using (var session = CreateSession(flushModel, new V121Desktop(), new V121Telemetry(flushEvents)))
        {
            session.OnVoiceSessionStarted();
            session.OnVoiceSpeechStarted("utt-1");
            session.OnVoicePartialTranscript("Show desktop", itemId: "utt-1");
            session.OnVoiceSpeechStopped(itemId: "utt-1");

            session.OnVoiceSpeechStarted("utt-2");
            session.OnVoicePartialTranscript("...", itemId: "utt-2");
            await session.HandleVoiceFinalTranscriptAsync("Show desktop", itemId: "utt-1");
            session.OnVoiceSpeechStopped(itemId: "utt-2");
            var flushedReport = await session.HandleVoiceFinalTranscriptAsync("   ", itemId: "utt-2");

            bool flushedOk = flushedReport is { Completed: true } &&
                             flushModel.UserTexts.Count == 1 &&
                             flushModel.UserTexts[0].Contains("Show desktop", StringComparison.Ordinal) &&
                             flushEvents.Any(e => e.Event == "voice.deferred_fragments_flushed" &&
                                                  Equals(e.Fields["reason"], "empty_newer_final"));
            check(flushedOk,
                "v1.21 PR86: empty newer utterance B flushes deferred utterance A immediately so real speech is never swallowed");
        }

        // 3. Late empty Final from preempted A must NOT wipe active newer B!
        var emptyGuardEvents = new List<(string Event, Dictionary<string, object?> Fields)>();
        var emptyGuardModel = new V121Model((_, _) => Task.FromResult("say \"OK\"\ndone\n"));
        using (var session = CreateSession(emptyGuardModel, new V121Desktop(), new V121Telemetry(emptyGuardEvents)))
        {
            session.OnVoiceSessionStarted();
            session.OnVoiceSpeechStarted("utt-old");
            session.OnVoicePartialTranscript("uh", itemId: "utt-old");
            session.OnVoiceSpeechStopped(itemId: "utt-old");

            session.OnVoiceSpeechStarted("utt-new");
            session.OnVoicePartialTranscript("Open Notepad", itemId: "utt-new");
            await session.HandleVoiceFinalTranscriptAsync("", itemId: "utt-old");

            bool preservedNew = emptyGuardEvents.Any(e => e.Event == "transcription.empty_completed" &&
                                                          Equals(e.Fields["preserved_newer_utterance"], true)) &&
                                session.ActiveUtteranceIdForTesting == "utt-new";
            check(preservedNew,
                "v1.21 PR86: late empty completion from preempted utterance A never wipes active newer utterance B");
        }
    }

    private static async Task TestLateFinalIsolationAsync(Action<bool, string> check)
    {
        var model = new V121Model((_, _) => Task.FromResult("say \"OK\"\ndone\n"));
        using var session = CreateSession(model, new V121Desktop(), NullTelemetrySink.Instance);
        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("earlier");
        session.OnVoiceSpeechStopped(itemId: "earlier");
        session.OnVoiceSpeechStarted("newer");
        session.OnVoiceSpeechStopped(itemId: "newer");
        var newer = await session.HandleVoiceFinalTranscriptAsync("Open calendar", itemId: "newer");
        var late = await session.HandleVoiceFinalTranscriptAsync("Open mail", itemId: "earlier");
        check(newer is { Completed: true } && late is null && model.UserTexts.Count == 1,
            "A delayed nonempty Final cannot start a second turn after its successor was submitted");

        session.OnVoiceSpeechStarted("before-lock");
        session.OnVoiceSpeechStopped(itemId: "before-lock");
        session.OnVoiceSpeechStarted("at-lock");
        session.InvalidateVoiceSessionGeneration(markSessionInactive: true);
        var stop = session.BeginEmergencyInterruptSynchronously("windows_session_unavailable");
        await session.CompleteEmergencyInterruptAsync(stop, "windows_session_unavailable");
        session.OnVoiceSessionStopped(triggerConsolidation: false);
        var closed = await session.HandleVoiceFinalTranscriptAsync("While locked", itemId: "closed");
        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("fresh");
        var old = await session.HandleVoiceFinalTranscriptAsync("Before lock", itemId: "before-lock");
        var stale = await session.HandleVoiceFinalTranscriptAsync("At lock", itemId: "at-lock");
        session.OnVoiceSpeechStopped(itemId: "fresh");
        var fresh = await session.HandleVoiceFinalTranscriptAsync("Read the page", itemId: "fresh");
        check(closed is null && old is null && stale is null && fresh is { Completed: true } &&
              model.UserTexts.Count == 2 && model.UserTexts[^1].Contains("Read the page") &&
              !model.UserTexts[^1].Contains("lock", StringComparison.OrdinalIgnoreCase),
            "Session invalidation retires active and preempted UIDs, rejects closed-session Finals and accepts fresh speech");
    }

    private static async Task TestVoiceAdmissionBoundariesAsync(Action<bool, string> check)
    {
        var model = new V121Model((_, _) => Task.FromResult("say \"OK\"\ndone\n"));
        using var session = CreateSession(model, new V121Desktop(), NullTelemetrySink.Instance, voiceHoldEnabled: true);
        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("pending");
        session.OnVoiceSpeechStopped(itemId: "pending");
        await session.SubmitTurnAsync("Use this instead", fromVoice: false);
        var obsolete = await session.HandleVoiceFinalTranscriptAsync("Stale command", itemId: "pending");
        check(obsolete is null && model.UserTexts.Count == 1 && session.ActiveUtteranceIdForTesting is null,
            "A submitted text turn retires the pending voice UID before a delayed Final can run");

        session.OnVoiceSpeechStarted("real");
        session.OnVoiceSpeechStopped(itemId: "real");
        session.OnVoiceSpeechStarted("noise");
        session.OnVoiceSpeechStopped(itemId: "noise");
        int before = model.UserTexts.Count;
        await session.HandleVoiceFinalTranscriptAsync("...", itemId: "noise");
        var real = await session.HandleVoiceFinalTranscriptAsync("Read calendar", itemId: "real");
        check(real is { Completed: true } && model.UserTexts.Count == before + 1 &&
              model.UserTexts[^1].Contains("Read calendar"),
            "A punctuation-only successor cannot retire a real Final which arrives just after it");

        session.OnVoiceSpeechStarted("adopting");
        session.OnVoiceSpeechStopped(itemId: "adopting");
        model.OnCancelPrewarm = () =>
        {
            model.OnCancelPrewarm = null;
            session.OnVoiceSpeechStarted("barge");
            session.OnVoiceSpeechStopped(itemId: "barge");
        };
        await session.HandleVoiceFinalTranscriptAsync("First task", itemId: "adopting");
        bool held = session.ActiveVoiceHoldCount == 1;
        await session.HandleVoiceFinalTranscriptAsync("...", itemId: "barge");
        check(held && session.ActiveVoiceHoldCount == 0,
            "Barge-in during adoption holds only the new UID and never re-arms the already resolved one");
    }

    private static async Task TestDeferredReplayDoesNotRefreshLifetimeAsync(Action<bool, string> check)
    {
        var now = DateTimeOffset.UtcNow;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new V121Model((_, ct) =>
        {
            entered.TrySetResult();
            return finish.Task.WaitAsync(ct);
        }, (_, _) => Task.FromResult("done\n"));
        using var session = CreateSession(model, new V121Desktop(), NullTelemetrySink.Instance, () => now);
        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("a");
        session.OnVoiceSpeechStopped(itemId: "a");
        session.OnVoiceSpeechStarted("b");
        await session.HandleVoiceFinalTranscriptAsync("earlier clause", itemId: "a");
        now = now.AddSeconds(14);
        session.OnVoiceSpeechStopped(itemId: "b");
        var replay = session.HandleVoiceFinalTranscriptAsync("...", itemId: "b");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        now = now.AddSeconds(2);
        var replacement = await session.SubmitTurnAsync("new request", fromVoice: true);
        finish.TrySetResult("done\n");
        await replay;
        check(replacement.Completed && model.UserTexts.Count == 2 && model.UserTexts[0].Contains("earlier clause") &&
              !model.UserTexts[1].Contains("earlier clause"),
            "Replaying a deferred Final after noise does not refresh its lifetime for a later barge-in");
    }

    private static AgentSession CreateSession(IAgentModelClient model, IDesktopEnvironment desktop, ITelemetrySink telemetry,
        Func<DateTimeOffset>? clock = null, bool voiceHoldEnabled = false) =>
        new(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            new V121Overlay(),
            telemetry,
            new V121Archive(),
            new V121Memory(),
            new AgentSessionOptions { EnableInterCommandPacing = false, VoiceHoldEnabled = voiceHoldEnabled }, clock: clock);

    private sealed class V121Desktop : IDesktopEnvironment
    {
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWindow";
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1056, 704, new PixelRect(0, 0, 1920, 1080), 101, 1, ActiveAppName, ActiveWindowTitle));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class V121Model(params Func<ModelTurnRequest, CancellationToken, Task<string>>[] turns) : IAgentModelClient
    {
        private int _idx;
        public Action? OnCancelPrewarm { get; set; }
        public void CancelPrewarmTasks() => OnCancelPrewarm?.Invoke();
        public List<string> UserTexts { get; } = [];
        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            UserTexts.Add(request.UserText);
            int i = Math.Min(_idx++, turns.Length - 1);
            string text = await turns[i](request, ct);
            onTextDelta(text);
            return new ModelTurnOutcome(text, $"resp-v121-{i}", "completed", true);
        }
        public void ResetConversation() => _idx = 0;
    }

    private sealed class V121Telemetry(List<(string Event, Dictionary<string, object?> Fields)> events) : ITelemetrySink
    {
        public string? TelemetryDirectory => null;
        public void RecordEvent(string eventName, int turnId, IReadOnlyDictionary<string, object?>? fields = null) =>
            events.Add((eventName, fields is null ? [] : new Dictionary<string, object?>(fields)));
        public string? SaveFrame(int turnId, int step, string tag, byte[] jpegBytes) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class V121Overlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class V121Archive : IScreenArchive
    {
        public int RecordFrame(byte[] jpeg, int w, int h, string app, string title, string trigger, string summary) => 1;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class V121Memory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => "ok";
    }
}
