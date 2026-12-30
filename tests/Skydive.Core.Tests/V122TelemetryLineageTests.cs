using System.Text.Json;
using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Focused v1.22 regression suite for PR #96 telemetry replay lineage:
/// - TelemetryLogger: strictly monotonic FIFO `seq` under concurrent writes, 0.1ms `session_elapsed_ms`,
///   caller-supplied domain `elapsed_ms` preservation alongside `session_elapsed_ms`, ISO-8601 fractional `ts`,
///   and `FormatCallId` / `FormatUtteranceId`;
/// - UnactedVoiceFragmentBuffer: co-stored `UtteranceId` lockstep across max-4 pruning, >10s expiry,
///   popping, explicit cancel, and `ComposePromptWithLineage`;
/// - End-to-end AgentSession lineage: `voice.speech_started` / `voice.speech_stopped` / `voice.fragment_deferred_while_speaking` /
///   `voice.unacted_coalesced` / `turn.start.utterance_ids` across coalesced fragments, and multi-round
///   `round` + `call_id` (`tNNN-rMM`) across `protocol.timing`, `model.turn`, `tool.exec`, and `continuation.input`.
/// </summary>
internal static class V122TelemetryLineageTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await TestTelemetryLoggerSubMsSeqAndDomainElapsedAsync(check);
        TestUnactedVoiceFragmentUtteranceIdLockstep(check);
        await TestEndToEndVoiceAndMultiRoundCallIdLineageAsync(check);
    }

    private static async Task TestTelemetryLoggerSubMsSeqAndDomainElapsedAsync(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"skydive-v122-telemetry-{Guid.NewGuid():N}");
        try
        {
            using var logger = new TelemetryLogger(tempDir, saveFrames: false, sessionId: "lin01");
            // Concurrent writes must produce strictly monotonic FIFO seq 1..32 in the JSONL file!
            var tasks = Enumerable.Range(0, 32).Select(idx => Task.Run(() =>
            {
                if (idx == 0)
                    logger.RecordEvent("sleep.executed", 1, new Dictionary<string, object?> { ["elapsed_ms"] = 812 });
                else
                    logger.RecordEvent("probe.tick", 1, new Dictionary<string, object?> { ["idx"] = idx });
            })).ToArray();
            await Task.WhenAll(tasks);

            string[] lines = await File.ReadAllLinesAsync(logger.EventsFilePath);
            var seqs = new List<long>();
            bool domainElapsedPreserved = false;
            bool allHaveSessionElapsedAndTs = lines.Length == 32;

            foreach (string line in lines)
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                long seq = root.GetProperty("seq").GetInt64();
                seqs.Add(seq);
                if (!root.TryGetProperty("session_elapsed_ms", out var sessEl) || sessEl.GetDouble() < 0 ||
                    !root.TryGetProperty("ts", out var tsProp) || !(tsProp.GetString()?.Contains('.') ?? false) ||
                    !root.TryGetProperty("mono_ns", out _))
                {
                    allHaveSessionElapsedAndTs = false;
                }
                if (root.GetProperty("event").GetString() == "sleep.executed" &&
                    root.GetProperty("elapsed_ms").GetInt32() == 812 &&
                    root.GetProperty("session_elapsed_ms").GetDouble() >= 0)
                {
                    domainElapsedPreserved = true;
                }
            }

            bool strictMonotonicSeq = seqs.SequenceEqual(Enumerable.Range(1, 32).Select(static i => (long)i));
            bool helpersOk = TelemetryLogger.FormatCallId(1, 2) == "t001-r02" &&
                             TelemetryLogger.FormatUtteranceId(7) == "u007" &&
                             logger.AllocateUtteranceId() == "u001" &&
                             logger.AllocateUtteranceId() == "u002";

            // Non-finite / non-numeric domain elapsed_ms falls back cleanly to session_elapsed_ms (never throws!)
            logger.RecordEvent("guard.nan_elapsed", 1, new Dictionary<string, object?> { ["elapsed_ms"] = double.NaN });
            logger.RecordEvent("guard.str_elapsed", 1, new Dictionary<string, object?> { ["elapsed_ms"] = "bad" });
            string[] tailLines = await File.ReadAllLinesAsync(logger.EventsFilePath);
            using var nanDoc = JsonDocument.Parse(tailLines[^2]);
            using var strDoc = JsonDocument.Parse(tailLines[^1]);
            bool domainGuardOk = nanDoc.RootElement.GetProperty("elapsed_ms").ValueKind == JsonValueKind.Number &&
                                 strDoc.RootElement.GetProperty("elapsed_ms").ValueKind == JsonValueKind.Number;

            check(strictMonotonicSeq && domainElapsedPreserved && allHaveSessionElapsedAndTs && helpersOk && domainGuardOk,
                "v1.22 PR96: TelemetryLogger emits strictly monotonic FIFO seq under concurrency, session-scoped AllocateUtteranceId, finite domain elapsed_ms fallback, and canonical IDs");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void TestUnactedVoiceFragmentUtteranceIdLockstep(Action<bool, string> check)
    {
        var buf = new UnactedVoiceFragmentBuffer(maxFragments: 2, maxWindowSeconds: 10.0);
        var t0 = DateTimeOffset.UtcNow;

        buf.Record("first", t0, t0, "u001");
        buf.Record("second", t0.AddSeconds(1), t0.AddSeconds(1), "u002");
        // Max-2 pruning evicts u001 in strict lockstep with "first"
        buf.Record("third", t0.AddSeconds(2), t0.AddSeconds(2), "u003");

        var composed = buf.ComposePromptWithLineage("fourth", "u004", t0.AddSeconds(3));
        bool prunedLockstep = composed.CoalescedCount == 2 &&
                              composed.UtteranceIds.SequenceEqual(["u002", "u003", "u004"]) &&
                              !composed.Prompt.Contains("first", StringComparison.Ordinal);

        // PopLatestFragment preserves u003 alongside "third"
        var popped = buf.PopLatestFragment(t0.AddSeconds(3));
        bool poppedLockstep = popped is { Text: "third", UtteranceId: "u003" };

        // Expiry (>10s) evicts u002 before composing
        var afterExpiry = buf.ComposePromptWithLineage("fresh", "u005", t0.AddSeconds(20));
        bool expiredLockstep = afterExpiry.CoalescedCount == 0 &&
                               afterExpiry.UtteranceIds.SequenceEqual(["u005"]);

        check(prunedLockstep && poppedLockstep && expiredLockstep,
            "v1.22 PR96: UnactedVoiceFragmentBuffer keeps co-stored utterance_ids strictly in lockstep across max-N pruning, popping, and >10s expiry");

        var continuous = new UnactedVoiceFragmentBuffer();
        continuous.Record("first", t0, t0, "a");
        continuous.Record("second", t0.AddSeconds(12), t0.AddSeconds(12), "b");
        continuous.Record("third", t0.AddSeconds(24), t0.AddSeconds(24), "c");
        var atCap = continuous.ComposePromptWithLineage("fourth", "d", t0.AddSeconds(30));
        var pastCap = continuous.ComposePromptWithLineage("fourth", "d", t0.AddSeconds(31));
        var idle = continuous.ComposePromptWithLineage("fresh", "e", t0.AddSeconds(39.01));
        check(atCap.UtteranceIds.SequenceEqual(["a", "b", "c", "d"]) &&
              pastCap.UtteranceIds.SequenceEqual(["b", "c", "d"]) && !pastCap.Prompt.Contains("first") &&
              idle.UtteranceIds.SequenceEqual(["e"]),
            "Continuous clauses survive 12s pauses, expire individually past 30s and all expire after 15s idle");
    }

    private static async Task TestEndToEndVoiceAndMultiRoundCallIdLineageAsync(Action<bool, string> check)
    {
        var events = new List<(string Event, int Turn, Dictionary<string, object?> Fields)>();
        var model = new V122Model(
            (_, _) => Task.FromResult("move 200,200\nclick\n"),
            (_, _) => Task.FromResult("say \"All done\"\ndone\n"));
        using var session = new AgentSession(
            model,
            SkydiveWireProtocol.Default,
            new V122Desktop(),
            new V122Overlay(),
            new V122Telemetry(events),
            new V122Archive(),
            new V122Memory(),
            new AgentSessionOptions { EnableInterCommandPacing = false });

        session.OnVoiceSessionStarted();
        // Utterance A deferred while B starts -> coalesced into Turn 1 with utterance_ids = ["u001", "u002"]!
        session.OnVoiceSpeechStarted("u001");
        session.OnVoicePartialTranscript("Open menu", itemId: "u001");
        session.OnVoiceSpeechStopped(itemId: "u001");

        session.OnVoiceSpeechStarted("u002");
        session.OnVoicePartialTranscript("and click OK", itemId: "u002");
        await session.HandleVoiceFinalTranscriptAsync("Open menu", itemId: "u001");
        session.OnVoiceSpeechStopped(itemId: "u002");
        var report = await session.HandleVoiceFinalTranscriptAsync("and click OK", itemId: "u002");

        var startEv = events.FirstOrDefault(e => e.Event == "turn.start");
        var startUids = startEv.Fields?.GetValueOrDefault("utterance_ids") as IReadOnlyList<string>;
        bool voiceLineageOk =
            events.Any(e => e.Event == "voice.speech_started" && Equals(e.Fields["utterance_id"], "u001")) &&
            events.Any(e => e.Event == "voice.speech_stopped" && Equals(e.Fields["utterance_id"], "u002")) &&
            events.Any(e => e.Event == "voice.fragment_deferred_while_speaking" && Equals(e.Fields["utterance_id"], "u001")) &&
            startUids is not null && startUids.SequenceEqual(["u001", "u002"]);

        bool roundLineageOk =
            events.Any(e => e.Event == "model.turn" && Equals(e.Fields["round"], 1) && Equals(e.Fields["call_id"], "t001-r01")) &&
            events.Any(e => e.Event == "tool.exec" && Equals(e.Fields["round"], 1) && Equals(e.Fields["call_id"], "t001-r01")) &&
            events.Any(e => e.Event == "continuation.input" && Equals(e.Fields["round"], 2) && Equals(e.Fields["call_id"], "t001-r02") && Equals(e.Fields["trigger"], "continuation")) &&
            events.Any(e => e.Event == "model.turn" && Equals(e.Fields["round"], 2) && Equals(e.Fields["call_id"], "t001-r02")) &&
            events.Any(e => e.Event == "protocol.timing" && Equals(e.Fields["call_id"], "t001-r01")) &&
            events.Any(e => e.Event == "protocol.timing" && Equals(e.Fields["call_id"], "t001-r02"));

        check(report is { Completed: true } && voiceLineageOk && roundLineageOk &&
              events.Count(e => e.Event == "voice.speech_started") == 2 &&
              events.Count(e => e.Event == "voice.speech_stopped") == 2,
            "v1.22 PR96: end-to-end telemetry records exact single-emitted speech boundaries, coalesced utterance_ids on turn.start, and multi-round call_id (t001-r01 / t001-r02)");

        // Budget exhaustion at maxSteps == 1 must NOT emit a dangling continuation.input for non-existent r02!
        var capEvents = new List<(string Event, int Turn, Dictionary<string, object?> Fields)>();
        var capModel = new V122Model(
            (_, _) => Task.FromResult("move 200,200\nclick\n"),
            (_, _) => Task.FromResult("say \"Budget summary\"\ndone\n"));
        using var capSession = new AgentSession(
            capModel,
            SkydiveWireProtocol.Default,
            new V122Desktop(),
            new V122Overlay(),
            new V122Telemetry(capEvents),
            new V122Archive(),
            new V122Memory(),
            new AgentSessionOptions { EnableInterCommandPacing = false, MaxStepsPerTurn = 1 });
        var capReport = await capSession.SubmitTurnAsync("Click once", fromVoice: false);
        check(capReport.BudgetExhausted && !capEvents.Any(e => e.Event == "continuation.input"),
            "v1.22 PR96 P1: maxSteps budget exhaustion never emits a dangling continuation.input for a non-existent next round");

        // 4. Codex Round-2 P1 #1: Server item_id arriving on speech_stopped / completed MUST stay aliased to immutable uNNN from speech_started!
        {
            var srvEvents = new List<(string Event, int Turn, Dictionary<string, object?> Fields)>();
            var srvTelemetry = new V122Telemetry(srvEvents);
            using var voice = new PersistentVoiceClient(
                HybridVadConfiguration.Default,
                AzureTurnDetectionMode.ServerVad,
                telemetry: srvTelemetry,
                outboundSenderOverride: _ => { });
            string? startedUid = null;
            voice.SpeechStarted += uid => startedUid = uid;
            await voice.ConnectDirectAsync();
            voice.HandleServerEventJson("""{"type":"session.updated"}""");
            voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started"}""");
            voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped","item_id":"item_srv_42"}""");
            string? stoppedUid = voice.LastSpeechStoppedItemId;
            string? resolvedFinalUid = null;
            voice.CompletedTranscriptReceived += (itemId, _, _) => resolvedFinalUid = voice.ResolveUtteranceIdForCompletedItem(itemId);
            voice.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_srv_42","transcript":"Open Chrome"}""");

            check(startedUid == "u001" && stoppedUid == "u001" && resolvedFinalUid == "u001",
                "v1.22 PR96 R2 P1 #1: early server item_id stays aliased to immutable u001 across speech_started, speech_stopped, and completed");
        }

        // 5. Codex Round-2 P1 #2: Deferred A(u001) -> noise B(u002) triggers replay of A -> C(u003) barges in before A acts -> turn.start MUST carry [u001, u003], NEVER [u002, u003]!
        {
            var replayEvents = new List<(string Event, int Turn, Dictionary<string, object?> Fields)>();
            var turn1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseTurn1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var replayModel = new V122Model(
                async (_, ct) =>
                {
                    turn1Entered.TrySetResult();
                    await releaseTurn1.Task.WaitAsync(ct);
                    return "say \"Turn 1\"\ndone\n";
                },
                (_, _) => Task.FromResult("say \"Merged A+C\"\ndone\n"));
            using var replaySession = new AgentSession(
                replayModel,
                SkydiveWireProtocol.Default,
                new V122Desktop(),
                new V122Overlay(),
                new V122Telemetry(replayEvents),
                new V122Archive(),
                new V122Memory(),
                new AgentSessionOptions { EnableInterCommandPacing = false, MaxStepsPerTurn = 4 });

            replaySession.OnVoiceSessionStarted();
            replaySession.OnVoiceSpeechStarted("u001");
            replaySession.OnVoiceSpeechStopped(itemId: "u001");
            replaySession.OnVoiceSpeechStarted("u002");
            // A finishes while B is active -> deferred as ("Open settings", u001)
            await replaySession.HandleVoiceFinalTranscriptAsync("Open settings", itemId: "u001");
            replaySession.OnVoiceSpeechStopped(itemId: "u002");
            // B finishes as punctuation-only noise -> clears u002 & starts replaying A(u001)
            Task<AgentTurnReport?> replayTaskA = replaySession.HandleVoiceFinalTranscriptAsync("...", itemId: "u002");
            await turn1Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            // C(u003) arrives while A is running: under #190 single-track, non-brake Final updates SingleTrackPlan
            // in-flight (preserving A's SSE!) and drains via single_track_drain with exact [u001, u003] lineage!
            replaySession.OnVoiceSpeechStarted("u003");
            replaySession.OnVoiceSpeechStopped(itemId: "u003");
            var finalReportC = await replaySession.HandleVoiceFinalTranscriptAsync("and toggle dark mode", itemId: "u003");
            releaseTurn1.TrySetResult();
            var completedReportA = await replayTaskA;

            var drainEvent = replayEvents.LastOrDefault(e => e.Event == "continuation.input" &&
                Equals(e.Fields?.GetValueOrDefault("trigger"), "single_track_drain"));
            var uids = drainEvent.Fields?.GetValueOrDefault("utterance_ids") as IReadOnlyList<string>;
            check(finalReportC is null && completedReportA is { Completed: true } &&
                  uids is not null && uids.SequenceEqual(["u001", "u003"]),
                "v1.22 PR96 + v1.79 #190: replayed deferred A(u001) after noise B(u002) followed by C(u003) drains cleanly with exact [u001, u003] lineage");
        }

        // 6. Out-of-order delayed OnVoiceSpeechStopped(u001) after OnVoiceSpeechStarted(u002) MUST emit u001 without clobbering B(u002)!
        {
            var oooEvents = new List<(string Event, int Turn, Dictionary<string, object?> Fields)>();
            using var oooSession = new AgentSession(
                new V122Model((_, _) => Task.FromResult("say \"OK\"\ndone\n")),
                SkydiveWireProtocol.Default,
                new V122Desktop(),
                new V122Overlay(),
                new V122Telemetry(oooEvents),
                new V122Archive(),
                new V122Memory(),
                new AgentSessionOptions { EnableInterCommandPacing = false });
            oooSession.OnVoiceSessionStarted();
            oooSession.OnVoiceSpeechStarted("u001");
            oooSession.OnVoiceSpeechStarted("u002"); // B starts before A's async SpeechStopped callback fires!
            oooSession.OnVoiceSpeechStopped(itemId: "u001"); // Delayed stop for A
            var delayedStop = oooEvents.LastOrDefault(e => e.Event == "voice.speech_stopped");
            bool delayedStopOk = delayedStop.Fields is not null && Equals(delayedStop.Fields["utterance_id"], "u001") &&
                                 oooSession.ActiveUtteranceIdForTesting is null; // B stays active without being clobbered by A!
            await oooSession.HandleVoiceFinalTranscriptAsync("Delayed A", itemId: "u001"); // Deferred as u001!
            oooSession.OnVoiceSpeechStopped(itemId: "u002");
            var stopB = oooEvents.LastOrDefault(e => e.Event == "voice.speech_stopped");
            bool stopBOk = stopB.Fields is not null && Equals(stopB.Fields["utterance_id"], "u002") &&
                           oooSession.ActiveUtteranceIdForTesting == "u002";
            var bReport = await oooSession.HandleVoiceFinalTranscriptAsync("Hello B", itemId: "u002");
            var bStart = oooEvents.LastOrDefault(e => e.Event == "turn.start");
            var bUids = bStart.Fields?.GetValueOrDefault("utterance_ids") as IReadOnlyList<string>;
            check(delayedStopOk && stopBOk && bReport is { Completed: true } && bUids is not null && bUids.SequenceEqual(["u001", "u002"]),
                "v1.22 PR96 R2B: out-of-order delayed SpeechStopped(u001) after SpeechStarted(u002) emits u001, defers A(u001), and preserves active B(u002)");
        }
    }

    private sealed class V122Desktop : IDesktopEnvironment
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
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true, landedPixel: new DesktopPixel(200, 200), landedImagePoint: (200, 200)));
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class V122Model(params Func<ModelTurnRequest, CancellationToken, Task<string>>[] turns) : IAgentModelClient
    {
        private int _idx;
        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            int i = Math.Min(_idx++, turns.Length - 1);
            string text = await turns[i](request, ct);
            onTextDelta(text);
            return new ModelTurnOutcome(text, $"resp-v122-{i}", "completed", true);
        }
        public void ResetConversation() => _idx = 0;
    }

    private sealed class V122Telemetry(List<(string Event, int Turn, Dictionary<string, object?> Fields)> events) : ITelemetrySink
    {
        private long _uttSeq;
        public string? TelemetryDirectory => null;
        public string AllocateUtteranceId() => TelemetryLogger.FormatUtteranceId(Interlocked.Increment(ref _uttSeq));
        public void RecordEvent(string eventName, int turnId, IReadOnlyDictionary<string, object?>? fields = null) =>
            events.Add((eventName, turnId, fields is null ? [] : new Dictionary<string, object?>(fields)));
        public string? SaveFrame(int turnId, int step, string tag, byte[] jpegBytes) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class V122Overlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class V122Archive : IScreenArchive
    {
        public int RecordFrame(byte[] jpeg, int w, int h, string app, string title, string trigger, string summary) => 1;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class V122Memory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => "ok";
    }
}
