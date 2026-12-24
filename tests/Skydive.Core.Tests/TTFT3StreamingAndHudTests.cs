using System.Collections.Concurrent;
using System.Text.Json;
using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Deterministic offline test suite for macOS PR #50 (TTFT-3):
/// incremental streaming `ink text1` &amp; prose narration, FIFO ink barrier, stash/restore on abort,
/// dismissed pill non-resurrection, early &lt;265ms cancel fade, leaf `TranscriptHudModel` (&lt;200ms ack,
/// zero broad SnapshotChanged fanout), cancelled ASR final discard, and monotonic `turn.ttf_*` telemetry.
/// </summary>
public static class TTFT3StreamingAndHudTests
{
    private static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xFF, 0xD9];

    public static async Task RunAsync(Action<bool, string> check)
    {
        await TestStreamingInkText1StartsOnColonUpdatesInPlaceAndFinalizesWithoutDuplicationAsync(check);
        TestInkTextPillTimingStreamingHoldAndEarlyCancelFade(check);
        TestNonVisualAndMalformedCommandsNeverTriggerStreamingPreview(check);
        TestStreamingProseNarrationCjkEnglishAmbiguousAsciiAndGuards(check);
        TestInkLayerEngineStashRestoreOnAbortAndFailure(check);
        await TestSameChunkTwoOverlappingInkText1LinesExecuteStrictlyFifoAsync(check);
        await TestInterruptedMidStreamInkText1CleansUpWithoutRemovingFinalizedPillsAsync(check);
        await TestDismissedStreamingInkText1DoesNotResurrectAndFailedActionSkipsTtfActionAsync(check);
        await TestMonotonicTurnLatencyTelemetryMilestonesAsync(check);
        await TestTranscriptHudModelZeroSnapshotFanoutAndLifecycleClearingAsync(check);
        await TestCancellingWaitingForAsrUtteranceDiscardsLateFinalAsync(check);
    }

    private static async Task TestStreamingInkText1StartsOnColonUpdatesInPlaceAndFinalizesWithoutDuplicationAsync(Action<bool, string> check)
    {
        var model = new ScriptedDeltaModel(
            ["ink text1 white 20 120,240:", "Hel", "lo ", "World\n", "done\n"]);
        var overlay = new StreamingRecordingOverlay();
        var telemetry = new RecordingTelemetry();
        using var session = CreateSession(model, overlay, telemetry);

        var report = await session.SubmitTurnAsync("show greeting", fromVoice: false);

        bool startedOnColon = overlay.StreamProjects.Count >= 3 &&
                              overlay.StreamProjects[0].Preview.Text == string.Empty &&
                              overlay.StreamProjects[1].Preview.Text == "Hel" &&
                              overlay.StreamProjects[^1].Preview.Text == "Hello ";
        Guid firstId = overlay.StreamProjects[0].Id;
        bool sameIdThroughout = overlay.StreamProjects.All(p => p.Id == firstId) &&
                                overlay.FinalizedStreams.Count == 1 &&
                                overlay.FinalizedStreams[0].Id == firstId &&
                                overlay.FinalizedStreams[0].Text == "Hello World";
        bool noDuplicateApply = overlay.CommittedTextIds.Count == 1 &&
                                overlay.CommittedTextIds[0] == InkTextRecord.FormatSyncId(firstId);

        // Also verify direct `text1` shorthand parses & streams identically.
        var directPreview = SkydiveWireProtocol.ParsePartialInkText1("text1 cyan 18 200,300:Hi", (1280, 720));
        bool directOk = directPreview is { Color: "cyan", Size: 18, X: 200, Y: 300, Text: "Hi" } &&
                        SkydiveWireProtocol.TryParseLine("text1 cyan 18 200,300:Hi", out var directCmd, out _) &&
                        directCmd?.Action is LabelAction { IsInkText: true, Text: "Hi", Color: "cyan" };

        check(report.Completed && startedOnColon && sameIdThroughout && noDuplicateApply && directOk,
            "TTFT-3: streaming ink text1/text1 starts on ':', updates in-place with stable ID, and finalizes without duplication");
    }

    private static void TestInkTextPillTimingStreamingHoldAndEarlyCancelFade(Action<bool, string> check)
    {
        var timing = InkTextPillTiming.Default;
        var ring = timing.Evaluate(0.05, 0, isStreaming: true);
        var morph = timing.Evaluate(0.18, 0, isStreaming: true);
        var emptyStreamHold = timing.Evaluate(0.40, 0, isStreaming: true);
        var midStreamHold = timing.Evaluate(5.0, 6, isStreaming: true);
        var settledAfterFinalize = timing.Evaluate(5.0, 6, isStreaming: false);

        // Early <265ms cancel fade preserves frozen entrance phase without snapping to Settled or flashing full text.
        var earlyCancelMid = timing.EvaluateStreamingCancelExit(
            rawExitElapsed: timing.WipeExitDuration * 0.5,
            streamElapsedAtCancel: 0.12,
            rawCount: 8);
        var earlyCancelEnd = timing.EvaluateStreamingCancelExit(
            rawExitElapsed: timing.WipeExitDuration,
            streamElapsedAtCancel: 0.12,
            rawCount: 8);

        check(ring.Phase == InkTextPillPhase.RingAppear &&
              morph.Phase == InkTextPillPhase.PillMorph &&
              emptyStreamHold.Phase == InkTextPillPhase.Streaming && emptyStreamHold.TrailingWhiteDotRatio == 1.0 &&
              midStreamHold.Phase == InkTextPillPhase.Streaming && midStreamHold.MetaballDetachProgress == 0.0 && midStreamHold.DetachedDotVisible &&
              settledAfterFinalize.Phase == InkTextPillPhase.Settled && !settledAfterFinalize.DetachedDotVisible &&
              earlyCancelMid.Frame.Phase == InkTextPillPhase.PillMorph && earlyCancelMid.Frame.TextOpacity == 0.0 &&
              earlyCancelMid.Opacity > 0.0 && earlyCancelMid.Opacity < 1.0 && earlyCancelMid.Scale < 1.0 &&
              earlyCancelEnd.Opacity == 0.0,
            "TTFT-3: InkTextPillTiming overlaps 265ms entrance, holds streaming dot until finalized, and fades early <265ms cancels without settled flash");
    }

    private static void TestNonVisualAndMalformedCommandsNeverTriggerStreamingPreview(Action<bool, string> check)
    {
        (double, double) bounds = (1280, 720);
        string[] mustBeNone =
        [
            "",
            "   ",
            "move 100,200",
            "move100,200",
            "click left",
            "sleep 250",
            "sleep500",
            "scroll -200",
            "hotkey ctrl+l",
            "ink pen red 4 10,10 20,20",
            "ink bg on black",
            "ink text1 100,200", // missing colon
            "ink text1 +10,-5:Relative", // relative coords disallowed
            "ink text1 2000,900:OutOfBounds", // outside bounds
            "ink text1 badtoken 100,200:Nope",
            "*** Begin Patch",
            "```wire",
            "{\"command\":\"sleep\",\"ms\":200}",
            "- move 100,200",
            "1. click left",
            "open_app Notepad",
            "task.finish",
            "foo.bar baz"
        ];

        bool allNone = mustBeNone.All(line =>
            SkydiveWireProtocol.ClassifyPartialLine(line, bounds).Kind == PartialLinePreviewKind.None);

        check(allNone,
            "TTFT-3: non-visual, malformed, relative/OOB, patch, fence, JSON, and legacy commands never trigger partial streaming preview");
    }

    private static void TestStreamingProseNarrationCjkEnglishAmbiguousAsciiAndGuards(Action<bool, string> check)
    {
        (double, double) bounds = (1280, 720);

        // CJK streams immediately; ASCII buffers first token until whitespace disambiguates it.
        var cjkImmediate = SkydiveWireProtocol.ClassifyPartialLine("我", bounds);
        var asciiAmbiguous = SkydiveWireProtocol.ClassifyPartialLine("Opening", bounds);
        var asciiDisambiguated = SkydiveWireProtocol.ClassifyPartialLine("Opening Calculator", bounds);
        var inlineHeldBack = SkydiveWireProtocol.ClassifyPartialLine("我先打开应用。hot", bounds);
        var inlineFullHeldBack = SkydiveWireProtocol.ClassifyPartialLine("我先打开应用。move 100,200", bounds);

        // Fullwidth space U+3000 trimming, unclosed double quote holdback, and code fence suppression.
        var fullwidthCmd = SkydiveWireProtocol.ClassifyPartialLine("\u3000move 100,200", bounds);
        var fullwidthProse = SkydiveWireProtocol.ClassifyPartialLine("\u3000你好世界", bounds);
        var unclosedQuote = SkydiveWireProtocol.ClassifyPartialLine("我先打开应用。canvas open title \"Note. move 100,200", bounds);

        var parser = new SkydiveWireStreamParser(resilient: true, pictureBounds: bounds);
        _ = parser.Feed("```\n");
        _ = parser.Feed("Checking inside fence");
        var insideFence = parser.GetCurrentPartialPreview();
        _ = parser.Feed("\n```\n");
        _ = parser.Feed("Checking outside fence");
        var outsideFence = parser.GetCurrentPartialPreview();

        check(cjkImmediate == PartialLinePreview.FromProse("我") &&
              asciiAmbiguous.Kind == PartialLinePreviewKind.None &&
              asciiDisambiguated == PartialLinePreview.FromProse("Opening Calculator") &&
              inlineHeldBack == PartialLinePreview.FromProse("我先打开应用。") &&
              inlineFullHeldBack == PartialLinePreview.FromProse("我先打开应用。") &&
              fullwidthCmd.Kind == PartialLinePreviewKind.None &&
              fullwidthProse == PartialLinePreview.FromProse("你好世界") &&
              unclosedQuote == PartialLinePreview.FromProse("我先打开应用。") &&
              insideFence.Kind == PartialLinePreviewKind.None &&
              outsideFence == PartialLinePreview.FromProse("Checking outside fence"),
            "TTFT-3: prose narration streams CJK & disambiguated ASCII while guarding U+3000, inline commands, unclosed quotes, and code fences");
    }

    private static void TestInkLayerEngineStashRestoreOnAbortAndFailure(Action<bool, string> check)
    {
        var engine = new InkLayerEngine(1280, 720);
        var prior = engine.CommitFormalText1(200, 200, "Original Formal", "white", 18);

        // Start overlapping streaming preview at same coords -> stashes prior formal label.
        Guid streamId = Guid.NewGuid();
        engine.BeginOrUpdateStreamingText1(streamId, 200, 200, "Streaming...", "white", 18);
        bool priorDisplacedWhileStreaming = engine.Texts.Count == 1 && engine.Texts[0].Id == streamId && engine.Texts[0].IsStreaming;

        // Abort/cancel streaming preview -> prior formal label is restored cleanly!
        bool cancelled = engine.CancelStreamingText1(streamId);
        bool priorRestoredOnCancel = engine.Texts.Count == 1 && engine.Texts[0].Id == prior.Id && !engine.Texts[0].IsStreaming;

        // Start again and fail finalization (empty text) -> preview removed & prior formal label restored!
        Guid streamId2 = Guid.NewGuid();
        engine.BeginOrUpdateStreamingText1(streamId2, 200, 200, "Bad", "white", 18);
        bool threwOnEmptyFinalize = false;
        try { engine.FinalizeStreamingText1(streamId2, 200, 200, "   ", "white", 18); }
        catch (AssistantException) { threwOnEmptyFinalize = true; }
        bool priorRestoredOnFail = engine.Texts.Count == 1 && engine.Texts[0].Id == prior.Id && !engine.Texts[0].IsStreaming;

        // Start again and finalize cleanly -> prior stash discarded & streaming pill becomes formal with SAME ID.
        Guid streamId3 = Guid.NewGuid();
        engine.BeginOrUpdateStreamingText1(streamId3, 200, 200, "New ", "white", 18);
        engine.FinalizeStreamingText1(streamId3, 200, 200, "New Formal", "white", 18);
        bool committedCleanly = engine.Texts.Count == 1 &&
                                engine.Texts[0].Id == streamId3 &&
                                !engine.Texts[0].IsStreaming &&
                                engine.Texts[0].Text == "New Formal";

        check(priorDisplacedWhileStreaming && cancelled && priorRestoredOnCancel &&
              threwOnEmptyFinalize && priorRestoredOnFail && committedCleanly,
            "TTFT-3: InkLayerEngine stashes overlapping formal ink text1 during streaming, restores on cancel/failure, and discards stash on clean finalize");
    }

    private static async Task TestSameChunkTwoOverlappingInkText1LinesExecuteStrictlyFifoAsync(Action<bool, string> check)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var overlay = new StreamingRecordingOverlay { FirstApplyGate = gate };
        var model = new GatedDeltaModel(async (emit, ct) =>
        {
            // Single SSE chunk contains completed Line 1 + partial Line 2 at identical coordinates!
            emit("ink text1 white 18 100,100:First\nink text1 white 18 100,100:Sec");
            // Give overlay worker a moment to block on FirstApplyGate.
            await Task.Delay(30, ct);
            bool heldWhileFirstBlocked = overlay.StreamProjects.Count == 0;
            gate.TrySetResult();
            // Allow First to finish and barrier callback to stream Second!
            await Task.Delay(40, ct);
            bool secondStreamedAfterFirst = overlay.StreamProjects.Any(p => p.Preview.Text == "Sec");
            emit("ond\ndone\n");
            return (heldWhileFirstBlocked && secondStreamedAfterFirst) ? "OK" : "BARRIER_VIOLATED";
        });

        using var session = CreateSession(model, overlay, new RecordingTelemetry());
        var report = await session.SubmitTurnAsync("two pills", fromVoice: false);

        check(report.Completed &&
              model.CustomResult == "OK" &&
              overlay.AppliedTexts.Contains("First") &&
              overlay.FinalizedStreams.Any(f => f.Text == "Second"),
            "TTFT-3: same-chunk two overlapping ink text1 lines enforce strict FIFO barrier without leapfrogging");
    }

    private static async Task TestInterruptedMidStreamInkText1CleansUpWithoutRemovingFinalizedPillsAsync(Action<bool, string> check)
    {
        var midStreamSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var overlay = new StreamingRecordingOverlay();
        var model = new GatedDeltaModel(async (emit, ct) =>
        {
            emit("ink text1 white 18 100,100:Finalized Pill\n");
            await Task.Delay(25, ct);
            emit("ink text1 white 18 300,300:Partial Unfinal");
            midStreamSignal.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return "NEVER";
        });

        using var session = CreateSession(model, overlay, new RecordingTelemetry());
        var turnTask = session.SubmitTurnAsync("interrupt mid-stream", fromVoice: false);
        await midStreamSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await session.InterruptAsync("user_stop");
        var report = await turnTask.WaitAsync(TimeSpan.FromSeconds(5));

        check(report.Interrupted &&
              overlay.CancelAllCount >= 1 &&
              overlay.ActiveStreamingIds.Count == 0 &&
              overlay.AppliedTexts.Contains("Finalized Pill"),
            "TTFT-3: interrupting mid-stream cancels unfinalized streaming ink text1 cleanly while keeping finalized pills");
    }

    private static async Task TestDismissedStreamingInkText1DoesNotResurrectAndFailedActionSkipsTtfActionAsync(Action<bool, string> check)
    {
        // Part 1: Dismiss streaming pill mid-line -> subsequent deltas & newline must NOT resurrect it!
        var overlay = new StreamingRecordingOverlay();
        var modelDismiss = new GatedDeltaModel((emit, _) =>
        {
            emit("ink text1 white 18 120,240:Hel");
            Guid activeId = overlay.StreamProjects[0].Id;
            overlay.SimulateUserDismiss(InkTextRecord.FormatSyncId(activeId));
            emit("lo World\n");
            emit("done\n");
            return Task.FromResult("DONE");
        });

        using (var session = CreateSession(modelDismiss, overlay, new RecordingTelemetry()))
        {
            var report = await session.SubmitTurnAsync("dismiss mid-stream", fromVoice: false);
            check(report.Completed &&
                  overlay.StreamProjects.Count == 1 &&
                  overlay.FinalizedStreams.Count == 0 &&
                  overlay.AppliedTexts.Count == 0,
                "TTFT-3: user-dismissed streaming ink text1 does not resurrect on subsequent same-line deltas or newline");
        }

        // Part 2: Failed external action must NOT emit turn.ttf_action!
        var failDesktop = new FakeDesktop { FailNextAction = true };
        var failTelemetry = new RecordingTelemetry();
        var failModel = new ScriptedDeltaModel(["move 100,100\nclick left\n"], ["say \"failed\"\ndone\n"]);
        using (var failSession = CreateSession(failModel, new StreamingRecordingOverlay(), failTelemetry, desktop: failDesktop))
        {
            _ = await failSession.SubmitTurnAsync("click target", fromVoice: false);
            bool noTtfActionOnFailure = !failTelemetry.Events.Any(e => e.Type == "turn.ttf_action");
            check(noTtfActionOnFailure,
                "TTFT-3: failed external action does NOT emit turn.ttf_action");
        }
    }

    private static async Task TestMonotonicTurnLatencyTelemetryMilestonesAsync(Action<bool, string> check)
    {
        double monoNow = 100.0;
        var telemetry = new RecordingTelemetry();
        var model = new GatedDeltaModel((emit, _) =>
        {
            monoNow += 0.050; // +50ms
            emit("正在点击。\n");
            monoNow += 0.080; // +130ms
            emit("move 100,100\n");
            return Task.FromResult("STEP1");
        }, followUpReply: "say \"done\"\ndone\n");

        using var session = CreateSession(model, new StreamingRecordingOverlay(), telemetry, monotonicNow: () => monoNow);
        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("utt-1");
        session.OnVoicePartialTranscript("帮我点击", "utt-1");
        session.OnVoiceSpeechStopped(itemId: "utt-1");
        monoNow += 0.045; // 45ms between speech_stop and final submission

        var report = await session.HandleVoiceFinalTranscriptAsync("帮我点击", itemId: "utt-1");

        var ack = telemetry.Events.FirstOrDefault(e => e.Type == "turn.ttf_acknowledge");
        var meaningful = telemetry.Events.FirstOrDefault(e => e.Type == "turn.ttf_meaningful");
        var action = telemetry.Events.FirstOrDefault(e => e.Type == "turn.ttf_action");

        bool hasAll = ack is not null && meaningful is not null && action is not null;
        double ackMs = ack is not null ? Convert.ToDouble(ack.Fields["ms_since_turn_start"]) : -1;
        double sinceStopMs = ack is not null && ack.Fields.TryGetValue("ms_since_speech_stop", out var ss) ? Convert.ToDouble(ss) : -1;
        double meaningfulMs = meaningful is not null ? Convert.ToDouble(meaningful.Fields["first_visible_glyph_ms"]) : -1;
        double actionMs = action is not null ? Convert.ToDouble(action.Fields["first_external_action_ms"]) : -1;

        check(report is { Completed: true } &&
              hasAll &&
              ackMs >= 0 &&
              Math.Abs(sinceStopMs - 45.0) < 0.5 &&
              meaningfulMs >= ackMs &&
              actionMs >= ackMs &&
              string.Equals(action!.Fields["tool"]?.ToString(), "move", StringComparison.Ordinal),
            "TTFT-3: emits monotonic turn.ttf_acknowledge (with ms_since_speech_stop), turn.ttf_meaningful, and turn.ttf_action");
    }

    private static async Task TestTranscriptHudModelZeroSnapshotFanoutAndLifecycleClearingAsync(Action<bool, string> check)
    {
        // Unit test leaf TranscriptHudModel formatting & deduplication.
        var hudModel = new TranscriptHudModel();
        int changeCount = 0;
        hudModel.Changed += _ => changeCount++;
        bool p1 = hudModel.ShowListeningPartial("  打开   计算器\n  并算一下  ");
        bool p1Dup = hudModel.ShowListeningPartial("打开 计算器 并算一下");
        string longSnippet = TranscriptHudModel.FormatSnippet(new string('A', 60));
        bool transEmpty = hudModel.ShowTranscribing(null);
        bool ackShown = hudModel.ShowAcknowledged("打开计算器", "voice");
        bool ackCleared = hudModel.ClearIfAcknowledged();
        bool ackClearedAgain = hudModel.ClearIfAcknowledged();

        bool modelOk = p1 && !p1Dup &&
                       longSnippet.Length == TranscriptHudModel.MaxDisplayCharacters && longSnippet.EndsWith('…') &&
                       transEmpty && ackShown && ackCleared && !ackClearedAgain &&
                       !hudModel.IsVisible && changeCount == 4;

        // Verify rapid OnVoicePartialTranscript updates emit ZERO AgentSession.SnapshotChanged fanout,
        // and stop/mute/disconnect/error clear TranscriptFeedback cleanly!
        var model = new ScriptedDeltaModel(["done\n"]);
        using var session = CreateSession(model, new StreamingRecordingOverlay(), new RecordingTelemetry());
        int snapshotCount = 0;
        session.SnapshotChanged += _ => Interlocked.Increment(ref snapshotCount);

        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u1");
        int snapBeforePartials = Volatile.Read(ref snapshotCount);
        session.OnVoicePartialTranscript("打", "u1");
        session.OnVoicePartialTranscript("打开", "u1");
        session.OnVoicePartialTranscript("打开日历", "u1");
        int snapAfterPartials = Volatile.Read(ref snapshotCount);
        bool zeroFanout = snapBeforePartials == snapAfterPartials &&
                          session.TranscriptFeedback.Phase == TranscriptHudPhase.ListeningPartial &&
                          session.TranscriptFeedback.Text == "打开日历";

        // Mute while idle clears TranscriptFeedback
        session.OnVoiceMutedChanged(true);
        bool clearedOnMute = !session.TranscriptFeedback.IsVisible;
        session.OnVoiceMutedChanged(false);

        // StopVoice clears TranscriptFeedback
        session.OnVoiceSpeechStarted("u2");
        session.OnVoicePartialTranscript("测试", "u2");
        session.OnVoiceSessionStopped(triggerConsolidation: false);
        bool clearedOnStop = !session.TranscriptFeedback.IsVisible;

        // Disconnected clears TranscriptFeedback
        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u3");
        session.OnVoicePartialTranscript("断线", "u3");
        session.OnVoiceDisconnected("socket_closed");
        bool clearedOnDisconnect = !session.TranscriptFeedback.IsVisible;

        // ASR error clears TranscriptFeedback
        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u4");
        session.OnVoicePartialTranscript("报错", "u4");
        session.OnVoiceTranscriptionError("asr_error", "u4");
        bool clearedOnError = !session.TranscriptFeedback.IsVisible;

        await Task.CompletedTask;
        check(modelOk && zeroFanout && clearedOnMute && clearedOnStop && clearedOnDisconnect && clearedOnError,
            "TTFT-3: leaf TranscriptHudModel has zero SnapshotChanged fanout and clears cleanly on mute/stop/disconnect/ASR error");
    }

    private static async Task TestCancellingWaitingForAsrUtteranceDiscardsLateFinalAsync(Action<bool, string> check)
    {
        var model = new ScriptedDeltaModel(["say \"should not run\"\ndone\n"]);
        var telemetry = new RecordingTelemetry();
        using var session = CreateSession(model, new StreamingRecordingOverlay(), telemetry);

        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("utt-cancel");
        session.OnVoicePartialTranscript("打开浏览器", "utt-cancel");
        session.OnVoiceSpeechStopped(itemId: "utt-cancel");
        bool showingTranscribing = session.TranscriptFeedback.Phase == TranscriptHudPhase.Transcribing;

        // User cancels while waiting for ASR final!
        await session.InterruptAsync("user_cancel");
        bool clearedOnCancel = !session.TranscriptFeedback.IsVisible;

        // Late-arriving ASR final for the cancelled utterance must be discarded cleanly.
        var lateReport = await session.HandleVoiceFinalTranscriptAsync("打开浏览器", itemId: "utt-cancel");

        check(showingTranscribing &&
              clearedOnCancel &&
              lateReport is null &&
              model.StreamCalls == 0 &&
              telemetry.Events.Any(e => e.Type == "voice.cancelled_transcript_discarded"),
            "TTFT-3: cancelling while awaiting ASR final clears HUD and discards late-arriving final without submitting turn");
    }

    private static AgentSession CreateSession(
        IAgentModelClient model,
        IOverlayPresenter overlay,
        ITelemetrySink telemetry,
        IDesktopEnvironment? desktop = null,
        Func<double>? monotonicNow = null) =>
        new(
            model,
            SkydiveWireProtocol.Default,
            desktop ?? new FakeDesktop(),
            overlay,
            telemetry,
            new NullArchive(),
            new NullMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false, SpeculativePartialAsrEnabled = false },
            monotonicNowProvider: monotonicNow);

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

    private sealed class ScriptedDeltaModel(params string[][] stepDeltas) : IAgentModelClient
    {
        private int _step;
        public int StreamCalls { get; private set; }

        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            StreamCalls++;
            string[] deltas = _step < stepDeltas.Length ? stepDeltas[_step++] : ["done\n"];
            foreach (string d in deltas)
            {
                ct.ThrowIfCancellationRequested();
                onTextDelta(d);
            }
            return Task.FromResult(new ModelTurnOutcome(string.Concat(deltas), $"resp_{StreamCalls}", "completed", true));
        }

        public void ResetConversation() { }
    }

    private sealed class GatedDeltaModel(Func<Action<string>, CancellationToken, Task<string>> step1, string? followUpReply = null) : IAgentModelClient
    {
        private int _call;
        public string CustomResult { get; private set; } = string.Empty;

        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            int idx = Interlocked.Increment(ref _call);
            if (idx == 1)
            {
                CustomResult = await step1(onTextDelta, ct).ConfigureAwait(false);
                return new ModelTurnOutcome(CustomResult, "resp_1", "completed", true);
            }
            string reply = followUpReply ?? "done\n";
            onTextDelta(reply);
            return new ModelTurnOutcome(reply, $"resp_{idx}", "completed", true);
        }

        public void ResetConversation() { }
    }

    private sealed class StreamingRecordingOverlay : IOverlayPresenter
    {
        public List<(Guid Id, PartialInkText1Preview Preview)> StreamProjects { get; } = [];
        public List<(Guid Id, string Text)> FinalizedStreams { get; } = [];
        public List<string> AppliedTexts { get; } = [];
        public List<string> CommittedTextIds { get; } = [];
        public HashSet<Guid> ActiveStreamingIds { get; } = [];
        public int CancelAllCount { get; private set; }
        public TaskCompletionSource? FirstApplyGate { get; set; }
        public event Action<string>? StreamingInkTextDismissed;

        public void SimulateUserDismiss(string syncId) => StreamingInkTextDismissed?.Invoke(syncId);

        public bool ProjectStreamingInkText1(Guid streamingId, PartialInkText1Preview preview, CapturedFrame? activeFrame)
        {
            StreamProjects.Add((streamingId, preview));
            ActiveStreamingIds.Add(streamingId);
            return true;
        }

        public Task<ToolExecutionResult> FinalizeStreamingInkText1Async(Guid streamingId, WireCommand command, CapturedFrame? activeFrame, CancellationToken ct)
        {
            ActiveStreamingIds.Remove(streamingId);
            string text = command.Action is LabelAction lbl ? lbl.Text : string.Empty;
            FinalizedStreams.Add((streamingId, text));
            CommittedTextIds.Add(InkTextRecord.FormatSyncId(streamingId));
            return Task.FromResult(ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, id = InkTextRecord.FormatSyncId(streamingId) })));
        }

        public bool CancelStreamingInkText1(Guid streamingId) => ActiveStreamingIds.Remove(streamingId);

        public int CancelAllStreamingInkTexts()
        {
            CancelAllCount++;
            int c = ActiveStreamingIds.Count;
            ActiveStreamingIds.Clear();
            return c;
        }

        public async Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct)
        {
            if (FirstApplyGate is { } gate)
            {
                FirstApplyGate = null;
                await gate.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            if (command.Action is LabelAction lbl)
                AppliedTexts.Add(lbl.Text);
            return ToolExecutionResult.Success("{\"ok\":true}");
        }

        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class FakeDesktop : IDesktopEnvironment
    {
        public bool FailNextAction { get; set; }
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "Window";
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, FakeJpeg, 1280, 720, new PixelRect(0, 0, 1280, 720), 101, 1001, "TestApp", "Window"));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            if (FailNextAction)
                return Task.FromResult(ToolExecutionResult.Failure("action.failed", "Simulated failure"));
            return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", mutatesDesktop: true));
        }
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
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
