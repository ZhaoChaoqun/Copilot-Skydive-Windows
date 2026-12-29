using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Regression suite for Windows v1.27.0 (macOS PR #114 / Issue #106):
/// per-utterance 3s ASR commit deadlines, monotonic connectionGeneration isolation,
/// stale Final quarantine, bounded stall-recovery reconnect, mandatory unacknowledged timeout isolation
/// during reconnect cooldown, and foreground-strict AgentSession timeout handling &amp; watchdog alignment.
/// </summary>
public static class V127AsrDeadlineAndIsolationTests
{
    private static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xFF, 0xD9];
    private static readonly AzureConnection FakeConnection = new(_ => ValueTask.FromResult("test-bearer-token"));

    public static async Task RunAsync(Action<bool, string> check)
    {
        await TestPerUtteranceDeadlineUnderContinuousSpeechAndStaleFinalDropAsync(check);
        await TestForegroundStrictTimeoutAndWatchdogAlignmentAsync(check);
        await TestExactPlusOneGenerationIsolationOnConsecutiveAcknowledgedTimeoutsAsync(check);
        await TestManualPcmBoundariesAsync(check);
        await TestQueuedManualPcmAsync(check);
        await TestManualSetupOverflowAsync(check);
        await TestManualWriteOrderAsync(check);
        await TestManualPcmIsolationAsync(check);
        await TestManualReconnectOwnershipAsync(check);
        await TestManualHandshakeReentryAsync(check);
        await TestManualNotificationReentryAsync(check);
        await TestManualInlineReceiptsAsync(check);
        await TestManualInlineSettlementAsync(check);
        await TestManualInlineTransportLossAsync(check);
        await TestQueuedManualDeadlineAsync(check);
        await TestManualRecoveryOwnershipAsync(check);
        await TestRetiredManualAckAsync(check);
        await TestManualCommitCapacityAsync(check);
        await TestUnacknowledgedTimeoutMandatoryIsolationEvenDuringCooldownAsync(check);
        await TestLateFailureAfterTimeoutSwallowedCleanlyAsync(check);
        await TestRound1RunAsyncLiveSocketRecoveryAndServerItemIdTimeoutMatchAsync(check);
    }

    private static async Task TestPerUtteranceDeadlineUnderContinuousSpeechAndStaleFinalDropAsync(Action<bool, string> check)
    {
        var telemetry = new RecordingTelemetry();
        var timedOutEvents = new ConcurrentQueue<(string Utt, string? Item, ulong Gen)>();
        var completedTexts = new ConcurrentQueue<(string Item, string Text)>();
        var timeoutTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var voice = new PersistentVoiceClient(
            vadConfiguration: HybridVadConfiguration.Default,
            turnDetectionMode: AzureTurnDetectionMode.ServerVad,
            telemetry: telemetry,
            outboundSenderOverride: _ => { },
            commitFinalTimeoutSeconds: 0.12,
            stallRecoveryTimeoutThreshold: 5);

        voice.AsrCommitTimedOut += (utt, item, gen, _) =>
        {
            timedOutEvents.Enqueue((utt, item, gen));
            timeoutTcs.TrySetResult();
        };
        voice.CompletedTranscriptReceived += (item, text, _) => completedTexts.Enqueue((item, text));

        await voice.ConnectDirectAsync();
        voice.HandleServerEventJson("""{"type":"session.updated"}""");

        // Utterance 1 commits (item_1), then continuous speech starts Utterance 2 immediately!
        voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started"}""");
        voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped","item_id":"item_1"}""");
        voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_started"}"""); // Utterance 2 begins before u1 Final arrives

        // Utterance 1's independent deadline expires cleanly despite Utterance 2 speaking!
        await timeoutTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Now Utterance 2 stops and gets its timely Final (item_2), while stale item_1 arrives late!
        voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped","item_id":"item_2"}""");
        voice.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_1","transcript":"stale backlog"}""");
        voice.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_2","transcript":"fresh utterance"}""");

        var timedOut = timedOutEvents.ToArray();
        var completed = completedTexts.ToArray();
        bool timeoutLogged = telemetry.Events.Any(e =>
            e.Type == "voice.asr_final_timeout" &&
            string.Equals(e.Fields["item_id"]?.ToString(), "item_1", StringComparison.Ordinal));
        bool staleDroppedLogged = telemetry.Events.Any(e =>
            e.Type == "voice.asr_stale_final_dropped" &&
            string.Equals(e.Fields["reason"]?.ToString(), "timed_out_utterance", StringComparison.Ordinal) &&
            string.Equals(e.Fields["item_id"]?.ToString(), "item_1", StringComparison.Ordinal));

        check(timedOut.Length == 1 &&
              timedOut[0].Item == "item_1" &&
              completed.Length == 1 &&
              completed[0] == ("item_2", "fresh utterance") &&
              timeoutLogged &&
              staleDroppedLogged,
            "v1.27 PR114: independent per-utterance deadline expires under continuous speech, drops stale Final, and delivers fresh utterance cleanly");
    }

    private static async Task TestForegroundStrictTimeoutAndWatchdogAlignmentAsync(Action<bool, string> check)
    {
        // 1. Watchdog alignment with SKYDIVE_ASR_FINAL_TIMEOUT_SECONDS
        bool default5s = Math.Abs(AgentSession.ResolveFallbackSpeechStoppedTimeoutSeconds(_ => null) - 5.0) < 1e-9;
        bool disabled0s = Math.Abs(AgentSession.ResolveFallbackSpeechStoppedTimeoutSeconds(k => k == SkydiveEnvConfig.AsrFinalTimeoutSecondsEnvVar ? "0" : null) - 0.0) < 1e-9;
        bool extended8s = Math.Abs(AgentSession.ResolveFallbackSpeechStoppedTimeoutSeconds(k => k == SkydiveEnvConfig.AsrFinalTimeoutSecondsEnvVar ? "6.0" : null) - 8.0) < 1e-9;
        bool floor5s = Math.Abs(AgentSession.ResolveFallbackSpeechStoppedTimeoutSeconds(k => k == SkydiveEnvConfig.AsrFinalTimeoutSecondsEnvVar ? "2.0" : null) - 5.0) < 1e-9;

        // 2. Foreground-strict OnVoiceAsrCommitTimedOut: stale timeout for u_old MUST NOT disturb foreground u_new,
        // while matching timeout for u_new discards pending speculation with reason "asr_final_timeout" and clears HUD!
        int httpCalls = 0;
        var handler = new StubHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return StaticSse("r_spec", "say \"ok\"\ndone\n");
        });
        using var terra = new TerraResponsesClient(FakeConnection, handler);
        var telemetry = new RecordingTelemetry();
        var desktop = new SimpleDesktop();
        using var session = new AgentSession(
            terra, SkydiveWireProtocol.Default, desktop, new NullOverlay(), telemetry, new NullArchive(), new NullMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false, SpeculativePartialAsrEnabled = true, VadMinUtterancePeakRms = 0.015 });

        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u_new");
        session.OnVoicePartialTranscript("打开设置", "u_new");
        session.OnVoiceSpeechStopped(new SpeechUtteranceMetrics(0.06, 0.03, 350, 15), "u_new", "打开设置");
        await Task.Delay(35);

        // Stale timeout for older u_old MUST NOT touch u_new's HUD, watchdog, or pending speculation!
        session.OnVoiceAsrCommitTimedOut("u_old", "item_old", 1);
        bool survivedStaleTimeout = session.IsSpeechStoppedWatchdogArmedForTesting &&
                                    session.HasPendingSpeculativeTurnForTesting &&
                                    session.TranscriptFeedback.IsVisible;

        // Matching timeout for foreground u_new clears HUD, disarms watchdog, and logs speculative.outcome reason="asr_final_timeout"!
        session.OnVoiceAsrCommitTimedOut("u_new", "item_new", 1);
        bool clearedMatchingForeground = !session.IsSpeechStoppedWatchdogArmedForTesting &&
                                         !session.HasPendingSpeculativeTurnForTesting &&
                                         !session.TranscriptFeedback.IsVisible &&
                                         telemetry.Events.Any(e =>
                                             e.Type == "speculative.outcome" &&
                                             e.Fields["hit"] is false &&
                                             string.Equals(e.Fields["reason"]?.ToString(), "asr_final_timeout", StringComparison.Ordinal));

        check(default5s && disabled0s && extended8s && floor5s && survivedStaleTimeout && clearedMatchingForeground,
            "v1.27 PR114: watchdog aligns with SKYDIVE_ASR_FINAL_TIMEOUT_SECONDS and OnVoiceAsrCommitTimedOut strictly matches foreground utterance");
    }

    private static async Task TestExactPlusOneGenerationIsolationOnConsecutiveAcknowledgedTimeoutsAsync(Action<bool, string> check)
    {
        var telemetry = new RecordingTelemetry();
        var completed = new ConcurrentQueue<string>();
        int timeoutHits = 0;
        var twoTimeouts = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var voice = new PersistentVoiceClient(
            vadConfiguration: HybridVadConfiguration.Default,
            turnDetectionMode: AzureTurnDetectionMode.ServerVad,
            telemetry: telemetry,
            outboundSenderOverride: _ => { },
            commitFinalTimeoutSeconds: 0.10,
            stallRecoveryTimeoutThreshold: 2,
            stallRecoveryCooldownSeconds: 10.0);

        voice.AsrCommitTimedOut += (_, _, _, _) =>
        {
            if (Interlocked.Increment(ref timeoutHits) >= 2)
                twoTimeouts.TrySetResult();
        };
        voice.CompletedTranscriptReceived += (_, txt, _) => completed.Enqueue(txt);

        await voice.ConnectDirectAsync();
        voice.HandleServerEventJson("""{"type":"session.updated"}""");
        ulong genBefore = voice.CurrentConnectionGeneration;

        // Two consecutive acknowledged commits (item_a, item_b) time out -> exact +1 generation & +1 reconnectCount!
        voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped","item_id":"item_a"}""");
        await Task.Delay(160);
        voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped","item_id":"item_b"}""");
        await twoTimeouts.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(30);

        ulong genAfter = voice.CurrentConnectionGeneration;
        int reconnectsAfter = voice.ReconnectCount;

        // Late gen-1 Final arrives tagged with connectionGeneration: genBefore -> MUST be dropped with reason="stale_connection_generation"!
        voice.HandleServerEventJson(
            """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_late_g1","transcript":"ghost"}""",
            connectionGeneration: genBefore);

        bool staleGenDropped = telemetry.Events.Any(e =>
            e.Type == "voice.asr_stale_final_dropped" &&
            string.Equals(e.Fields["reason"]?.ToString(), "stale_connection_generation", StringComparison.Ordinal));
        bool recoveryLogged = telemetry.Events.Any(e =>
            e.Type == "voice.asr_stall_recovery_triggered" &&
            string.Equals(e.Fields["reason"]?.ToString(), "asr_commit_backlog_stall", StringComparison.Ordinal));

        check(genBefore == 1 &&
              genAfter == 2 &&
              reconnectsAfter == 1 &&
              completed.IsEmpty &&
              staleGenDropped &&
              recoveryLogged,
            $"v1.27 PR114: 2 consecutive acknowledged timeouts advance exact +1 generation ({genBefore}->{genAfter}) & reconnectCount ({reconnectsAfter}) and drop stale gen-1 Finals");
    }

    private static async Task TestManualPcmBoundariesAsync(Action<bool, string> check)
    {
        var telemetry = new RecordingTelemetry();
        var sent = new List<string>();
        var uploaded = new List<byte>();
        int stops = 0;
        using var client = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ManualCommit,
            telemetry: telemetry, outboundSenderOverride: json =>
            {
                using var doc = JsonDocument.Parse(json);
                string type = doc.RootElement.GetProperty("type").GetString()!;
                if (type == "session.update") return;
                sent.Add(type);
                if (type == "input_audio_buffer.append")
                    uploaded.AddRange(doc.RootElement.GetProperty("audio").GetBytesFromBase64());
            });
        client.SpeechStopped += (_, _, _) => stops++;
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        byte[] chunk = new byte[1920];
        Array.Fill(chunk, (byte)11);
        await client.AppendAudioPcm16Async(chunk);
        await client.AppendAudioPcm16Async(chunk);
        await client.CommitAudioBufferAsync();
        var drop = telemetry.Events.SingleOrDefault(e => e.Type == "voice.asr_pending_commit_dropped_empty");
        check(sent.Count == 0 && stops == 0 && client.PendingAsrCommits.Count == 0 &&
              drop?.Fields.Count == 3 && drop.Fields["buffered_bytes"] is 3840 &&
              drop.Fields["min_commit_bytes"] is 4800 && drop.Fields["commit_reason"] is "manual",
            "Manual 80 ms stays local; dropping it creates only count metadata, no deadline or speech-stop event");
        await client.CommitAudioBufferAsync();
        check(sent.Count == 0 && stops == 0 && client.PendingAsrCommits.Count == 0,
            "An empty manual commit cannot reserve an ACK or start stall recovery");

        Array.Fill(chunk, (byte)22);
        await client.AppendAudioPcm16Async(chunk);
        Array.Fill(chunk, (byte)33);
        await client.AppendAudioPcm16Async(chunk);
        bool stillLocal = sent.Count == 0;
        Array.Fill(chunk, (byte)44);
        await client.AppendAudioPcm16Async(chunk[..960]);
        await client.CommitAudioBufferAsync();
        bool exact = stillLocal && sent.SequenceEqual(["input_audio_buffer.append", "input_audio_buffer.commit"]) &&
                     uploaded.SequenceEqual(Enumerable.Repeat((byte)22, 1920).Concat(Enumerable.Repeat((byte)33, 1920))
                         .Concat(Enumerable.Repeat((byte)44, 960))) &&
                     client.PendingAsrCommits is [{ CommitReason: "manual" }];
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"manual-1"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"manual-1","transcript":"valid"}""");
        await client.CommitAudioBufferAsync();
        check(exact && client.PendingAsrCommits.Count == 0 && stops == 1 && sent.Count == 2,
            "Manual 40+40+20 ms copies reusable frames and binds exactly one commit at 4800 bytes");

        sent.Clear();
        uploaded.Clear();
        await client.AppendAudioPcm16Async(new byte[4798]);
        await client.ClearAudioBufferAsync();
        await client.AppendAudioPcm16Async(new byte[2]);
        await client.CommitAudioBufferAsync();
        await client.AppendAudioPcm16Async(chunk);
        client.Muted = true;
        client.Muted = false;
        await client.AppendAudioPcm16Async(new byte[2880]);
        await client.CommitAudioBufferAsync();
        await client.AppendAudioPcm16Async(chunk);
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        await client.AppendAudioPcm16Async(new byte[2880]);
        await client.CommitAudioBufferAsync();
        check(uploaded.Count == 0 && !sent.Contains("input_audio_buffer.commit") && stops == 1,
            "Clear, rapid mute and a new manual generation never carry a short prefix forward");
    }

    private static async Task TestQueuedManualPcmAsync(Action<bool, string> check)
    {
        var uploads = new List<byte>();
        var finals = new List<string>();
        int commits = 0;
        using var client = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ManualCommit,
            outboundSenderOverride: json =>
            {
                using var doc = JsonDocument.Parse(json);
                switch (doc.RootElement.GetProperty("type").GetString())
                {
                    case "input_audio_buffer.append": uploads.AddRange(doc.RootElement.GetProperty("audio").GetBytesFromBase64()); break;
                    case "input_audio_buffer.commit": commits++; break;
                }
            });
        client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);
        await client.ConnectDirectAsync();
        byte[] reused = new byte[1920];
        try
        {
            for (int i = 0; i < 2; i++) await client.AppendAudioPcm16Async(reused);
            await client.CommitAudioBufferAsync();
            Array.Fill(reused, (byte)77);
            for (int i = 0; i < 3; i++) await client.AppendAudioPcm16Async(reused);
            await client.CommitAudioBufferAsync();
            Array.Clear(reused);
        }
        catch (InvalidOperationException)
        {
            check(false, "Manual input arriving during session setup must remain local until ready");
            return;
        }
        bool pending = uploads.Count == 0 && commits == 0 && client.PendingAsrCommits.Count == 0;
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"valid"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"unrelated","transcript":"wrong"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"valid","transcript":"keep"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"orphan","transcript":"drop"}""");
        check(pending && uploads.SequenceEqual(Enumerable.Repeat((byte)77, 5760)) &&
              commits == 1 && finals.SequenceEqual(["keep"]) && client.PendingAsrCommits.Count == 0,
            "Queued manual 80 ms and 120 ms keep only the second phrase, one ACK and one owned Final");
    }

    private static async Task TestManualSetupOverflowAsync(Action<bool, string> check)
    {
        foreach (bool open in new[] { false, true })
        {
            var uploaded = new List<byte>();
            int commits = 0;
            using var client = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ManualCommit,
                outboundSenderOverride: json =>
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("audio", out var pcm))
                        uploaded.AddRange(pcm.GetBytesFromBase64());
                    if (doc.RootElement.GetProperty("type").GetString() == "input_audio_buffer.commit") commits++;
                });
            await client.ConnectDirectAsync();
            await client.AppendAudioPcm16Async(new byte[120 * PersistentVoiceClient.ChunkBytes40ms]);
            if (!open) await client.CommitAudioBufferAsync();
            byte[] good = Enumerable.Repeat((byte)33, 4800).ToArray();
            await client.AppendAudioPcm16Async(open ? new byte[960] : good);
            client.HandleServerEventJson("""{"type":"session.updated"}""");
            if (open)
            {
                await client.AppendAudioPcm16Async(new byte[4800]);
                await client.CommitAudioBufferAsync();
                await client.AppendAudioPcm16Async(good);
            }
            await client.CommitAudioBufferAsync();
            check(commits == 1 && uploaded.SequenceEqual(good),
                $"A manual setup overflow evicts whole phrases and never revives their suffix across Ready (open={open})");
        }
    }

    private static async Task TestManualWriteOrderAsync(Action<bool, string> check)
    {
        foreach (string boundary in new[] { "commit", "clear", "mute", "stop", "cancel" })
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sent = new ConcurrentQueue<string>();
            using var client = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ManualCommit,
                outboundSenderOverride: json =>
                {
                    using var doc = JsonDocument.Parse(json);
                    string? type = doc.RootElement.GetProperty("type").GetString();
                    if (type == "session.update") return;
                    if (type == "input_audio_buffer.append" && entered.TrySetResult())
                        resume.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                    sent.Enqueue(type!);
                });
            await client.ConnectDirectAsync();
            client.HandleServerEventJson("""{"type":"session.updated"}""");
            Task first = Task.Run(() => client.AppendAudioPcm16Async(new byte[4800]));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            using var cancel = new CancellationTokenSource();
            var commit = client.CommitAudioBufferAsync(cancel.Token);
            var clear = Task.CompletedTask;
            switch (boundary)
            {
                case "clear": clear = client.ClearAudioBufferAsync(); break;
                case "mute": client.Muted = true; client.Muted = false; break;
                case "stop": await client.StopAsync(); break;
                case "cancel": cancel.Cancel(); break;
            }
            bool waited = sent.IsEmpty && client.PendingAsrCommits.Count == 0;
            resume.TrySetResult();
            await Task.WhenAll(first, clear);
            try { await commit; }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            if (boundary == "mute")
                await client.CommitAudioBufferAsync();
            check(waited && sent.First() == "input_audio_buffer.append" &&
                  sent.Count(m => m == "input_audio_buffer.commit") == (boundary == "commit" ? 1 : 0) &&
                  sent.Count(m => m == "input_audio_buffer.clear") == (boundary is "mute" or "clear" ? 1 : 0) &&
                  (boundary != "cancel" || client.ActiveConnectionGeneration is null),
                $"Manual {boundary} preserves wire order and cannot commit a superseded in-flight append");
        }
    }

    private static async Task TestManualPcmIsolationAsync(Action<bool, string> check)
    {
        foreach (string failOn in new[] { "append", "clear", "commit" })
        {
            bool failing = true;
            int cleanWrites = 0;
            using var client = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ManualCommit,
                outboundSenderOverride: json =>
                {
                    using var doc = JsonDocument.Parse(json);
                    string? type = doc.RootElement.GetProperty("type").GetString();
                    if (failing && type == $"input_audio_buffer.{failOn}")
                        throw new WebSocketException("Simulated manual transport failure");
                    if (type == "input_audio_buffer.append" && doc.RootElement.GetProperty("audio").GetBytesFromBase64()[0] == 88)
                        cleanWrites++;
                });
            await client.ConnectDirectAsync();
            client.HandleServerEventJson("""{"type":"session.updated"}""");
            bool failed = false;
            try
            {
                await client.AppendAudioPcm16Async(new byte[4800]);
                if (failOn == "clear") await client.ClearAudioBufferAsync();
                if (failOn == "commit") await client.CommitAudioBufferAsync();
            }
            catch (WebSocketException) { failed = true; }
            failing = false;
            byte[] clean = Enumerable.Repeat((byte)88, 5760).ToArray();
            try { await client.AppendAudioPcm16Async(clean); }
            catch (InvalidOperationException) { }
            bool isolated = failed && cleanWrites == 0 && client.ActiveConnectionGeneration is null && client.PendingAsrCommits.Count == 0;
            await client.ConnectDirectAsync();
            client.HandleServerEventJson("""{"type":"session.updated"}""");
            await client.AppendAudioPcm16Async(clean);
            await client.CommitAudioBufferAsync();
            check(isolated && cleanWrites == 1 && client.PendingAsrCommits.Count == 1,
                $"A failed manual {failOn} quarantines the transport until an explicit fresh connection");
        }
    }

    private static async Task TestManualReconnectOwnershipAsync(Action<bool, string> check)
    {
        var sent = new List<string>();
        byte[] valid = new byte[4800];
        bool failHandshake = false;
        using var client = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ManualCommit,
            outboundSenderOverride: json =>
            {
                using var doc = JsonDocument.Parse(json);
                string type = doc.RootElement.GetProperty("type").GetString()!;
                sent.Add(type);
                if (failHandshake && type == "session.update")
                    throw new WebSocketException("Simulated handshake loss");
            }, commitFinalTimeoutSeconds: 0);
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        await client.AppendAudioPcm16Async(valid);
        await client.CommitAudioBufferAsync();
        sent.Clear();
        void OnDiscard(string? _, SpeechDiscardReason reason)
        {
            if (reason == SpeechDiscardReason.Disconnected)
                client.AppendAudioPcm16Async(valid).GetAwaiter().GetResult();
        }
        client.SpeechDiscarded += OnDiscard;
        await client.ConnectDirectAsync();
        client.SpeechDiscarded -= OnDiscard;
        bool waiting = sent.SequenceEqual(["session.update"]);
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        await client.CommitAudioBufferAsync();
        check(waiting && sent.SequenceEqual(["session.update", "input_audio_buffer.append", "input_audio_buffer.commit"]),
            "Reentrant manual input on reconnect waits for the new handshake");

        failHandshake = true;
        bool failed = false;
        try { await client.ConnectDirectAsync(); }
        catch (WebSocketException) { failed = true; }
        sent.Clear();
        try { await client.AppendAudioPcm16Async(valid); }
        catch (InvalidOperationException) { }
        client.HandleServerEventJson("""{"type":"session.updated"}""", client.CurrentConnectionGeneration);
        check(failed && client.ActiveConnectionGeneration is null && client.ConnectionState == VoiceConnectionState.Disconnected &&
              sent.Count == 0, "A late updated cannot admit PCM after a failed session.update write");

        foreach (bool duringSetup in new[] { true, false })
        {
            var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivered = new ConcurrentQueue<byte>();
            int connects = 0;
            using var stream = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ManualCommit,
                outboundSenderOverride: json =>
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("audio", out var pcm))
                        delivered.Enqueue(pcm.GetBytesFromBase64()[0]);
                    if (doc.RootElement.GetProperty("type").GetString() == "session.update" && ++connects == 2)
                        updated.TrySetResult();
                }, commitFinalTimeoutSeconds: 0.15, stallRecoveryCooldownSeconds: 0);
            stream.TranscriptionConnected += (_, _) =>
            {
                if (stream.ActiveConnectionGeneration == 2) ready.TrySetResult();
            };
            await stream.ConnectDirectAsync();
            stream.HandleServerEventJson("""{"type":"session.updated"}""");
            await stream.AppendAudioPcm16Async(valid);
            await stream.CommitAudioBufferAsync();
            await stream.AppendAudioPcm16Async(new byte[3840]);
            await updated.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (!duringSetup)
            {
                stream.HandleServerEventJson("""{"type":"session.updated"}""", 2);
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
            }
            await stream.AppendAudioPcm16Async(Enumerable.Repeat((byte)2, 5760).ToArray());
            await stream.CommitAudioBufferAsync();
            if (duringSetup)
            {
                stream.HandleServerEventJson("""{"type":"session.updated"}""", 2);
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
            }
            await stream.AppendAudioPcm16Async(Enumerable.Repeat((byte)3, 4800).ToArray());
            await stream.CommitAudioBufferAsync();
            check(delivered.SequenceEqual(new byte[] { 0, 3 }) && stream.PendingAsrCommits.Count == 1,
                $"A manual ACK timeout suppresses the entire interrupted next clip through its delimiter (setup={duringSetup})");
        }
    }

    private static async Task TestManualHandshakeReentryAsync(Action<bool, string> check)
    {
        foreach (bool fail in new[] { false, true })
        {
            Action? acknowledge = null;
            int ready = 0, connected = 0, uploads = 0;
            bool appendFinished = false, failed = false;
            using var client = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ManualCommit,
                outboundSenderOverride: json =>
                {
                    if (json.Contains("session.update", StringComparison.Ordinal))
                    {
                        acknowledge!();
                        if (fail) throw new WebSocketException("Write failed after synchronous acknowledgement");
                    }
                    else if (json.Contains("input_audio_buffer.append", StringComparison.Ordinal))
                        uploads++;
                });
            acknowledge = () => client.HandleServerEventJson("""{"type":"session.updated"}""", client.CurrentConnectionGeneration);
            client.ConnectionStateChanged += state =>
            {
                if (state != VoiceConnectionState.Ready) return;
                ready++;
                // Bound the synchronous wait so a regression cannot deadlock the test runner.
                appendFinished = client.AppendAudioPcm16Async(new byte[4800]).Wait(TimeSpan.FromSeconds(1));
            };
            client.TranscriptionConnected += (_, _) => connected++;
            try { await client.ConnectDirectAsync(); }
            catch (WebSocketException) { failed = true; }
            acknowledge();
            check(fail
                    ? failed && ready == 0 && connected == 0 && uploads == 0 && client.ActiveConnectionGeneration is null
                    : !failed && ready == 1 && connected == 1 && appendFinished && uploads == 1,
                $"Synchronous manual handshake publishes Ready exactly once after a successful write releases its slot (fail={fail})");
        }
    }

    private static async Task TestManualNotificationReentryAsync(Action<bool, string> check)
    {
        foreach (string callback in new[] { "disconnect", "discard", "recovery", "stopped" })
        {
            int updates = 0, appends = 0;
            var reentered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? next = null;
            Action? acknowledge = null;
            using var client = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ManualCommit,
                outboundSenderOverride: json =>
                {
                    if (json.Contains("session.update", StringComparison.Ordinal))
                    {
                        updates++;
                        acknowledge!();
                        if ((callback == "disconnect" && updates == 1) || (callback == "recovery" && updates == 2))
                            throw new WebSocketException("Failed update");
                    }
                    if (json.Contains("input_audio_buffer.append", StringComparison.Ordinal)) appends++;
                    if (callback == "discard" && json.Contains("input_audio_buffer.commit", StringComparison.Ordinal))
                        throw new WebSocketException("Failed commit");
                }, commitFinalTimeoutSeconds: callback == "recovery" ? 0.1 : 0);
            acknowledge = () => client.HandleServerEventJson("""{"type":"session.updated"}""", client.CurrentConnectionGeneration);
            void WaitForWrite(Task write)
            {
                next = write;
                reentered.TrySetResult(write.Wait(TimeSpan.FromSeconds(1)));
            }
            client.ConnectionStateChanged += state =>
            {
                if (callback == "disconnect" && state == VoiceConnectionState.Disconnected && next is null)
                    WaitForWrite(client.ConnectDirectAsync());
            };
            client.SpeechDiscarded += (_, _) => { if (callback == "discard") WaitForWrite(client.ConnectDirectAsync()); };
            client.TranscriptionErrorReceived += (code, _, _) =>
            {
                if (callback == "recovery" && code == "manual_reconnect_failed") WaitForWrite(client.ConnectDirectAsync());
            };
            client.SpeechStopped += (_, _, _) =>
            {
                if (callback == "stopped")
                    WaitForWrite(client.AppendAudioPcm16Async(new byte[4800]));
            };
            try
            {
                await client.ConnectDirectAsync();
                if (callback != "disconnect")
                {
                    await client.AppendAudioPcm16Async(new byte[4800]);
                    await client.CommitAudioBufferAsync();
                }
            }
            catch (WebSocketException) when (callback is "disconnect" or "discard") { }
            bool completedInsideCallback = await reentered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await next!.WaitAsync(TimeSpan.FromSeconds(3));
            check(completedInsideCallback && client.ConnectionState == VoiceConnectionState.Ready &&
                  (callback == "stopped" ? appends == 2 : updates == (callback == "recovery" ? 3 : 2)),
                $"Manual {callback} notification allows a synchronous next write after freeing the sender");
        }
    }

    private static async Task TestManualInlineReceiptsAsync(Action<bool, string> check)
    {
        foreach (bool failed in new[] { false, true })
        {
            Action? respond = null;
            Task? next = null;
            bool stopped = false, delivered = false;
            using var client = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ManualCommit,
                outboundSenderOverride: json =>
                {
                    if (json.Contains("input_audio_buffer.commit", StringComparison.Ordinal)) respond!();
                });
            respond = () =>
            {
                client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"a"}""");
                client.HandleServerEventJson(failed
                    ? """{"type":"conversation.item.input_audio_transcription.failed","item_id":"a","error":{"message":"failed"}}"""
                    : """{"type":"conversation.item.input_audio_transcription.completed","item_id":"a","transcript":"first"}""");
            };
            void Reenter(Task write)
            {
                next = write;
                delivered = write.Wait(TimeSpan.FromSeconds(1)) && stopped;
            }
            client.SpeechStopped += (_, _, _) => stopped = true;
            client.SpeechDiscarded += (_, reason) =>
            {
                if (reason == SpeechDiscardReason.ServerError) Reenter(client.ConnectDirectAsync());
            };
            client.CompletedTranscriptReceived += (_, _, _) => Reenter(client.AppendAudioPcm16Async(new byte[4800]));
            await client.ConnectDirectAsync();
            client.HandleServerEventJson("""{"type":"session.updated"}""");
            await client.AppendAudioPcm16Async(new byte[4800]);
            await client.CommitAudioBufferAsync();
            if (next is not null) await next.WaitAsync(TimeSpan.FromSeconds(3));
            check(delivered && client.PendingAsrCommits.Count == 0,
                $"Inline manual server reply follows stop and can synchronously start the next send (failed={failed})");
        }
    }

    private static async Task TestManualInlineSettlementAsync(Action<bool, string> check)
    {
        Action? onCommit = null, onAppend = null;
        using var client = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ManualCommit,
            outboundSenderOverride: json =>
            {
                if (json.Contains("input_audio_buffer.commit", StringComparison.Ordinal)) onCommit?.Invoke();
                if (json.Contains("input_audio_buffer.append", StringComparison.Ordinal)) onAppend?.Invoke();
            }, commitFinalTimeoutSeconds: 0.25);
        string? first = null, second = null, discarded = null;
        int commits = 0, finals = 0;
        var timedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.AsrCommitTimedOut += (_, _, _, _) => timedOut.TrySetResult();
        client.CompletedTranscriptReceived += (_, _, _) => finals++;
        client.SpeechDiscarded += (id, _) => discarded = id;
        client.SpeechStoppedWithContext += (id, _, _, _, _) =>
        {
            if (first is not null) { second = id; return; }
            first = id;
            client.AppendAudioPcm16Async(new byte[4800]).WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            client.CommitAudioBufferAsync().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        };
        onCommit = () => client.HandleServerEventJson(++commits == 1
            ? """{"type":"error","error":{"code":"input_audio_buffer_commit_empty","message":"empty"}}"""
            : """{"type":"input_audio_buffer.committed","item_id":"b"}""");
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        await client.AppendAudioPcm16Async(new byte[4800]);
        await client.CommitAudioBufferAsync();
        check(first is not null && second is not null && discarded == first &&
              client.PendingAsrCommits is [{ ItemId: "b" } pending] && pending.UtteranceId == second,
            "An inline commit error retires A before its stop listener commits B");

        bool settled = false;
        onAppend = () =>
        {
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"b","transcript":"valid"}""");
            settled = client.PendingAsrCommits.Count == 0 && finals == 0;
            timedOut.Task.Wait(TimeSpan.FromMilliseconds(400));
        };
        await client.AppendAudioPcm16Async(new byte[4800]);
        check(settled && !timedOut.Task.IsCompleted && finals == 1,
            "An on-time inline Final immediately cancels its own deadline even while the next write is blocked");
    }

    private static async Task TestManualInlineTransportLossAsync(Action<bool, string> check)
    {
        Action? onAppend = null;
        using var client = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ManualCommit,
            outboundSenderOverride: json =>
            {
                if (json.Contains("input_audio_buffer.append", StringComparison.Ordinal)) onAppend?.Invoke();
            });
        var retired = new List<string?>();
        int finals = 0;
        client.SpeechDiscarded += (id, _) => retired.Add(id);
        client.CompletedTranscriptReceived += (_, _, _) => finals++;
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        await client.AppendAudioPcm16Async(new byte[4800]);
        await client.CommitAudioBufferAsync();
        string first = client.PendingAsrCommits.Single().UtteranceId;
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"a"}""");
        onAppend = () =>
        {
            client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"a","transcript":"late"}""");
            throw new WebSocketException("Next write lost");
        };
        try { await client.AppendAudioPcm16Async(new byte[4800]); }
        catch (WebSocketException) { }
        check(client.ActiveConnectionGeneration is null && client.PendingAsrCommits.Count == 0 &&
              finals == 0 && retired.SequenceEqual([first]),
            "A settled inline Final is discarded exactly once if a later write fails before notification");
    }

    private static async Task TestQueuedManualDeadlineAsync(Action<bool, string> check)
    {
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int appended = 0, stopped = 0, finals = 0;
        using var client = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ManualCommit,
            outboundSenderOverride: json =>
            {
                if (json.Contains("input_audio_buffer.append", StringComparison.Ordinal) && ++appended == 2)
                {
                    blocked.SetResult();
                    release.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                }
            }, commitFinalTimeoutSeconds: 0.1, stallRecoveryTimeoutThreshold: 3);
        client.SpeechStopped += (_, _, _) => Interlocked.Increment(ref stopped);
        client.CompletedTranscriptReceived += (_, _, _) => Interlocked.Increment(ref finals);
        client.AsrCommitTimedOut += (_, item, _, _) => { if (item == "a") expired.TrySetResult(); };
        await client.ConnectDirectAsync();
        for (int i = 0; i < 2; i++)
        {
            await client.AppendAudioPcm16Async(new byte[4800]);
            await client.CommitAudioBufferAsync();
        }
        Task flush = Task.Run(() => client.HandleServerEventJson("""{"type":"session.updated"}"""));
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(3));
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"a"}""");
        await Task.WhenAny(expired.Task, Task.Delay(1000));
        bool expiredOnTime = expired.Task.IsCompleted && Volatile.Read(ref stopped) == 1;
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"a","transcript":"late"}""");
        release.TrySetResult();
        await flush.WaitAsync(TimeSpan.FromSeconds(3));
        check(expiredOnTime && finals == 0 && stopped == 2 && client.PendingAsrCommits.Count == 1,
            "A blocked second setup phrase cannot postpone the first manual speech stop or Final deadline");
    }

    private static async Task TestManualRecoveryOwnershipAsync(Action<bool, string> check)
    {
        foreach (bool explicitReconnect in new[] { false, true })
        {
            var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Action? acknowledge = null;
            using var client = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ManualCommit,
                nowProvider: () => 1, commitFinalTimeoutSeconds: 0.1, stallRecoveryCooldownSeconds: 0.1,
                outboundSenderOverride: json =>
                {
                    if (json.Contains("session.update", StringComparison.Ordinal)) acknowledge!();
                });
            acknowledge = () => client.HandleServerEventJson("""{"type":"session.updated"}""", client.CurrentConnectionGeneration);
            client.TranscriptionConnected += (_, _) =>
            {
                if (client.CurrentConnectionGeneration == 2) second.TrySetResult();
                if (client.CurrentConnectionGeneration == 3) third.TrySetResult();
            };
            client.AsrCommitTimedOut += (_, _, generation, _) =>
            {
                if (generation == 2 && explicitReconnect)
                    client.ConnectDirectAsync().GetAwaiter().GetResult();
            };
            await client.ConnectDirectAsync();
            foreach (var next in new[] { second, third })
            {
                await client.AppendAudioPcm16Async(new byte[4800]);
                await client.CommitAudioBufferAsync();
                await next.Task.WaitAsync(TimeSpan.FromSeconds(3));
            }
            if (explicitReconnect) await Task.Delay(300);
            check(client.ActiveConnectionGeneration == 3 && client.ConnectionState == VoiceConnectionState.Ready &&
                  client.ReconnectCount == (explicitReconnect ? 1 : 2),
                $"Manual cooldown reconnect only replaces the generation isolated by the timeout (explicit={explicitReconnect})");
        }
    }

    private static async Task TestRetiredManualAckAsync(Action<bool, string> check)
    {
        var timedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finals = new List<string>();
        using var client = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ManualCommit,
            outboundSenderOverride: _ => { }, commitFinalTimeoutSeconds: 0.2, stallRecoveryTimeoutThreshold: 2);
        client.AsrCommitTimedOut += (_, _, _, _) => timedOut.TrySetResult();
        client.CompletedTranscriptReceived += (_, text, _) => finals.Add(text);
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        await client.AppendAudioPcm16Async(new byte[4800]);
        await client.CommitAudioBufferAsync();
        const string oldAck = """{"type":"input_audio_buffer.committed","item_id":"old"}""";
        client.HandleServerEventJson(oldAck);
        await timedOut.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await client.AppendAudioPcm16Async(new byte[4800]);
        await client.CommitAudioBufferAsync();
        client.HandleServerEventJson(oldAck);
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"new"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"old","transcript":"stale"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"new","transcript":"fresh"}""");
        check(client.ActiveConnectionGeneration == 1 && client.PendingAsrCommits.Count == 0 && finals.SequenceEqual(["fresh"]),
            "A repeated ACK for a timed-out manual clip cannot claim the next commit on the same connection");
    }

    private static async Task TestManualCommitCapacityAsync(Action<bool, string> check)
    {
        int appends = 0, commits = 0;
        using var client = new PersistentVoiceClient(HybridVadConfiguration.Default, AzureTurnDetectionMode.ManualCommit,
            outboundSenderOverride: json =>
            {
                if (json.Contains("input_audio_buffer.append", StringComparison.Ordinal)) appends++;
                if (json.Contains("input_audio_buffer.commit", StringComparison.Ordinal)) commits++;
            }, commitFinalTimeoutSeconds: 0);
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        byte[] valid = new byte[4800];
        await client.AppendAudioPcm16Async(valid);
        await client.CommitAudioBufferAsync();
        string first = client.PendingAsrCommits.Single().UtteranceId;
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.failed","item_id":"alien","error":{"message":"unrelated"}}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.cancelled"}""");
        check(client.PendingAsrCommits is [{ ItemId: null }] && client.PendingAsrCommits[0].UtteranceId == first,
            "Unbound failure/cancel cannot steal a manual commit before its ACK");
        for (int i = 1; i <= 64; i++)
        {
            await client.AppendAudioPcm16Async(valid);
            await client.CommitAudioBufferAsync();
        }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"oldest"}""");
        bool kept = appends == 64 && commits == 64 && client.PendingAsrCommits.Count == 64 &&
                    client.PendingAsrCommits[0] is { ItemId: "oldest" } oldest && oldest.UtteranceId == first;
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"oldest","transcript":"first"}""");
        await client.AppendAudioPcm16Async(valid);
        await client.CommitAudioBufferAsync();
        check(kept && appends == 65 && commits == 65 && client.PendingAsrCommits.Count == 64,
            "A full manual ACK ledger refuses new PCM, preserves the oldest slot and resumes after one terminal event");
    }

    private static async Task TestUnacknowledgedTimeoutMandatoryIsolationEvenDuringCooldownAsync(Action<bool, string> check)
    {
        var telemetry = new RecordingTelemetry();
        var completed = new ConcurrentQueue<string>();
        int timeouts = 0;
        var firstTimeout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTimeout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var voice = new PersistentVoiceClient(
            vadConfiguration: HybridVadConfiguration.Default,
            turnDetectionMode: AzureTurnDetectionMode.ManualCommit,
            telemetry: telemetry,
            outboundSenderOverride: _ => { },
            commitFinalTimeoutSeconds: 0.10,
            stallRecoveryTimeoutThreshold: 5,
            stallRecoveryCooldownSeconds: 10.0);

        voice.AsrCommitTimedOut += (_, _, _, _) =>
        {
            int n = Interlocked.Increment(ref timeouts);
            if (n == 1) firstTimeout.TrySetResult();
            if (n == 2) secondTimeout.TrySetResult();
        };
        voice.CompletedTranscriptReceived += (_, txt, _) => completed.Enqueue(txt);

        await voice.ConnectDirectAsync();
        voice.HandleServerEventJson("""{"type":"session.updated"}""");

        // Unacknowledged commit #1 (server never echoes input_audio_buffer.committed -> boundItemId == null):
        // MUST immediately isolate gen-1 -> gen-2 & reconnectCount == 1!
        await voice.AppendAudioPcm16Async(new byte[4800]);
        await voice.CommitAudioBufferAsync();
        await firstTimeout.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(30);
        bool firstIsolated = voice.CurrentConnectionGeneration == 2 && voice.ReconnectCount == 1;

        // Re-mark gen-2 Ready, then trigger unacknowledged commit #2 WITHIN the 10s cooldown:
        // MUST STILL isolate gen-2 immediately (ActiveConnectionGeneration == null) while throttling ONLY reconnectCount!
        voice.HandleServerEventJson("""{"type":"session.updated"}""", connectionGeneration: 2);
        await voice.AppendAudioPcm16Async(new byte[4800]);
        await voice.CommitAudioBufferAsync();
        await secondTimeout.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(30);

        bool secondMandatoryIsolated = voice.ActiveConnectionGeneration is null &&
                                       voice.ReconnectCount == 1 &&
                                       telemetry.Events.Any(e =>
                                           e.Type == "voice.asr_stall_recovery_triggered" &&
                                           string.Equals(e.Fields["reason"]?.ToString(), "asr_commit_unacknowledged_timeout", StringComparison.Ordinal) &&
                                           e.Fields.TryGetValue("throttled_by_cooldown", out object? throttled) &&
                                           throttled is true);

        // Delayed gen-2 echo arriving after mandatory isolation MUST be dropped cleanly!
        voice.HandleServerEventJson(
            """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_g2_late","transcript":"late g2"}""",
            connectionGeneration: 2);

        check(firstIsolated && secondMandatoryIsolated && completed.IsEmpty,
            "v1.27 PR114: unacknowledged commit timeout enforces mandatory generation isolation even during 10s reconnect cooldown and blocks delayed echoes");
    }

    private static async Task TestLateFailureAfterTimeoutSwallowedCleanlyAsync(Action<bool, string> check)
    {
        var errorCount = 0;
        var timeoutTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var voice = new PersistentVoiceClient(
            vadConfiguration: HybridVadConfiguration.Default,
            turnDetectionMode: AzureTurnDetectionMode.ServerVad,
            outboundSenderOverride: _ => { },
            commitFinalTimeoutSeconds: 0.10,
            stallRecoveryTimeoutThreshold: 5);

        voice.AsrCommitTimedOut += (_, _, _, _) => timeoutTcs.TrySetResult();
        voice.TranscriptionErrorReceived += (_, _, _) => Interlocked.Increment(ref errorCount);

        await voice.ConnectDirectAsync();
        voice.HandleServerEventJson("""{"type":"session.updated"}""");
        voice.HandleServerEventJson("""{"type":"input_audio_buffer.speech_stopped","item_id":"item_fail_late"}""");
        await timeoutTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Late failed event for already-timed-out item MUST be swallowed cleanly (zero duplicate error notification!)
        voice.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.failed","item_id":"item_fail_late","error":{"code":"server_error","message":"late fail"}}""");

        check(Volatile.Read(ref errorCount) == 0,
            "v1.27 PR114: late transcription.failed for already-timed-out utterance is swallowed without duplicate error");
    }

    private static async Task TestRound1RunAsyncLiveSocketRecoveryAndServerItemIdTimeoutMatchAsync(Action<bool, string> check)
    {
        // 1. Round-1 P1 #4: Foreground partial sets server item_id ("item_srv_2") while telemetry holds canonical "u002".
        // Unacknowledged timeout arrives with (utteranceId: "u002", itemId: null) -> MUST match foreground & clear HUD/speculation!
        var telemetry = new RecordingTelemetry();
        using var terra = new TerraResponsesClient(FakeConnection, new StubHandler((_, _) => StaticSse("r_ok", "done\n")));
        using var session = new AgentSession(
            terra, SkydiveWireProtocol.Default, new SimpleDesktop(), new NullOverlay(), telemetry, new NullArchive(), new NullMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false, SpeculativePartialAsrEnabled = true, VadMinUtterancePeakRms = 0.015 });

        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u002");
        session.OnVoicePartialTranscript("打开计算器", "item_srv_2");
        session.OnVoiceSpeechStopped(new SpeechUtteranceMetrics(0.06, 0.03, 350, 15), itemId: "item_srv_2", authoritativePartial: "打开计算器");
        await Task.Delay(30);
        session.OnVoiceAsrCommitTimedOut("u002", itemId: null, connectionGeneration: 1);
        bool partialAliasTimeoutMatched = !session.IsSpeechStoppedWatchdogArmedForTesting &&
                                          !session.HasPendingSpeculativeTurnForTesting &&
                                          !session.TranscriptFeedback.IsVisible;

        // 2. Round-1 P1 #1/#2/#3: Real RunAsync + fake IVoiceSocketAdapter stall recovery settles _pendingCommitAck/_byItemId
        // cleanly so gen-2's utterance commits & completes on its own clean context without inheriting gen-1's ACK!
        int socketOpens = 0;
        int connectedEvents = 0;
        var timedOutFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gen2Completed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var liveClient = new PersistentVoiceClient(
            vadConfiguration: HybridVadConfiguration.Default,
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            telemetry: telemetry,
            socketFactory: () =>
            {
                int idx = Interlocked.Increment(ref socketOpens);
                return new ScriptedVoiceSocket(idx);
            },
            commitFinalTimeoutSeconds: 0.12,
            stallRecoveryTimeoutThreshold: 1,
            stallRecoveryCooldownSeconds: 0.0);

        liveClient.TranscriptionConnected += (_, _) => Interlocked.Increment(ref connectedEvents);
        liveClient.AsrCommitTimedOut += (_, _, _, _) => timedOutFirst.TrySetResult();
        liveClient.TranscriptReceived += ev =>
        {
            if (ev.IsFinal)
                gen2Completed.TrySetResult(ev.Text);
        };

        var pcmChannel = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        using var runCts = new CancellationTokenSource();
        Task runTask = liveClient.RunAsync(pcmChannel.Reader.ReadAllAsync(runCts.Token), runCts.Token);

        byte[] speech = MakeSinePcm16(20, 0.08);
        byte[] silence = new byte[speech.Length];

        // Utterance 1 on socket #1: commits, server NEVER echoes committed/completed -> times out & triggers stall recovery -> opens socket #2!
        for (int i = 0; i < 12; i++) pcmChannel.Writer.TryWrite(speech);
        for (int i = 0; i < 45; i++) pcmChannel.Writer.TryWrite(silence);
        await timedOutFirst.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(120); // allow immediate gen-2 reconnect handshake

        // Utterance 2 on socket #2: gets clean committed + completed on gen-2 without gen-1 ACK corruption!
        for (int i = 0; i < 12; i++) pcmChannel.Writer.TryWrite(speech);
        for (int i = 0; i < 45; i++) pcmChannel.Writer.TryWrite(silence);
        string gen2Text = await gen2Completed.Task.WaitAsync(TimeSpan.FromSeconds(3));

        pcmChannel.Writer.Complete();
        await liveClient.StopAsync();
        try { await runTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }

        // 3. Round-2 P1 #1/#3: Active speaking utterance B interrupted by stall recovery clears _voiceUtteranceActive & ignores late stop cleanly!
        session.OnVoiceSpeechStarted("u_stream_b");
        session.OnVoicePartialTranscript("正在说话", "u_stream_b");
        session.OnVoiceAsrCommitTimedOut("u_stream_b", itemId: null, connectionGeneration: 1);
        session.OnVoiceSpeechStopped(new SpeechUtteranceMetrics(0.06, 0.03, 300, 12), itemId: "u_stream_b", authoritativePartial: "正在说话");
        bool activeStreamingCleaned = !session.IsSpeechStoppedWatchdogArmedForTesting &&
                                      !session.HasPendingSpeculativeTurnForTesting;

        check(partialAliasTimeoutMatched &&
              Volatile.Read(ref socketOpens) >= 2 &&
              Volatile.Read(ref connectedEvents) >= 2 &&
              gen2Text == "gen2 clean final" &&
              activeStreamingCleaned,
            $"v1.27 Round-1/2 P1: partial alias timeout, live RunAsync stall recovery (sockets={socketOpens}, connected={connectedEvents}, text='{gen2Text}'), and active-speaking interrupt cleanup all pass");
    }

    private static byte[] MakeSinePcm16(int durationMs, double targetRms)
    {
        int samples = VoiceLive.SampleRate * durationMs / 1000;
        double peak = Math.Clamp(targetRms * Math.Sqrt(2.0), 0.0, 1.0);
        var buf = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            double v = peak * Math.Sin(2.0 * Math.PI * 300.0 * i / VoiceLive.SampleRate);
            short s = (short)Math.Clamp((int)Math.Round(v * 32768.0), short.MinValue, short.MaxValue);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(i * 2, 2), s);
        }
        return buf;
    }

    private sealed class ScriptedVoiceSocket(int generationIndex) : IVoiceSocketAdapter
    {
        private readonly System.Threading.Channels.Channel<string?> _inbound = System.Threading.Channels.Channel.CreateUnbounded<string?>();
        public System.Net.WebSockets.WebSocketState State { get; private set; } = System.Net.WebSockets.WebSocketState.None;

        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            State = System.Net.WebSockets.WebSocketState.Open;
            _inbound.Writer.TryWrite("""{"type":"session.created","session":{"id":"s1"}}""");
            return Task.CompletedTask;
        }

        public Task SendTextAsync(string text, CancellationToken ct)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(text);
            string? msgType = doc.RootElement.GetProperty("type").GetString();
            if (msgType == "session.update")
            {
                string modelJson = System.Text.Json.JsonSerializer.Serialize(AzureConnection.SpeechModel);
                _inbound.Writer.TryWrite(
                    $"{{\"type\":\"session.updated\",\"session\":{{\"type\":\"transcription\",\"audio\":{{\"input\":{{\"format\":{{\"type\":\"audio/pcm\",\"rate\":24000}},\"transcription\":{{\"model\":{modelJson}}},\"turn_detection\":null}}}}}}}}");
            }
            else if (msgType == "input_audio_buffer.commit" && generationIndex >= 2)
            {
                _inbound.Writer.TryWrite("""{"type":"input_audio_buffer.committed","item_id":"item_g2_1"}""");
                _inbound.Writer.TryWrite("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_g2_1","status":"completed","transcript":"gen2 clean final"}""");
            }
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken ct)
        {
            try
            {
                return await _inbound.Reader.ReadAsync(ct).ConfigureAwait(false);
            }
            catch (System.Threading.Channels.ChannelClosedException)
            {
                return null;
            }
        }

        public Task CloseAsync(System.Net.WebSockets.WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct)
        {
            State = System.Net.WebSockets.WebSocketState.Closed;
            _inbound.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            State = System.Net.WebSockets.WebSocketState.Closed;
            _inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private static HttpResponseMessage StaticSse(string id, string wireText)
    {
        string delta = System.Text.Json.JsonSerializer.Serialize(new { type = "response.output_text.delta", delta = wireText });
        string sse =
            $"data: {{\"type\":\"response.created\",\"response\":{{\"id\":\"{id}\"}}}}\n\n" +
            $"data: {delta}\n\n" +
            $"data: {{\"type\":\"response.completed\",\"response\":{{\"id\":\"{id}\",\"status\":\"completed\"}}}}\n\n" +
            "data: [DONE]\n\n";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request, cancellationToken));
    }

    private sealed class RecordingTelemetry : ITelemetrySink
    {
        public sealed record Entry(string Type, int TurnId, Dictionary<string, object?> Fields);
        public ConcurrentQueue<Entry> Events { get; } = new();
        public string? TelemetryDirectory => null;
        public void RecordEvent(string eventType, int turnId, IReadOnlyDictionary<string, object?>? fields = null) =>
            Events.Enqueue(new Entry(eventType, turnId, fields is null ? [] : new Dictionary<string, object?>(fields)));
        public string? SaveFrame(int turnId, int step, string tag, byte[] jpegBytes) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class SimpleDesktop : IDesktopEnvironment
    {
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "Win";
        public int ActiveExternalProcessId => 100;
        public nint ActiveExternalWindowHandle => 2001;
        public nint ActiveDisplayHandle => 101;
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, FakeJpeg, 1280, 720, new PixelRect(0, 0, 1920, 1080), 101, 2001, "TestApp", "Win"));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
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
