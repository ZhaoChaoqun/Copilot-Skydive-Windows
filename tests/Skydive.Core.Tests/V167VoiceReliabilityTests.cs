using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace Skydive.Core.Tests;

internal static class V167VoiceReliabilityTests
{
    private sealed class CapturingTelemetry : ITelemetrySink
    {
        public ConcurrentQueue<(string Type, IReadOnlyDictionary<string, object?> Fields)> Events { get; } = new();
        private int _uttSeq;

        public string? TelemetryDirectory => null;

        public string AllocateUtteranceId() => $"u{Interlocked.Increment(ref _uttSeq):D3}";

        public void RecordEvent(string eventType, int turn = 0, IReadOnlyDictionary<string, object?>? fields = null) =>
            Events.Enqueue((eventType, fields ?? new Dictionary<string, object?>()));

        public string? SaveFrame(int turn, int step, string label, byte[] jpegBytes) => null;

        public string? GenerateHtmlReport() => null;
    }

    private sealed class ConstantPredictor(float probability) : IAcousticTurnPredictor
    {
        public TurnPredictionResult? PredictEndOfTurn(ReadOnlySpan<byte> pcm16Mono24k) =>
            new(probability, 1.0);
    }

    private sealed class ScriptedVoiceSocket : IVoiceSocketAdapter
    {
        private readonly Action<ScriptedVoiceSocket, string>? _onSend;
        private readonly Channel<string?> _inbound = Channel.CreateUnbounded<string?>();
        private int _closed;

        public ScriptedVoiceSocket(Action<ScriptedVoiceSocket, string>? onSend = null)
        {
            _onSend = onSend;
        }

        public ConcurrentQueue<string> SentTypes { get; } = new();
        public int CloseCount { get; private set; }
        public WebSocketState State => Volatile.Read(ref _closed) == 0 ? WebSocketState.Open : WebSocketState.Closed;

        public void EnqueueInbound(string? json) => _inbound.Writer.TryWrite(json);

        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct) =>
            Task.CompletedTask;

