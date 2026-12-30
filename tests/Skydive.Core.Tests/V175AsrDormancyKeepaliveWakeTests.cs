using System.Net.WebSockets;
using System.Threading.Channels;

namespace Skydive.Core.Tests;

internal static class V175AsrDormancyKeepaliveWakeTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestEnvConfig300sDefaultsAndOverrides(check);
        await TestZeroPollingWhenDisabledOrDormantAndProactiveWakeDedupAsync(check);
        await TestProactiveWakeFailureDegradesSilentlyAndCallerCancelIsolatedAsync(check);
        await TestKeepaliveFailureAndNativeTimeoutAbortDegradeSilentlyAsync(check);
        await TestDisconnectIfGenerationAsyncIgnoresStaleAndClosesCurrentAsync(check);
    }

    private static void TestEnvConfig300sDefaultsAndOverrides(Action<bool, string> check)
    {
        double def = SkydiveEnvConfig.ResolveTranscriptionIdleDormancySeconds(_ => null);
        double invalid = SkydiveEnvConfig.ResolveTranscriptionIdleDormancySeconds(_ => "not_a_number");
        double nan = SkydiveEnvConfig.ResolveTranscriptionIdleDormancySeconds(_ => "NaN");
        double inf = SkydiveEnvConfig.ResolveTranscriptionIdleDormancySeconds(_ => "Infinity");
        double zero = SkydiveEnvConfig.ResolveTranscriptionIdleDormancySeconds(_ => "0");
        double neg = SkydiveEnvConfig.ResolveTranscriptionIdleDormancySeconds(_ => "-10");
        double custom = SkydiveEnvConfig.ResolveTranscriptionIdleDormancySeconds(_ => "45.5");
        double clamped = SkydiveEnvConfig.ResolveTranscriptionIdleDormancySeconds(_ => "99999999");
        TimeSpan zeroTimeout = SkydiveEnvConfig.ResolveTranscriptionIdleDormancyTimeout(_ => "0");
        TimeSpan defaultTimeout = SkydiveEnvConfig.ResolveTranscriptionIdleDormancyTimeout(_ => null);

        using var defaultClient = new PersistentVoiceClient(() => new HandshakeVoiceSocket());
        check(def == 300.0 && invalid == 300.0 && nan == 300.0 && inf == 300.0 &&
              zero == 0.0 && neg == 0.0 && custom == 45.5 && clamped == 2_147_483.0 &&
              zeroTimeout == Timeout.InfiniteTimeSpan && defaultTimeout == TimeSpan.FromSeconds(300) &&
              defaultClient.IdleDormancyTimeout == TimeSpan.FromSeconds(300) &&
              defaultClient.KeepalivePingInterval == TimeSpan.FromSeconds(25),
            "v1.75 #188: SKYDIVE_TRANSCRIPTION_IDLE_DORMANCY_SECONDS defaults to 300s, handles <=0 disable/overrides/non-finite, and PersistentVoiceClient defaults to 300s/25s");
    }

    private static async Task TestZeroPollingWhenDisabledOrDormantAndProactiveWakeDedupAsync(Action<bool, string> check)
    {
        int socketsCreated = 0;
        var wakeConnectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWakeConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var client = new PersistentVoiceClient(
            () =>
            {
                int n = Interlocked.Increment(ref socketsCreated);
                return new HandshakeVoiceSocket(
                    onConnectAsync: n == 2
                        ? async ct =>
                        {
                            wakeConnectStarted.TrySetResult();
                            await releaseWakeConnect.Task.WaitAsync(ct);
                        }
                        : null);
            },
            connectOnStart: true)
        {
            IdleDormancyTimeout = TimeSpan.FromMilliseconds(80)
        };

        var ch = Channel.CreateUnbounded<byte[]>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        Task runTask = client.RunAsync(ch.Reader.ReadAllAsync(cts.Token), cts.Token);

        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Ready);
        bool timerArmedWhileReady = client.HasActiveSocketDormancyTimerForTesting;

        // Wait for one-shot dormancy timer to fire -> Hibernating with ZERO timers armed!
        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Hibernating);
        bool zeroTimerWhileDormant = !client.HasActiveSocketDormancyTimerForTesting &&
                                     !client.HasActiveKeepalivePingLoopForTesting &&
                                     client.HasActiveOrPendingConnection;

        // Two concurrent proactive WakeIfDormantAsync calls MUST deduplicate into ONE single handshake!
        Task<bool> wake1 = client.WakeIfDormantAsync();
        await wakeConnectStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task<bool> wake2 = client.WakeIfDormantAsync();
        releaseWakeConnect.TrySetResult();
        bool[] wakeResults = await Task.WhenAll(wake1, wake2).WaitAsync(TimeSpan.FromSeconds(2));

        // Disable dormancy at runtime -> immediately cancels one-shot dormancy timer (zero polling)!
        client.IdleDormancyTimeout = Timeout.InfiniteTimeSpan;
        bool disabledZeroTimer = !client.HasActiveSocketDormancyTimerForTesting;

        ch.Writer.TryComplete();
        await client.StopAsync();
        await runTask;

        // WakeIfDormantAsync on stopped client MUST return false and NEVER resurrect a socket!
        bool wakeAfterStop = await client.WakeIfDormantAsync();
        check(timerArmedWhileReady && zeroTimerWhileDormant &&
              wakeResults[0] && wakeResults[1] && socketsCreated == 2 &&
              disabledZeroTimer && !wakeAfterStop && socketsCreated == 2,
            $"v1.75 #188: one-shot dormancy timer has zero polling while dormant/disabled, concurrent WakeIfDormantAsync deduplicates to 1 handshake, and stopped client never resurrects (readyTimer={timerArmedWhileReady}, dormantZero={zeroTimerWhileDormant}, socks={socketsCreated}, disZero={disabledZeroTimer}, afterStop={wakeAfterStop})");
    }

    private static async Task TestProactiveWakeFailureDegradesSilentlyAndCallerCancelIsolatedAsync(Action<bool, string> check)
    {
        int attempt = 0;
        var secondConnectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int faultCount = 0;

        using var client = new PersistentVoiceClient(
            () =>
            {
                int n = Interlocked.Increment(ref attempt);
                return new HandshakeVoiceSocket(
                    onConnectAsync: n switch
                    {
                        2 => _ => throw new WebSocketException("transient network drop during wake"),
                        3 => async ct =>
                        {
                            secondConnectEntered.TrySetResult();
                            await releaseSecondConnect.Task.WaitAsync(ct);
                        },
                        _ => null
                    });
            },
            connectOnStart: true)
        {
            IdleDormancyTimeout = TimeSpan.FromMilliseconds(70)
        };
        client.Faulted += _ => Interlocked.Increment(ref faultCount);

        var ch = Channel.CreateUnbounded<byte[]>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        Task runTask = client.RunAsync(ch.Reader.ReadAllAsync(cts.Token), cts.Token);

        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Hibernating);

        // Attempt 2 fails transiently -> returns false, degrades silently to Hibernating, ZERO Faulted!
        bool failedWake = await client.WakeIfDormantAsync();
        bool stillHibernating = client.ConnectionState == VoiceConnectionState.Hibernating && Volatile.Read(ref faultCount) == 0;

        // Attempt 3: Caller A cancels its own ct while shared wake is in flight -> shared wake STILL completes cleanly to Ready!
        using var callerCts = new CancellationTokenSource();
        Task<bool> callerA = client.WakeIfDormantAsync(callerCts.Token);
        await secondConnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        callerCts.Cancel();
        bool callerAResult = await callerA.WaitAsync(TimeSpan.FromSeconds(2));
        releaseSecondConnect.TrySetResult();
        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Ready);
        bool recoveredReady = client.ConnectionState == VoiceConnectionState.Ready && Volatile.Read(ref faultCount) == 0;

        ch.Writer.TryComplete();
        await client.StopAsync();
        await runTask;

        check(!failedWake && stillHibernating && !callerAResult && recoveredReady,
            $"v1.75 #188: transient WakeIfDormantAsync failure degrades silently to Hibernating (0 faults) and caller ct cancellation never kills shared wake (fail={failedWake}, hib={stillHibernating}, callerA={callerAResult}, ready={recoveredReady})");
    }

    private static async Task TestKeepaliveFailureAndNativeTimeoutAbortDegradeSilentlyAsync(Action<bool, string> check)
    {
        // 1. Idle KeepalivePingOverride failure degrades silently into Hibernating (0 Faulted) and stops ping loop!
        int pingCalls = 0;
        int faults1 = 0;
        using (var c1 = new PersistentVoiceClient(() => new HandshakeVoiceSocket(), connectOnStart: true)
        {
            IdleDormancyTimeout = Timeout.InfiniteTimeSpan,
            KeepalivePingInterval = TimeSpan.FromMilliseconds(40),
            KeepalivePingOverrideForTesting = _ =>
            {
                Interlocked.Increment(ref pingCalls);
                return Task.FromException(new WebSocketException("pong timeout"));
            }
        })
        {
            c1.Faulted += _ => Interlocked.Increment(ref faults1);
            var ch = Channel.CreateUnbounded<byte[]>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            Task run = c1.RunAsync(ch.Reader.ReadAllAsync(cts.Token), cts.Token);
            await WaitUntilAsync(() => c1.ConnectionState == VoiceConnectionState.Hibernating);
            bool ok1 = Volatile.Read(ref pingCalls) >= 1 &&
                       c1.ConnectionState == VoiceConnectionState.Hibernating &&
                       Volatile.Read(ref faults1) == 0 &&
                       !c1.HasActiveKeepalivePingLoopForTesting;
            ch.Writer.TryComplete();
            await c1.StopAsync();
            await run;
            check(ok1, $"v1.75 #188: idle keepalive ping failure degrades silently into Hibernating with 0 faults and cancels ping loop (pings={pingCalls}, faults={faults1})");
        }

        // 2. Native .NET 10 ManagedWebSocket KeepAliveTimeout abort (ReceiveTextAsync throws uncancelled OperationCanceledException)
        //    degrades idle socket silently into Hibernating with 0 faults!
        var triggerAbort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int faults2 = 0;
        using (var c2 = new PersistentVoiceClient(
            () => new HandshakeVoiceSocket(onIdleReceiveAsync: async ct =>
            {
                await triggerAbort.Task.WaitAsync(ct);
                throw new OperationCanceledException("Simulated ManagedWebSocket KeepAliveTimeout abort");
            }),
            connectOnStart: true)
        {
            IdleDormancyTimeout = Timeout.InfiniteTimeSpan
        })
        {
            c2.Faulted += _ => Interlocked.Increment(ref faults2);
            var ch = Channel.CreateUnbounded<byte[]>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            Task run = c2.RunAsync(ch.Reader.ReadAllAsync(cts.Token), cts.Token);
            await WaitUntilAsync(() => c2.ConnectionState == VoiceConnectionState.Ready);
            triggerAbort.TrySetResult();
            await WaitUntilAsync(() => c2.ConnectionState == VoiceConnectionState.Hibernating);
            bool ok2 = c2.ConnectionState == VoiceConnectionState.Hibernating && Volatile.Read(ref faults2) == 0;
            ch.Writer.TryComplete();
            await c2.StopAsync();
            await run;
            check(ok2, $"v1.75 #188: native KeepAliveTimeout uncancelled OperationCanceledException degrades idle socket silently to Hibernating (faults={faults2})");
        }
    }

    private static async Task TestDisconnectIfGenerationAsyncIgnoresStaleAndClosesCurrentAsync(Action<bool, string> check)
    {
        using var client = new PersistentVoiceClient(() => new HandshakeVoiceSocket(), connectOnStart: true)
        {
            IdleDormancyTimeout = TimeSpan.FromMilliseconds(70)
        };
        var ch = Channel.CreateUnbounded<byte[]>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        Task run = client.RunAsync(ch.Reader.ReadAllAsync(cts.Token), cts.Token);

        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Ready);
        ulong gen1 = client.CurrentConnectionGeneration;

        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Hibernating);
        // Codex R1 P1#1: DisconnectIfGenerationAsync(gen1) while ALREADY Hibernating MUST be a no-op (never turn Hibernating -> Disconnected)!
        await client.DisconnectIfGenerationAsync(gen1);
        bool dormantProtected = client.ConnectionState == VoiceConnectionState.Hibernating;

        bool woke = await client.WakeIfDormantAsync();
        await WaitUntilAsync(() => client.ConnectionState == VoiceConnectionState.Ready);
        ulong gen2 = client.CurrentConnectionGeneration;

        // Disconnecting stale gen1 while gen2 is Ready MUST be a no-op!
        await client.DisconnectIfGenerationAsync(gen1);
        bool gen2Untouched = dormantProtected && woke && gen2 > gen1 && client.ConnectionState == VoiceConnectionState.Ready;

        // Disconnecting matching gen2 cleanly closes it!
        await client.DisconnectIfGenerationAsync(gen2);
        bool gen2Closed = client.ConnectionState == VoiceConnectionState.Disconnected;

        ch.Writer.TryComplete();
        await client.StopAsync();
        await run;

        // Codex R2 P1#2: Synchronous DisconnectIfGenerationAsync inside TranscriptionConnected MUST NOT throw ObjectDisposedException!
        int syncDiscFaults = 0;
        using (var syncClient = new PersistentVoiceClient(() => new HandshakeVoiceSocket(), connectOnStart: true)
        {
            IdleDormancyTimeout = Timeout.InfiniteTimeSpan
        })
        {
            syncClient.Faulted += _ => Interlocked.Increment(ref syncDiscFaults);
            syncClient.TranscriptionConnected += (_, _) =>
            {
                syncClient.DisconnectIfGenerationAsync(syncClient.CurrentConnectionGeneration).GetAwaiter().GetResult();
            };
            var ch2 = Channel.CreateUnbounded<byte[]>();
            using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            Task run2 = syncClient.RunAsync(ch2.Reader.ReadAllAsync(cts2.Token), cts2.Token);
            await WaitUntilAsync(() => syncClient.ConnectionState == VoiceConnectionState.Disconnected && syncClient.ConnectCount == 1);
            ch2.Writer.TryComplete();
            await syncClient.StopAsync();
            await run2;
        }

        check(gen2Untouched && gen2Closed && syncDiscFaults == 0,
            $"v1.75 #188: DisconnectIfGenerationAsync ignores stale gen {gen1}, closes matching gen {gen2}, and handles synchronous callback disconnect cleanly (faults={syncDiscFaults})");
    }

    private static async Task WaitUntilAsync(Func<bool> cond, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(10);
    }

    private sealed class HandshakeVoiceSocket(
        Func<CancellationToken, Task>? onConnectAsync = null,
        Func<CancellationToken, Task>? onIdleReceiveAsync = null) : IVoiceSocketAdapter
    {
        private int _step;
        public WebSocketState State { get; private set; } = WebSocketState.None;

        public async Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            if (onConnectAsync is not null)
                await onConnectAsync(ct).ConfigureAwait(false);
            State = WebSocketState.Open;
        }

        public Task SendTextAsync(string json, CancellationToken ct) => Task.CompletedTask;

        public async Task<string?> ReceiveTextAsync(CancellationToken ct)
        {
            int s = Interlocked.Increment(ref _step);
            if (s == 1)
                return """{"type":"session.created"}""";
            if (s == 2)
                return "{\"type\":\"session.updated\",\"session\":{\"type\":\"transcription\",\"audio\":{\"input\":{\"format\":{\"type\":\"audio/pcm\",\"rate\":24000},\"transcription\":{\"model\":\"" + AzureConnection.SpeechModel + "\"},\"turn_detection\":null}}}}";
            if (onIdleReceiveAsync is not null)
                await onIdleReceiveAsync(ct).ConfigureAwait(false);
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
