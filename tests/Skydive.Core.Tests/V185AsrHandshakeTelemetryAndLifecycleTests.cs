using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Skydive.Core.Tests;

internal static class V185AsrHandshakeTelemetryAndLifecycleTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await TestDeterministicHandshakeStageBreakdownAndVoiceResumeAsync(check);
        await TestBufferedPcmDepthOldestAgeAndFirstAudioTriggerAsync(check);
        await TestZeroOriginClockPreservesOldestPcmAgeAsync(check);
        await TestProactiveWakeDormantWakeAndStopPrivacyBaselineAsync(check);
        await TestStallRecoveryReasonPropagatesToConnectTriggerAsync(check);
        await TestHybridPendingDirectAudioAccountingClearAndCleanupAsync(check);
        await TestTelemetryExceptionDoesNotSkipReceiveLoopInitAsync(check);
        await TestHandshakeFailureFactoryThrowAndWasapiFaultLifecycleHardeningAsync(check);
    }

    private static async Task TestDeterministicHandshakeStageBreakdownAndVoiceResumeAsync(Action<bool, string> check)
    {
        double now = 100.0;
        var telemetry = new CapturingTelemetrySink();
        int connectedCallbacks = 0;

        using var client = new PersistentVoiceClient(
            socketFactory: () => new StagedHandshakeSocket(
                onBeforeSessionCreated: () => now += 0.450,
                onBeforeSessionUpdated: () => now += 0.180),
            headerProvider: _ =>
            {
                now += 0.125;
                return ValueTask.FromResult<IReadOnlyDictionary<string, string>?>(
                    new Dictionary<string, string> { ["Authorization"] = "Bearer test" });
            },
            connectOnStart: true,
            telemetry: telemetry,
            nowProvider: () => now)
        {
            IdleDormancyTimeout = Timeout.InfiniteTimeSpan
        };

        client.TranscriptionConnected += (_, _) => Interlocked.Increment(ref connectedCallbacks);

        var ch = Channel.CreateUnbounded<byte[]>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task run = client.RunAsync(ch.Reader.ReadAllAsync(cts.Token), cts.Token);

        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Ready && telemetry.GetEvents("transcription.connected").Length == 1);

        var events = telemetry.GetEvents("transcription.connected");
        var hs = client.LastHandshakeTelemetry;
        bool exactBreakdown =
            events.Length == 1 &&
            connectedCallbacks == 1 &&
            client.EmitsConnectedTelemetry &&
            hs is not null &&
            hs.ConnectTrigger == "voice_resume" &&
            hs.AuthMs == 125.0 &&
            hs.WsOpenMs == 450.0 &&
            hs.SessionUpdatedMs == 180.0 &&
            hs.BufferedPcmMs == 0.0 &&
            hs.OldestPcmAgeMs == 0.0 &&
            hs.ConnectionGeneration == 1 &&
            Equals(events[0].Fields["model"], AzureConnection.SpeechModel) &&
            Equals(events[0].Fields["vad"], client.ActiveVadMode) &&
            Equals(events[0].Fields["connect_trigger"], "voice_resume") &&
            Equals(events[0].Fields["auth_ms"], 125.0) &&
            Equals(events[0].Fields["ws_open_ms"], 450.0) &&
            Equals(events[0].Fields["session_updated_ms"], 180.0) &&
            Equals(events[0].Fields["buffered_pcm_ms"], 0.0) &&
            Equals(events[0].Fields["oldest_pcm_age_ms"], 0.0) &&
            Equals(events[0].Fields["connection_generation"], 1UL);

        ch.Writer.TryComplete();
        await client.StopAsync();
        await run;

        check(exactBreakdown,
            $"v1.85 #195: voice_resume emits single 9-field transcription.connected with deterministic stage timings (events={events.Length}, hs={hs})");
    }

    private static async Task TestBufferedPcmDepthOldestAgeAndFirstAudioTriggerAsync(Action<bool, string> check)
    {
        double now = 200.0;
        var telemetry = new CapturingTelemetrySink();
        var connectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Deterministic turn detector: frame 1 -> SpeechStarted (20ms pre-roll = 960 bytes),
        // frame 2 + frame 3 -> 1 x 40ms AppendAudio (1920 bytes) -> total 2880 bytes = 60.0 ms at 24kHz (48 B/ms)!
        var detector = new ScriptedAcousticDetector();

        using var client = new PersistentVoiceClient(
            socketFactory: () => new StagedHandshakeSocket(
                onConnectAsync: async ct =>
                {
                    connectEntered.TrySetResult();
                    await releaseConnect.Task.WaitAsync(ct);
                    now += 0.300;
                },
                onBeforeSessionCreated: () => now += 0.050,
                onBeforeSessionUpdated: () => now += 0.080),
            headerProvider: _ => ValueTask.FromResult<IReadOnlyDictionary<string, string>?>(null),
            turnDetector: detector,
            connectOnStart: false,
            telemetry: telemetry,
            nowProvider: () => now)
        {
            IdleDormancyTimeout = Timeout.InfiniteTimeSpan
        };

        var ch = Channel.CreateUnbounded<byte[]>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task run = client.RunAsync(ch.Reader.ReadAllAsync(cts.Token), cts.Token);

        // Chunk 1 (40ms = 2 x 20ms): triggers StartUtterance with 1920B pre-roll at t=200.0 and enters ConnectAsync.
        await ch.Writer.WriteAsync(CreateLoudChunk40ms(), cts.Token);
        await connectEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Chunk 2 (40ms = 2 x 20ms): completes one 40ms AppendAudio batch (1920B) while handshake is still in flight!
        // Total buffered PCM = 960 (20ms pre-roll) + 1920 (40ms AppendAudio) = 2880 bytes = 60.0 ms at 24kHz (48 B/ms).
        now += 0.100; // t=200.1
        await ch.Writer.WriteAsync(CreateLoudChunk40ms(), cts.Token);
        await WaitUntilAsync(() => detector.FramesProcessed >= 4);

        // Release handshake: +0.300s connect + 0.050s created + 0.080s updated -> t=200.530, oldest=200.0 -> age=530.0 ms!
        releaseConnect.TrySetResult();
        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Ready && telemetry.GetEvents("transcription.connected").Length == 1);

        var hs = client.LastHandshakeTelemetry;
        bool bufferedAccurate =
            hs is not null &&
            hs.ConnectTrigger == "first_audio" &&
            hs.BufferedPcmMs == 60.0 &&
            hs.OldestPcmAgeMs == 530.0;

        ch.Writer.TryComplete();
        await client.StopAsync();
        await run;

        // Second sub-case: utterance older than HandshakeTimeout MUST be expired BEFORE buffered_pcm_ms is sampled!
        double now2 = 500.0;
        var telemetry2 = new CapturingTelemetrySink();
        var connectEntered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnect2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detector2 = new ScriptedAcousticDetector();

        using var client2 = new PersistentVoiceClient(
            socketFactory: () => new StagedHandshakeSocket(
                onConnectAsync: async ct =>
                {
                    connectEntered2.TrySetResult();
                    await releaseConnect2.Task.WaitAsync(ct);
                    now2 += 20.0; // Exceeds 15s HandshakeTimeout -> outbox utterance expires before sampling!
                }),
            turnDetector: detector2,
            connectOnStart: false,
            telemetry: telemetry2,
            nowProvider: () => now2)
        {
            IdleDormancyTimeout = Timeout.InfiniteTimeSpan
        };

        var ch2 = Channel.CreateUnbounded<byte[]>();
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task run2 = client2.RunAsync(ch2.Reader.ReadAllAsync(cts2.Token), cts2.Token);

        await ch2.Writer.WriteAsync(CreateLoudChunk40ms(), cts2.Token);
        await connectEntered2.Task.WaitAsync(TimeSpan.FromSeconds(2));
        releaseConnect2.TrySetResult();
        await WaitUntilAsync(() => client2.ConnectionState == VoiceConnectionState.Ready && telemetry2.GetEvents("transcription.connected").Length == 1);

        var hs2 = client2.LastHandshakeTelemetry;
        bool expiredExcluded =
            hs2 is not null &&
            hs2.BufferedPcmMs == 0.0 &&
            hs2.OldestPcmAgeMs == 0.0;

        ch2.Writer.TryComplete();
        await client2.StopAsync();
        await run2;

        check(bufferedAccurate && expiredExcluded,
            $"v1.85 #195: first_audio samples 24kHz buffered_pcm_ms/oldest_pcm_age_ms accurately (hs={hs}) and excludes expired utterances before sampling (hs2={hs2})");
    }

    private static async Task TestZeroOriginClockPreservesOldestPcmAgeAsync(Action<bool, string> check)
    {
        // Codex R1 P2#1: injected clock starting at 0.0 MUST NOT treat timestamp 0.0 as missing!
        double now = 0.0;
        var telemetry = new CapturingTelemetrySink();
        var connectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detector = new ScriptedAcousticDetector();

        using var client = new PersistentVoiceClient(
            socketFactory: () => new StagedHandshakeSocket(
                onConnectAsync: async ct =>
                {
                    connectEntered.TrySetResult();
                    await releaseConnect.Task.WaitAsync(ct);
                    now += 0.250;
                }),
            turnDetector: detector,
            connectOnStart: false,
            telemetry: telemetry,
            nowProvider: () => now)
        {
            IdleDormancyTimeout = Timeout.InfiniteTimeSpan
        };

        var ch = Channel.CreateUnbounded<byte[]>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task run = client.RunAsync(ch.Reader.ReadAllAsync(cts.Token), cts.Token);

        await ch.Writer.WriteAsync(CreateLoudChunk40ms(), cts.Token);
        await connectEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        releaseConnect.TrySetResult();
        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Ready && telemetry.GetEvents("transcription.connected").Length == 1);

        var hs = client.LastHandshakeTelemetry;
        bool zeroOriginAccurate = hs is not null && hs.BufferedPcmMs == 20.0 && hs.OldestPcmAgeMs == 250.0;

        ch.Writer.TryComplete();
        await client.StopAsync();
        await run;

        check(zeroOriginAccurate,
            $"v1.85 #195 R1 P2#1: injected clock starting at t=0.0 preserves oldest_pcm_age_ms (hs={hs})");
    }

    private static async Task TestProactiveWakeDormantWakeAndStopPrivacyBaselineAsync(Action<bool, string> check)
    {
        var telemetry = new CapturingTelemetrySink();
        int socketsCreated = 0;
        var detector = new ScriptedAcousticDetector();

        using var client = new PersistentVoiceClient(
            socketFactory: () =>
            {
                Interlocked.Increment(ref socketsCreated);
                return new StagedHandshakeSocket();
            },
            turnDetector: detector,
            connectOnStart: true,
            telemetry: telemetry)
        {
            IdleDormancyTimeout = TimeSpan.FromMilliseconds(70)
        };

        var ch = Channel.CreateUnbounded<byte[]>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        Task run = client.RunAsync(ch.Reader.ReadAllAsync(cts.Token), cts.Token);

        // 1) Initial eager connect -> voice_resume
        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Ready);
        // 2) Drop into dormancy -> proactive_wake
        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Hibernating);
        bool woke = await client.WakeIfDormantAsync("proactive_wake", cts.Token);
        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Ready && telemetry.GetEvents("transcription.connected").Length >= 2);
        string? secondTrigger = client.LastHandshakeTelemetry?.ConnectTrigger;

        // 3) Drop into dormancy again -> spoken utterance wakes with dormant_wake
        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Hibernating);
        await ch.Writer.WriteAsync(CreateLoudChunk40ms(), cts.Token);
        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Ready && telemetry.GetEvents("transcription.connected").Length >= 3);
        string? thirdTrigger = client.LastHandshakeTelemetry?.ConnectTrigger;

        // 4) StopAsync -> WakeIfDormantAsync MUST return false and open zero extra sockets!
        ch.Writer.TryComplete();
        await client.StopAsync();
        await run;

        int socketsAtStop = Volatile.Read(ref socketsCreated);
        bool wakeAfterStop = await client.WakeIfDormantAsync("proactive_wake");
        bool zeroColdAsr = !wakeAfterStop && Volatile.Read(ref socketsCreated) == socketsAtStop;

        check(woke && secondTrigger == "proactive_wake" && thirdTrigger == "dormant_wake" && zeroColdAsr,
            $"v1.85 #195: proactive_wake ({secondTrigger}), dormant_wake ({thirdTrigger}), and stopped zero-cold-ASR privacy gate (wakeAfterStop={wakeAfterStop}, sockets={socketsCreated}/{socketsAtStop})");
    }

    private static async Task TestStallRecoveryReasonPropagatesToConnectTriggerAsync(Action<bool, string> check)
    {
        var telemetry = new CapturingTelemetrySink();
        int socketsCreated = 0;

        using var client = new PersistentVoiceClient(
            vadConfiguration: HybridVadConfiguration.Default,
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            telemetry: telemetry,
            socketFactory: () =>
            {
                Interlocked.Increment(ref socketsCreated);
                return new StagedHandshakeSocket();
            },
            connectOnStart: true,
            commitFinalTimeoutSeconds: 0.08,
            stallRecoveryTimeoutThreshold: 5,
            stallRecoveryCooldownSeconds: 0.0)
        {
            IdleDormancyTimeout = Timeout.InfiniteTimeSpan
        };

        var ch = Channel.CreateUnbounded<byte[]>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task run = client.RunAsync(ch.Reader.ReadAllAsync(cts.Token), cts.Token);

        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Ready && telemetry.GetEvents("transcription.connected").Length == 1);

        // Drive an unacknowledged commit (socket never echoes input_audio_buffer.committed):
        // 15 loud frames + 25 silent frames triggers speech start + turn end + commit -> 80ms deadline expires -> stall reconnect!
        for (int i = 0; i < 15; i++)
            await ch.Writer.WriteAsync(CreateLoudChunk40ms(), cts.Token);
        for (int i = 0; i < 30; i++)
            await ch.Writer.WriteAsync(new byte[PersistentVoiceClient.ChunkBytes40ms], cts.Token);

        await WaitUntilAsync(() => telemetry.GetEvents("transcription.connected").Length >= 2, timeoutMs: 4000);

        var connectedEvents = telemetry.GetEvents("transcription.connected");
        string? recoveryTrigger = connectedEvents.Length >= 2
            ? connectedEvents[1].Fields["connect_trigger"]?.ToString()
            : null;

        ch.Writer.TryComplete();
        await client.StopAsync();
        await run;

        check(recoveryTrigger == "asr_commit_unacknowledged_timeout",
            $"v1.85 #195: unacknowledged commit timeout propagates exact connect_trigger (actual={recoveryTrigger}, count={connectedEvents.Length}, sockets={socketsCreated})");
    }

    private static async Task TestHybridPendingDirectAudioAccountingClearAndCleanupAsync(Action<bool, string> check)
    {
        // 1) Real HybridPredictorLiveMode (turnPredictor != null) cold start MUST tag "first_audio" (NOT "dormant_wake"),
        //    count _pendingDirectHandshakeAudio accurately, and clear entries after send!
        double now = 300.0;
        var telemetry = new CapturingTelemetrySink();
        var connectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var client = new PersistentVoiceClient(
            vadConfiguration: HybridVadConfiguration.Default,
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            turnPredictor: new AlwaysEndTurnPredictor(),
            telemetry: telemetry,
            nowProvider: () => now,
            socketFactory: () => new StagedHandshakeSocket(
                onConnectAsync: async ct =>
                {
                    connectEntered.TrySetResult();
                    await releaseConnect.Task.WaitAsync(ct);
                    now += 0.200;
                },
                onBeforeSessionCreated: () => now += 0.050,
                onBeforeSessionUpdated: () => now += 0.050,
                autoAckAndCompleteCommits: true),
            connectOnStart: false)
        {
            IdleDormancyTimeout = TimeSpan.FromMilliseconds(70)
        };

        var ch = Channel.CreateUnbounded<byte[]>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task run = client.RunAsync(ch.Reader.ReadAllAsync(cts.Token), cts.Token);

        for (int i = 0; i < 6 && !connectEntered.Task.IsCompleted; i++)
            await ch.Writer.WriteAsync(CreateLoudChunk40ms(), cts.Token);
        await connectEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        releaseConnect.TrySetResult();
        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Ready && telemetry.GetEvents("transcription.connected").Length == 1);

        var firstHs = client.LastHandshakeTelemetry;
        bool hybridCounted =
            firstHs is not null &&
            firstHs.ConnectTrigger == "first_audio" &&
            firstHs.BufferedPcmMs >= 40.0 &&
            firstHs.OldestPcmAgeMs == 300.0;

        for (int i = 0; i < 30; i++)
            await ch.Writer.WriteAsync(new byte[PersistentVoiceClient.ChunkBytes40ms], cts.Token);
        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Hibernating, timeoutMs: 3000);
        bool woke = await client.WakeIfDormantAsync("proactive_wake", cts.Token);
        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Ready && telemetry.GetEvents("transcription.connected").Length >= 2);

        var secondHs = client.LastHandshakeTelemetry;
        bool cleanedUp =
            woke &&
            secondHs is not null &&
            secondHs.ConnectTrigger == "proactive_wake" &&
            secondHs.BufferedPcmMs == 0.0 &&
            secondHs.OldestPcmAgeMs == 0.0;

        ch.Writer.TryComplete();
        await client.StopAsync();
        await run;

        // 2) Codex R1 P1#5: ClearAudioBufferAsync() during an in-flight Hybrid handshake invalidates pending direct audio
        //    so Ready snapshot reports 0.0 buffered_pcm_ms and 0.0 oldest_pcm_age_ms!
        double now2 = 400.0;
        var telemetry2 = new CapturingTelemetrySink();
        var connectEntered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnect2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var client2 = new PersistentVoiceClient(
            vadConfiguration: HybridVadConfiguration.Default,
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            turnPredictor: new AlwaysEndTurnPredictor(),
            telemetry: telemetry2,
            nowProvider: () => now2,
            socketFactory: () => new StagedHandshakeSocket(
                onConnectAsync: async ct =>
                {
                    connectEntered2.TrySetResult();
                    await releaseConnect2.Task.WaitAsync(ct);
                    now2 += 0.250;
                },
                autoAckAndCompleteCommits: true),
            connectOnStart: false)
        {
            IdleDormancyTimeout = Timeout.InfiniteTimeSpan
        };

        var ch2 = Channel.CreateUnbounded<byte[]>();
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task run2 = client2.RunAsync(ch2.Reader.ReadAllAsync(cts2.Token), cts2.Token);

        for (int i = 0; i < 6 && !connectEntered2.Task.IsCompleted; i++)
            await ch2.Writer.WriteAsync(CreateLoudChunk40ms(), cts2.Token);
        await connectEntered2.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await client2.ClearAudioBufferAsync();
        releaseConnect2.TrySetResult();
        await WaitUntilAsync(() => client2.ConnectionState == VoiceConnectionState.Ready && telemetry2.GetEvents("transcription.connected").Length == 1);

        var clearedHs = client2.LastHandshakeTelemetry;
        bool clearedExcluded =
            clearedHs is not null &&
            clearedHs.ConnectTrigger == "first_audio" &&
            clearedHs.BufferedPcmMs == 0.0 &&
            clearedHs.OldestPcmAgeMs == 0.0;

        ch2.Writer.TryComplete();
        await client2.StopAsync();
        await run2;

        check(hybridCounted && cleanedUp && clearedExcluded,
            $"v1.85 #195 R1 P1#4/#5: real HybridPredictorLiveMode tags first_audio (first={firstHs}), cleans up (second={secondHs}), and excludes cleared audio (cleared={clearedHs})");
    }

    private static async Task TestTelemetryExceptionDoesNotSkipReceiveLoopInitAsync(Action<bool, string> check)
    {
        // Codex R1 P1#3: Throwing ITelemetrySink on transcription.connected MUST NOT skip ReceiveLoopAsync initialization!
        var throwingTelemetry = new ThrowingConnectedTelemetrySink();
        var completedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var client = new PersistentVoiceClient(
            socketFactory: () => new StagedHandshakeSocket(autoAckAndCompleteCommits: true),
            connectOnStart: true,
            telemetry: throwingTelemetry)
        {
            IdleDormancyTimeout = Timeout.InfiniteTimeSpan
        };

        client.CompletedTranscriptReceived += (_, text, _) => completedTcs.TrySetResult(text);

        var ch = Channel.CreateUnbounded<byte[]>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task run = client.RunAsync(ch.Reader.ReadAllAsync(cts.Token), cts.Token);

        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Ready);
        for (int i = 0; i < 15; i++)
            await ch.Writer.WriteAsync(CreateLoudChunk40ms(), cts.Token);
        for (int i = 0; i < 30; i++)
            await ch.Writer.WriteAsync(new byte[PersistentVoiceClient.ChunkBytes40ms], cts.Token);

        string received = await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        ch.Writer.TryComplete();
        await client.StopAsync();
        await run;

        check(throwingTelemetry.ThrewCount == 1 && received == "ok",
            $"v1.85 #195 R1 P1#3: throwing transcription.connected telemetry still starts ReceiveLoopAsync and receives Final (threw={throwingTelemetry.ThrewCount}, received={received})");

        // Codex R2 P1#2: Throwing ConnectionStateChanged subscriber on Ready MUST STILL initialize ReceiveLoopAsync!
        int stateThrowCount = 0;
        var completedAfterStateThrowTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client2 = new PersistentVoiceClient(
            socketFactory: () => new StagedHandshakeSocket(autoAckAndCompleteCommits: true),
            connectOnStart: true)
        {
            IdleDormancyTimeout = Timeout.InfiniteTimeSpan
        };
        client2.ConnectionStateChanged += state =>
        {
            if (state == VoiceConnectionState.Ready && Interlocked.Increment(ref stateThrowCount) == 1)
                throw new InvalidOperationException("simulated ConnectionStateChanged Ready subscriber boom");
        };
        client2.CompletedTranscriptReceived += (_, text, _) => completedAfterStateThrowTcs.TrySetResult(text);

        var ch2 = Channel.CreateUnbounded<byte[]>();
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task run2 = client2.RunAsync(ch2.Reader.ReadAllAsync(cts2.Token), cts2.Token);

        await WaitUntilAsync(() => client2.ConnectionState == VoiceConnectionState.Ready);
        for (int i = 0; i < 15; i++)
            await ch2.Writer.WriteAsync(CreateLoudChunk40ms(), cts2.Token);
        for (int i = 0; i < 30; i++)
            await ch2.Writer.WriteAsync(new byte[PersistentVoiceClient.ChunkBytes40ms], cts2.Token);

        string received2 = await completedAfterStateThrowTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        ch2.Writer.TryComplete();
        await client2.StopAsync();
        await run2;

        check(Volatile.Read(ref stateThrowCount) == 1 && received2 == "ok",
            $"v1.85 #195 R2 P1#2: throwing ConnectionStateChanged(Ready) still initializes ReceiveLoopAsync and delivers Final (threw={stateThrowCount}, received={received2})");

        // Codex R3 P1#2: On connectOnStart=false (first spoken utterance triggers EnsureConnectedAsync via SendPreRoll),
        // throwing ConnectionStateChanged(Ready) & TranscriptionConnected MUST NOT lose the first utterance or skip telemetry!
        var telemetry3 = new CapturingTelemetrySink();
        int wakeStateThrows = 0;
        int wakeConnectedThrows = 0;
        var wakeCompletedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client3 = new PersistentVoiceClient(
            socketFactory: () => new StagedHandshakeSocket(autoAckAndCompleteCommits: true),
            connectOnStart: false,
            telemetry: telemetry3)
        {
            IdleDormancyTimeout = Timeout.InfiniteTimeSpan
        };
        client3.ConnectionStateChanged += state =>
        {
            if (state == VoiceConnectionState.Ready && Interlocked.Increment(ref wakeStateThrows) == 1)
                throw new InvalidOperationException("simulated wake ConnectionStateChanged boom");
        };
        client3.TranscriptionConnected += (_, _) =>
        {
            if (Interlocked.Increment(ref wakeConnectedThrows) == 1)
                throw new InvalidOperationException("simulated wake TranscriptionConnected boom");
        };
        client3.CompletedTranscriptReceived += (_, text, _) => wakeCompletedTcs.TrySetResult(text);

        var ch3 = Channel.CreateUnbounded<byte[]>();
        using var cts3 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task run3 = client3.RunAsync(ch3.Reader.ReadAllAsync(cts3.Token), cts3.Token);

        for (int i = 0; i < 15; i++)
            await ch3.Writer.WriteAsync(CreateLoudChunk40ms(), cts3.Token);
        for (int i = 0; i < 30; i++)
            await ch3.Writer.WriteAsync(new byte[PersistentVoiceClient.ChunkBytes40ms], cts3.Token);

        string received3 = await wakeCompletedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var wakeTelemetryEvents = telemetry3.GetEvents("transcription.connected");
        ch3.Writer.TryComplete();
        await client3.StopAsync();
        await run3;

        check(Volatile.Read(ref wakeStateThrows) == 1 &&
              Volatile.Read(ref wakeConnectedThrows) == 1 &&
              received3 == "ok" &&
              wakeTelemetryEvents.Length == 1 &&
              Equals(wakeTelemetryEvents[0].Fields["connect_trigger"], "first_audio"),
            $"v1.85 #195 R3 P1#2: connectOnStart=false speech wake preserves first utterance & telemetry when Ready subscribers throw (stateThrows={wakeStateThrows}, connThrows={wakeConnectedThrows}, events={wakeTelemetryEvents.Length}, received={received3})");

        // Codex R4 P1: Real Hibernating -> Connecting -> Ready dormant wake where DormancyChanged(false) throws
        // MUST NOT abort handshake before ConnectAsync or drop the first post-dormancy spoken utterance!
        var telemetry4 = new CapturingTelemetrySink();
        int dormancyExitThrows = 0;
        var dormantWakeCompletedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client4 = new PersistentVoiceClient(
            socketFactory: () => new StagedHandshakeSocket(autoAckAndCompleteCommits: true),
            connectOnStart: true,
            telemetry: telemetry4)
        {
            IdleDormancyTimeout = TimeSpan.FromMilliseconds(70)
        };
        client4.DormancyChanged += dormant =>
        {
            if (!dormant && Interlocked.Increment(ref dormancyExitThrows) == 1)
                throw new InvalidOperationException("simulated DormancyChanged(false) boom on Hibernating->Connecting");
        };
        client4.CompletedTranscriptReceived += (_, text, _) => dormantWakeCompletedTcs.TrySetResult(text);

        var ch4 = Channel.CreateUnbounded<byte[]>();
        using var cts4 = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        Task run4 = client4.RunAsync(ch4.Reader.ReadAllAsync(cts4.Token), cts4.Token);

        await WaitUntilAsync(() => client4.ConnectionState == VoiceConnectionState.Ready);
        await WaitUntilAsync(() => client4.ConnectionState == VoiceConnectionState.Hibernating);

        for (int i = 0; i < 15; i++)
            await ch4.Writer.WriteAsync(CreateLoudChunk40ms(), cts4.Token);
        for (int i = 0; i < 30; i++)
            await ch4.Writer.WriteAsync(new byte[PersistentVoiceClient.ChunkBytes40ms], cts4.Token);

        string received4 = await dormantWakeCompletedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var dormantWakeEvents = telemetry4.GetEvents("transcription.connected");
        ch4.Writer.TryComplete();
        await client4.StopAsync();
        await run4;

        check(Volatile.Read(ref dormancyExitThrows) == 1 &&
              received4 == "ok" &&
              dormantWakeEvents.Length == 2 &&
              Equals(dormantWakeEvents[1].Fields["connect_trigger"], "dormant_wake"),
            $"v1.85 #195 R4 P1: Hibernating->Connecting DormancyChanged(false) exception still completes dormant_wake and delivers Final (throws={dormancyExitThrows}, events={dormantWakeEvents.Length}, received={received4})");
    }

    private static async Task TestHandshakeFailureFactoryThrowAndWasapiFaultLifecycleHardeningAsync(Action<bool, string> check)
    {
        // 1) _socketFactory throw on connectOnStart MUST degrade cleanly to Hibernating with ZERO transcription.connected events,
        //    and MUST NOT crash OutboundLoopAsync (a later WakeIfDormantAsync succeeds cleanly!).
        var telemetry1 = new CapturingTelemetrySink();
        int factoryAttempt = 0;
        using (var client1 = new PersistentVoiceClient(
            socketFactory: () =>
            {
                if (Interlocked.Increment(ref factoryAttempt) == 1)
                    throw new InvalidOperationException("simulated socket factory boom");
                return new StagedHandshakeSocket();
            },
            connectOnStart: true,
            telemetry: telemetry1)
        {
            IdleDormancyTimeout = Timeout.InfiniteTimeSpan
        })
        {
            var ch = Channel.CreateUnbounded<byte[]>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task run = client1.RunAsync(ch.Reader.ReadAllAsync(cts.Token), cts.Token);

            await WaitUntilAsync(() => client1.ConnectionState == VoiceConnectionState.Hibernating && Volatile.Read(ref factoryAttempt) == 1);
            bool zeroOnFailure = telemetry1.GetEvents("transcription.connected").Length == 0 && client1.LastHandshakeTelemetry is null;

            bool recovered = await client1.WakeIfDormantAsync("proactive_wake", cts.Token);
            await WaitUntilAsync(() => client1.ConnectionState == VoiceConnectionState.Ready);
            bool recoveredCleanly = recovered &&
                telemetry1.GetEvents("transcription.connected").Length == 1 &&
                client1.LastHandshakeTelemetry?.ConnectTrigger == "proactive_wake";

            ch.Writer.TryComplete();
            await client1.StopAsync();
            await run;

            check(zeroOnFailure && recoveredCleanly,
                $"v1.85 #195: _socketFactory failure degrades to Hibernating inside _socketGate without emitting connected telemetry and recovers cleanly (zeroOnFailure={zeroOnFailure}, recovered={recoveredCleanly})");
        }

        // 2) WASAPI/audio-source fault during an in-flight connectOnStart handshake MUST set _stopped=1 and cancel runCts
        //    BEFORE invoking Faulted, so the slow handshake NEVER publishes Ready or transcription.connected!
        var telemetry2 = new CapturingTelemetrySink();
        var handshakeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool sawReadyAfterFault = false;
        bool faultedObserved = false;

        using (var client2 = new PersistentVoiceClient(
            socketFactory: () => new StagedHandshakeSocket(
                onConnectAsync: async ct =>
                {
                    handshakeEntered.TrySetResult();
                    try { await releaseHandshake.Task.WaitAsync(ct); }
                    catch (OperationCanceledException) { throw; }
                }),
            connectOnStart: true,
            telemetry: telemetry2)
        {
            IdleDormancyTimeout = Timeout.InfiniteTimeSpan
        })
        {
            client2.ConnectionStateChanged += state =>
            {
                if (state == VoiceConnectionState.Ready)
                    sawReadyAfterFault = true;
            };
            client2.Faulted += _ =>
            {
                faultedObserved = true;
                // Release the handshake synchronously inside Faulted to race maximally against Ready publication!
                releaseHandshake.TrySetResult();
            };

            async IAsyncEnumerable<byte[]> FaultingWasapiAsync([EnumeratorCancellation] CancellationToken ct)
            {
                await handshakeEntered.Task.WaitAsync(ct);
                throw new InvalidOperationException("simulated WASAPI capture startup failure");
#pragma warning disable CS0162
                yield break;
#pragma warning restore CS0162
            }

            using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            bool threw = false;
            try
            {
                await client2.RunAsync(FaultingWasapiAsync(cts2.Token), cts2.Token);
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }

            await Task.Delay(50);
            bool blockedReadyOnFault =
                threw &&
                faultedObserved &&
                !sawReadyAfterFault &&
                client2.ConnectionState != VoiceConnectionState.Ready &&
                telemetry2.GetEvents("transcription.connected").Length == 0 &&
                client2.LastHandshakeTelemetry is null;

            check(blockedReadyOnFault,
                $"v1.85 #195: WASAPI startup fault blocks late Ready/transcription.connected publication before notifying Faulted (threw={threw}, faulted={faultedObserved}, ready={sawReadyAfterFault}, events={telemetry2.GetEvents("transcription.connected").Length})");
        }

        // 3) Codex R1 P1#2: Even when _nowProvider() blocks right before SetConnectionState(Ready) acquires _stateLock
        //    and WASAPI faults during that pause, revocation inside _stateLock MUST prevent writing Ready or LastHandshakeTelemetry!
        var telemetry3 = new CapturingTelemetrySink();
        int nowCalls = 0;
        var readyNowBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReadyNow = new ManualResetEventSlim(false);
        bool sawReady3 = false;

        using (var client3 = new PersistentVoiceClient(
            socketFactory: () => new StagedHandshakeSocket(
                onConnectAsync: async ct => await Task.Yield()),
            connectOnStart: true,
            telemetry: telemetry3,
            nowProvider: () =>
            {
                // Call 1: connectStart, Call 2: authEnd, Call 3: sessionCreatedAt, Call 4: sessionUpdatedAt,
                // Call 5: SetConnectionState(Ready) now sample right before lock(_stateLock)!
                int c = Interlocked.Increment(ref nowCalls);
                if (c == 5)
                {
                    readyNowBlocked.TrySetResult();
                    releaseReadyNow.Wait(TimeSpan.FromSeconds(3));
                }
                return 100.0 + c * 0.01;
            })
        {
            IdleDormancyTimeout = Timeout.InfiniteTimeSpan
        })
        {
            client3.ConnectionStateChanged += s => { if (s == VoiceConnectionState.Ready) sawReady3 = true; };
            client3.Faulted += _ => releaseReadyNow.Set();

            async IAsyncEnumerable<byte[]> FaultAfterNowBlockedAsync([EnumeratorCancellation] CancellationToken ct)
            {
                await readyNowBlocked.Task.WaitAsync(ct);
                throw new InvalidOperationException("WASAPI fault while SetConnectionState(Ready) paused in _nowProvider");
#pragma warning disable CS0162
                yield break;
#pragma warning restore CS0162
            }

            using var cts3 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            bool threw3 = false;
            try
            {
                await client3.RunAsync(FaultAfterNowBlockedAsync(cts3.Token), cts3.Token);
            }
            catch (InvalidOperationException)
            {
                threw3 = true;
            }
            finally
            {
                releaseReadyNow.Set();
            }

            await Task.Delay(50);
            bool atomicBlocked =
                threw3 &&
                !sawReady3 &&
                client3.ConnectionState != VoiceConnectionState.Ready &&
                client3.LastHandshakeTelemetry is null &&
                telemetry3.GetEvents("transcription.connected").Length == 0;

            check(atomicBlocked,
                $"v1.85 #195 R1 P1#2: atomic _stateLock revocation prevents late Ready/LastHandshakeTelemetry even when _nowProvider blocks (threw={threw3}, ready={sawReady3}, hs={client3.LastHandshakeTelemetry})");
        }
    }

    private static byte[] CreateLoudChunk40ms()
    {
        var bytes = new byte[PersistentVoiceClient.ChunkBytes40ms];
        for (int i = 0; i < bytes.Length; i += 2)
        {
            short sample = (short)(Math.Sin(i * 0.25) * 16000);
            bytes[i] = (byte)(sample & 0xFF);
            bytes[i + 1] = (byte)((sample >> 8) & 0xFF);
        }
        return bytes;
    }

    private static async Task WaitUntilAsync(Func<bool> cond, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds >= timeoutMs)
                throw new TimeoutException($"Condition did not become true within {timeoutMs}ms.");
            await Task.Delay(10);
        }
    }

    private sealed class AlwaysEndTurnPredictor : IAcousticTurnPredictor
    {
        public TurnPredictionResult? PredictEndOfTurn(ReadOnlySpan<byte> pcm24kMono) =>
            new(Probability: 0.95, InferenceMs: 1.0);
    }

    private sealed class ThrowingConnectedTelemetrySink : ITelemetrySink
    {
        private int _threwCount;
        public int ThrewCount => Volatile.Read(ref _threwCount);
        public string? TelemetryDirectory => null;

        public void RecordEvent(string eventName, int turnId, IReadOnlyDictionary<string, object?>? fields = null)
        {
            if (eventName == "transcription.connected")
            {
                Interlocked.Increment(ref _threwCount);
                throw new IOException("simulated telemetry disk write failure");
            }
        }

        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class CapturingTelemetrySink : ITelemetrySink
    {
        private readonly ConcurrentQueue<(string EventName, int TurnId, IReadOnlyDictionary<string, object?> Fields)> _events = new();

        public string? TelemetryDirectory => null;

        public void RecordEvent(string eventName, int turnId, IReadOnlyDictionary<string, object?>? fields = null)
        {
            var copy = fields is null
                ? new Dictionary<string, object?>()
                : new Dictionary<string, object?>(fields);
            _events.Enqueue((eventName, turnId, copy));
        }

        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;
        public string? GenerateHtmlReport() => null;

        public (string EventName, int TurnId, IReadOnlyDictionary<string, object?> Fields)[] GetEvents(string name) =>
            _events.Where(e => e.EventName == name).ToArray();
    }

    private sealed class ScriptedAcousticDetector : IAcousticTurnDetector
    {
        private int _frames;
        public int FramesProcessed => Volatile.Read(ref _frames);

        public AcousticFrameDecision ProcessFrame(ReadOnlySpan<byte> pcm16Frame)
        {
            int n = Interlocked.Increment(ref _frames);
            if (n == 1)
                return new AcousticFrameDecision(AcousticState.SpeechStarted, 0.2, true);
            return new AcousticFrameDecision(AcousticState.Speaking, 0.2, true);
        }

        public void Reset() => Interlocked.Exchange(ref _frames, 0);
    }

    private sealed class StagedHandshakeSocket(
        Func<CancellationToken, Task>? onConnectAsync = null,
        Action? onBeforeSessionCreated = null,
        Action? onBeforeSessionUpdated = null,
        bool autoAckAndCompleteCommits = false) : IVoiceSocketAdapter
    {
        private int _step;
        private int _commitSeq;
        private readonly Channel<string> _serverEvents = Channel.CreateUnbounded<string>();
        public WebSocketState State { get; private set; } = WebSocketState.None;

        public async Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            if (onConnectAsync is not null)
                await onConnectAsync(ct).ConfigureAwait(false);
            State = WebSocketState.Open;
        }

        public Task SendTextAsync(string json, CancellationToken ct)
        {
            if (autoAckAndCompleteCommits && json.Contains("\"input_audio_buffer.commit\"", StringComparison.Ordinal))
            {
                int seq = Interlocked.Increment(ref _commitSeq);
                string itemId = $"item_{seq}";
                _serverEvents.Writer.TryWrite($"{{\"type\":\"input_audio_buffer.committed\",\"item_id\":\"{itemId}\"}}");
                _serverEvents.Writer.TryWrite($"{{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"{itemId}\",\"transcript\":\"ok\"}}");
            }
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken ct)
        {
            int s = Interlocked.Increment(ref _step);
            if (s == 1)
            {
                onBeforeSessionCreated?.Invoke();
                return """{"type":"session.created"}""";
            }
            if (s == 2)
            {
                onBeforeSessionUpdated?.Invoke();
                return "{\"type\":\"session.updated\",\"session\":{\"type\":\"transcription\",\"audio\":{\"input\":{\"format\":{\"type\":\"audio/pcm\",\"rate\":24000},\"transcription\":{\"model\":\"" + AzureConnection.SpeechModel + "\"},\"turn_detection\":null}}}}";
            }
            if (autoAckAndCompleteCommits)
                return await _serverEvents.Reader.ReadAsync(ct).ConfigureAwait(false);
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return null;
        }

        public Task CloseAsync(WebSocketCloseStatus status, string? statusDescription, CancellationToken ct)
        {
            State = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            State = WebSocketState.Closed;
            return ValueTask.CompletedTask;
        }
    }
}