        public Task SendTextAsync(string json, CancellationToken ct)
        {
            using (var doc = JsonDocument.Parse(json))
            {
                if (doc.RootElement.TryGetProperty("type", out var t) && t.GetString() is { } s)
                    SentTypes.Enqueue(s);
            }
            _onSend?.Invoke(this, json);
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken ct)
        {
            if (!await _inbound.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                return null;
            return _inbound.Reader.TryRead(out var msg) ? msg : null;
        }

        public Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                CloseCount++;
                _inbound.Writer.TryComplete();
            }
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                CloseCount++;
                _inbound.Writer.TryComplete();
            }
            return ValueTask.CompletedTask;
        }
    }

    private static byte[] MakePcm(int ms, double amplitude)
    {
        int samples = VoiceLive.SampleRate * ms / 1000;
        var buf = new byte[samples * 2];
        short value = (short)Math.Clamp(amplitude * short.MaxValue, short.MinValue, short.MaxValue);
        for (int i = 0; i < samples; i++)
        {
            double s = Math.Sin(2.0 * Math.PI * 440.0 * i / VoiceLive.SampleRate);
            short sample = (short)(s * value);
            buf[i * 2] = (byte)(sample & 0xFF);
            buf[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
        }
        return buf;
    }

    private static string MakeSessionUpdatedJson()
    {
        string modelJson = JsonSerializer.Serialize(AzureConnection.SpeechModel);
        return $"{{\"type\":\"session.updated\",\"session\":{{\"type\":\"transcription\",\"audio\":{{\"input\":{{\"format\":{{\"type\":\"audio/pcm\",\"rate\":24000}},\"transcription\":{{\"model\":{modelJson}}},\"turn_detection\":null}}}}}}}}";
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        await TestDirectByteBoundary0And4798And4800Async(check);
        await TestShortTrailingContinuationPromotesPrefixReadyAndPendingAsync(check);
        await TestShortSecondTentativeRestoresPrefixMetadataAndKeepsGuardAsync(check);
        await TestSoleShortTentativeDroppedAndSuppressesTailAsync(check);
        await TestResidualClearFailureOnOverrideFencesDirtyBufferAndRecoversAsync(check);
        await TestResidualClearFailureOnLiveSocketDeliversReadyPrefixAndWakesFreshSocketAsync(check);
        await TestFailedDirectCommitRetainsBytesAndStaleGenCannotPolluteAsync(check);
        await TestServerVadNullSocketDoesNotIncrementOutboundBytesAsync(check);
        await TestSoleTentativeServerFailureSuppressesSpokenTailAcrossReconnectAsync(check);
        await TestVoiceLiveSessionUpdateRejectionIncludesServerDetailAsync(check);
        await TestRound1CodexP1AndP2RegressionsAsync(check);
    }

    private static async Task TestDirectByteBoundary0And4798And4800Async(Action<bool, string> check)
    {
        double now = 100.0;
        var sentTypes = new List<string>();
        var discards = new List<(string? Uid, SpeechDiscardReason Reason)>();
        var finals = new List<string>();
        int stops = 0;
        var telemetry = new CapturingTelemetry();

        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration
            {
                SpeechStartThreshold = 0.015,
                SpeechStopThreshold = 0.008,
                MinOnsetFrames = 1,
                MinSpeechMs = 20,
                SilenceDurationMs = 500
            },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            outboundSenderOverride: json =>
            {
                using var doc = JsonDocument.Parse(json);
                sentTypes.Add(doc.RootElement.GetProperty("type").GetString()!);
            },
            telemetry: telemetry,
            nowProvider: () => now);
        client.SpeechDiscarded += (uid, r) => discards.Add((uid, r));
        client.SpeechStopped += (_, _, _) => stops++;
        client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        sentTypes.Clear();

        // 1. 0 bytes explicit commit -> dropped empty without wire commit, speech stop, or spurious discard.
        await client.CommitAudioBufferAsync();
        var drop0 = telemetry.Events.LastOrDefault(e => e.Type == "voice.asr_pending_commit_dropped_empty");
        bool zeroOk = sentTypes.Count == 0 && stops == 0 && discards.Count == 0 &&
                      client.PendingCommitSlotCountForTesting == 0 &&
                      drop0.Fields is not null && drop0.Fields["buffered_bytes"] is 0 && drop0.Fields["min_commit_bytes"] is 4800;

        // 2. 4798 bytes (< 4800 B) spoken audio + explicit commit -> dropped empty, ShortBurst emitted, residual clear sent!
        byte[] speech4798 = MakePcm(100, 0.12)[..4798];
        await client.AppendAudioPcm16Async(speech4798);
        bool tracked4798 = client.DirectOutboundAudioBytesForTesting == 4798;
        await client.CommitAudioBufferAsync();
        var drop4798 = telemetry.Events.LastOrDefault(e => e.Type == "voice.asr_pending_commit_dropped_empty");
        bool shortOk = tracked4798 &&
                       !sentTypes.Contains("input_audio_buffer.commit") &&
                       sentTypes.Contains("input_audio_buffer.clear") &&
                       stops == 0 &&
                       discards.Count == 1 && discards[0].Reason == SpeechDiscardReason.ShortBurst &&
                       client.DirectOutboundAudioBytesForTesting == 0 &&
                       client.PendingCommitSlotCountForTesting == 0 &&
                       drop4798.Fields is not null && drop4798.Fields["buffered_bytes"] is 4798;

        // 3. Exact 4800 bytes (100 ms) spoken audio + explicit commit -> commits cleanly and zeroes counter!
        sentTypes.Clear();
        byte[] speech4800 = MakePcm(100, 0.12);
        await client.AppendAudioPcm16Async(speech4800);
        bool tracked4800 = client.DirectOutboundAudioBytesForTesting == 4800;
        await client.CommitAudioBufferAsync();
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_exact"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_exact","transcript":"exact 100ms"}""");
        bool exactOk = tracked4800 &&
                       sentTypes.Count(t => t == "input_audio_buffer.commit") == 1 &&
                       stops == 1 &&
                       client.DirectOutboundAudioBytesForTesting == 0 &&
                       finals.SequenceEqual(["exact 100ms"]);

        check(zeroOk && shortOk && exactOk,
            $"v1.67 #148: Direct byte floor enforces exact 0/4798/4800 B boundary (zero={zeroOk}, short4798={shortOk}, exact4800={exactOk})");
    }

    private static async Task TestShortTrailingContinuationPromotesPrefixReadyAndPendingAsync(Action<bool, string> check)
    {
        foreach (bool a1ReadyBeforeShortTail in new[] { true, false })
        {
            double now = 200.0;
            var sentTypes = new List<string>();
            var finals = new List<string>();
            int stops = 0;
            var telemetry = new CapturingTelemetry();

            using var client = new PersistentVoiceClient(
                vadConfiguration: new HybridVadConfiguration
                {
                    SpeechStartThreshold = 0.015,
                    SpeechStopThreshold = 0.008,
                    MinOnsetFrames = 1,
                    MinSpeechMs = 40,
                    SilenceDurationMs = 1200,
                    SmartTurnProbeSilenceMs = 400,
                    SmartTurnTentativeCommitMs = 800,
                    SmartTurnMaxSilenceMs = 1200
                },
                turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
                turnPredictor: new ConstantPredictor(0.10f),
                outboundSenderOverride: json =>
                {
                    using var doc = JsonDocument.Parse(json);
                    sentTypes.Add(doc.RootElement.GetProperty("type").GetString()!);
                },
                telemetry: telemetry,
                nowProvider: () => now);
            client.SpeechStopped += (_, _, _) => stops++;
            client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);
            await client.ConnectDirectAsync();
            client.HandleServerEventJson("""{"type":"session.updated"}""");
            sentTypes.Clear();

            byte[] speech40 = MakePcm(40, 0.12);
            byte[] silence40 = new byte[speech40.Length];
            // A1: 240ms speech + 800ms silence -> tentative commit (well above 4800 B)
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"a1_item"}""");
            if (a1ReadyBeforeShortTail)
                client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"a1_item","transcript":"open settings"}""");

            // Resume with a 40ms short continuation tail (1920 B < 4800 B) and immediately commit/finalize!
            sentTypes.Clear();
            await client.AppendAudioPcm16Async(speech40);
            now += 0.04;
            bool shortTailBytes = client.DirectOutboundAudioBytesForTesting == 1920;
            await client.CommitAudioBufferAsync();

            bool droppedEmptyLogged = telemetry.Events.Any(e =>
                e.Type == "voice.asr_pending_commit_dropped_empty" && e.Fields["buffered_bytes"] is 1920);
            bool noSecondCommit = !sentTypes.Contains("input_audio_buffer.commit");
            bool clearedTail = sentTypes.Contains("input_audio_buffer.clear") && client.DirectOutboundAudioBytesForTesting == 0;
            bool readyImmediate = a1ReadyBeforeShortTail
                ? (stops == 1 && finals.SequenceEqual(["open settings"]) && !client.HasActiveContinuationStateForTesting)
                : (stops == 1 && finals.Count == 0 && client.HasActiveContinuationStateForTesting);

            if (!a1ReadyBeforeShortTail)
                client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"a1_item","transcript":"open settings"}""");

            bool converged = stops == 1 && finals.SequenceEqual(["open settings"]) && !client.HasActiveContinuationStateForTesting;

            // Next utterance B starts cleanly onto cleared buffer with zero contamination!
            sentTypes.Clear();
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            await client.CommitAudioBufferAsync();
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"b_item"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"b_item","transcript":"next clean"}""");
            bool nextClean = sentTypes.Count(t => t == "input_audio_buffer.commit") == 1 &&
                             finals.SequenceEqual(["open settings", "next clean"]);

            check(shortTailBytes && droppedEmptyLogged && noSecondCommit && clearedTail && readyImmediate && converged && nextClean,
                $"v1.67 #148: Short trailing continuation (<4800 B) drops only tail, clears residual audio, promotes A1 (ready={a1ReadyBeforeShortTail}), and keeps next utterance clean");
        }
    }

    private static async Task TestShortSecondTentativeRestoresPrefixMetadataAndKeepsGuardAsync(Action<bool, string> check)
    {
        double now = 300.0;
        var sentTypes = new List<string>();
        var finals = new List<string>();
        var stoppedPartials = new List<string>();
        var telemetry = new CapturingTelemetry();

        // Compact windows: probe=20ms, tentative=40ms, maxSilence=120ms so 20ms speech + 40ms silence = 60ms = 2880 B < 4800 B!
        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration
            {
                SpeechStartThreshold = 0.015,
                SpeechStopThreshold = 0.008,
                MinOnsetFrames = 1,
                MinSpeechMs = 20,
                SilenceDurationMs = 120,
                SmartTurnProbeSilenceMs = 20,
                SmartTurnTentativeCommitMs = 40,
                SmartTurnMaxSilenceMs = 120
            },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            turnPredictor: new ConstantPredictor(0.10f),
            outboundSenderOverride: json =>
            {
                using var doc = JsonDocument.Parse(json);
                sentTypes.Add(doc.RootElement.GetProperty("type").GetString()!);
            },
            telemetry: telemetry,
            nowProvider: () => now);
        client.SpeechStoppedWithContext += (_, partial, _, _, _) => stoppedPartials.Add(partial ?? string.Empty);
        client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        sentTypes.Clear();

        byte[] speech20 = MakePcm(20, 0.12);
        byte[] silence20 = new byte[speech20.Length];

        // Segment 1 (A1): 120ms speech (5760 B) + 40ms silence (1920 B) -> tentative commit A1 succeeds (keep Pending so restored A1 partial is observable on promotion)!
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech20); now += 0.02; }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"a1_item","intermediate":"first part"}""");
        for (int i = 0; i < 2; i++) { await client.AppendAudioPcm16Async(silence20); now += 0.02; }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"a1_item"}""");
        bool a1Committed = sentTypes.Count(t => t == "input_audio_buffer.commit") == 1;

        // Segment 2 (short tentative A2): 20ms speech + 40ms silence = 2880 B (< 4800 B!) -> A2 dropped, A1 metadata restored, guard stays active!
        sentTypes.Clear();
        await client.AppendAudioPcm16Async(speech20); now += 0.02;
        for (int i = 0; i < 2; i++) { await client.AppendAudioPcm16Async(silence20); now += 0.02; }
        bool a2DroppedNoCommit = !sentTypes.Contains("input_audio_buffer.commit") &&
                                 sentTypes.Contains("input_audio_buffer.clear") &&
                                 client.DirectOutboundAudioBytesForTesting == 0 &&
                                 client.HasActiveContinuationStateForTesting &&
                                 telemetry.Events.Any(e => e.Type == "voice.asr_pending_commit_dropped_empty" && e.Fields["buffered_bytes"] is 2880);

        // Complete remaining 80ms silence (40ms -> 120ms) -> promotes A1 with restored A1 partial ("first part"), then A1 Final completes!
        for (int i = 0; i < 4; i++) { await client.AppendAudioPcm16Async(silence20); now += 0.02; }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"a1_item","transcript":"first part"}""");
        bool a1PromotedCleanly = finals.SequenceEqual(["first part"]) &&
                                 stoppedPartials.Count == 1 && stoppedPartials[0] == "first part" &&
                                 !client.HasActiveContinuationStateForTesting;

        check(a1Committed && a2DroppedNoCommit && a1PromotedCleanly,
            $"v1.67 #148: Short second tentative segment (<4800 B) restores A1 metadata, keeps guard in sync, and promotes A1 cleanly (a1={a1Committed}, drop={a2DroppedNoCommit}, promo={a1PromotedCleanly}, partial={stoppedPartials.FirstOrDefault()})");
    }

    private static async Task TestSoleShortTentativeDroppedAndSuppressesTailAsync(Action<bool, string> check)
    {
        double now = 350.0;
        var sentTypes = new List<string>();
        var discards = new List<SpeechDiscardReason>();
        var telemetry = new CapturingTelemetry();

        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration
            {
                SpeechStartThreshold = 0.015,
                SpeechStopThreshold = 0.008,
                MinOnsetFrames = 1,
                MinSpeechMs = 20,
                SilenceDurationMs = 120,
                SmartTurnProbeSilenceMs = 20,
                SmartTurnTentativeCommitMs = 40,
                SmartTurnMaxSilenceMs = 120
            },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            turnPredictor: new ConstantPredictor(0.10f),
            outboundSenderOverride: json =>
            {
                using var doc = JsonDocument.Parse(json);
                sentTypes.Add(doc.RootElement.GetProperty("type").GetString()!);
            },
            telemetry: telemetry,
            nowProvider: () => now);
        client.SpeechDiscarded += (_, r) => discards.Add(r);
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        sentTypes.Clear();

        byte[] speech20 = MakePcm(20, 0.12);
        byte[] silence20 = new byte[speech20.Length];
        // Sole tentative segment: 20ms speech + 40ms silence = 2880 B < 4800 B
        await client.AppendAudioPcm16Async(speech20); now += 0.02;
        for (int i = 0; i < 2; i++) { await client.AppendAudioPcm16Async(silence20); now += 0.02; }

        bool dropped = !sentTypes.Contains("input_audio_buffer.commit") &&
                       sentTypes.Contains("input_audio_buffer.clear") &&
                       discards.SequenceEqual([SpeechDiscardReason.ShortBurst]) &&
                       !client.HasActiveContinuationStateForTesting &&
                       telemetry.Events.Any(e => e.Type == "voice.asr_pending_commit_dropped_empty" && e.Fields["buffered_bytes"] is 2880);

        // Immediate tail before real 120ms silence boundary MUST stay suppressed!
        sentTypes.Clear();
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech20); now += 0.02; }
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(silence20); now += 0.02; }
        bool tailSuppressed = sentTypes.Count == 0;

        check(dropped && tailSuppressed,
            $"v1.67 #148: Sole short tentative segment (<4800 B) retires chain as ShortBurst, clears residual bytes, and suppresses tail until real silence (dropped={dropped}, suppressed={tailSuppressed})");
    }

    private static async Task TestResidualClearFailureOnOverrideFencesDirtyBufferAndRecoversAsync(Action<bool, string> check)
    {
        foreach (bool a1ReadyBeforeFail in new[] { true, false })
        {
            double now = 400.0;
            var sentTypes = new List<string>();
            var finals = new List<string>();
            var telemetry = new CapturingTelemetry();
            bool failClear = true;

            using var client = new PersistentVoiceClient(
                vadConfiguration: new HybridVadConfiguration
                {
                    SpeechStartThreshold = 0.015,
                    SpeechStopThreshold = 0.008,
                    MinOnsetFrames = 1,
                    MinSpeechMs = 120,
                    SilenceDurationMs = 1200,
                    SmartTurnProbeSilenceMs = 400,
                    SmartTurnTentativeCommitMs = 800,
                    SmartTurnMaxSilenceMs = 1200
                },
                turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
                turnPredictor: new ConstantPredictor(0.10f),
                outboundSenderOverride: json =>
                {
                    using var doc = JsonDocument.Parse(json);
                    string type = doc.RootElement.GetProperty("type").GetString()!;
                    if (type == "input_audio_buffer.clear" && failClear)
                        throw new InvalidOperationException("simulated residual clear failure");
                    sentTypes.Add(type);
                },
                telemetry: telemetry,
                nowProvider: () => now);
            client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);
            await client.ConnectDirectAsync();
            client.HandleServerEventJson("""{"type":"session.updated"}""");
            sentTypes.Clear();

            byte[] speech40 = MakePcm(40, 0.12);
            byte[] silence40 = new byte[speech40.Length];
            // A1 tentative commits at 800ms
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"a1_dirty"}""");
            if (a1ReadyBeforeFail)
                client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"a1_dirty","transcript":"keep me"}""");

            // Trigger continuation noise burst (40ms < 120ms MinSpeechMs) + 1200ms silence -> promotes A1 then residual clear throws!
            await client.AppendAudioPcm16Async(speech40); now += 0.04;
            for (int i = 0; i < 30; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }

            bool dirtyFenced = client.IsDirectBufferDirtyForTesting &&
                               client.DirectOutboundAudioBytesForTesting > 0 &&
                               telemetry.Events.Any(e => e.Type == "voice.asr_residual_clear_failed" && (int)e.Fields["buffered_bytes"]! > 0);
            bool a1Preserved;
            if (a1ReadyBeforeFail)
            {
                a1Preserved = finals.SequenceEqual(["keep me"]);
            }
            else
            {
                // Pending A1 still resolves cleanly while dirty fence blocks new appends/commits!
                client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"a1_dirty","transcript":"keep me"}""");
                a1Preserved = finals.SequenceEqual(["keep me"]);
            }

            // Subsequent utterance B MUST NOT append or commit onto dirty buffer!
            sentTypes.Clear();
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            await client.CommitAudioBufferAsync();
            bool blockedWhileDirty = sentTypes.Count == 0 && client.IsDirectBufferDirtyForTesting;

            // Explicit ClearAudioBufferAsync once transport recovers clears dirty fence & resets bytes -> utterance C works!
            failClear = false;
            await client.ClearAudioBufferAsync();
            bool recovered = !client.IsDirectBufferDirtyForTesting && client.DirectOutboundAudioBytesForTesting == 0;
            sentTypes.Clear();
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
            await client.CommitAudioBufferAsync();
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"c_clean"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"c_clean","transcript":"after clear"}""");
            bool cSucceeded = sentTypes.Count(t => t == "input_audio_buffer.commit") == 1 &&
                              finals.SequenceEqual(["keep me", "after clear"]);

            check(dirtyFenced && a1Preserved && blockedWhileDirty && recovered && cSucceeded,
                $"v1.67 #148: Residual clear failure on override preserves A1 (ready={a1ReadyBeforeFail}), retains bytes & fences dirty buffer until explicit clear recovers (dirty={dirtyFenced}, a1={a1Preserved}, blocked={blockedWhileDirty}, rec={recovered}, c={cSucceeded})");
        }
    }

    private static async Task TestResidualClearFailureOnLiveSocketDeliversReadyPrefixAndWakesFreshSocketAsync(Action<bool, string> check)
    {
        var finals = new ConcurrentQueue<string>();
        var telemetry = new CapturingTelemetry();
        var sockets = new List<ScriptedVoiceSocket>();
        var hibernated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        ScriptedVoiceSocket Open()
        {
            bool first = sockets.Count == 0;
            var sock = new ScriptedVoiceSocket((s, json) =>
            {
                using var doc = JsonDocument.Parse(json);
                string type = doc.RootElement.GetProperty("type").GetString()!;
                switch (type)
                {
                    case "session.update":
                        s.EnqueueInbound(MakeSessionUpdatedJson());
                        break;
                    case "input_audio_buffer.commit":
                        if (first)
                        {
                            s.EnqueueInbound("""{"type":"input_audio_buffer.committed","item_id":"live_a1"}""");
                            s.EnqueueInbound("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"live_a1","transcript":"live prefix"}""");
                        }
                        else
                        {
                            s.EnqueueInbound("""{"type":"input_audio_buffer.committed","item_id":"live_b"}""");
                            s.EnqueueInbound("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"live_b","transcript":"fresh socket"}""");
                        }
                        break;
                    case "input_audio_buffer.clear":
                        if (first)
                            throw new WebSocketException("simulated live clear transport failure");
                        break;
                }
            });
            sock.EnqueueInbound("""{"type":"session.created"}""");
            sockets.Add(sock);
            return sock;
        }

        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration
            {
                SpeechStartThreshold = 0.015,
                SpeechStopThreshold = 0.008,
                MinOnsetFrames = 1,
                MinSpeechMs = 120,
                SilenceDurationMs = 1200,
                SmartTurnProbeSilenceMs = 400,
                SmartTurnTentativeCommitMs = 800,
                SmartTurnMaxSilenceMs = 1200
            },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            turnPredictor: new ConstantPredictor(0.10f),
            telemetry: telemetry,
            socketFactory: Open);
        client.CompletedTranscriptReceived += (_, text, _) => finals.Enqueue(text);
        client.ConnectionStateChanged += state =>
        {
            if (state is VoiceConnectionState.Hibernating or VoiceConnectionState.Disconnected)
                hibernated.TrySetResult();
        };

        byte[] speech20 = MakePcm(20, 0.12);
        byte[] silence20 = new byte[speech20.Length];

        // A1: 240ms speech + 800ms silence -> tentative commit on socket #1, A1 completes immediately!
        for (int i = 0; i < 12; i++) await client.AppendAudioPcm16Async(speech20);
        for (int i = 0; i < 40; i++) await client.AppendAudioPcm16Async(silence20);
        // Let socket #1 receive loop process live_a1 Ready before noise burst triggers clear failure.
        await Task.Delay(120);

        // Continuation noise burst (40ms < 120ms MinSpeechMs) + 1200ms silence -> promotes Ready A1 first, then clear fails & closes socket #1!
        for (int i = 0; i < 2; i++) await client.AppendAudioPcm16Async(speech20);
        for (int i = 0; i < 60; i++) await client.AppendAudioPcm16Async(silence20);
        await hibernated.Task.WaitAsync(TimeSpan.FromSeconds(3));

        bool a1DeliveredAndClosed = finals.SequenceEqual(["live prefix"]) &&
                                    sockets.Count == 1 && sockets[0].CloseCount == 1 &&
                                    !client.IsDirectBufferDirtyForTesting &&
                                    telemetry.Events.Any(e => e.Type == "voice.asr_residual_clear_failed");

        // Next utterance B wakes a fresh clean socket #2 (never stuck dirty in Hibernating!)
        for (int i = 0; i < 12; i++) await client.AppendAudioPcm16Async(speech20);
        await client.CommitAudioBufferAsync();
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (finals.Count < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        bool bWokeFreshSocket = sockets.Count == 2 && finals.SequenceEqual(["live prefix", "fresh socket"]);
        check(a1DeliveredAndClosed && bWokeFreshSocket,
            $"v1.67 #148: Live WebSocket residual clear failure delivers Ready A1 before closing dirty socket #1 and wakes clean socket #2 (a1={a1DeliveredAndClosed}, b={bWokeFreshSocket}, sockets={sockets.Count})");
    }

    private static async Task TestFailedDirectCommitRetainsBytesAndStaleGenCannotPolluteAsync(Action<bool, string> check)
    {
        double now = 500.0;
        bool failCommit = true;
        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration
            {
                SpeechStartThreshold = 0.015,
                SpeechStopThreshold = 0.008,
                MinOnsetFrames = 1,
                MinSpeechMs = 40,
                SilenceDurationMs = 500
            },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            outboundSenderOverride: json =>
            {
                if (failCommit && json.Contains("input_audio_buffer.commit", StringComparison.Ordinal))
                    throw new InvalidOperationException("simulated commit transport failure");
            },
            nowProvider: () => now);
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");

        byte[] speech120 = MakePcm(120, 0.12); // 5760 B
        await client.AppendAudioPcm16Async(speech120);
        bool threw = false;
        try { await client.CommitAudioBufferAsync(); }
        catch (InvalidOperationException) { threw = true; }
        bool retainedOnFailure = threw && client.DirectOutboundAudioBytesForTesting == speech120.Length;

        // Reconnect allocates a new generation, resetting counter to 0 and preventing stale gen pollution!
        failCommit = false;
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        bool resetOnNewGen = client.DirectOutboundAudioBytesForTesting == 0 && !client.IsDirectBufferDirtyForTesting;

        check(retainedOnFailure && resetOnNewGen,
            $"v1.67 #148: Failed direct commit retains exact outbound byte count ({client.DirectOutboundAudioBytesForTesting}) and new generation resets cleanly");
    }

    private static async Task TestServerVadNullSocketDoesNotIncrementOutboundBytesAsync(Action<bool, string> check)
    {
        using var client = new PersistentVoiceClient(
            vadConfiguration: HybridVadConfiguration.Default,
            turnDetectionMode: AzureTurnDetectionMode.ServerVad,
            outboundSenderOverride: null);
        // No socket connected -> silent return MUST NOT increment _directOutboundAudioBytes!
        await client.AppendAudioPcm16Async(MakePcm(120, 0.12));
        check(client.DirectOutboundAudioBytesForTesting == 0,
            $"v1.67 #148: ServerVad append without an open socket does not increment outbound byte counter ({client.DirectOutboundAudioBytesForTesting})");
    }

    private static async Task TestSoleTentativeServerFailureSuppressesSpokenTailAcrossReconnectAsync(Action<bool, string> check)
    {
        double now = 600.0;
        var sentTypes = new List<string>();
        var finals = new List<string>();
        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration
            {
                SpeechStartThreshold = 0.015,
                SpeechStopThreshold = 0.008,
                MinOnsetFrames = 1,
                MinSpeechMs = 120,
                SilenceDurationMs = 1200,
                SmartTurnProbeSilenceMs = 400,
                SmartTurnTentativeCommitMs = 800,
                SmartTurnMaxSilenceMs = 1200
            },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            turnPredictor: new ConstantPredictor(0.10f),
            outboundSenderOverride: json =>
            {
                using var doc = JsonDocument.Parse(json);
                sentTypes.Add(doc.RootElement.GetProperty("type").GetString()!);
            },
            nowProvider: () => now);
        client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        sentTypes.Clear();

        byte[] speech40 = MakePcm(40, 0.12);
        byte[] silence40 = new byte[speech40.Length];
        // Prefix A1 ("don't") tentative commits at 800ms, then server fails A1!
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 20; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"neg_prefix"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.failed","item_id":"neg_prefix","error":{"code":"asr_err","message":"prefix failed"}}""");

        // User immediately continues speaking tail ("delete the file"), even across a transient reconnect mid-tail!
        sentTypes.Clear();
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 30; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        bool tailFullySuppressed = !sentTypes.Contains("input_audio_buffer.commit") &&
                                   !sentTypes.Contains("input_audio_buffer.append") &&
                                   finals.Count == 0;

        // After real 1200ms silence completes, next independent utterance commits normally!
        sentTypes.Clear();
        for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech40); now += 0.04; }
        for (int i = 0; i < 30; i++) { await client.AppendAudioPcm16Async(silence40); now += 0.04; }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"fresh_after_fail"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"fresh_after_fail","transcript":"safe command"}""");
        bool freshWorks = sentTypes.Count(t => t == "input_audio_buffer.commit") == 1 &&
                          finals.SequenceEqual(["safe command"]);

        check(tailFullySuppressed && freshWorks,
            $"v1.67 #148: Sole tentative server failure suppresses trailing spoken tail even across mid-tail reconnect until genuine silence (suppressed={tailFullySuppressed}, fresh={freshWorks})");
    }

    private static async Task TestVoiceLiveSessionUpdateRejectionIncludesServerDetailAsync(Action<bool, string> check)
    {
        var telemetry = new CapturingTelemetry();
        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration { MinOnsetFrames = 1 },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            telemetry: telemetry,
            socketFactory: () =>
            {
                var sock = new ScriptedVoiceSocket((s, json) =>
                {
                    if (json.Contains("session.update", StringComparison.Ordinal))
                        s.EnqueueInbound("""{"type":"error","error":{"code":"invalid_model","message":"Unsupported transcription model"}}""");
                });
                sock.EnqueueInbound("""{"type":"session.created"}""");
                return sock;
            });

        string? message = null;
        try
        {
            await client.AppendAudioPcm16Async(MakePcm(120, 0.12));
        }
        catch (AssistantException ex)
        {
            message = ex.Message;
        }

        check(message is not null &&
              message.Contains("语音服务拒绝了本次转写会话设置。", StringComparison.Ordinal) &&
              message.Contains("invalid_model", StringComparison.Ordinal) &&
              message.Contains("Unsupported transcription model", StringComparison.Ordinal) &&
              message.Contains($"model={AzureConnection.SpeechModel}", StringComparison.Ordinal),
            $"v1.67: Voice Live session.update rejection preserves Chinese prefix and surfaces server error code, message, and model ({message})");
    }

    private static async Task TestRound1CodexP1AndP2RegressionsAsync(Action<bool, string> check)
    {
        // 1. P1 #1 + P1 #2: Short first tentative A1 (<4800 B) queued behind an in-flight append while concurrent
        //    continuation A2 + Commit/Flush preallocate behind it MUST abort the entire chain (A2 never commits standalone)
        //    and MUST NOT emit a phantom SpeechStopped from re-entrant Flush!
        {
            double now = 700.0;
            var gate = new ManualResetEventSlim(false);
            var enteredFirstAppend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int appendCalls = 0;
            var sentTypes = new ConcurrentQueue<string>();
            var discards = new ConcurrentQueue<SpeechDiscardReason>();
            int stops = 0;

            using var client = new PersistentVoiceClient(
                vadConfiguration: new HybridVadConfiguration
                {
                    SpeechStartThreshold = 0.015,
                    SpeechStopThreshold = 0.008,
                    MinOnsetFrames = 1,
                    MinSpeechMs = 20,
                    SilenceDurationMs = 120,
                    SmartTurnProbeSilenceMs = 20,
                    SmartTurnTentativeCommitMs = 40,
                    SmartTurnMaxSilenceMs = 120
                },
                turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
                turnPredictor: new ConstantPredictor(0.10f),
                outboundSenderOverride: json =>
                {
                    using var doc = JsonDocument.Parse(json);
                    string type = doc.RootElement.GetProperty("type").GetString()!;
                    sentTypes.Enqueue(type);
                    if (type == "input_audio_buffer.append" && Interlocked.Increment(ref appendCalls) == 1)
                    {
                        enteredFirstAppend.TrySetResult();
                        gate.Wait(TimeSpan.FromSeconds(5));
                    }
                },
                nowProvider: () => now);
            client.SpeechDiscarded += (_, r) => discards.Enqueue(r);
            client.SpeechStopped += (_, _, _) => Interlocked.Increment(ref stops);
            await client.ConnectDirectAsync();
            client.HandleServerEventJson("""{"type":"session.updated"}""");
            while (sentTypes.TryDequeue(out _)) { }

            byte[] speech20 = MakePcm(20, 0.12);
            byte[] silence20 = new byte[speech20.Length];

            // Start frame 1 on background thread so it holds _directSendTail while subsequent frames preallocate A1 + A2 + Commit!
            Task f1 = Task.Run(() => client.AppendAudioPcm16Async(speech20));
            await enteredFirstAppend.Task.WaitAsync(TimeSpan.FromSeconds(3));
            // 2 silence frames -> preallocate short tentative A1 (20ms+40ms = 2880 B < 4800 B!)
            Task s1 = client.AppendAudioPcm16Async(silence20);
            Task s2 = client.AppendAudioPcm16Async(silence20);
            // Concurrent continuation A2 + Commit preallocates segment 2 behind short A1!
            Task a2_1 = client.AppendAudioPcm16Async(speech20);
            Task a2_2 = client.AppendAudioPcm16Async(speech20);
            Task a2_3 = client.AppendAudioPcm16Async(speech20);
            Task a2_commit = client.CommitAudioBufferAsync();

            gate.Set();
            await Task.WhenAll(f1, s1, s2, a2_1, a2_2, a2_3, a2_commit).WaitAsync(TimeSpan.FromSeconds(5));

            bool p1_1NoStandaloneA2 = !sentTypes.Contains("input_audio_buffer.commit") &&
                                      Volatile.Read(ref stops) == 0 &&
                                      discards.SequenceEqual([SpeechDiscardReason.ShortBurst]) &&
                                      !client.HasActiveContinuationStateForTesting;

            // P1 #2: Re-entrant FlushTurnIfSpeakingAsync queued behind short sole tentative A1 emits 0 phantom SpeechStopped!
            await client.ClearAudioBufferAsync();
            while (sentTypes.TryDequeue(out _)) { }
            while (discards.TryDequeue(out _)) { }
            gate.Reset();
            appendCalls = 0;
            enteredFirstAppend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Task pf1 = Task.Run(() => client.AppendAudioPcm16Async(speech20));
            await enteredFirstAppend.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Task ps1 = client.AppendAudioPcm16Async(silence20);
            Task ps2 = client.AppendAudioPcm16Async(silence20); // short sole tentative A1
            Task pFlush = client.FlushTurnIfSpeakingAsync();    // re-entrant Flush while A1 is queued!

            gate.Set();
            await Task.WhenAll(pf1, ps1, ps2, pFlush).WaitAsync(TimeSpan.FromSeconds(5));

            bool p1_2NoPhantomStop = !sentTypes.Contains("input_audio_buffer.commit") &&
                                     Volatile.Read(ref stops) == 0 &&
                                     discards.SequenceEqual([SpeechDiscardReason.ShortBurst]);

            check(p1_1NoStandaloneA2 && p1_2NoPhantomStop,
                $"v1.67 R1 P1#1/#2: Short A1 with queued A2 aborts full chain and re-entrant Flush emits zero phantom SpeechStopped (p1_1={p1_1NoStandaloneA2}, p1_2={p1_2NoPhantomStop}, stops={stops})");
        }

        // 2. P1 #3: Short 2nd tentative A2 whose residual clear FAILS promotes A1 BEFORE dirtying/closing so Pending A1
        //    survives ClearAudioBufferAsync recovery on override and Ready A1 delivers on live WebSocket!
        {
            double now = 750.0;
            bool failClear = true;
            var finals = new List<string>();
            int stops = 0;
            var telemetry = new CapturingTelemetry();

            using var client = new PersistentVoiceClient(
                vadConfiguration: new HybridVadConfiguration
                {
                    SpeechStartThreshold = 0.015,
                    SpeechStopThreshold = 0.008,
                    MinOnsetFrames = 1,
                    MinSpeechMs = 20,
                    SilenceDurationMs = 120,
                    SmartTurnProbeSilenceMs = 20,
                    SmartTurnTentativeCommitMs = 40,
                    SmartTurnMaxSilenceMs = 120
                },
                turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
                turnPredictor: new ConstantPredictor(0.10f),
                outboundSenderOverride: json =>
                {
                    if (failClear && json.Contains("input_audio_buffer.clear", StringComparison.Ordinal))
                        throw new InvalidOperationException("simulated 2nd-tentative clear failure");
                },
                telemetry: telemetry,
                nowProvider: () => now);
            client.SpeechStopped += (_, _, _) => stops++;
            client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);
            await client.ConnectDirectAsync();
            client.HandleServerEventJson("""{"type":"session.updated"}""");

            byte[] speech20 = MakePcm(20, 0.12);
            byte[] silence20 = new byte[speech20.Length];
            // A1 commits (5760+1920 B), keep Pending!
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech20); now += 0.02; }
            for (int i = 0; i < 2; i++) { await client.AppendAudioPcm16Async(silence20); now += 0.02; }
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"p1_3_a1"}""");

            // Short 2nd tentative A2 (2880 B) -> clear throws -> A1 promoted to Finalized before dirtying!
            await client.AppendAudioPcm16Async(speech20); now += 0.02;
            for (int i = 0; i < 2; i++) { await client.AppendAudioPcm16Async(silence20); now += 0.02; }
            bool dirtyAndPromoted = client.IsDirectBufferDirtyForTesting && stops == 1;

            // Recover dirty buffer with explicit ClearAudioBufferAsync -> MUST preserve Finalized Pending A1!
            failClear = false;
            await client.ClearAudioBufferAsync();
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"p1_3_a1","transcript":"survived clear fail"}""");
            bool a1Survived = !client.IsDirectBufferDirtyForTesting && finals.SequenceEqual(["survived clear fail"]);

            check(dirtyAndPromoted && a1Survived,
                $"v1.67 R1 P1#3: Short 2nd tentative clear failure promotes A1 to Finalized so explicit clear recovers dirty buffer without losing Pending A1 (dirtyPromo={dirtyAndPromoted}, survived={a1Survived})");
        }

        // 3. P1 #4: Failed direct commit on override marks buffer dirty so short B (1920 B) CANNOT reuse A's stale bytes
        //    to commit A+B in the same generation; explicit ClearAudioBufferAsync recovers cleanly in same generation!
        {
            double now = 800.0;
            bool failCommit = true;
            var sentTypes = new List<string>();
            var finals = new List<string>();

            using var client = new PersistentVoiceClient(
                vadConfiguration: new HybridVadConfiguration
                {
                    SpeechStartThreshold = 0.015,
                    SpeechStopThreshold = 0.008,
                    MinOnsetFrames = 1,
                    MinSpeechMs = 20,
                    SilenceDurationMs = 500
                },
                turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
                outboundSenderOverride: json =>
                {
                    using var doc = JsonDocument.Parse(json);
                    string type = doc.RootElement.GetProperty("type").GetString()!;
                    if (failCommit && type == "input_audio_buffer.commit")
                        throw new InvalidOperationException("commit fail");
                    sentTypes.Add(type);
                },
                nowProvider: () => now);
            client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);
            await client.ConnectDirectAsync();
            client.HandleServerEventJson("""{"type":"session.updated"}""");
            sentTypes.Clear();

            await client.AppendAudioPcm16Async(MakePcm(120, 0.12)); // 5760 B
            try { await client.CommitAudioBufferAsync(); } catch (InvalidOperationException) { }
            bool dirtyAfterCommitFail = client.IsDirectBufferDirtyForTesting && client.DirectOutboundAudioBytesForTesting == 5760;

            // Even after transport recovers, short B (1920 B) in SAME generation MUST be blocked until ClearAudioBufferAsync!
            failCommit = false;
            sentTypes.Clear();
            await client.AppendAudioPcm16Async(MakePcm(40, 0.12));
            await client.CommitAudioBufferAsync();
            bool blockedSameGen = sentTypes.Count == 0 && client.IsDirectBufferDirtyForTesting;

            // Explicit ClearAudioBufferAsync in same generation clears A's stale bytes -> short B still rejected (<4800), full B commits!
            await client.ClearAudioBufferAsync();
            sentTypes.Clear();
            await client.AppendAudioPcm16Async(MakePcm(40, 0.12)); // 1920 B < 4800
            await client.CommitAudioBufferAsync();
            bool shortBAfterClearRejected = !sentTypes.Contains("input_audio_buffer.commit") && sentTypes.Contains("input_audio_buffer.clear");

            sentTypes.Clear();
            await client.AppendAudioPcm16Async(MakePcm(100, 0.12)); // 4800 B
            await client.CommitAudioBufferAsync();
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"same_gen_b"}""");
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"same_gen_b","transcript":"clean same gen"}""");
            bool fullBSucceeded = sentTypes.Count(t => t == "input_audio_buffer.commit") == 1 && finals.SequenceEqual(["clean same gen"]);

            check(dirtyAfterCommitFail && blockedSameGen && shortBAfterClearRejected && fullBSucceeded,
                $"v1.67 R1 P1#4: Failed commit fences dirty override buffer against A+B mix and recovers cleanly via same-generation clear (dirty={dirtyAfterCommitFail}, blocked={blockedSameGen}, shortRej={shortBAfterClearRejected}, fullB={fullBSucceeded})");
        }

        // 4. P1 #5: ServerVad speech_stopped consumes A so empty/short commit fails floor, while late committed ACK for A
        //    arriving after B appended 4800 B does NOT clobber B's byte count!
        {
            var sentTypes = new List<string>();
            using var client = new PersistentVoiceClient(
                vadConfiguration: HybridVadConfiguration.Default,
                turnDetectionMode: AzureTurnDetectionMode.ServerVad,
                outboundSenderOverride: json =>
                {
                    using var doc = JsonDocument.Parse(json);
                    sentTypes.Add(doc.RootElement.GetProperty("type").GetString()!);
                });
            await client.ConnectDirectAsync();
            client.HandleServerEventJson("""{"type":"session.updated"}""");
            sentTypes.Clear();

            // Utterance A appends 5760 B, then ServerVad auto-stops A!
            await client.AppendAudioPcm16Async(MakePcm(120, 0.12));
            client.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started","item_id":"sv_a"}""");
            client.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped","item_id":"sv_a"}""");
            bool zeroAfterServerStop = client.DirectOutboundAudioBytesForTesting == 0;

            // Empty manual CommitAudioBufferAsync after server stop MUST NOT pass floor using consumed A bytes!
            sentTypes.Clear();
            await client.CommitAudioBufferAsync();
            bool emptyDroppedAfterServerStop = !sentTypes.Contains("input_audio_buffer.commit");

            // Now client appends B (4800 B) BEFORE late committed ACK for A arrives -> late ACK MUST NOT zero B!
            sentTypes.Clear();
            await client.AppendAudioPcm16Async(MakePcm(100, 0.12));
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"sv_a"}""");
            bool bPreservedAcrossLateAck = client.DirectOutboundAudioBytesForTesting == 4800;
            await client.CommitAudioBufferAsync();
            bool bCommitted = sentTypes.Count(t => t == "input_audio_buffer.commit") == 1 && client.DirectOutboundAudioBytesForTesting == 0;

            check(zeroAfterServerStop && emptyDroppedAfterServerStop && bPreservedAcrossLateAck && bCommitted,
                $"v1.67 R1 P1#5: ServerVad tracks server consumption without letting late ACK clobber next utterance B (zero={zeroAfterServerStop}, emptyDrop={emptyDroppedAfterServerStop}, bPreserved={bPreservedAcrossLateAck}, bCommit={bCommitted})");
        }

        // 5. P2 #6 + P2 #7 + R2 P2 #5/#6: Throwing StablePartialReceived in ServerVad (genuinely triggered after >160ms
        //    clock advance!) runs strictly AFTER waiting for Previous so FIFO order holds & never deadlocks _directSendTail;
        //    throwing SpeechStopped during short-tail promotion STILL clears residual bytes AND finalizes/emits Ready A1!
        {
            double svNow = 900.0;
            var svGate = new ManualResetEventSlim(false);
            var svFirstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var svOrder = new ConcurrentQueue<string>();
            int svAppendIdx = 0;
            using var svClient = new PersistentVoiceClient(
                vadConfiguration: HybridVadConfiguration.Default,
                turnDetectionMode: AzureTurnDetectionMode.ServerVad,
                outboundSenderOverride: json =>
                {
                    using var doc = JsonDocument.Parse(json);
                    string t = doc.RootElement.GetProperty("type").GetString()!;
                    if (t == "input_audio_buffer.append")
                    {
                        int n = Interlocked.Increment(ref svAppendIdx);
                        if (n == 1)
                        {
                            svFirstEntered.TrySetResult();
                            svGate.Wait(TimeSpan.FromSeconds(5));
                        }
                        svOrder.Enqueue($"append_{n}");
                    }
                },
                nowProvider: () => svNow);
            await svClient.ConnectDirectAsync();
            svClient.HandleServerEventJson("""{"type":"session.updated"}""");
            svClient.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started","item_id":"sv_throw"}""");
            svClient.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"sv_throw","intermediate":"hello world"}""");
            bool threwOnce = false;
            svClient.StablePartialReceived += (_, _, _) =>
            {
                if (!threwOnce)
                {
                    threwOnce = true;
                    svOrder.Enqueue("stable_throw");
                    throw new InvalidOperationException("subscriber boom");
                }
            };
            // Hold append #1 open on _directSendTail, advance clock > 200ms so slot #2 triggers StablePartialReceived,
            // and queue append #3 behind slot #2: slot #2 MUST wait for append #1 BEFORE invoking StablePartialReceived!
            Task firstAppend = Task.Run(() => svClient.AppendAudioPcm16Async(MakePcm(100, 0.12)));
            await svFirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            svNow += 0.25;
            Task secondThrowingSlot = svClient.AppendAudioPcm16Async(new byte[4800]);
            Task thirdAppend = svClient.AppendAudioPcm16Async(MakePcm(100, 0.12));
            svGate.Set();
            await firstAppend.WaitAsync(TimeSpan.FromSeconds(3));
            bool secondThrew = false;
            try { await secondThrowingSlot.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (InvalidOperationException) { secondThrew = true; }
            await thirdAppend.WaitAsync(TimeSpan.FromSeconds(3));
            string[] observedOrder = svOrder.ToArray();
            bool p2_6StrictFifoAndNoDeadlock = threwOnce && secondThrew &&
                                              observedOrder.SequenceEqual(["append_1", "stable_throw", "append_2"]) &&
                                              svClient.DirectOutboundAudioBytesForTesting == 9600;

            double now = 950.0;
            var p27Sent = new List<string>();
            var p27Finals = new List<string>();
            using var chainClient = new PersistentVoiceClient(
                vadConfiguration: new HybridVadConfiguration
                {
                    SpeechStartThreshold = 0.015,
                    SpeechStopThreshold = 0.008,
                    MinOnsetFrames = 1,
                    MinSpeechMs = 40,
                    SilenceDurationMs = 1200,
                    SmartTurnProbeSilenceMs = 400,
                    SmartTurnTentativeCommitMs = 800,
                    SmartTurnMaxSilenceMs = 1200
                },
                turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
                turnPredictor: new ConstantPredictor(0.10f),
                outboundSenderOverride: json =>
                {
                    using var doc = JsonDocument.Parse(json);
                    p27Sent.Add(doc.RootElement.GetProperty("type").GetString()!);
                },
                nowProvider: () => now);
            chainClient.CompletedTranscriptReceived += (_, text, _) => p27Finals.Add(text);
            await chainClient.ConnectDirectAsync();
            chainClient.HandleServerEventJson("""{"type":"session.updated"}""");
            byte[] speech40 = MakePcm(40, 0.12);
            byte[] silence40 = new byte[speech40.Length];
            for (int i = 0; i < 6; i++) { await chainClient.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 20; i++) { await chainClient.AppendAudioPcm16Async(silence40); now += 0.04; }
            chainClient.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"p27_a1"}""");
            chainClient.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"p27_a1","transcript":"prefix"}""");

            chainClient.SpeechStopped += (_, _, _) => throw new InvalidOperationException("speech stopped boom");
            p27Sent.Clear();
            await chainClient.AppendAudioPcm16Async(speech40); // 1920 B short tail
            bool stopThrew = false;
            try { await chainClient.CommitAudioBufferAsync(); }
            catch (InvalidOperationException) { stopThrew = true; }
            bool p2_7ClearedAndConverged = stopThrew &&
                                           p27Sent.Contains("input_audio_buffer.clear") &&
                                           chainClient.DirectOutboundAudioBytesForTesting == 0 &&
                                           !chainClient.HasActiveContinuationStateForTesting &&
                                           p27Finals.SequenceEqual(["prefix"]);

            check(p2_6StrictFifoAndNoDeadlock && p2_7ClearedAndConverged,
                $"v1.67 R1/R2 P2#5/#6: Subscriber exceptions preserve ServerVad FIFO order, clear residual audio, and converge Ready chain without stranding (p2_6={p2_6StrictFifoAndNoDeadlock}, p2_7={p2_7ClearedAndConverged})");
        }

        // 6. R2 P1 #1 + P1 #2: Delayed ServerVad input_audio_buffer.cleared ACK cannot zero B's bytes or clear B's dirty
        //    flag, and speech_stopped arriving DURING an in-flight append does not let that append add consumed bytes back!
        {
            bool failClear = false;
            bool triggerStopMidAppend = false;
            PersistentVoiceClient? svRef = null;
            var sent = new List<string>();
            using var sv = new PersistentVoiceClient(
                vadConfiguration: HybridVadConfiguration.Default,
                turnDetectionMode: AzureTurnDetectionMode.ServerVad,
                outboundSenderOverride: json =>
                {
                    using var doc = JsonDocument.Parse(json);
                    string type = doc.RootElement.GetProperty("type").GetString()!;
                    if (failClear && type == "input_audio_buffer.clear")
                        throw new InvalidOperationException("clear fail on B");
                    sent.Add(type);
                    if (triggerStopMidAppend && type == "input_audio_buffer.append")
                    {
                        triggerStopMidAppend = false;
                        svRef!.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped","item_id":"sv_mid"}""");
                    }
                });
            svRef = sv;
            await sv.ConnectDirectAsync();
            sv.HandleServerEventJson("""{"type":"session.updated"}""");

            // P1 #1: Clear A succeeds, then B appends 4800 B -> delayed cleared ACK from A MUST NOT zero B!
            await sv.AppendAudioPcm16Async(MakePcm(100, 0.12));
            await sv.ClearAudioBufferAsync();
            await sv.AppendAudioPcm16Async(MakePcm(100, 0.12));
            sv.HandleServerEventJson("""{"type":"input_audio_buffer.cleared"}""");
            bool bBytesIntact = sv.DirectOutboundAudioBytesForTesting == 4800;

            // Even if B fails a clear (dirty=true), delayed cleared ACK from A MUST NOT clear B's dirty fence!
            failClear = true;
            try { await sv.ClearAudioBufferAsync(); } catch (InvalidOperationException) { }
            sv.HandleServerEventJson("""{"type":"input_audio_buffer.cleared"}""");
            bool bStillDirty = sv.IsDirectBufferDirtyForTesting && sv.DirectOutboundAudioBytesForTesting == 4800;

            failClear = false;
            await sv.ClearAudioBufferAsync();

            // P1 #2: speech_stopped arrives synchronously mid-append -> returning append MUST NOT add consumed bytes back!
            sent.Clear();
            triggerStopMidAppend = true;
            await sv.AppendAudioPcm16Async(MakePcm(120, 0.12));
            bool zeroAfterMidStop = sv.DirectOutboundAudioBytesForTesting == 0;
            await sv.CommitAudioBufferAsync();
            bool emptyRejectedAfterMidStop = !sent.Contains("input_audio_buffer.commit");

            check(bBytesIntact && bStillDirty && zeroAfterMidStop && emptyRejectedAfterMidStop,
                $"v1.67 R2 P1#1/#2: Delayed cleared ACK preserves B bytes/dirty fence and mid-append speech_stopped epoch prevents consumed bytes from returning (bBytes={bBytesIntact}, bDirty={bStillDirty}, zeroMid={zeroAfterMidStop}, emptyRej={emptyRejectedAfterMidStop})");
        }

        // 7. R2 P1 #3 + P1 #4 + R3 P2 #5:
        //    (a) Concurrent Flush sets Finalized while short A2 is queued, then explicit ClearAudioBufferAsync() races
        //        DIRECTLY inside A2's blocked residual clear window (between A2 drop and Flush promotion dispatch!) ->
        //        Finalized phase is preserved so Pending A1 survives Clear and still delivers!
        //    (b) Short A2 whose clear fails while queued tentative A3 (with its own partial!) was preallocated prunes
        //        unsent A3 AND preserves A1's own TentativeMetadata (partial "keep a1", NOT "unsent a3"!) before promoting!
        {
            double now = 1000.0;
            var gate = new ManualResetEventSlim(false);
            var clearGateA2 = new ManualResetEventSlim(false);
            var holdOnA2Append = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var enteredA2ResClear = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool armHold = false;
            bool holdNextClear = false;
            var finals = new List<string>();

            using var client = new PersistentVoiceClient(
                vadConfiguration: new HybridVadConfiguration
                {
                    SpeechStartThreshold = 0.015,
                    SpeechStopThreshold = 0.008,
                    MinOnsetFrames = 1,
                    MinSpeechMs = 20,
                    SilenceDurationMs = 120,
                    SmartTurnProbeSilenceMs = 20,
                    SmartTurnTentativeCommitMs = 40,
                    SmartTurnMaxSilenceMs = 120
                },
                turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
                turnPredictor: new ConstantPredictor(0.10f),
                outboundSenderOverride: json =>
                {
                    if (armHold && json.Contains("input_audio_buffer.append", StringComparison.Ordinal))
                    {
                        armHold = false;
                        holdOnA2Append.TrySetResult();
                        gate.Wait(TimeSpan.FromSeconds(5));
                    }
                    else if (holdNextClear && json.Contains("input_audio_buffer.clear", StringComparison.Ordinal))
                    {
                        holdNextClear = false;
                        enteredA2ResClear.TrySetResult();
                        clearGateA2.Wait(TimeSpan.FromSeconds(5));
                    }
                },
                nowProvider: () => now);
            client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);
            await client.ConnectDirectAsync();
            client.HandleServerEventJson("""{"type":"session.updated"}""");

            byte[] speech20 = MakePcm(20, 0.12);
            byte[] silence20 = new byte[speech20.Length];
            // Commit A1 (keep Pending so ClearAudioBufferAsync would kill it if Phase regressed to TentativeGuarded!)
            for (int i = 0; i < 6; i++) { await client.AppendAudioPcm16Async(speech20); now += 0.02; }
            for (int i = 0; i < 2; i++) { await client.AppendAudioPcm16Async(silence20); now += 0.02; }
            client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"r2_p13_a1"}""");

            // Hold A2's speech append on _directSendTail while short A2 tentative + Flush (which sets Finalized!) queue behind it!
            armHold = true;
            holdNextClear = true;
            Task a2Speech = Task.Run(() => client.AppendAudioPcm16Async(speech20));
            await holdOnA2Append.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Task a2Sil1 = client.AppendAudioPcm16Async(silence20);
            Task a2Sil2 = client.AppendAudioPcm16Async(silence20); // short 2nd tentative A2 (2880 B)
            Task flushAfterA2 = client.FlushTurnIfSpeakingAsync(); // sets Phase = Finalized!
            // Release A2 append so A2 drops short and blocks inside its residual clear BEFORE Flush dispatches!
            gate.Set();
            await enteredA2ResClear.Task.WaitAsync(TimeSpan.FromSeconds(3));
            // Trigger explicit ClearAudioBufferAsync() RIGHT INSIDE the race window between A2 drop and Flush dispatch!
            Task racingClear = client.ClearAudioBufferAsync();
            clearGateA2.Set();
            await Task.WhenAll(a2Speech, a2Sil1, a2Sil2, flushAfterA2, racingClear).WaitAsync(TimeSpan.FromSeconds(5));
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"r2_p13_a1","transcript":"finalized survived clear"}""");
            bool r2P1_3Ok = finals.SequenceEqual(["finalized survived clear"]);

            // (b) R2 P1 #4 + R3 P1 #3: A1 is Pending with partial "keep a1"; short A2 tentative blocks in residual clear
            //     while tentative A3 (with partial "unsent a3") preallocates, then clear throws -> A3 pruned AND A1's
            //     stopped partial is "keep a1" (NEVER "unsent a3"!), and A1 delivers cleanly!
            var clearGate = new ManualResetEventSlim(false);
            var enteredA2Clear = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool failOnClear = false;
            var p14Finals = new List<string>();
            var p14StoppedPartials = new List<string>();
            using var c4 = new PersistentVoiceClient(
                vadConfiguration: new HybridVadConfiguration
                {
                    SpeechStartThreshold = 0.015,
                    SpeechStopThreshold = 0.008,
                    MinOnsetFrames = 1,
                    MinSpeechMs = 20,
                    SilenceDurationMs = 120,
                    SmartTurnProbeSilenceMs = 20,
                    SmartTurnTentativeCommitMs = 40,
                    SmartTurnMaxSilenceMs = 120
                },
                turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
                turnPredictor: new ConstantPredictor(0.10f),
                outboundSenderOverride: json =>
                {
                    if (failOnClear && json.Contains("input_audio_buffer.clear", StringComparison.Ordinal))
                    {
                        failOnClear = false;
                        enteredA2Clear.TrySetResult();
                        clearGate.Wait(TimeSpan.FromSeconds(5));
                        throw new InvalidOperationException("a2 residual clear failed after A3 queued");
                    }
                },
                nowProvider: () => now);
            c4.SpeechStoppedWithContext += (_, partial, _, _, _) => p14StoppedPartials.Add(partial ?? string.Empty);
            c4.CompletedTranscriptReceived += (_, text, _) => p14Finals.Add(text);
            await c4.ConnectDirectAsync();
            c4.HandleServerEventJson("""{"type":"session.updated"}""");

            for (int i = 0; i < 6; i++) { await c4.AppendAudioPcm16Async(speech20); now += 0.02; }
            c4.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"r2_p14_a1","intermediate":"keep a1"}""");
            for (int i = 0; i < 2; i++) { await c4.AppendAudioPcm16Async(silence20); now += 0.02; }
            c4.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"r2_p14_a1"}""");

            // Feed short A2 (2880 B) where residual clear blocks on background thread
            await c4.AppendAudioPcm16Async(speech20); now += 0.02;
            await c4.AppendAudioPcm16Async(silence20); now += 0.02;
            failOnClear = true;
            Task a2ClearTrigger = Task.Run(() => c4.AppendAudioPcm16Async(silence20));
            await enteredA2Clear.Task.WaitAsync(TimeSpan.FromSeconds(3));

            // While A2's clear is blocked, preallocate tentative A3 with its own partial "unsent a3"!
            Task a3Speech = c4.AppendAudioPcm16Async(speech20);
            c4.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"r3_a3","intermediate":"unsent a3"}""");
            Task a3Sil1 = c4.AppendAudioPcm16Async(silence20);
            Task a3Sil2 = c4.AppendAudioPcm16Async(silence20);

            clearGate.Set();
            await Task.WhenAll(a2ClearTrigger, a3Speech, a3Sil1, a3Sil2).WaitAsync(TimeSpan.FromSeconds(5));
            c4.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"r2_p14_a1","transcript":"keep a1"}""");
            bool r2P1_4AndR3P1_3Ok = p14StoppedPartials.SequenceEqual(["keep a1"]) &&
                                     p14Finals.SequenceEqual(["keep a1"]) &&
                                     !c4.HasActiveContinuationStateForTesting;

            check(r2P1_3Ok && r2P1_4AndR3P1_3Ok,
                $"v1.67 R2/R3 P1#3/#4: Racing Clear inside A2 clear window preserves Finalized A1, and pruning unsent tentative A3 preserves A1 partial metadata (p1_3={r2P1_3Ok}, p1_4={r2P1_4AndR3P1_3Ok}, partials={string.Join(',', p14StoppedPartials)})");
        }

        // 8. R3 P1 #1 + P1 #2 + P2 #4:
        //    (a) ServerVad duplicate committed ACK for completed A MUST NOT zero B's 4800 B or consume stop counter!
        //    (b) SpeakingNextSegment A3 uploaded bytes + A1 fails -> immediate active-capture abort schedules ordered
        //        residual clear ahead of next utterance!
        //    (c) ServerVad queued StablePartialReceived suppressed when ClearAudioBufferAsync races before Previous completes!
        {
            var sentSv = new List<string>();
            using var sv = new PersistentVoiceClient(
                vadConfiguration: HybridVadConfiguration.Default,
                turnDetectionMode: AzureTurnDetectionMode.ServerVad,
                outboundSenderOverride: json =>
                {
                    using var doc = JsonDocument.Parse(json);
                    sentSv.Add(doc.RootElement.GetProperty("type").GetString()!);
                });
            await sv.ConnectDirectAsync();
            sv.HandleServerEventJson("""{"type":"session.updated"}""");
            await sv.AppendAudioPcm16Async(MakePcm(100, 0.12));
            sv.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"dup_a"}""");
            sv.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"dup_a","transcript":"done a"}""");
            await sv.AppendAudioPcm16Async(MakePcm(100, 0.12)); // B = 4800 B
            sv.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"dup_a"}"""); // duplicate ACK for A!
            bool r3P1_1Ok = sv.DirectOutboundAudioBytesForTesting == 4800;

            double now = 1100.0;
            var a3Sent = new ConcurrentQueue<string>();
            var a3Cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var c3 = new PersistentVoiceClient(
                vadConfiguration: new HybridVadConfiguration
                {
                    SpeechStartThreshold = 0.015,
                    SpeechStopThreshold = 0.008,
                    MinOnsetFrames = 1,
                    MinSpeechMs = 40,
                    SilenceDurationMs = 1200,
                    SmartTurnProbeSilenceMs = 400,
                    SmartTurnTentativeCommitMs = 800,
                    SmartTurnMaxSilenceMs = 1200
                },
                turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
                turnPredictor: new ConstantPredictor(0.10f),
                outboundSenderOverride: json =>
                {
                    using var doc = JsonDocument.Parse(json);
                    string type = doc.RootElement.GetProperty("type").GetString()!;
                    a3Sent.Enqueue(type);
                    if (type == "input_audio_buffer.clear")
                        a3Cleared.TrySetResult();
                },
                nowProvider: () => now);
            await c3.ConnectDirectAsync();
            c3.HandleServerEventJson("""{"type":"session.updated"}""");
            byte[] speech40 = MakePcm(40, 0.12);
            byte[] silence40 = new byte[speech40.Length];
            // A1 tentative commits at 800ms
            for (int i = 0; i < 6; i++) { await c3.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 20; i++) { await c3.AppendAudioPcm16Async(silence40); now += 0.04; }
            c3.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"a1_fail_mid_a3"}""");
            // User resumes speaking A3 (Phase = SpeakingNextSegment, uploads 1920 B to server!)
            await c3.AppendAudioPcm16Async(speech40); now += 0.04;
            bool a3UploadedBeforeFail = c3.DirectOutboundAudioBytesForTesting == 1920;
            // Now A1 fails -> MUST abort active capture AND schedule ordered residual clear for A3's 1920 B!
            c3.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.failed","item_id":"a1_fail_mid_a3","error":{"code":"asr_fail","message":"prefix failed"}}""");
            await a3Cleared.Task.WaitAsync(TimeSpan.FromSeconds(3));
            // Wait a tiny beat for Post-Send DirectOutboundAudioBytes reset
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (c3.DirectOutboundAudioBytesForTesting != 0 && DateTime.UtcNow < deadline)
                await Task.Delay(10);
            bool r3P1_2Ok = a3UploadedBeforeFail &&
                            c3.DirectOutboundAudioBytesForTesting == 0 &&
                            !c3.HasActiveContinuationStateForTesting;

            // (c) R3 P2 #4: Queued ServerVad StablePartial suppressed when ClearAudioBufferAsync runs while waiting on Previous!
            double p24Now = 1200.0;
            var p24Gate = new ManualResetEventSlim(false);
            var p24Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int p24Appends = 0;
            int p24StableCallbacks = 0;
            using var p24Sv = new PersistentVoiceClient(
                vadConfiguration: HybridVadConfiguration.Default,
                turnDetectionMode: AzureTurnDetectionMode.ServerVad,
                outboundSenderOverride: json =>
                {
                    if (json.Contains("input_audio_buffer.append", StringComparison.Ordinal) &&
                        Interlocked.Increment(ref p24Appends) == 1)
                    {
                        p24Entered.TrySetResult();
                        p24Gate.Wait(TimeSpan.FromSeconds(5));
                    }
                },
                nowProvider: () => p24Now);
            p24Sv.StablePartialReceived += (_, _, _) => Interlocked.Increment(ref p24StableCallbacks);
            await p24Sv.ConnectDirectAsync();
            p24Sv.HandleServerEventJson("""{"type":"session.updated"}""");
            p24Sv.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started","item_id":"p24_item"}""");
            p24Sv.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"p24_item","intermediate":"stale partial"}""");
            Task p24First = Task.Run(() => p24Sv.AppendAudioPcm16Async(MakePcm(100, 0.12)));
            await p24Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            p24Now += 0.25;
            Task p24Second = p24Sv.AppendAudioPcm16Async(new byte[4800]); // queues stable partial behind p24First!
            Task p24Clear = p24Sv.ClearAudioBufferAsync();               // bumps _audioBufferClearEpoch synchronously!
            p24Gate.Set();
            await Task.WhenAll(p24First, p24Second, p24Clear).WaitAsync(TimeSpan.FromSeconds(5));
            bool r3P2_4Ok = Volatile.Read(ref p24StableCallbacks) == 0;

            check(r3P1_1Ok && r3P1_2Ok && r3P2_4Ok,
                $"v1.67 R3 P1#1/#2 & P2#4: Duplicate ServerVad ACK preserves B bytes, failed prefix mid-A3 clears residual audio, and racing Clear suppresses stale StablePartial (p1_1={r3P1_1Ok}, p1_2={r3P1_2Ok}, p2_4={r3P2_4Ok})");
        }

        // 9. R4 P1 #1 + P1 #2 + P2 #3 + P2 #4:
        //    (a) R4 P1 #1: A1 fails synchronously DURING first resumed continuation append (while byte count is still 0!) ->
        //        ordered clear waits behind that in-flight append and clears its credited bytes!
        //    (b) R4 P1 #2: Duplicate ACK for unbound A (whose Final has not arrived yet) MUST NOT bind B's pending commit slot!
        //    (c) R4 P2 #3: ServerVad queued StablePartial for A is suppressed when speech_started(B) replaces A before Previous finishes!
        //    (d) R4 P2 #4: ServerVad StablePartial subscriber synchronously muting prevents current frame from appending!
        {
            double now = 1300.0;
            var r4Cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            PersistentVoiceClient? r4cRef = null;
            bool injectFailDuringFirstResumedAppend = false;
            using var r4c = new PersistentVoiceClient(
                vadConfiguration: new HybridVadConfiguration
                {
                    SpeechStartThreshold = 0.015,
                    SpeechStopThreshold = 0.008,
                    MinOnsetFrames = 1,
                    MinSpeechMs = 40,
                    SilenceDurationMs = 1200,
                    SmartTurnProbeSilenceMs = 400,
                    SmartTurnTentativeCommitMs = 800,
                    SmartTurnMaxSilenceMs = 1200
                },
                turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
                turnPredictor: new ConstantPredictor(0.10f),
                outboundSenderOverride: json =>
                {
                    using var doc = JsonDocument.Parse(json);
                    string type = doc.RootElement.GetProperty("type").GetString()!;
                    if (injectFailDuringFirstResumedAppend && type == "input_audio_buffer.append")
                    {
                        injectFailDuringFirstResumedAppend = false;
                        // At this exact moment _directOutboundAudioBytes == 0 (first resumed append is mid-send)!
                        r4cRef!.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.failed","item_id":"r4_a1","error":{"code":"asr_fail","message":"mid first resumed append"}}""");
                    }
                    else if (type == "input_audio_buffer.clear")
                    {
                        r4Cleared.TrySetResult();
                    }
                },
                nowProvider: () => now);
            r4cRef = r4c;
            await r4c.ConnectDirectAsync();
            r4c.HandleServerEventJson("""{"type":"session.updated"}""");
            byte[] speech40 = MakePcm(40, 0.12);
            byte[] silence40 = new byte[speech40.Length];
            for (int i = 0; i < 6; i++) { await r4c.AppendAudioPcm16Async(speech40); now += 0.04; }
            for (int i = 0; i < 20; i++) { await r4c.AppendAudioPcm16Async(silence40); now += 0.04; }
            r4c.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"r4_a1"}""");

            // Resume with 120ms speech (5760 B) while injecting A1 failure synchronously mid-append!
            injectFailDuringFirstResumedAppend = true;
            await r4c.AppendAudioPcm16Async(MakePcm(120, 0.12));
            await r4Cleared.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var clearDeadline = DateTime.UtcNow.AddSeconds(2);
            while (r4c.DirectOutboundAudioBytesForTesting != 0 && DateTime.UtcNow < clearDeadline)
                await Task.Delay(10);
            bool r4P1_1Ok = r4c.DirectOutboundAudioBytesForTesting == 0 && !r4c.HasActiveContinuationStateForTesting;

            // (b) R4 P1 #2: Duplicate ACK for unbound A (not yet completed) MUST NOT steal B's pending commit slot!
            using var dupSv = new PersistentVoiceClient(
                vadConfiguration: HybridVadConfiguration.Default,
                turnDetectionMode: AzureTurnDetectionMode.ServerVad,
                outboundSenderOverride: _ => { });
            await dupSv.ConnectDirectAsync();
            dupSv.HandleServerEventJson("""{"type":"session.updated"}""");
            // A auto-commits with no pending slot (not yet completed!)
            dupSv.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"unbound_a"}""");
            // B appends 4800 B and commits explicitly (creating unbound slot for B!)
            await dupSv.AppendAudioPcm16Async(MakePcm(100, 0.12));
            await dupSv.CommitAudioBufferAsync();
            // Duplicate ACK for unbound_a arrives -> MUST NOT bind B's slot!
            dupSv.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"unbound_a"}""");
            bool bSlotStillUnbound = dupSv.PendingAsrCommits.Count == 1 && dupSv.PendingAsrCommits[0].ItemId is null;
            dupSv.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"real_b"}""");
            bool bBoundProperly = dupSv.PendingAsrCommits.Count == 1 && dupSv.PendingAsrCommits[0].ItemId == "real_b";
            bool r4P1_2Ok = bSlotStillUnbound && bBoundProperly;

            // (c) R4 P2 #3: ServerVad queued StablePartial for A suppressed when speech_started(B) replaces A!
            double p23Now = 1400.0;
            var p23Gate = new ManualResetEventSlim(false);
            var p23Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int p23Appends = 0;
            int p23StableFired = 0;
            using var p23Sv = new PersistentVoiceClient(
                vadConfiguration: HybridVadConfiguration.Default,
                turnDetectionMode: AzureTurnDetectionMode.ServerVad,
                outboundSenderOverride: json =>
                {
                    if (json.Contains("input_audio_buffer.append", StringComparison.Ordinal) &&
                        Interlocked.Increment(ref p23Appends) == 1)
                    {
                        p23Entered.TrySetResult();
                        p23Gate.Wait(TimeSpan.FromSeconds(5));
                    }
                },
                nowProvider: () => p23Now);
            p23Sv.StablePartialReceived += (_, _, _) => Interlocked.Increment(ref p23StableFired);
            await p23Sv.ConnectDirectAsync();
            p23Sv.HandleServerEventJson("""{"type":"session.updated"}""");
            p23Sv.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started","item_id":"sv_cap_a"}""");
            p23Sv.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"sv_cap_a","intermediate":"old a"}""");
            Task p23First = Task.Run(() => p23Sv.AppendAudioPcm16Async(MakePcm(100, 0.12)));
            await p23Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            p23Now += 0.25;
            Task p23Second = p23Sv.AppendAudioPcm16Async(new byte[4800]); // queues stable partial for A
            // Replace capture A with new speech_started(B) without changing gen or clearEpoch!
            p23Sv.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started","item_id":"sv_cap_b"}""");
            p23Gate.Set();
            await Task.WhenAll(p23First, p23Second).WaitAsync(TimeSpan.FromSeconds(5));
            bool r4P2_3Ok = Volatile.Read(ref p23StableFired) == 0;

            // (d) R4 P2 #4: ServerVad StablePartial subscriber synchronously muting skips sending current frame!
            double p24bNow = 1500.0;
            int p24bAppends = 0;
            using var p24bSv = new PersistentVoiceClient(
                vadConfiguration: HybridVadConfiguration.Default,
                turnDetectionMode: AzureTurnDetectionMode.ServerVad,
                outboundSenderOverride: json =>
                {
                    if (json.Contains("input_audio_buffer.append", StringComparison.Ordinal))
                        Interlocked.Increment(ref p24bAppends);
                },
                nowProvider: () => p24bNow);
            bool mutedInsideCallback = false;
            p24bSv.StablePartialReceived += (_, _, _) =>
            {
                mutedInsideCallback = true;
                p24bSv.Muted = true;
            };
            await p24bSv.ConnectDirectAsync();
            p24bSv.HandleServerEventJson("""{"type":"session.updated"}""");
            p24bSv.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started","item_id":"sv_mute_cb"}""");
            p24bSv.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"sv_mute_cb","intermediate":"mute now"}""");
            p24bNow += 0.25;
            await p24bSv.AppendAudioPcm16Async(new byte[4800]);
            bool r4P2_4Ok = mutedInsideCallback && Volatile.Read(ref p24bAppends) == 0 && p24bSv.DirectOutboundAudioBytesForTesting == 0;

            check(r4P1_1Ok && r4P1_2Ok && r4P2_3Ok && r4P2_4Ok,
                $"v1.67 R4 P1#1/#2 & P2#3/#4: In-flight resumed append cleared after A1 fail, duplicate unbound ACK spares B slot, replaced capture suppresses stale StablePartial, and mute inside callback stops frame send (p1_1={r4P1_1Ok}, p1_2={r4P1_2Ok}, p2_3={r4P2_3Ok}, p2_4={r4P2_4Ok})");
        }
    }
}
