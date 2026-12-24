using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Skydive.Core;

public enum VoiceConnectionState
{
    Disconnected,
    Connecting,
    Ready,
    Hibernating
}

public sealed record VoiceTranscriptEvent(
    string UtteranceId,
    string Text,
    bool IsFinal,
    bool IsSpeechStart = false,
    double Rms = 0,
    SpeechUtteranceMetrics? UtteranceMetrics = null);

public interface IVoiceSocketAdapter : IAsyncDisposable
{
    WebSocketState State { get; }
    Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct);
    Task SendTextAsync(string json, CancellationToken ct);
    Task<string?> ReceiveTextAsync(CancellationToken ct);
    Task CloseAsync(WebSocketCloseStatus status, string? statusDescription, CancellationToken ct);
}

public sealed class ClientWebSocketAdapter : IVoiceSocketAdapter
{
    private const int MaxMessageBytes = 262_144;
    private readonly ClientWebSocket _socket = new();
    private readonly HttpMessageInvoker _transport;
    private readonly bool _ownsTransport;
    private int _disposed;

    public ClientWebSocketAdapter() : this(new HttpMessageInvoker(AzureConnection.CreateHandler()), ownsTransport: true) { }

    internal ClientWebSocketAdapter(HttpMessageHandler handler)
        : this(new HttpMessageInvoker(handler), ownsTransport: true) { }

    private ClientWebSocketAdapter(HttpMessageInvoker transport, bool ownsTransport)
    {
        _transport = transport;
        _ownsTransport = ownsTransport;
    }

    public WebSocketState State => _socket.State;

    public async Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        _socket.Options.CollectHttpResponseDetails = true;
        if (headers != null)
        {
            foreach (var (key, value) in headers)
                _socket.Options.SetRequestHeader(key, value);
        }

        try
        {
            await _socket.ConnectAsync(uri, _transport, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            throw new AssistantException(_socket.HttpStatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => AzureConnection.AccessDenied,
                HttpStatusCode.TooManyRequests => "语音服务已达到速率限制，请稍后再试。",
                _ => "未能连接 Voice Live 服务，请检查网络后重试。"
            });
        }
    }

    public Task SendTextAsync(string json, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        return _socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, endOfMessage: true, ct).AsTask();
    }

    public async Task<string?> ReceiveTextAsync(CancellationToken ct)
    {
        var buffer = new byte[16_384];
        using var stream = new MemoryStream();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            ValueWebSocketReceiveResult result = await _socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            if (result.MessageType != WebSocketMessageType.Text)
                throw new AssistantException("语音事件格式不支持。");

            if (stream.Length + result.Count > MaxMessageBytes)
                throw new AssistantException("语音事件超出大小限制。");

            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }
    }

    public async Task CloseAsync(WebSocketCloseStatus status, string? statusDescription, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await _socket.CloseAsync(status, statusDescription, ct).ConfigureAwait(false);
            else if (_socket.State is WebSocketState.Connecting or WebSocketState.CloseSent)
                _socket.Abort();
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            try { _socket.Abort(); } catch { /* ignore */ }
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;

        try { _socket.Abort(); } catch { /* ignore */ }
        _socket.Dispose();
        if (_ownsTransport)
            _transport.Dispose();
        return ValueTask.CompletedTask;
    }
}

public sealed class PersistentVoiceClient : IDisposable
{
    public const int SampleRate = VoiceLive.SampleRate;
    public const int FrameBytes20ms = SampleRate * 2 / 50; // 960 bytes
    public const int ChunkBytes40ms = FrameBytes20ms * 2;  // 1,920 bytes
    public const int PreRollFrameCount = 25;               // 500 ms
    public const int MaxTranscriptChars = 4_000;

    private const string TranscriptPrefix = "conversation.item.input_audio_transcription.";
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<IVoiceSocketAdapter> _socketFactory;
    private readonly Func<CancellationToken, ValueTask<IReadOnlyDictionary<string, string>?>>? _headerProvider;
    private readonly Uri _endpoint;
    private readonly IAcousticTurnDetector _turnDetector;
    private readonly bool _connectOnStart;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _socketGate = new(1, 1);

    private readonly Queue<byte[]> _preRoll = new(PreRollFrameCount);
    private readonly Queue<UtteranceContext> _pendingCommitAck = new();
    private readonly Dictionary<string, UtteranceContext> _byItemId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SpeechUtteranceMetrics?> _committedItemMetrics = new(StringComparer.Ordinal);
    private readonly Queue<(Guid Token, SpeechUtteranceMetrics? Metrics)> _pendingCommitMetrics = new();
    private readonly HashSet<string> _completedItemIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cancelledUtteranceIds = new(StringComparer.Ordinal);
    private SpeechUtteranceMetrics? _lastSpeechStoppedMetrics;

    private UtteranceContext? _activeStreamingUtterance;
    private string? _currentAudioUtteranceId;

    private IVoiceSocketAdapter? _socket;
    private CancellationTokenSource? _socketCts;
    private Task? _receiveTask;
    private long _socketGeneration;

    private CancellationTokenSource? _activeRunCts;
    private Task? _backgroundRunTask;
    private Channel<OutboundCommand>? _activeOutboundChannel;

    private int _connectionState = (int)VoiceConnectionState.Disconnected;
    private int _muted;
    private int _muteEpoch;
    private int _running;
    private int _stopped;
    private int _disposed;
    private int _connectCount;
    private long _utteranceSeq;
    private long _lastActivityUtcTicks;

    public PersistentVoiceClient(
        AzureConnection connection,
        IAcousticTurnDetector? turnDetector = null,
        AcousticTurnOptions? turnOptions = null,
        bool connectOnStart = false)
        : this(
            () => new ClientWebSocketAdapter(),
            async ct =>
            {
                var auth = await connection.AuthorizeAsync(ct).ConfigureAwait(false);
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Authorization"] = auth.ToString()
                };
            },
            AzureConnection.VoiceLive,
            turnDetector,
            turnOptions,
            connectOnStart)
    {
        ArgumentNullException.ThrowIfNull(connection);
    }

    public PersistentVoiceClient(
        Func<IVoiceSocketAdapter> socketFactory,
        Func<CancellationToken, ValueTask<IReadOnlyDictionary<string, string>?>>? headerProvider = null,
        Uri? endpoint = null,
        IAcousticTurnDetector? turnDetector = null,
        AcousticTurnOptions? turnOptions = null,
        bool connectOnStart = false)
    {
        _socketFactory = socketFactory ?? throw new ArgumentNullException(nameof(socketFactory));
        _headerProvider = headerProvider;
        _endpoint = endpoint ?? AzureConnection.VoiceLive;
        _turnDetector = turnDetector ?? new AcousticTurnDetector(turnOptions);
        _connectOnStart = connectOnStart;
    }

    public VoiceConnectionState ConnectionState => (VoiceConnectionState)Volatile.Read(ref _connectionState);
    public bool IsRunning => Volatile.Read(ref _running) != 0;
    public int ConnectCount => Volatile.Read(ref _connectCount);
    public string ActiveVadMode => _turnDetector.VadModeTag;

    /// <summary>
    /// Resolves the accurate runtime VAD telemetry tag from turn-detection mode and loaded local detectors
    /// (aligned 1:1 with macOS PR #24 `AzureTranscriptionClient.resolveVADTag`).
    /// </summary>
    public static string ResolveVadModeTag(
        string turnDetectionMode,
        bool hasSpeechDetector,
        bool hasTurnPredictor)
    {
        string normalized = (turnDetectionMode ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized is "manual" or "manual_commit")
            return "manual";
        if (normalized.Length > 0 && normalized is not ("client_energy" or "client_energy_vad" or "local_vad"))
            return normalized;

        return (hasSpeechDetector, hasTurnPredictor) switch
        {
            (true, true) => "silero_vad+smart_turn",
            (true, false) => "silero_vad",
            (false, true) => "client_energy+smart_turn",
            (false, false) => "client_energy"
        };
    }

    /// <summary>
    /// Proactive local idle auto-dormancy timeout (default 60s, aligned with macOS 1747721).
    /// When connected with no active utterance or pending commits for this duration, closes the STT WebSocket
    /// cleanly into <see cref="VoiceConnectionState.Hibernating"/> while keeping local VAD + 500ms pre-roll alive.
    /// Set to <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/> to disable.
    /// </summary>
    public TimeSpan IdleDormancyTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public bool Muted
    {
        get => Volatile.Read(ref _muted) != 0;
        set
        {
            int next = value ? 1 : 0;
            int prev = Interlocked.Exchange(ref _muted, next);
            if (next == 1 && prev == 0)
                HandleMuteActivated();
        }
    }

    public event Action<VoiceConnectionState>? ConnectionStateChanged;
    /// <summary>Fired when transcription session completes handshake: (model, runtimeActiveVadMode) (PR #24).</summary>
    public event Action<string, string>? TranscriptionConnected;
    /// <summary>Lightweight callback fired on silent dormancy enter/wake transitions without noisy protocol events (PR #26).</summary>
    public event Action<bool>? DormancyChanged;
    public event Action<VoiceTranscriptEvent>? TranscriptReceived;
    public event Action<string>? SpeechStarted;
    public event Action<int>? EmptyTranscriptCompleted;
    public event Action<int, int>? ShortBurstDiscarded;
    /// <summary>Fired when a completed utterance met minSpeechMs but was rejected as far-field (&lt; MinUtterancePeakRms) before ASR commit (PR #39).</summary>
    public event Action<SpeechUtteranceMetrics>? FarFieldRejected;
    /// <summary>Fired when an utterance commits to ASR with its speech-frame acoustic metrics (PR #39).</summary>
    public event Action<SpeechUtteranceMetrics>? UtteranceMetricsCommitted;
    public event Action<Exception>? Faulted;

    /// <summary>
    /// Pure classifier for commit-related server errors (e.g. `input_audio_buffer_commit_empty`)
    /// so the `pendingCommitMetrics` FIFO pops the failed commit and never shifts off-by-one (PR #39).
    /// </summary>
    public static bool IsCommitError(string? code, string? message)
    {
        if (!string.IsNullOrWhiteSpace(code))
        {
            string lowerCode = code.Trim().ToLowerInvariant();
            if (lowerCode.Contains("commit", StringComparison.Ordinal) || lowerCode == "audio_too_short")
                return true;
        }
        if (!string.IsNullOrWhiteSpace(message))
        {
            string lowerMsg = message.ToLowerInvariant();
            if (lowerMsg.Contains("commit", StringComparison.Ordinal) ||
                lowerMsg.Contains("buffer too small", StringComparison.Ordinal) ||
                lowerMsg.Contains("empty audio buffer", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Immediately disconnects the voice transcription WebSocket and clears local buffers/commit FIFO
    /// without affecting any Responses reasoning client or conversation history (PR #33 Issue #28).
    /// </summary>
    public Task StopVoiceTranscriptionAsync() => StopAsync();

    public void Start(IAsyncEnumerable<byte[]> audioStream, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(audioStream);

        var startCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_stateLock)
        {
            if (_backgroundRunTask is { IsCompleted: false } || Volatile.Read(ref _running) != 0)
            {
                startCts.Dispose();
                throw new InvalidOperationException("PersistentVoiceClient is already running.");
            }

            _activeRunCts = startCts;
            _backgroundRunTask = Task.Run(async () =>
            {
                try
                {
                    await RunAsync(audioStream, startCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(_activeRunCts, startCts))
                            _activeRunCts = null;
                    }
                    startCts.Dispose();
                }
            }, CancellationToken.None);
        }
    }

    public async Task RunAsync(IAsyncEnumerable<byte[]> audioStream, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(audioStream);
        if (ct.IsCancellationRequested)
            return;

        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            throw new InvalidOperationException("PersistentVoiceClient is already running.");

        Interlocked.Exchange(ref _stopped, 0);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var runToken = runCts.Token;

        var outbound = Channel.CreateBounded<OutboundCommand>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        lock (_stateLock)
        {
            _activeRunCts = runCts;
            _activeOutboundChannel = outbound;
            ClearPreRollLocked();
            _currentAudioUtteranceId = null;
        }

        _turnDetector.Reset();
        TouchActivity();

        Task outboundTask = OutboundLoopAsync(outbound.Reader, runToken);
        Task dormancyTask = IdleDormancyMonitorAsync(runToken);
        try
        {
            await AudioLoopAsync(audioStream, outbound.Writer, runToken).ConfigureAwait(false);
            outbound.Writer.TryComplete();

            // Natural completion of finite audio stream (without stop/cancel): drain outbound & pending finals.
            await outboundTask.ConfigureAwait(false);
            if (!runToken.IsCancellationRequested && Volatile.Read(ref _stopped) == 0)
                await DrainPendingUtterancesAsync(runToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
        {
            // Clean shutdown.
        }
        catch (Exception ex)
        {
            Faulted?.Invoke(ex);
            throw;
        }
        finally
        {
            Interlocked.Exchange(ref _stopped, 1);
            outbound.Writer.TryComplete();
            try { runCts.Cancel(); } catch { /* ignore */ }

            CancelAllUtterancesAndClearPreRoll();

            try { await outboundTask.ConfigureAwait(false); }
            catch { /* expected on cancellation */ }
            try { await dormancyTask.ConfigureAwait(false); }
            catch { /* expected on cancellation */ }

            await CloseAndDisposeActiveSocketAsync(VoiceConnectionState.Disconnected).ConfigureAwait(false);

            lock (_stateLock)
            {
                if (ReferenceEquals(_activeRunCts, runCts))
                    _activeRunCts = null;
                if (ReferenceEquals(_activeOutboundChannel, outbound))
                    _activeOutboundChannel = null;
                _currentAudioUtteranceId = null;
            }

            _turnDetector.Reset();
            SetConnectionState(VoiceConnectionState.Disconnected);
            Interlocked.Exchange(ref _running, 0);
        }
    }

    public async Task StopAsync()
    {
        Interlocked.Exchange(ref _stopped, 1);

        CancellationTokenSource? cts;
        Task? bgTask;
        lock (_stateLock)
        {
            cts = _activeRunCts;
            bgTask = _backgroundRunTask;
        }

        CancelAllUtterancesAndClearPreRoll();
        if (cts != null)
        {
            try { cts.Cancel(); } catch { /* ignore */ }
        }

        await CloseAndDisposeActiveSocketAsync(VoiceConnectionState.Disconnected).ConfigureAwait(false);

        if (bgTask != null)
        {
            try { await bgTask.ConfigureAwait(false); }
            catch { /* expected on stop */ }
        }

        SetConnectionState(VoiceConnectionState.Disconnected);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Interlocked.Exchange(ref _stopped, 1);
        CancellationTokenSource? cts;
        lock (_stateLock)
            cts = _activeRunCts;

        CancelAllUtterancesAndClearPreRoll();
        if (cts != null)
        {
            try { cts.Cancel(); } catch { /* ignore */ }
        }

        IVoiceSocketAdapter? socketToDispose;
        CancellationTokenSource? socketCts;
        lock (_stateLock)
        {
            socketToDispose = _socket;
            socketCts = _socketCts;
            _socket = null;
            _socketCts = null;
            _socketGeneration++;
        }

        if (socketCts != null)
        {
            try { socketCts.Cancel(); socketCts.Dispose(); } catch { /* ignore */ }
        }

        if (socketToDispose != null)
        {
            try { socketToDispose.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* ignore */ }
        }

        SetConnectionState(VoiceConnectionState.Disconnected);
        _socketGate.Dispose();
    }

    private async Task AudioLoopAsync(
        IAsyncEnumerable<byte[]> audioStream,
        ChannelWriter<OutboundCommand> outbound,
        CancellationToken ct)
    {
        var frameScratch = new byte[FrameBytes20ms];
        int frameFilled = 0;
        var uploadBatch = new byte[ChunkBytes40ms];
        int uploadFilled = 0;
        bool inUtterance = false;
        string? activeUtteranceId = null;
        int seenMuteEpoch = Volatile.Read(ref _muteEpoch);

        await foreach (byte[] chunk in audioStream.WithCancellation(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _stopped) != 0)
                return;

            int currentMuteEpoch = Volatile.Read(ref _muteEpoch);
            if (currentMuteEpoch != seenMuteEpoch)
            {
                seenMuteEpoch = currentMuteEpoch;
                frameFilled = 0;
                uploadFilled = 0;
                inUtterance = false;
                activeUtteranceId = null;
                _turnDetector.Reset();
            }

            if (chunk is null || chunk.Length == 0)
                continue;

            if (Muted)
            {
                frameFilled = 0;
                uploadFilled = 0;
                if (inUtterance)
                {
                    string? toCancel = activeUtteranceId;
                    inUtterance = false;
                    activeUtteranceId = null;
                    _turnDetector.Reset();
                    lock (_stateLock)
                    {
                        ClearPreRollLocked();
                        _currentAudioUtteranceId = null;
                        if (toCancel != null)
                            _cancelledUtteranceIds.Add(toCancel);
                    }
                    if (toCancel != null)
                        outbound.TryWrite(new OutboundCommand(OutboundCommandKind.CancelUtterance, toCancel, null));
                }
                else
                {
                    lock (_stateLock) ClearPreRollLocked();
                    _turnDetector.Reset();
                }
                continue;
            }

            for (int offset = 0; offset < chunk.Length;)
            {
                int take = Math.Min(FrameBytes20ms - frameFilled, chunk.Length - offset);
                Buffer.BlockCopy(chunk, offset, frameScratch, frameFilled, take);
                frameFilled += take;
                offset += take;
                if (frameFilled < FrameBytes20ms)
                    continue;

                frameFilled = 0;
                currentMuteEpoch = Volatile.Read(ref _muteEpoch);
                if (Muted || currentMuteEpoch != seenMuteEpoch)
                {
                    seenMuteEpoch = currentMuteEpoch;
                    uploadFilled = 0;
                    inUtterance = false;
                    activeUtteranceId = null;
                    lock (_stateLock)
                    {
                        ClearPreRollLocked();
                        _currentAudioUtteranceId = null;
                    }
                    _turnDetector.Reset();
                    break;
                }

                // Always keep the latest 20ms frame in pre-roll while idle so first syllable is preserved.
                if (!inUtterance)
                {
                    var frameCopy = new byte[FrameBytes20ms];
                    Buffer.BlockCopy(frameScratch, 0, frameCopy, 0, FrameBytes20ms);
                    lock (_stateLock)
                    {
                        if (_preRoll.Count >= PreRollFrameCount)
                            _preRoll.Dequeue();
                        _preRoll.Enqueue(frameCopy);
                    }
                }

                AcousticFrameDecision decision = _turnDetector.ProcessFrame(frameScratch);
                switch (decision.State)
                {
                    case AcousticState.Silence:
                    {
                        if (decision.DiscardedSpeechMs > 0 || decision.RejectedAsFarField)
                        {
                            if (inUtterance && activeUtteranceId != null)
                            {
                                string cancelledId = activeUtteranceId;
                                inUtterance = false;
                                activeUtteranceId = null;
                                uploadFilled = 0;
                                lock (_stateLock)
                                {
                                    if (_currentAudioUtteranceId == cancelledId)
                                        _currentAudioUtteranceId = null;
                                    _cancelledUtteranceIds.Add(cancelledId);
                                }
                                await outbound.WriteAsync(
                                    new OutboundCommand(OutboundCommandKind.CancelUtterance, cancelledId, null),
                                    ct).ConfigureAwait(false);
                            }
                            if (Volatile.Read(ref _stopped) == 0 && !ct.IsCancellationRequested)
                            {
                                if (decision.RejectedAsFarField && decision.UtteranceMetrics is { } farMetrics)
                                    FarFieldRejected?.Invoke(farMetrics);
                                else if (decision.DiscardedSpeechMs > 0)
                                    ShortBurstDiscarded?.Invoke(decision.DiscardedSpeechMs, decision.MinSpeechThresholdMs);
                            }
                        }
                        break;
                    }

                    case AcousticState.SpeechStarted:
                    {
                        TouchActivity();
                        string utteranceId = $"utt-{Interlocked.Increment(ref _utteranceSeq)}";
                        byte[] preRollPayload;
                        lock (_stateLock)
                        {
                            preRollPayload = DrainPreRollLocked();
                            _currentAudioUtteranceId = utteranceId;
                        }

                        inUtterance = true;
                        activeUtteranceId = utteranceId;
                        uploadFilled = 0;

                        // Fire barge-in / screenshot pre-fetch signal IMMEDIATELY before any network I/O.
                        if (Volatile.Read(ref _stopped) == 0 && !Muted && !ct.IsCancellationRequested)
                        {
                            SpeechStarted?.Invoke(utteranceId);
                            TranscriptReceived?.Invoke(new VoiceTranscriptEvent(
                                utteranceId,
                                string.Empty,
                                IsFinal: false,
                                IsSpeechStart: true,
                                Rms: decision.Rms));
                        }

                        await outbound.WriteAsync(
                            new OutboundCommand(OutboundCommandKind.StartUtterance, utteranceId, preRollPayload),
                            ct).ConfigureAwait(false);
                        break;
                    }

                    case AcousticState.Speaking:
                    {
                        if (!inUtterance || activeUtteranceId == null)
                            break;

                        TouchActivity();
                        Buffer.BlockCopy(frameScratch, 0, uploadBatch, uploadFilled, FrameBytes20ms);
                        uploadFilled += FrameBytes20ms;
                        if (uploadFilled == ChunkBytes40ms)
                        {
                            var chunkCopy = new byte[ChunkBytes40ms];
                            Buffer.BlockCopy(uploadBatch, 0, chunkCopy, 0, ChunkBytes40ms);
                            uploadFilled = 0;
                            await outbound.WriteAsync(
                                new OutboundCommand(OutboundCommandKind.AppendAudio, activeUtteranceId, chunkCopy),
                                ct).ConfigureAwait(false);
                        }
                        break;
                    }

                    case AcousticState.TurnEnded:
                    {
                        if (!inUtterance || activeUtteranceId == null)
                            break;

                        Buffer.BlockCopy(frameScratch, 0, uploadBatch, uploadFilled, FrameBytes20ms);
                        uploadFilled += FrameBytes20ms;
                        if (uploadFilled > 0)
                        {
                            var tail = new byte[uploadFilled];
                            Buffer.BlockCopy(uploadBatch, 0, tail, 0, uploadFilled);
                            uploadFilled = 0;
                            await outbound.WriteAsync(
                                new OutboundCommand(OutboundCommandKind.AppendAudio, activeUtteranceId, tail),
                                ct).ConfigureAwait(false);
                        }

                        string finishedId = activeUtteranceId;
                        inUtterance = false;
                        activeUtteranceId = null;
                        lock (_stateLock)
                        {
                            if (_currentAudioUtteranceId == finishedId)
                                _currentAudioUtteranceId = null;
                        }

                        await outbound.WriteAsync(
                            new OutboundCommand(OutboundCommandKind.CommitUtterance, finishedId, null, decision.UtteranceMetrics),
                            ct).ConfigureAwait(false);
                        TouchActivity();
                        break;
                    }
                }
            }
        }
    }

    private async Task OutboundLoopAsync(ChannelReader<OutboundCommand> reader, CancellationToken ct)
    {
        if (_connectOnStart && !ct.IsCancellationRequested && Volatile.Read(ref _stopped) == 0)
            await EnsureConnectedAsync(ct).ConfigureAwait(false);

        await foreach (OutboundCommand cmd in reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _stopped) != 0)
                return;

            switch (cmd.Kind)
            {
                case OutboundCommandKind.StartUtterance:
                {
                    if (IsUtteranceCancelled(cmd.UtteranceId))
                        continue;

                    await SendPreRollWithReconnectRetryAsync(cmd.UtteranceId, cmd.Payload ?? [], ct).ConfigureAwait(false);
                    break;
                }

                case OutboundCommandKind.AppendAudio:
                {
                    if (IsUtteranceCancelled(cmd.UtteranceId) || cmd.Payload is not { Length: > 0 })
                        continue;

                    IVoiceSocketAdapter? socket = GetOpenSocket();
                    if (socket == null)
                        continue;

                    try
                    {
                        await SendAudioAppendAsync(socket, cmd.Payload, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
                    {
                        if (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
                            return;
                        await HandleSocketClosedAsync(socket, CurrentSocketGeneration(), isError: true).ConfigureAwait(false);
                    }
                    break;
                }

                case OutboundCommandKind.CommitUtterance:
                {
                    if (IsUtteranceCancelled(cmd.UtteranceId))
                        continue;

                    IVoiceSocketAdapter? socket = GetOpenSocket();
                    if (socket == null)
                        continue;

                    UtteranceContext? committing;
                    Guid commitToken = Guid.NewGuid();
                    lock (_stateLock)
                    {
                        committing = _activeStreamingUtterance;
                        if (committing != null && committing.UtteranceId == cmd.UtteranceId && !committing.Cancelled)
                        {
                            committing.Metrics = cmd.Metrics;
                            _activeStreamingUtterance = null;
                            _pendingCommitAck.Enqueue(committing);
                            _pendingCommitMetrics.Enqueue((commitToken, cmd.Metrics));
                            while (_pendingCommitMetrics.Count > 64)
                                _pendingCommitMetrics.Dequeue();
                            if (cmd.Metrics is not null)
                                _lastSpeechStoppedMetrics = cmd.Metrics;
                        }
                        else
                        {
                            committing = null;
                        }
                    }

                    if (committing == null)
                        continue;

                    try
                    {
                        await socket.SendTextAsync("""{"type":"input_audio_buffer.commit"}""", ct).ConfigureAwait(false);
                        if (cmd.Metrics is { } committedMetrics && Volatile.Read(ref _stopped) == 0)
                            UtteranceMetricsCommitted?.Invoke(committedMetrics);
                    }
                    catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
                    {
                        RemovePendingCommitMetricByToken(commitToken);
                        if (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
                            return;
                        await HandleSocketClosedAsync(socket, CurrentSocketGeneration(), isError: true).ConfigureAwait(false);
                    }
                    catch
                    {
                        RemovePendingCommitMetricByToken(commitToken);
                        throw;
                    }
                    break;
                }

                case OutboundCommandKind.CancelUtterance:
                {
                    lock (_stateLock)
                    {
                        _cancelledUtteranceIds.Add(cmd.UtteranceId);
                        if (_activeStreamingUtterance?.UtteranceId == cmd.UtteranceId)
                        {
                            _activeStreamingUtterance.Cancelled = true;
                            _activeStreamingUtterance.Finalized = true;
                            _activeStreamingUtterance.CompletedTcs.TrySetResult();
                            _activeStreamingUtterance = null;
                        }
                    }

                    IVoiceSocketAdapter? socket = GetOpenSocket();
                    if (socket != null)
                    {
                        try
                        {
                            await socket.SendTextAsync("""{"type":"input_audio_buffer.clear"}""", ct).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
                        {
                            if (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
                                return;
                            await HandleSocketClosedAsync(socket, CurrentSocketGeneration(), isError: true).ConfigureAwait(false);
                        }
                    }
                    break;
                }
            }
        }
    }

    private async Task SendPreRollWithReconnectRetryAsync(string utteranceId, byte[] preRoll, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (IsUtteranceCancelled(utteranceId))
                return;

            IVoiceSocketAdapter socket = await EnsureConnectedAsync(ct).ConfigureAwait(false);
            long gen = CurrentSocketGeneration();

            lock (_stateLock)
            {
                if (_cancelledUtteranceIds.Contains(utteranceId))
                    return;
                _activeStreamingUtterance = new UtteranceContext(utteranceId);
            }

            try
            {
                // Flush the 500ms pre-roll in 40ms (1,920-byte) slices to preserve the first syllable.
                for (int offset = 0; offset < preRoll.Length; offset += ChunkBytes40ms)
                {
                    int length = Math.Min(ChunkBytes40ms, preRoll.Length - offset);
                    byte[] slice = offset == 0 && length == preRoll.Length
                        ? preRoll
                        : preRoll.AsSpan(offset, length).ToArray();
                    await SendAudioAppendAsync(socket, slice, ct).ConfigureAwait(false);
                }
                return;
            }
            catch (Exception ex) when (attempt == 0 && ex is WebSocketException or IOException or ObjectDisposedException)
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
                    throw;
                // Transparently recover once if an idle socket went half-open just before speech began.
                await HandleSocketClosedAsync(socket, gen, isError: true).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (!Muted && Volatile.Read(ref _stopped) == 0)
                        _cancelledUtteranceIds.Remove(utteranceId);
                }
            }
        }
    }

    private async Task<IVoiceSocketAdapter> EnsureConnectedAsync(CancellationToken ct)
    {
        IVoiceSocketAdapter? existing = GetOpenSocket();
        if (existing != null && ConnectionState == VoiceConnectionState.Ready)
            return existing;

        await _socketGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            existing = GetOpenSocket();
            if (existing != null && ConnectionState == VoiceConnectionState.Ready)
                return existing;

            if (Volatile.Read(ref _stopped) != 0)
                throw new OperationCanceledException(ct);

            SetConnectionState(VoiceConnectionState.Connecting);

            IVoiceSocketAdapter socket = _socketFactory();
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeCts.CancelAfter(HandshakeTimeout);
            var hToken = handshakeCts.Token;

            try
            {
                IReadOnlyDictionary<string, string>? headers = _headerProvider != null
                    ? await _headerProvider(hToken).ConfigureAwait(false)
                    : null;

                await socket.ConnectAsync(_endpoint, headers, hToken).ConfigureAwait(false);
                Interlocked.Increment(ref _connectCount);

                await PerformHandshakeAsync(socket, hToken).ConfigureAwait(false);
            }
            catch
            {
                try { await socket.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
                if (Volatile.Read(ref _stopped) != 0 || ct.IsCancellationRequested)
                    SetConnectionState(VoiceConnectionState.Disconnected);
                else
                    SetConnectionState(VoiceConnectionState.Hibernating);
                throw;
            }

            // PR #33 Issue #28 race guard: if StopAsync/StopVoiceTranscriptionAsync ran while handshake was in flight,
            // immediately close/dispose the newly opened socket instead of leaking an open WebSocket or emitting .Ready.
            if (Volatile.Read(ref _stopped) != 0 || ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                try { await socket.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
                SetConnectionState(VoiceConnectionState.Disconnected);
                throw new OperationCanceledException(ct);
            }

            var socketCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            long generation;
            lock (_stateLock)
            {
                if (Volatile.Read(ref _stopped) != 0 || Volatile.Read(ref _disposed) != 0)
                {
                    socketCts.Dispose();
                    throw new OperationCanceledException(ct);
                }
                _socket = socket;
                _socketCts = socketCts;
                generation = ++_socketGeneration;
            }

            SetConnectionState(VoiceConnectionState.Ready);
            if (Volatile.Read(ref _stopped) == 0 && !ct.IsCancellationRequested)
                TranscriptionConnected?.Invoke(AzureConnection.SpeechModel, ActiveVadMode);
            TouchActivity();
            _receiveTask = Task.Run(() => ReceiveLoopAsync(socket, generation, socketCts.Token), CancellationToken.None);
            return socket;
        }
        finally
        {
            _socketGate.Release();
        }
    }

    private static async Task PerformHandshakeAsync(IVoiceSocketAdapter socket, CancellationToken ct)
    {
        string? createdText = await socket.ReceiveTextAsync(ct).ConfigureAwait(false)
            ?? throw new AssistantException("语音连接在握手阶段意外关闭。");

        using (var createdDoc = JsonDocument.Parse(createdText))
        {
            if (GetString(createdDoc.RootElement, "type") != "session.created")
                throw new AssistantException("语音服务握手异常，未收到 session.created。");
        }

        string sessionUpdateJson = JsonSerializer.Serialize(new
        {
            type = "session.update",
            session = new
            {
                type = "transcription",
                audio = new
                {
                    input = new
                    {
                        format = new { type = "audio/pcm", rate = SampleRate },
                        transcription = new { model = AzureConnection.SpeechModel },
                        turn_detection = (object?)null
                    }
                }
            }
        });

        await socket.SendTextAsync(sessionUpdateJson, ct).ConfigureAwait(false);

        string? updatedText = await socket.ReceiveTextAsync(ct).ConfigureAwait(false)
            ?? throw new AssistantException("语音连接在等待 session.updated 时关闭。");

        using var updatedDoc = JsonDocument.Parse(updatedText);
        var root = updatedDoc.RootElement;
        string? type = GetString(root, "type");
        if (type is "error" or "session.closed" or "session.cancelled")
            throw new AssistantException("语音服务拒绝了本次转写会话设置。");

        var settings = GetProperty(root, "session");
        var input = GetProperty(GetProperty(settings, "audio"), "input");
        var format = GetProperty(input, "format");
        var rate = GetProperty(format, "rate");

        if (type != "session.updated" ||
            GetString(settings, "type") != "transcription" ||
            GetString(GetProperty(input, "transcription"), "model") != AzureConnection.SpeechModel ||
            GetString(format, "type") != "audio/pcm" ||
            rate.ValueKind != JsonValueKind.Number ||
            !rate.TryGetInt32(out int hz) || hz != SampleRate ||
            GetProperty(input, "turn_detection").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            throw new AssistantException("语音服务未确认本次转写设置，未开启音频上传。");
        }
    }

    private async Task ReceiveLoopAsync(IVoiceSocketAdapter socket, long generation, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && Volatile.Read(ref _stopped) == 0)
            {
                string? raw = await socket.ReceiveTextAsync(ct).ConfigureAwait(false);
                if (raw == null)
                {
                    // Clean server close (e.g., idle timeout) -> hibernate without reconnect spam.
                    await HandleSocketClosedAsync(socket, generation, isError: false).ConfigureAwait(false);
                    return;
                }

                bool sessionClosed = HandleServerMessage(raw);
                if (sessionClosed)
                {
                    await HandleSocketClosedAsync(socket, generation, isError: false).ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
        {
            // Expected on stop/dispose.
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            if (!ct.IsCancellationRequested && Volatile.Read(ref _stopped) == 0)
                await HandleSocketClosedAsync(socket, generation, isError: true).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            if (!ct.IsCancellationRequested && Volatile.Read(ref _stopped) == 0)
            {
                Faulted?.Invoke(ex);
                await HandleSocketClosedAsync(socket, generation, isError: true).ConfigureAwait(false);
            }
        }
    }

    private bool HandleServerMessage(string rawJson)
    {
        if (Volatile.Read(ref _stopped) != 0)
            return false;

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;
        string? type = GetString(root, "type");
        if (string.IsNullOrEmpty(type))
            return false;

        if (type is "session.closed" or "session.cancelled")
            return true;

        if (type == "error")
        {
            var errObj = GetProperty(root, "error");
            string? errCode = GetString(errObj, "code");
            string? errMsg = GetString(errObj, "message");
            if (IsCommitError(errCode, errMsg))
            {
                lock (_stateLock)
                {
                    if (_pendingCommitMetrics.Count > 0)
                        _pendingCommitMetrics.Dequeue();
                    if (_pendingCommitAck.TryDequeue(out var failedCommit))
                    {
                        failedCommit.Finalized = true;
                        failedCommit.CompletedTcs.TrySetResult();
                    }
                    _lastSpeechStoppedMetrics = null;
                }
                return false;
            }
            return true;
        }

        if (type == "input_audio_buffer.committed")
        {
            string? itemId = GetString(root, "item_id");
            if (string.IsNullOrWhiteSpace(itemId))
                return false;

            lock (_stateLock)
            {
                SpeechUtteranceMetrics? boundMetrics = _pendingCommitMetrics.Count > 0
                    ? _pendingCommitMetrics.Dequeue().Metrics
                    : null;
                _committedItemMetrics[itemId] = boundMetrics;

                if (_pendingCommitAck.TryDequeue(out var ctx))
                {
                    if (!string.IsNullOrWhiteSpace(ctx.ItemId) && ctx.ItemId != itemId)
                        _byItemId.Remove(ctx.ItemId);
                    ctx.ItemId = itemId;
                    ctx.ServerCommitted = true;
                    ctx.Metrics ??= boundMetrics;
                    if (!ctx.Cancelled && !ctx.Finalized)
                        _byItemId[itemId] = ctx;
                    else
                        _completedItemIds.Add(itemId);
                }
                else if (_byItemId.TryGetValue(itemId, out var existing))
                {
                    existing.ServerCommitted = true;
                    existing.Metrics ??= boundMetrics;
                }
                else
                {
                    _completedItemIds.Add(itemId);
                }
            }
            return false;
        }

        if (!type.StartsWith(TranscriptPrefix, StringComparison.Ordinal))
            return false;

        string? eventItemId = GetString(root, "item_id");
        bool hasError = GetProperty(root, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

        VoiceTranscriptEvent? toEmit = null;
        int? emptyCompletedRawLength = null;
        TaskCompletionSource? completedToSignal = null;
        lock (_stateLock)
        {
            if (Volatile.Read(ref _stopped) != 0)
                return false;

            TouchActivity();
            switch (type)
            {
                case TranscriptPrefix + "delta":
                {
                    if (hasError) break;
                    string? delta = GetString(root, "delta");
                    if (string.IsNullOrEmpty(delta)) break;

                    UtteranceContext? ctx = ResolveUtteranceLocked(eventItemId, bindIfActive: true);
                    if (ctx == null || ctx.Cancelled || ctx.Finalized) break;

                    if (ctx.ConfirmedDelta.Length + delta.Length > MaxTranscriptChars)
                        break;

                    ctx.ConfirmedDelta.Append(delta);
                    toEmit = new VoiceTranscriptEvent(ctx.UtteranceId, ctx.ConfirmedDelta.ToString(), IsFinal: false);
                    break;
                }

                case TranscriptPrefix + "intermediate":
                {
                    if (hasError) break;
                    string? intermediate = GetString(root, "intermediate");
                    if (intermediate == null) break;

                    UtteranceContext? ctx = ResolveUtteranceLocked(eventItemId, bindIfActive: true);
                    if (ctx == null || ctx.Cancelled || ctx.Finalized) break;

                    string provisional = ctx.ConfirmedDelta.ToString() + intermediate;
                    if (provisional.Length > MaxTranscriptChars)
                        break;

                    toEmit = new VoiceTranscriptEvent(ctx.UtteranceId, provisional, IsFinal: false);
                    break;
                }

                case TranscriptPrefix + "completed":
                {
                    if (string.IsNullOrWhiteSpace(eventItemId))
                        break;

                    if (_completedItemIds.Contains(eventItemId))
                        break;

                    if (!_byItemId.TryGetValue(eventItemId, out var ctx))
                        break;

                    _completedItemIds.Add(eventItemId);
                    _byItemId.Remove(eventItemId);

                    if (ctx.Finalized)
                        break;

                    ctx.Finalized = true;
                    completedToSignal = ctx.CompletedTcs;

                    if (ctx.Cancelled || !ctx.ServerCommitted || hasError)
                        break;

                    var statusElem = GetProperty(root, "status");
                    if (statusElem.ValueKind != JsonValueKind.Undefined && GetString(root, "status") != "completed")
                        break;

                    string? transcript = GetString(root, "transcript");
                    if (string.IsNullOrWhiteSpace(transcript))
                    {
                        emptyCompletedRawLength = transcript?.Length ?? 0;
                        break;
                    }

                    string trimmed = transcript.Trim();
                    if (trimmed.Length == 0 || trimmed.Length > MaxTranscriptChars)
                        break;

                    SpeechUtteranceMetrics? resolvedMetrics = null;
                    if (_committedItemMetrics.Remove(eventItemId, out var itemMetrics))
                        resolvedMetrics = itemMetrics;
                    resolvedMetrics ??= ctx.Metrics;
                    if (resolvedMetrics is null && _lastSpeechStoppedMetrics is not null)
                    {
                        resolvedMetrics = _lastSpeechStoppedMetrics;
                        _lastSpeechStoppedMetrics = null;
                    }

                    toEmit = new VoiceTranscriptEvent(ctx.UtteranceId, trimmed, IsFinal: true, UtteranceMetrics: resolvedMetrics);
                    break;
                }

                case TranscriptPrefix + "failed":
                case TranscriptPrefix + "cancelled":
                {
                    if (!string.IsNullOrWhiteSpace(eventItemId))
                    {
                        _completedItemIds.Add(eventItemId);
                        _committedItemMetrics.Remove(eventItemId);
                        if (_byItemId.Remove(eventItemId, out var ctx))
                        {
                            ctx.Finalized = true;
                            completedToSignal = ctx.CompletedTcs;
                        }
                    }
                    break;
                }
            }
        }

        if (toEmit != null && Volatile.Read(ref _stopped) == 0)
            TranscriptReceived?.Invoke(toEmit);
        else if (emptyCompletedRawLength is { } rawLen && Volatile.Read(ref _stopped) == 0)
            EmptyTranscriptCompleted?.Invoke(rawLen);

        // Signal completion AFTER TranscriptReceived has been delivered so finite-stream drain never races.
        completedToSignal?.TrySetResult();

        return false;
    }

    private UtteranceContext? ResolveUtteranceLocked(string? itemId, bool bindIfActive)
    {
        if (!string.IsNullOrWhiteSpace(itemId))
        {
            if (_completedItemIds.Contains(itemId))
                return null;

            if (_byItemId.TryGetValue(itemId, out var existing))
                return existing;

            if (bindIfActive && _activeStreamingUtterance is { Cancelled: false, Finalized: false } active
                && (active.ItemId is null || active.ItemId == itemId))
            {
                active.ItemId = itemId;
                _byItemId[itemId] = active;
                return active;
            }

            if (bindIfActive)
            {
                foreach (var pending in _pendingCommitAck)
                {
                    if (!pending.Cancelled && !pending.Finalized && (pending.ItemId is null || pending.ItemId == itemId))
                    {
                        pending.ItemId = itemId;
                        _byItemId[itemId] = pending;
                        return pending;
                    }
                }
            }

            return null;
        }

        if (_activeStreamingUtterance is { Cancelled: false, Finalized: false } current)
            return current;

        foreach (var pending in _pendingCommitAck)
        {
            if (!pending.Cancelled && !pending.Finalized)
                return pending;
        }

        return null;
    }

    private async Task HandleSocketClosedAsync(IVoiceSocketAdapter deadSocket, long generation, bool isError)
    {
        CancellationTokenSource? oldCts = null;
        bool shouldDispose = false;

        lock (_stateLock)
        {
            if (_socketGeneration == generation && ReferenceEquals(_socket, deadSocket))
            {
                _socket = null;
                oldCts = _socketCts;
                _socketCts = null;
                _socketGeneration++;
                shouldDispose = true;

                // Fail/settle any utterances that were in-flight on this closed socket so nothing hangs.
                FailInFlightUtterancesLocked();
            }
        }

        if (oldCts != null)
        {
            try { oldCts.Cancel(); oldCts.Dispose(); } catch { /* ignore */ }
        }

        if (shouldDispose)
        {
            try { await deadSocket.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }

            if (Volatile.Read(ref _stopped) != 0 || Volatile.Read(ref _running) == 0)
            {
                SetConnectionState(VoiceConnectionState.Disconnected);
            }
            else
            {
                // Cleanly enter Hibernating on idle disconnect (zero reconnect attempts until speech!).
                SetConnectionState(VoiceConnectionState.Hibernating);
            }
        }

        _ = isError;
    }

    private async Task CloseAndDisposeActiveSocketAsync(VoiceConnectionState finalState)
    {
        IVoiceSocketAdapter? socketToClose;
        CancellationTokenSource? socketCts;
        Task? receiveTask;

        lock (_stateLock)
        {
            socketToClose = _socket;
            socketCts = _socketCts;
            receiveTask = _receiveTask;
            _socket = null;
            _socketCts = null;
            _receiveTask = null;
            _socketGeneration++;
            _committedItemMetrics.Clear();
            _pendingCommitMetrics.Clear();
            _lastSpeechStoppedMetrics = null;
        }

        if (socketCts != null)
        {
            try { socketCts.Cancel(); } catch { /* ignore */ }
        }

        if (socketToClose != null)
        {
            using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await socketToClose.CloseAsync(
                    WebSocketCloseStatus.NormalClosure,
                    "Stopped",
                    closeTimeout.Token).ConfigureAwait(false);
            }
            catch { /* ignore close errors during shutdown */ }

            try { await socketToClose.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
        }

        if (receiveTask != null)
        {
            try { await receiveTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch { /* expected on shutdown */ }
        }

        if (socketCts != null)
        {
            try { socketCts.Dispose(); } catch { /* ignore */ }
        }

        SetConnectionState(finalState);
    }

    private async Task DrainPendingUtterancesAsync(CancellationToken ct)
    {
        List<Task> pendingTasks;
        lock (_stateLock)
        {
            pendingTasks = [];
            foreach (var ctx in _pendingCommitAck)
            {
                if (!ctx.Finalized && !ctx.Cancelled)
                    pendingTasks.Add(ctx.CompletedTcs.Task);
            }
            foreach (var ctx in _byItemId.Values)
            {
                if (!ctx.Finalized && !ctx.Cancelled)
                    pendingTasks.Add(ctx.CompletedTcs.Task);
            }
        }

        if (pendingTasks.Count == 0)
            return;

        try
        {
            await Task.WhenAll(pendingTasks).WaitAsync(DrainTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Timed out waiting for late final; proceed to clean close.
        }
    }

    private void HandleMuteActivated()
    {
        Interlocked.Increment(ref _muteEpoch);
        Channel<OutboundCommand>? outbound;
        string? toCancel = null;

        lock (_stateLock)
        {
            ClearPreRollLocked();
            outbound = _activeOutboundChannel;

            if (_currentAudioUtteranceId != null)
            {
                toCancel = _currentAudioUtteranceId;
                _cancelledUtteranceIds.Add(toCancel);
                _currentAudioUtteranceId = null;
            }

            if (_activeStreamingUtterance is { } active)
            {
                toCancel ??= active.UtteranceId;
                _cancelledUtteranceIds.Add(active.UtteranceId);
                active.Cancelled = true;
                active.Finalized = true;
                active.CompletedTcs.TrySetResult();
                _activeStreamingUtterance = null;
            }
        }

        if (toCancel != null && outbound != null)
            outbound.Writer.TryWrite(new OutboundCommand(OutboundCommandKind.CancelUtterance, toCancel, null));
    }

    private void CancelAllUtterancesAndClearPreRoll()
    {
        lock (_stateLock)
        {
            ClearPreRollLocked();
            _currentAudioUtteranceId = null;
            FailInFlightUtterancesLocked();
        }
    }

    private void FailInFlightUtterancesLocked()
    {
        if (_activeStreamingUtterance != null)
        {
            _activeStreamingUtterance.Cancelled = true;
            _activeStreamingUtterance.Finalized = true;
            _activeStreamingUtterance.CompletedTcs.TrySetResult();
            _cancelledUtteranceIds.Add(_activeStreamingUtterance.UtteranceId);
            _activeStreamingUtterance = null;
        }

        while (_pendingCommitAck.TryDequeue(out var pending))
        {
            pending.Cancelled = true;
            pending.Finalized = true;
            pending.CompletedTcs.TrySetResult();
            _cancelledUtteranceIds.Add(pending.UtteranceId);
        }

        foreach (var (itemId, ctx) in _byItemId)
        {
            _completedItemIds.Add(itemId);
            ctx.Cancelled = true;
            ctx.Finalized = true;
            ctx.CompletedTcs.TrySetResult();
        }
        _byItemId.Clear();
        _committedItemMetrics.Clear();
        _pendingCommitMetrics.Clear();
        _lastSpeechStoppedMetrics = null;
    }

    private void RemovePendingCommitMetricByToken(Guid token)
    {
        lock (_stateLock)
        {
            if (_pendingCommitMetrics.Count == 0)
                return;
            int count = _pendingCommitMetrics.Count;
            for (int i = 0; i < count; i++)
            {
                var item = _pendingCommitMetrics.Dequeue();
                if (item.Token != token)
                    _pendingCommitMetrics.Enqueue(item);
            }
        }
    }

    private bool IsUtteranceCancelled(string utteranceId)
    {
        lock (_stateLock)
            return _cancelledUtteranceIds.Contains(utteranceId);
    }

    private IVoiceSocketAdapter? GetOpenSocket()
    {
        lock (_stateLock)
            return _socket is { State: WebSocketState.Open } s ? s : null;
    }

    private long CurrentSocketGeneration()
    {
        lock (_stateLock)
            return _socketGeneration;
    }

    private void ClearPreRollLocked() => _preRoll.Clear();

    private byte[] DrainPreRollLocked()
    {
        if (_preRoll.Count == 0)
            return [];

        int total = 0;
        foreach (byte[] frame in _preRoll)
            total += frame.Length;

        var result = new byte[total];
        int offset = 0;
        while (_preRoll.TryDequeue(out var frame))
        {
            Buffer.BlockCopy(frame, 0, result, offset, frame.Length);
            offset += frame.Length;
        }
        return result;
    }

    private void TouchActivity() =>
        Volatile.Write(ref _lastActivityUtcTicks, DateTimeOffset.UtcNow.Ticks);

    private async Task IdleDormancyMonitorAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && Volatile.Read(ref _stopped) == 0)
            {
                TimeSpan timeout = IdleDormancyTimeout;
                if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    continue;
                }

                int pollMs = (int)Math.Clamp(timeout.TotalMilliseconds / 4.0, 20.0, 1000.0);
                await Task.Delay(pollMs, ct).ConfigureAwait(false);

                if (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
                    return;

                if (ConnectionState != VoiceConnectionState.Ready)
                    continue;

                long elapsedTicks = DateTimeOffset.UtcNow.Ticks - Volatile.Read(ref _lastActivityUtcTicks);
                if (elapsedTicks < timeout.Ticks)
                    continue;

                bool isIdle;
                lock (_stateLock)
                {
                    isIdle = _socket != null &&
                             _activeStreamingUtterance == null &&
                             _currentAudioUtteranceId == null &&
                             _pendingCommitAck.Count == 0 &&
                             _byItemId.Count == 0;
                }

                if (isIdle)
                    await CloseAndDisposeActiveSocketAsync(VoiceConnectionState.Hibernating).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private void SetConnectionState(VoiceConnectionState state)
    {
        int prev = Interlocked.Exchange(ref _connectionState, (int)state);
        if (prev != (int)state)
        {
            ConnectionStateChanged?.Invoke(state);
            bool wasDormant = prev == (int)VoiceConnectionState.Hibernating;
            bool isDormant = state == VoiceConnectionState.Hibernating;
            if (wasDormant != isDormant)
                DormancyChanged?.Invoke(isDormant);
        }
    }

    private static Task SendAudioAppendAsync(IVoiceSocketAdapter socket, byte[] pcmBytes, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(new
        {
            type = "input_audio_buffer.append",
            audio = Convert.ToBase64String(pcmBytes)
        });
        return socket.SendTextAsync(json, ct);
    }

    private static JsonElement GetProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var prop) ? prop : default;

    private static string? GetString(JsonElement element, string name) =>
        GetProperty(element, name) is { ValueKind: JsonValueKind.String } prop ? prop.GetString() : null;

    private enum OutboundCommandKind
    {
        StartUtterance,
        AppendAudio,
        CommitUtterance,
        CancelUtterance
    }

    private readonly record struct OutboundCommand(
        OutboundCommandKind Kind,
        string UtteranceId,
        byte[]? Payload,
        SpeechUtteranceMetrics? Metrics = null);

    private sealed class UtteranceContext(string utteranceId)
    {
        public string UtteranceId { get; } = utteranceId;
        public string? ItemId { get; set; }
        public SpeechUtteranceMetrics? Metrics { get; set; }
        public StringBuilder ConfirmedDelta { get; } = new();
        public bool ServerCommitted { get; set; }
        public bool Finalized { get; set; }
        public bool Cancelled { get; set; }
        public TaskCompletionSource CompletedTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
