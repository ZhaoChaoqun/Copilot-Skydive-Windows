using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Skydive.Core;

public enum VoiceConnectionState
{
    Disconnected,
    Connecting,
    Ready,
    Hibernating
}

public enum VoiceTranscriptEventKind
{
    SpeechStarted,
    IntermediateHypothesis,
    Delta,
    StablePartial,
    Completed,
    SpeechStopped,
    Error
}

public sealed record VoiceHandshakeTelemetry(
    string Model,
    string Vad,
    string ConnectTrigger,
    double AuthMs,
    double WsOpenMs,
    double SessionUpdatedMs,
    double BufferedPcmMs,
    double OldestPcmAgeMs,
    ulong ConnectionGeneration);

/// <summary>
/// Immutable per-utterance ledger record tracking one committed ASR utterance awaiting its completed Final (PR #114 / Issue #106).
/// </summary>
public sealed record PendingAsrCommit(
    string UtteranceId,
    string? TelemetryUtteranceId,
    string? ItemId,
    double CommitMonotonicTime,
    ulong ConnectionGeneration,
    double DeadlineSeconds,
    string? CommitReason = null);

public sealed record VoiceTranscriptEvent(
    string UtteranceId,
    string Text,
    bool IsFinal,
    bool IsSpeechStart = false,
    double Rms = 0,
    SpeechUtteranceMetrics? UtteranceMetrics = null,
    string? ItemId = null,
    VoiceTranscriptEventKind? Kind = null,
    string? ErrorCode = null,
    string? RawFragment = null,
    SmartTurnProbeResult? SmartTurnProbe = null,
    double? EndpointLatencyMs = null);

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
    private readonly Action<string>? _onAuthRejected;
    private TimeSpan? _keepAliveInterval;
    private TimeSpan? _keepAliveTimeout;
    private int _disposed;

    public ClientWebSocketAdapter(Action<string>? onAuthRejected = null)
        : this(new HttpMessageInvoker(AzureConnection.CreateHandler()), ownsTransport: true, onAuthRejected) { }

    internal ClientWebSocketAdapter(HttpMessageHandler handler, Action<string>? onAuthRejected = null)
        : this(new HttpMessageInvoker(handler), ownsTransport: true, onAuthRejected) { }

    private ClientWebSocketAdapter(HttpMessageInvoker transport, bool ownsTransport, Action<string>? onAuthRejected)
    {
        _transport = transport;
        _ownsTransport = ownsTransport;
        _onAuthRejected = onAuthRejected;
    }

    public WebSocketState State => _socket.State;

    /// <summary>
    /// Configures native .NET 10 RFC 6455 Ping/Pong keepalive on this socket instance prior to
    /// <see cref="ConnectAsync"/> (without affecting other callers like DualRailDiarizationClient).
    /// Non-positive interval disables keepalive.
    /// </summary>
    public void ConfigureKeepAlive(TimeSpan interval, TimeSpan timeout)
    {
        _keepAliveInterval = interval;
        _keepAliveTimeout = timeout;
    }

    public async Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        _socket.Options.CollectHttpResponseDetails = true;
        if (_keepAliveInterval is { } kaInterval)
        {
            if (kaInterval > TimeSpan.Zero && kaInterval != Timeout.InfiniteTimeSpan)
            {
                _socket.Options.KeepAliveInterval = kaInterval;
                _socket.Options.KeepAliveTimeout = _keepAliveTimeout is { } kt && kt > TimeSpan.Zero && kt != Timeout.InfiniteTimeSpan
                    ? kt
                    : TimeSpan.FromSeconds(10);
            }
            else
            {
                _socket.Options.KeepAliveInterval = Timeout.InfiniteTimeSpan;
            }
        }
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
            if (_socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden &&
                AzureConnection.TryExtractBearerToken(headers) is { } rejectedBearer)
            {
                _onAuthRejected?.Invoke(rejectedBearer);
            }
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

public sealed partial class PersistentVoiceClient : IDisposable
{
    public const int SampleRate = VoiceLive.SampleRate;
    public const int FrameBytes20ms = SampleRate * 2 / 50; // 960 bytes
    public const int ChunkBytes40ms = FrameBytes20ms * 2;  // 1,920 bytes
    public const int PreRollFrameCount = 25;               // 500 ms
    public const int MaxTranscriptChars = 4_000;

    private const string TranscriptPrefix = "conversation.item.input_audio_transcription.";
    private const int MaxTrackedCommittedItemIds = 64;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<IVoiceSocketAdapter> _socketFactory;
    private readonly Func<CancellationToken, ValueTask<IReadOnlyDictionary<string, string>?>>? _headerProvider;
    private readonly Uri _endpoint;
    private readonly string _speechModel;
    private readonly IAcousticTurnDetector _turnDetector;
    private readonly AcousticTurnOptions _turnOptions;
    private readonly HybridVoiceActivityDetector? _hybridVad;
    private readonly AzureTurnDetectionMode _turnDetectionMode;
    private readonly ITelemetrySink _telemetry;
    private readonly Func<double> _nowProvider;
    private readonly Action<string>? _outboundSenderOverride;
    private readonly bool _connectOnStart;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _socketGate = new(1, 1);

    private readonly Queue<byte[]> _preRoll = new(PreRollFrameCount);
    private readonly Dictionary<string, UtteranceContext> _byItemId = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _inFlightFinalDeliveries = [];
    private readonly List<string> _committedItemIds = [];
    private readonly List<string> _recentlyFinishedItemIds = [];
    private readonly List<PendingCommitSlot> _pendingCommitSlots = [];
    private readonly List<TimedOutCommitRecord> _timedOutCommitRecords = [];
    private readonly HashSet<string> _timedOutItemIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _timedOutItemIdOrder = new();
    private readonly HashSet<string> _completedItemIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cancelledUtteranceIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _settledDiscardUtteranceIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _settledDiscardUtteranceOrder = new();
    private readonly double _commitFinalTimeoutSeconds;
    private readonly int _stallRecoveryTimeoutThreshold;
    private readonly double _stallRecoveryCooldownSeconds;
    private ulong _connectionGeneration;
    private ulong? _activeConnectionGeneration;
    private int _reconnectCount;
    private int _consecutiveCommitTimeouts;
    private double? _lastStallRecoveryAt;
    private CancellationTokenSource? _stallReconnectCts;
    private ActiveUtteranceShadowState _activeShadow;
    private SpeechUtteranceMetrics? _lastSpeechStoppedMetrics;
    private string? _lastSpeechStoppedItemId;
    private Task _directSendTail = Task.CompletedTask;
    private readonly Dictionary<string, string> _lastSpeechStoppedPartials = new(StringComparer.Ordinal);
    private readonly Queue<string> _lastSpeechStoppedPartialOrder = new();
    private readonly Dictionary<string, string> _utteranceAliasMap = new(StringComparer.Ordinal);
    private readonly Queue<string> _utteranceAliasOrder = new();
    // Several frames can have their VAD decision queued behind the same cold handshake.
    // They keep this owner even if the detector has already ended the phrase or started another.
    private sealed class DirectCapture(string uid, DirectCapture? clippedPrefix = null)
    {
        public string Uid { get; } = uid;
        public DirectCapture Phrase => clippedPrefix ?? this;
        public bool WakeFailed { get; set; }
        public bool PrefixAborted { get; set; }
    }
    private DirectCapture? _activeDirectCapture;
    private DirectCapture? _clippedPrefix;
    private int _directOutboundAudioBytes;
    private ulong _directBufferResetEpoch;
    private ulong? _directDirtyBufferGeneration;
    private int _serverVadConsumedBySpeechStoppedCount;
    private string? _lastCommittedItemId;
    private bool _serverVadSpeechActive;
    private bool _localAudioLoopSpeaking;
    private double _localAudioLoopTrailingSilenceMs;
    private SpeechUtteranceMetrics? _localAudioLoopUtteranceMetrics;
    private CancellationTokenSource? _directDormancyCts;
    private CancellationTokenSource? _socketDormancyCts;
    private CancellationTokenSource? _keepalivePingCts;
    private (Guid Id, Task<bool> Task)? _proactiveWake;
    private long _lastActivityMonoTimestamp;

    private UtteranceContext? _activeStreamingUtterance;
    private string? _currentAudioUtteranceId;
    private string? _retryingPreRollUid;
    private long _retryingPreRollSocketGen = -1;

    private IVoiceSocketAdapter? _socket;
    private CancellationTokenSource? _socketCts;
    private Task? _receiveTask;
    private long _socketGeneration;

    private CancellationTokenSource? _activeRunCts;
    private Task? _backgroundRunTask;
    private VoiceOutbox? _activeOutbox;
    private readonly List<(Guid Token, int Bytes, double EnqueuedAt, ulong ClearEpoch, int MuteEpoch)> _pendingDirectHandshakeAudio = [];
    private VoiceHandshakeTelemetry? _lastHandshakeTelemetry;

    public bool EmitsConnectedTelemetry => true;
    public VoiceHandshakeTelemetry? LastHandshakeTelemetry
    {
        get { lock (_stateLock) return _lastHandshakeTelemetry; }
    }

    private int _connectionState = (int)VoiceConnectionState.Disconnected;
    private int _muted;
    private int _muteEpoch;
    private int _running;
    private int _stopped;
    private int _disposed;
    private int _connectCount;
    private long _lastActivityUtcTicks;

    public PersistentVoiceClient(
        AzureConnection connection,
        IAcousticTurnDetector? turnDetector = null,
        AcousticTurnOptions? turnOptions = null,
        bool connectOnStart = false,
        ITelemetrySink? telemetry = null,
        Func<double>? nowProvider = null)
        : this(
            connection ?? throw new ArgumentNullException(nameof(connection)),
            connection.VoiceLiveUri,
            turnDetector,
            turnOptions,
            connectOnStart,
            telemetry,
            nowProvider)
    {
    }

    private PersistentVoiceClient(
        AzureConnection connection,
        Uri frozenEndpoint,
        IAcousticTurnDetector? turnDetector,
        AcousticTurnOptions? turnOptions,
        bool connectOnStart,
        ITelemetrySink? telemetry,
        Func<double>? nowProvider)
        : this(
            () => new ClientWebSocketAdapter(connection.NotifyAuthRejected),
            async ct => await connection.GetWebSocketAuthHeadersForTargetAsync(frozenEndpoint, ct, forTranscription: true).ConfigureAwait(false),
            frozenEndpoint,
            turnDetector,
            turnOptions,
            connectOnStart,
            telemetry,
            nowProvider)
    {
        _speechModel = connection.EffectiveSpeechModel;
    }

    public PersistentVoiceClient(
        Func<IVoiceSocketAdapter> socketFactory,
        Func<CancellationToken, ValueTask<IReadOnlyDictionary<string, string>?>>? headerProvider = null,
        Uri? endpoint = null,
        IAcousticTurnDetector? turnDetector = null,
        AcousticTurnOptions? turnOptions = null,
        bool connectOnStart = false,
        ITelemetrySink? telemetry = null,
        Func<double>? nowProvider = null)
    {
        _socketFactory = socketFactory ?? throw new ArgumentNullException(nameof(socketFactory));
        _headerProvider = headerProvider;
        _endpoint = endpoint ?? AzureConnection.VoiceLive;
        _speechModel = AzureConnection.SpeechModel;
        _turnOptions = turnOptions ?? new AcousticTurnOptions();
        _turnDetector = turnDetector ?? new AcousticTurnDetector(_turnOptions);
        _turnDetectionMode = AzureTurnDetectionMode.ClientEnergyVad;
        _telemetry = telemetry ?? NullTelemetrySink.Instance;
        _nowProvider = nowProvider ?? DefaultMonotonicSeconds;
        _connectOnStart = connectOnStart;
        _commitFinalTimeoutSeconds = SkydiveEnvConfig.ResolveAsrFinalTimeoutSeconds();
        _stallRecoveryTimeoutThreshold = SkydiveEnvConfig.DefaultAsrStallRecoveryTimeoutThreshold;
        _stallRecoveryCooldownSeconds = SkydiveEnvConfig.DefaultAsrStallRecoveryCooldownSeconds;
    }

    /// <summary>
    /// Full macOS-parity transcription client constructor supporting <see cref="HybridVoiceActivityDetector"/>,
    /// stepped Smart-Turn probing (PR #48 + PR #113), Server VAD / Manual Commit modes, Voice Live v1 <c>intermediate</c>
    /// two-buffer parsing (PR #51), per-utterance 3s ASR commit deadlines &amp; generation isolation (PR #114),
    /// monotonic shadow telemetry, and zero-network deterministic <paramref name="outboundSenderOverride"/>.
    /// </summary>
    public PersistentVoiceClient(
        HybridVadConfiguration? vadConfiguration,
        AzureTurnDetectionMode turnDetectionMode = AzureTurnDetectionMode.ClientEnergyVad,
        IAcousticTurnPredictor? turnPredictor = null,
        ISpeechActivityDetector? speechDetector = null,
        ITelemetrySink? telemetry = null,
        Func<double>? nowProvider = null,
        Func<string, string?>? envReader = null,
        Action<string>? outboundSenderOverride = null,
        Func<IVoiceSocketAdapter>? socketFactory = null,
        Func<CancellationToken, ValueTask<IReadOnlyDictionary<string, string>?>>? headerProvider = null,
        Uri? endpoint = null,
        bool connectOnStart = false,
        double? commitFinalTimeoutSeconds = null,
        int stallRecoveryTimeoutThreshold = SkydiveEnvConfig.DefaultAsrStallRecoveryTimeoutThreshold,
        double stallRecoveryCooldownSeconds = SkydiveEnvConfig.DefaultAsrStallRecoveryCooldownSeconds)
    {
        _socketFactory = socketFactory ?? (() => new ClientWebSocketAdapter());
        _headerProvider = headerProvider;
        _endpoint = endpoint ?? AzureConnection.ResolveVoiceLiveUri(envReader);
        _speechModel = SkydiveEnvConfig.ResolveTranscriptionModel(envReader);
        _turnDetectionMode = turnDetectionMode;
        _telemetry = telemetry ?? NullTelemetrySink.Instance;
        _nowProvider = nowProvider ?? DefaultMonotonicSeconds;
        _outboundSenderOverride = outboundSenderOverride;
        _connectOnStart = connectOnStart;
        _commitFinalTimeoutSeconds = commitFinalTimeoutSeconds is { } explicitDeadline
            ? (double.IsFinite(explicitDeadline) && explicitDeadline > 0.0 ? explicitDeadline : 0.0)
            : SkydiveEnvConfig.ResolveAsrFinalTimeoutSeconds(envReader);
        _stallRecoveryTimeoutThreshold = Math.Max(0, stallRecoveryTimeoutThreshold);
        _stallRecoveryCooldownSeconds = double.IsFinite(stallRecoveryCooldownSeconds) && stallRecoveryCooldownSeconds >= 0.0
            ? stallRecoveryCooldownSeconds
            : 0.0;

        HybridVadConfiguration resolvedVad = HybridVadConfiguration.ResolveWithEnvironment(
            vadConfiguration ?? HybridVadConfiguration.Default,
            envReader);
        _hybridVad = new HybridVoiceActivityDetector(
            resolvedVad,
            predictor: turnDetectionMode == AzureTurnDetectionMode.ClientEnergyVad ? turnPredictor : null,
            speechDetector: speechDetector);
        _turnOptions = new AcousticTurnOptions
        {
            MinSpeechMs = resolvedVad.MinSpeechMs,
            MinUtterancePeakRms = resolvedVad.MinUtterancePeakRms
        };
        _turnDetector = new AcousticTurnDetector(_turnOptions);
    }

    private static double DefaultMonotonicSeconds() =>
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    public VoiceConnectionState ConnectionState => (VoiceConnectionState)Volatile.Read(ref _connectionState);
    public bool IsRunning => Volatile.Read(ref _running) != 0;
    public int ConnectCount => Volatile.Read(ref _connectCount);
    public int ReconnectCount => Volatile.Read(ref _reconnectCount);
    public ulong CurrentConnectionGeneration { get { lock (_stateLock) return _connectionGeneration; } }
    internal int DirectOutboundAudioBytesForTesting { get { lock (_stateLock) return _directOutboundAudioBytes; } }
    internal bool IsDirectBufferDirtyForTesting { get { lock (_stateLock) return IsDirectBufferDirtyLocked(_connectionGeneration); } }

    private bool IsDirectBufferDirtyLocked(ulong generation) =>
        _directDirtyBufferGeneration is { } dirtyGen && dirtyGen == generation;
    public ulong? ActiveConnectionGeneration { get { lock (_stateLock) return _activeConnectionGeneration; } }
    public IReadOnlyList<PendingAsrCommit> PendingAsrCommits { get { lock (_stateLock) return _pendingCommitSlots.Select(static s => s.Commit).ToArray(); } }
    public int TimedOutAsrCommitCount { get { lock (_stateLock) return _timedOutCommitRecords.Count; } }
    public int ConsecutiveAsrCommitTimeouts { get { lock (_stateLock) return _consecutiveCommitTimeouts; } }
    public double EffectiveCommitFinalTimeoutSeconds => _commitFinalTimeoutSeconds;
    public AzureTurnDetectionMode TurnDetectionMode => _turnDetectionMode;
    public HybridVadConfiguration? CurrentVadConfiguration => _hybridVad?.Configuration;
    public bool ServerVadSpeechActive { get { lock (_stateLock) return _serverVadSpeechActive; } }
    public string ActiveVadMode => _hybridVad is not null
        ? ResolveVadModeTag(
            _turnDetectionMode switch
            {
                AzureTurnDetectionMode.ServerVad => "server_vad",
                AzureTurnDetectionMode.ManualCommit => "manual",
                _ => "client_energy"
            },
            _hybridVad.SpeechDetector is not null,
            _hybridVad.Predictor is not null)
        : _turnDetector.VadModeTag;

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

    public const double DefaultIdleDormancySeconds = SkydiveEnvConfig.DefaultTranscriptionIdleDormancySeconds;
    public const double DefaultKeepalivePingIntervalSeconds = 25.0;
    public const double DefaultKeepalivePingTimeoutSeconds = 10.0;

    private TimeSpan _idleDormancyTimeout = TimeSpan.FromSeconds(DefaultIdleDormancySeconds);

    /// <summary>
    /// Proactive local idle auto-dormancy timeout (default 300s = 5 min, aligned with macOS PR #188).
    /// When connected with no active utterance, uncommitted manual audio, or pending commits for this duration,
    /// closes the STT WebSocket cleanly into <see cref="VoiceConnectionState.Hibernating"/> while keeping local
    /// VAD + 500ms pre-roll alive. Event-driven one-shot timer (zero polling while dormant/disconnected/disabled).
    /// Set to <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/> to disable.
    /// </summary>
    public TimeSpan IdleDormancyTimeout
    {
        get { lock (_stateLock) return _idleDormancyTimeout; }
        set
        {
            lock (_stateLock)
            {
                _idleDormancyTimeout = value;
                if (ConnectionState == VoiceConnectionState.Ready && _socket is not null)
                    ScheduleSocketDormancyTimerLocked();
                else if (value <= TimeSpan.Zero || value == Timeout.InfiniteTimeSpan)
                    CancelSocketDormancyTimerLocked();
            }
        }
    }

    /// <summary>
    /// Native .NET 10 WebSocket RFC 6455 Ping interval while Ready (default 25s, macOS PR #188).
    /// Set to <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/> to disable.
    /// </summary>
    public TimeSpan KeepalivePingInterval { get; set; } = TimeSpan.FromSeconds(DefaultKeepalivePingIntervalSeconds);

    /// <summary>Native .NET 10 WebSocket Pong timeout before aborting a dead idle socket (default 10s).</summary>
    public TimeSpan KeepalivePingTimeout { get; set; } = TimeSpan.FromSeconds(DefaultKeepalivePingTimeoutSeconds);

    /// <summary>
    /// Internal test-only keepalive override (mutually exclusive with native socket timers; zero overhead in production).
    /// </summary>
    internal Func<CancellationToken, Task>? KeepalivePingOverrideForTesting { get; set; }

    internal bool HasActiveSocketDormancyTimerForTesting { get { lock (_stateLock) return _socketDormancyCts is not null; } }
    internal bool HasActiveKeepalivePingLoopForTesting { get { lock (_stateLock) return _keepalivePingCts is not null; } }

    /// <summary>
    /// True whenever a transcription connection or handshake is active or pending (including a running
    /// <see cref="VoiceConnectionState.Hibernating"/> session or in-flight proactive wake, macOS PR #188).
    /// </summary>
    public bool HasActiveOrPendingConnection
    {
        get
        {
            lock (_stateLock)
            {
                VoiceConnectionState state = ConnectionState;
                if (state is VoiceConnectionState.Ready or VoiceConnectionState.Connecting)
                    return true;
                if (state == VoiceConnectionState.Hibernating &&
                    Volatile.Read(ref _running) != 0 &&
                    Volatile.Read(ref _stopped) == 0 &&
                    Volatile.Read(ref _disposed) == 0)
                {
                    return true;
                }
                return _proactiveWake is { Task.IsCompleted: false };
            }
        }
    }

    /// <summary>
    /// Proactively reconnects a running <see cref="VoiceConnectionState.Hibernating"/> transcription client
    /// back toward <see cref="VoiceConnectionState.Ready"/> without waiting for incoming speech frames
    /// (e.g. on Windows <c>PowerModes.Resume</c>, macOS PR #188). Deduplicates concurrent callers into one
    /// single-flight handshake bound to the run CTS, preserves pre-roll, and degrades silently to
    /// <see cref="VoiceConnectionState.Hibernating"/> on transient failure without emitting fatal <see cref="Faulted"/>.
    /// </summary>
    public Task<bool> WakeIfDormantAsync(CancellationToken ct = default) =>
        WakeIfDormantAsync("proactive_wake", ct);

    public async Task<bool> WakeIfDormantAsync(string trigger, CancellationToken ct = default)
    {
        string normalizedTrigger = string.IsNullOrWhiteSpace(trigger) ? "proactive_wake" : trigger.Trim();
        Task<bool> wakeTask;
        lock (_stateLock)
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                Volatile.Read(ref _stopped) != 0 ||
                Volatile.Read(ref _running) == 0 ||
                _activeRunCts is not { IsCancellationRequested: false } runCts)
            {
                return false;
            }

            if (_proactiveWake is { Task.IsCompleted: false } existing)
            {
                wakeTask = existing.Task;
            }
            else if (ConnectionState != VoiceConnectionState.Hibernating)
            {
                return false;
            }
            else
            {
                Guid wakeId = Guid.NewGuid();
                // Codex R2 P1#1: Capture runCts.Token synchronously under _stateLock BEFORE Task.Run
                // so a concurrent RunAsync/Dispose disposing runCts can never throw ObjectDisposedException!
                CancellationToken runToken = runCts.Token;
                Task<bool> created = Task.Run(() => RunProactiveWakeAsync(wakeId, normalizedTrigger, runToken), CancellationToken.None);
                _proactiveWake = (wakeId, created);
                wakeTask = created;
            }
        }

        try
        {
            return await wakeTask.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Caller cancelled only its own wait; shared wake stays governed by run CTS.
            return false;
        }
    }

    private async Task<bool> RunProactiveWakeAsync(Guid wakeId, string trigger, CancellationToken runToken)
    {
        try
        {
            if (runToken.IsCancellationRequested ||
                Volatile.Read(ref _stopped) != 0 ||
                Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }
            if (ConnectionState != VoiceConnectionState.Hibernating)
                return ConnectionState == VoiceConnectionState.Ready;

            _ = await EnsureConnectedAsync(runToken, trigger).ConfigureAwait(false);
            return ConnectionState == VoiceConnectionState.Ready &&
                   Volatile.Read(ref _stopped) == 0 &&
                   Volatile.Read(ref _disposed) == 0;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (Exception ex)
        {
            // EnsureConnectedAsync already transitioned state cleanly inside _socketGate; never write
            // Hibernating unguarded outside _socketGate where a concurrent speech onset may already be Connecting/Ready!
            _telemetry.RecordEvent("voice.proactive_wake_deferred", 0, new Dictionary<string, object?>
            {
                ["error"] = ex.GetType().Name
            });
            return false;
        }
        finally
        {
            lock (_stateLock)
            {
                if (_proactiveWake is { } current && current.Id == wakeId)
                    _proactiveWake = null;
            }
        }
    }

    /// <summary>
    /// Disconnects ONLY when <see cref="ActiveConnectionGeneration"/> (or <see cref="CurrentConnectionGeneration"/>)
    /// still matches <paramref name="expectedGeneration"/>, preventing stale prewarm/wake callers from
    /// tearing down a newer voice session (macOS PR #188).
    /// </summary>
    public async Task DisconnectIfGenerationAsync(ulong expectedGeneration)
    {
        if (expectedGeneration == 0)
            return;
        await CloseAndDisposeActiveSocketAsync(
            VoiceConnectionState.Disconnected,
            explicitDiscardReason: SpeechDiscardReason.Cleared,
            expectedConnectionGeneration: expectedGeneration).ConfigureAwait(false);
    }

    public bool Muted
    {
        get => Volatile.Read(ref _muted) != 0;
        set
        {
            if (value)
                HandleMuteActivated();
            else
                lock (_stateLock) Volatile.Write(ref _muted, 0);
        }
    }

    public event Action<VoiceConnectionState>? ConnectionStateChanged;
    /// <summary>Fired when transcription session completes handshake: (model, runtimeActiveVadMode) (PR #24).</summary>
    public event Action<string, string>? TranscriptionConnected;
    /// <summary>Lightweight callback fired on silent dormancy enter/wake transitions without noisy protocol events (PR #26).</summary>
    public event Action<bool>? DormancyChanged;
    public event Action<VoiceTranscriptEvent>? TranscriptReceived;
    public event Action<string>? SpeechStarted;
    /// <summary>
    /// Fires synchronously on the local VAD worker the instant local speech closes (before WebSocket commit lag),
    /// allowing <see cref="VoiceSpeakerAudioTap"/> to freeze utterance PCM cleanly without cross-utterance bleed.
    /// </summary>
    public event Action<string, int?>? LocalSpeechEnded;
    public event Action<double?, SpeechUtteranceMetrics?, SmartTurnProbeResult?>? SpeechStopped;
    /// <summary>
    /// Atomic context-carrying variant of <see cref="SpeechStopped"/> delivering frozen
    /// <c>(utteranceId, stoppedPartial, endpointLatencyMs, utteranceMetrics, smartTurnProbe)</c> directly so
    /// concurrent next-utterance commits can NEVER overwrite shared <see cref="LastSpeechStoppedItemId"/> (PR #113 P1).
    /// </summary>
    public event Action<string?, string?, double?, SpeechUtteranceMetrics?, SmartTurnProbeResult?>? SpeechStoppedWithContext;
    /// <summary>
    /// Fired when a started voice utterance terminates without producing a Final transcript (PR #120):
    /// <c>(utteranceId, reason)</c>. Benign local discards (<c>ShortBurst</c>/<c>FarField</c>/<c>Cleared</c>)
    /// allow commit barrier release; failure reasons (<c>CommitFailed</c>/<c>ServerError</c>/<c>Disconnected</c>) fail closed.
    /// </summary>
    public event Action<string?, SpeechDiscardReason>? SpeechDiscarded;
    /// <summary>Fired on Voice Live v1 <c>intermediate</c> hypothesis: <c>(intermediateText, itemId)</c> (PR #51).</summary>
    public event Action<string, string?>? IntermediateHypothesisReceived;
    /// <summary>Metric-carrying variant of <see cref="IntermediateHypothesisReceived"/> delivering live utterance RMS metrics (PR #120).</summary>
    public event Action<string, string?, SpeechUtteranceMetrics?>? IntermediateHypothesisWithMetricsReceived;
    /// <summary>Fired on Voice Live v1 <c>delta</c>: <c>(deltaText, itemId)</c> (PR #51).</summary>
    public event Action<string, string?>? DeltaReceived;
    /// <summary>Metric-carrying variant of <see cref="DeltaReceived"/> delivering live utterance RMS metrics (PR #120).</summary>
    public event Action<string, string?, SpeechUtteranceMetrics?>? DeltaWithMetricsReceived;
    /// <summary>
    /// Fired once per utterance when partial hypotheses stabilize for &gt;= 160ms of trailing silence above the
    /// local VAD floor: <c>(stableText, itemId, metrics)</c> (PR #53 TTFT-4).
    /// </summary>
    public event Action<string, string?, SpeechUtteranceMetrics?>? StablePartialReceived;
    /// <summary>Fired on Voice Live v1 <c>completed</c> (including explicit empty <c>""</c> completions): <c>(itemId, transcript, metrics)</c> (PR #53).</summary>
    public event Action<string, string, SpeechUtteranceMetrics?>? CompletedTranscriptReceived;
    /// <summary>
    /// Fired when an utterance's independent per-commit ASR Final deadline expires (PR #114 / Issue #106):
    /// <c>(utteranceId, itemId, connectionGeneration, elapsedMs)</c>.
    /// </summary>
    public event Action<string, string?, ulong, double>? AsrCommitTimedOut;

    /// <summary>Peeks the utterance/item identifier associated with the most recent speech stop/commit (PR #53).</summary>
    public string? LastSpeechStoppedItemId { get { lock (_stateLock) return _lastSpeechStoppedItemId; } }

    /// <summary>
    /// Peeks the exact commit-time partial snapshot captured at <see cref="SpeechStopped"/> for
    /// <paramref name="utteranceId"/> (<c>""</c> when empty, <c>null</c> when unavailable or mismatched, macOS PR #111).
    /// </summary>
    public string? GetLastSpeechStoppedPartialTranscript(string? utteranceId)
    {
        if (string.IsNullOrWhiteSpace(utteranceId))
            return null;
        string key = utteranceId.Trim();
        lock (_stateLock)
        {
            if (_lastSpeechStoppedPartials.TryGetValue(key, out string? partial))
                return partial;
            if (_utteranceAliasMap.TryGetValue(key, out string? mapped) &&
                _lastSpeechStoppedPartials.TryGetValue(mapped, out string? aliasedPartial))
                return aliasedPartial;
            return null;
        }
    }

    /// <summary>
    /// Atomically reads both the canonical utterance ID and commit-time partial snapshot of the most recent
    /// <see cref="SpeechStopped"/> under a single lock so rapid back-to-back commits cannot tear (PR #111 P2).
    /// </summary>
    public (string? UtteranceId, string? StoppedPartial) GetLastSpeechStoppedContext()
    {
        lock (_stateLock)
        {
            string? id = _lastSpeechStoppedItemId;
            if (string.IsNullOrWhiteSpace(id))
                return (null, null);
            return _lastSpeechStoppedPartials.TryGetValue(id, out string? partial)
                ? (id, partial)
                : (id, null);
        }
    }

    /// <summary>
    /// Strictly read-only resolution of a server <paramref name="serverItemId"/> to its canonical <c>uNNN</c>
    /// utterance ID (NEVER mutates alias maps and NEVER attributes <c>null</c> or stale/completed IDs to a newer
    /// speaking utterance, PR #111 Round-1 P1).
    /// </summary>
    public string? PeekUtteranceIdForItem(string? serverItemId, bool allowFallbackToActive = false)
    {
        string? trimmed = string.IsNullOrWhiteSpace(serverItemId) ? null : serverItemId.Trim();
        lock (_stateLock)
        {
            if (trimmed is not null)
            {
                if (_utteranceAliasMap.TryGetValue(trimmed, out string? mapped))
                    return mapped;
                if (_byItemId.TryGetValue(trimmed, out var ctx) && !string.IsNullOrWhiteSpace(ctx.UtteranceId))
                    return ctx.UtteranceId;
                if (_completedItemIds.Contains(trimmed) ||
                    _recentlyFinishedItemIds.Contains(trimmed) ||
                    _timedOutItemIds.Contains(trimmed) ||
                    _pendingCommitSlots.Any(s => string.Equals(s.BoundItemId, trimmed, StringComparison.Ordinal)) ||
                    _committedItemIds.Contains(trimmed))
                {
                    return trimmed;
                }
            }
            if (!allowFallbackToActive)
                return trimmed;
            if (_pendingCommitSlots.Count > 0)
                return trimmed;
            string? activeCanonical = _activeDirectCapture?.Uid ?? _currentAudioUtteranceId;
            return !string.IsNullOrWhiteSpace(activeCanonical) ? activeCanonical : trimmed;
        }
    }

    // HUD attribution can fall back to an active UID. A remote observation cannot. In direct
    // and hybrid VAD the streaming UtteranceContext may not exist until after speech stops.
    public bool TryResolveBoundUtteranceId(string? serverItemId, out string? uid)
    {
        uid = null;
        string? item = NormalizeItemId(serverItemId);
        if (item is null) return false;
        lock (_stateLock)
        {
            string? current = _activeDirectCapture?.Uid ?? _currentAudioUtteranceId;
            if (current is null || HasAmbiguousDecisionCommitLocked() ||
                _activeShadow.BoundUid != current || _activeShadow.LatestItemId != item ||
                _activeShadow.AmbiguousIdentity || IsStaleCommittedItemIdLocked(item) ||
                (!IsLocalVadSpeakingLocked() && !_serverVadSpeechActive))
                return false;
            uid = current;
            return true;
        }
    }

    // A distinct, acknowledged older item can coexist with an explicitly tracked live WebSocket
    // utterance. Without that live context (direct mode), wait for all previous commits to finish.
    private bool HasAmbiguousDecisionCommitLocked() =>
        _pendingCommitSlots.Count != 0 && (_activeDirectCapture is not null ||
            _pendingCommitSlots.Any(static slot => slot.BoundItemId is null));

    private void BindLivePartialLocked(string? item)
    {
        string? uid = _activeDirectCapture?.Uid ?? _currentAudioUtteranceId;
        if (item is null || uid is null ||
            (_activeShadow.LatestItemId is { } previous && previous != item) ||
            (_activeShadow.BoundUid is { } bound && bound != uid) ||
            (_activeShadow.OnsetItemId is { } onset && onset != item) ||
            (_utteranceAliasMap.TryGetValue(item, out var alias) && alias != uid) ||
            HasAmbiguousDecisionCommitLocked() ||
            (_activeDirectCapture is null && (_activeStreamingUtterance is not { Cancelled: false, Finalized: false } live ||
                live.UtteranceId != uid || (live.ItemId is not null && live.ItemId != item))))
        {
            _activeShadow.AmbiguousIdentity = true;
            _activeShadow.FirstActionableClauseAt = null;
            _activeShadow.ClausePrefixCandidate = null;
            return;
        }
        _activeShadow.BoundUid = uid;
    }

    private void StoreStoppedPartialLocked(string? utteranceId, string? partialText)
    {
        if (string.IsNullOrWhiteSpace(utteranceId))
            return;
        string key = utteranceId.Trim();
        if (!_lastSpeechStoppedPartials.ContainsKey(key))
        {
            _lastSpeechStoppedPartialOrder.Enqueue(key);
            while (_lastSpeechStoppedPartialOrder.Count > 8)
                _lastSpeechStoppedPartials.Remove(_lastSpeechStoppedPartialOrder.Dequeue());
        }
        _lastSpeechStoppedPartials[key] = (partialText ?? string.Empty).Trim();
    }

    /// <summary>Peeks the acoustic utterance metrics associated with the most recent speech stop/commit (PR #53).</summary>
    public SpeechUtteranceMetrics? LastSpeechStoppedUtteranceMetrics { get { lock (_stateLock) return _lastSpeechStoppedMetrics; } }

    /// <summary>
    /// Resolves a completed server <paramref name="serverItemId"/> back to the utterance identifier exposed at
    /// <see cref="SpeechStopped"/>. Admission requires a real mapping; other callers may use the server ID for display.
    /// </summary>
    public string? ResolveUtteranceIdForCompletedItem(string? serverItemId, bool requireBound = false)
    {
        if (string.IsNullOrWhiteSpace(serverItemId))
            return null;
        string trimmed = serverItemId.Trim();
        lock (_stateLock)
        {
            if (_utteranceAliasMap.Remove(trimmed, out string? mapped))
                return mapped;
        }
        return requireBound ? null : trimmed;
    }
    /// <summary>Fired on Voice Live v1 <c>failed</c> or <c>error</c>: <c>(code, message, itemId)</c> (PR #51).</summary>
    public event Action<string?, string, string?>? TranscriptionErrorReceived;
    /// <summary>Fired whenever a Smart-Turn probe executes (PR #48).</summary>
    public event Action<SmartTurnProbeResult>? SmartTurnProbed;
    /// <summary>Fired whenever <c>voice.partial_shadow_eval</c> is evaluated on a completed final transcript (PR #48).</summary>
    public event Action<PartialASRShadowEvaluation>? PartialShadowEvaluated;
    public event Action<PartialClauseTimelineEvaluation>? PartialClauseTimelineEvaluated;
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

    /// <summary>
    /// Parses Azure Voice Live v1 <c>conversation.item.input_audio_transcription.intermediate</c> text (PR #51):
    /// checks <c>json["intermediate"]</c> FIRST, preserving non-empty text verbatim (including leading spaces such as
    /// <c>" safari"</c>) and normalizing explicit <c>""</c> / whitespace-only to <c>""</c> so it clears only
    /// <see cref="StreamingPartialTranscriptBuffer.ProvisionalSuffix"/>. Falls back to legacy keys
    /// (<c>transcript</c>, <c>delta</c>, <c>text</c>) ONLY when <c>"intermediate"</c> is absent.
    /// </summary>
    public static bool TryParseIntermediateText(JsonElement root, out string intermediateText) =>
        TryParseIntermediateText(root, out intermediateText, out _);

    private static bool TryParseIntermediateText(JsonElement root, out string intermediateText, out int removed)
    {
        if (GetProperty(root, "intermediate") is { ValueKind: JsonValueKind.String } explicitProp)
        {
            string text = CleanTranscript(explicitProp.GetString(), out removed);
            intermediateText = string.IsNullOrWhiteSpace(text) ? string.Empty : text;
            return true;
        }

        string? fallback = GetString(root, "transcript")
            ?? GetString(root, "delta")
            ?? GetString(root, "text");
        if (!string.IsNullOrWhiteSpace(fallback))
        {
            intermediateText = CleanTranscript(fallback, out removed).Trim();
            return true;
        }

        removed = 0;
        intermediateText = string.Empty;
        return false;
    }

    internal static string CleanTranscript(string? text, out int removed)
    {
        removed = 0;
        if (text is null) return string.Empty;
        int first = text.IndexOf('\uFFFD');
        if (first < 0) return text;

        var clean = new StringBuilder(text.Length).Append(text, 0, first);
        bool atGap = false;
        foreach (char c in text.AsSpan(first))
        {
            if (c == '\uFFFD')
            {
                removed++;
                atGap = true;
                continue;
            }
            // Collapse only a horizontal seam created by the repair, not ordinary ASR spacing.
            if (atGap && c is ' ' or '\t' && clean.Length > 0 && clean[^1] is ' ' or '\t')
                continue;
            clean.Append(c);
            atGap = false;
        }
        return clean.ToString();
    }

    /// <summary>
    /// Connects in direct/override mode (aligned with macOS <c>AzureTranscriptionClient.connect()</c>):
    /// sends <c>session.update</c> via <c>outboundSenderOverride</c> and awaits <c>session.created</c> + <c>session.updated</c>
    /// delivered through <see cref="HandleServerEventJson"/>.
    /// </summary>
    public Task ConnectDirectAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();
        bool manual = _turnDetectionMode == AzureTurnDetectionMode.ManualCommit;
        if (manual && (_outboundSenderOverride is null || IsRunning))
            throw new InvalidOperationException("Manual direct input requires a dedicated, caller-supplied transcription sender.");
        Interlocked.Exchange(ref _stopped, 0);

        ulong generation;
        List<CancellationTokenSource>? toCancel = null;
        List<(string Uid, SpeechDiscardReason Reason)>? connectDiscards = null;
        lock (_stateLock)
        {
            ClearCommitTrackingStateLocked(ref toCancel, ref connectDiscards, SpeechDiscardReason.Disconnected);
            CancelStallReconnectLocked(ref toCancel);
            generation = AllocateConnectionGenerationLocked();
            _serverVadSpeechActive = false;
            _turnDetector.Reset();
            if (manual)
                CancelDirectDormancyTimerLocked();
        }
        if (manual)
            SetConnectionState(VoiceConnectionState.Connecting, expectedConnection: generation);
        CancelAllCts(toCancel);
        EmitDiscards(connectDiscards);

        if (!manual)
            SetConnectionState(VoiceConnectionState.Connecting);
        Interlocked.Increment(ref _connectCount);
        if (manual)
            return SendManualSessionUpdateAsync(generation, recovery: false, ct);
        string sessionUpdateJson = BuildSessionUpdateJson();
        _outboundSenderOverride?.Invoke(sessionUpdateJson);
        TouchActivity();
        return Task.CompletedTask;
    }

    private (Task Previous, TaskCompletionSource Gate) ReserveDirectSendSlotLocked()
    {
        Task previous = _directSendTail;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _directSendTail = gate.Task;
        return (previous, gate);
    }

    private void FailUnsentCaptureLocked(DirectCapture capture, ref List<(string Uid, SpeechDiscardReason Reason)>? lost)
    {
        // The cold handshake never published a socket, so these segment tokens were only preallocated.
        _continuationChains.RemoveAll(c => c.TelemetryUtteranceId == capture.Uid);
        QueueDiscardLocked(ref lost, capture.Uid, SpeechDiscardReason.Disconnected);
    }

    /// <summary>
    /// Feeds a 24 kHz mono PCM16 audio chunk directly through the configured VAD + Partial ASR Shadow pipeline
    /// (aligned 1:1 with macOS <c>AzureTranscriptionClient.appendAudioPCM16</c>).
    /// </summary>
    public async Task AppendAudioPcm16Async(byte[] pcmData, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(pcmData);
        if (pcmData.Length == 0 || Muted || Volatile.Read(ref _stopped) != 0)
            return;

        double now = _nowProvider();
        switch (_turnDetectionMode)
        {
            case AzureTurnDetectionMode.ClientEnergyVad:
            {
                var vad = _hybridVad ?? throw new InvalidOperationException("HybridVoiceActivityDetector is required for direct ClientEnergyVad processing.");
                HybridVadDecision decision;
                PartialASRShadowSnapshot? preCommitSnapshot = null;
                string? shadowItemId = null;
                string? startedUtteranceId = null;
                DirectCapture? capture;
                string? currentTelemetryUid = null;
                (string Text, string? ItemId, SpeechUtteranceMetrics? Metrics)? stableToEmit = null;
                (Task Previous, TaskCompletionSource Gate)? sendSlot = null;
                Guid? directPendingAudioToken = null;
                Dictionary<string, object?>? tentativeCommitTelemetry = null;
                Dictionary<string, object?>? tentativeContinuedTelemetry = null;
                (Guid ChainId, Guid Token, string UtteranceId)? preallocatedTentative = null;
                (Guid ChainId, Guid Token, string UtteranceId)? preallocatedFinalSeg = null;
                Guid? noiseClearChainId = null;
                Guid? pendingPromotionChainId = null;
                bool orphanedPromotionDropped = false;
                bool neededWakeConnect = false;
                ulong startClearEpoch;
                ulong startConnectionGen;

                // PR #113 + PR #125: Serialize vad.Process + UID freeze/release + tentative/continuation chain
                // transition + wire-order slot reservation atomically under _stateLock!
                lock (_stateLock)
                {
                    if (Muted || Volatile.Read(ref _stopped) != 0)
                        return;
                    startClearEpoch = _audioBufferClearEpoch;
                    startConnectionGen = _connectionGeneration;
                    if (IsDirectBufferDirtyLocked(startConnectionGen))
                        return;
                    neededWakeConnect = _outboundSenderOverride is null && GetOpenSocketLocked() is null;
                    if (!vad.HasUnfinishedSpeech)
                        _clippedPrefix = null;
                    decision = vad.Process(pcmData);
                    if (decision.DidStartSpeech)
                    {
                        startedUtteranceId = _telemetry.AllocateUtteranceId();
                        CancelDirectDormancyTimerLocked();
                        _activeDirectCapture = new(startedUtteranceId, _clippedPrefix);
                        _clippedPrefix = null;
                    }
                    capture = _activeDirectCapture;
                    currentTelemetryUid = capture?.Uid;
                    string? newlyStable = UpdateShadowStateForClientVadDecisionLocked(decision, now);
                    if (newlyStable is not null && vad.IsSpeaking &&
                        !decision.ShouldTentativeCommit && !decision.ShouldCommit && !decision.ShouldClearBuffer)
                    {
                        stableToEmit = TryBuildStablePartialEmissionLocked(newlyStable, _activeShadow.LatestItemId);
                    }

                    if (decision.DidContinueAfterTentativeCommit)
                        tentativeContinuedTelemetry = MarkActiveChainContinuedLocked(decision.TentativeResumePauseMs);

                    if (decision.ShouldTentativeCommit)
                    {
                        shadowItemId = _activeShadow.LatestItemId;
                        preCommitSnapshot = _activeShadow.MakePreCommitSnapshotAndReset();
                        Guid segToken = Guid.NewGuid();
                        string segUid = AllocateShadowUtteranceIdLocked(shadowItemId);
                        var (chainId, tFields) = RecordTentativeSegmentInActiveChainLocked(
                            segToken,
                            segUid,
                            currentTelemetryUid,
                            decision.UtteranceMetrics,
                            preCommitSnapshot,
                            committedAt: now,
                            decision);
                        preallocatedTentative = (chainId, segToken, segUid);
                        tentativeCommitTelemetry = tFields;
                    }
                    else if (decision.ShouldCommit)
                    {
                        int activeIdx = FindActiveContinuationChainIndexLocked();
                        if (decision.DidPromoteTentativeCommit)
                        {
                            _activeShadow.Reset();
                            if (activeIdx >= 0)
                            {
                                var chain = _continuationChains[activeIdx];
                                chain.Phase = ContinuationChainPhase.Finalized;
                                pendingPromotionChainId = chain.Id;
                            }
                            else
                            {
                                // PR #125 R1 P1 #7: Never fall back to an empty commit if the owning chain was already cleared/disconnected!
                                orphanedPromotionDropped = true;
                            }
                        }
                        else
                        {
                            shadowItemId = _activeShadow.LatestItemId;
                            preCommitSnapshot = _activeShadow.MakePreCommitSnapshotAndReset();
                            if (activeIdx >= 0)
                            {
                                // PR #125 R1 P1 #6: Immediately exit IsActiveCapture and preallocate final segment token
                                // inside _stateLock so a concurrent newer utterance B can NEVER attach to A's chain!
                                var chain = _continuationChains[activeIdx];
                                Guid finalToken = Guid.NewGuid();
                                string finalUid = AllocateShadowUtteranceIdLocked(shadowItemId);
                                chain.Phase = ContinuationChainPhase.Finalized;
                                chain.Segments.Add(ContinuationSegment.Pending(finalToken, finalUid, decision.UtteranceMetrics));
                                chain.StoppedUtteranceId = finalUid;
                                preallocatedFinalSeg = (chain.Id, finalToken, finalUid);
                            }
                        }
                    }
                    else if (decision.ShouldClearBuffer)
                    {
                        _activeShadow.Reset();
                        int activeIdx = FindActiveContinuationChainIndexLocked();
                        if (activeIdx >= 0)
                        {
                            // PR #125 P1 #1: Atomically transition active chain to PromotingAfterNoiseClear
                            // BEFORE awaiting input_audio_buffer.clear so mid-clear segment-1 Finals stay bound!
                            var noiseChain = _continuationChains[activeIdx];
                            noiseChain.Phase = ContinuationChainPhase.PromotingAfterNoiseClear;
                            noiseClearChainId = noiseChain.Id;
                        }
                    }

                    if (decision.ShouldCommit || decision.ShouldClearBuffer || decision.DidEndSpeech)
                    {
                        // Duration cuts get distinct UIDs but share the same loss boundary until silence.
                        _clippedPrefix = vad.HasUnfinishedSpeech ? capture?.Phrase : null;
                        _activeDirectCapture = null;
                    }

                    if (!orphanedPromotionDropped &&
                        (decision.ChunksToSend.Count > 0 ||
                         decision.ShouldTentativeCommit ||
                         decision.ShouldCommit ||
                         decision.ShouldClearBuffer))
                    {
                        sendSlot = ReserveDirectSendSlotLocked();
                        if (_outboundSenderOverride is null && decision.ChunksToSend.Count > 0)
                        {
                            int pendingBytes = 0;
                            for (int c = 0; c < decision.ChunksToSend.Count; c++)
                                pendingBytes += decision.ChunksToSend[c].Length;
                            if (pendingBytes > 0)
                            {
                                Guid tok = Guid.NewGuid();
                                directPendingAudioToken = tok;
                                _pendingDirectHandshakeAudio.Add((tok, pendingBytes, now, startClearEpoch, Volatile.Read(ref _muteEpoch)));
                            }
                        }
                    }
                }

                bool handedPreallocatedTentativeToCommit = false;
                bool handedPreallocatedFinalToCommit = false;
                try
                {
                    if (stableToEmit is { } st && Volatile.Read(ref _stopped) == 0)
                        StablePartialReceived?.Invoke(st.Text, st.ItemId, st.Metrics);

                    if (decision.SmartTurnProbe is { } probe)
                    {
                        LogSmartTurnProbe(probe, currentTelemetryUid ?? shadowItemId);
                        SmartTurnProbed?.Invoke(probe);
                    }

                    if (decision.SmartTurnShadowTelemetry is { } shadowTelemetry)
                    {
                        string shadowOutcome = shadowTelemetry.DidResumeAfterShadow
                            ? "resumed"
                            : (decision.SmartTurnProbe?.Decision ?? (decision.ShouldCommit ? "commit" : "ended"));
                        LogSmartTurnShadowTelemetry(shadowTelemetry, shadowOutcome, currentTelemetryUid);
                    }

                    if (tentativeContinuedTelemetry is not null)
                        _telemetry.RecordEvent("smart_turn.tentative_continued", 0, tentativeContinuedTelemetry);

                    if (tentativeCommitTelemetry is not null)
                        _telemetry.RecordEvent("smart_turn.tentative_commit", 0, tentativeCommitTelemetry);

                    if (decision.DidStartSpeech && startedUtteranceId is not null)
                    {
                        TouchActivity();
                        SpeechStarted?.Invoke(startedUtteranceId);
                        TranscriptReceived?.Invoke(new VoiceTranscriptEvent(
                            startedUtteranceId,
                            string.Empty,
                            IsFinal: false,
                            IsSpeechStart: true,
                            Rms: decision.Rms,
                            Kind: VoiceTranscriptEventKind.SpeechStarted));
                    }

                    if (orphanedPromotionDropped)
                        return;

                    if (sendSlot is { } slot)
                        await slot.Previous.ConfigureAwait(false);
                    if (capture is { Phrase.WakeFailed: true })
                    {
                        if (decision.DidStartSpeech)
                        {
                            List<(string Uid, SpeechDiscardReason Reason)>? lost = null;
                            lock (_stateLock)
                                FailUnsentCaptureLocked(capture, ref lost);
                            EmitDiscards(lost);
                        }
                        return;
                    }
                    if (capture is { Phrase.PrefixAborted: true })
                        return;

                    // PR #125 R1 P1 #3 + R2 P1 #5/#6: On live cold-start or hibernation wake, legitimately adopt the newly opened
                    // connectionGeneration ONLY after re-verifying clearEpoch (skipped for already-frozen Finalized continuation tails!)
                    bool OwnsCaptureLocked() => preallocatedFinalSeg is { } frozen
                        ? FindChainIndexBySlotTokenLocked(frozen.Token) >= 0
                        : _audioBufferClearEpoch == startClearEpoch;
                    if (_outboundSenderOverride is null &&
                        (decision.ChunksToSend.Count > 0 || decision.ShouldTentativeCommit ||
                         (decision.ShouldCommit && pendingPromotionChainId is null)))
                    {
                        bool socketMissingNow;
                        lock (_stateLock)
                        {
                            if (!OwnsCaptureLocked())
                                return;
                            socketMissingNow = GetOpenSocketLocked() is null;
                        }
                        if (neededWakeConnect || socketMissingNow)
                        {
                            string directTrigger = ConnectionState == VoiceConnectionState.Hibernating ||
                                                   Volatile.Read(ref _connectCount) > 0
                                ? "dormant_wake"
                                : "first_audio";
                            try
                            {
                                _ = await EnsureConnectedAsync(ct, directTrigger).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (IsDirectTransportFailure(ex) && !ct.IsCancellationRequested)
                            {
                                // No socket has been published. Abort this capture's unsent frames and
                                // preallocated segments, without resetting a newer, independent phrase.
                                List<(string Uid, SpeechDiscardReason Reason)>? lost = null;
                                lock (_stateLock)
                                {
                                    if (capture is not null && _socket is null && _connectionGeneration == startConnectionGen &&
                                        _audioBufferClearEpoch == startClearEpoch)
                                    {
                                        capture.Phrase.WakeFailed = true;
                                        FailUnsentCaptureLocked(capture, ref lost);
                                        if ((_activeDirectCapture?.Phrase ?? _clippedPrefix) == capture.Phrase)
                                        {
                                            vad.ResetAfterTransportLoss();
                                            _activeShadow.Reset();
                                            _activeDirectCapture = null;
                                            _clippedPrefix = null;
                                        }
                                    }
                                }
                                EmitDiscards(lost);
                                throw;
                            }
                            lock (_stateLock)
                            {
                                if (!OwnsCaptureLocked() || GetOpenSocketLocked() is null)
                                    return;
                                startConnectionGen = _connectionGeneration;
                                if (preallocatedTentative is { } pt &&
                                    FindChainIndexBySlotTokenLocked(pt.Token) is >= 0 and var ptIdx)
                                {
                                    _continuationChains[ptIdx].ConnectionGeneration = startConnectionGen;
                                }
                                if (preallocatedFinalSeg is { } pf &&
                                    FindChainIndexBySlotTokenLocked(pf.Token) is >= 0 and var pfIdx)
                                {
                                    _continuationChains[pfIdx].ConnectionGeneration = startConnectionGen;
                                }
                            }
                        }
                    }

                    bool abortedByClearOrGen = false;
                    try
                    {
                        foreach (byte[] chunk in decision.ChunksToSend)
                        {
                            lock (_stateLock)
                            {
                                if (!OwnsCaptureLocked() ||
                                    _connectionGeneration != startConnectionGen ||
                                    IsDirectBufferDirtyLocked(startConnectionGen) ||
                                    capture is { Phrase.PrefixAborted: true })
                                {
                                    abortedByClearOrGen = true;
                                    break;
                                }
                            }
                            await SendAudioAppendDirectAsync(chunk, ct, startConnectionGen).ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                        if (decision.ShouldCommit && preallocatedFinalSeg is null && !string.IsNullOrEmpty(currentTelemetryUid))
                        {
                            List<(string Uid, SpeechDiscardReason Reason)>? appendErrDiscards = null;
                            lock (_stateLock)
                                QueueDiscardLocked(ref appendErrDiscards, currentTelemetryUid, SpeechDiscardReason.CommitFailed);
                            EmitDiscards(appendErrDiscards);
                        }
                        throw;
                    }

                    if (directPendingAudioToken is { } sentTok)
                    {
                        directPendingAudioToken = null;
                        lock (_stateLock)
                            _pendingDirectHandshakeAudio.RemoveAll(e => e.Token == sentTok);
                    }

                    if (abortedByClearOrGen)
                        return;

                    if (preallocatedTentative is { } tentative)
                    {
                        bool stillOwned;
                        lock (_stateLock)
                        {
                            stillOwned =
                                _audioBufferClearEpoch == startClearEpoch &&
                                _connectionGeneration == startConnectionGen &&
                                FindChainIndexByIdLocked(tentative.ChainId, startConnectionGen) >= 0 &&
                                FindChainIndexBySlotTokenLocked(tentative.Token, startConnectionGen) >= 0;
                        }
                        if (!stillOwned)
                            return;

                        handedPreallocatedTentativeToCommit = true;
                        await SendTentativeCommitDirectAsync(
                            tentative.ChainId,
                            tentative.Token,
                            tentative.UtteranceId,
                            startConnectionGen,
                            currentTelemetryUid,
                            decision.UtteranceMetrics,
                            preCommitSnapshot,
                            shadowItemId,
                            commitReason: $"tentative_{vad.Configuration.ClampedSmartTurnTentativeCommitMs}ms",
                            ct).ConfigureAwait(false);
                    }
                    else if (pendingPromotionChainId is { } promoChainId)
                    {
                        PromoteFinalizedChainIfAlive(
                            promoChainId,
                            startConnectionGen,
                            decision.EndpointLatencyMs,
                            decision.UtteranceMetrics,
                            decision.SmartTurnProbe,
                            ResolvePromotionReason(decision),
                            now);

                        lock (_stateLock)
                        {
                            if (ConnectionState == VoiceConnectionState.Ready && !IsLocalVadSpeakingLocked() && !_serverVadSpeechActive)
                                ResetDirectDormancyTimerLocked();
                        }
                    }
                    else if (decision.ShouldCommit)
                    {
                        if (preallocatedFinalSeg is { } finalSeg)
                        {
                            bool stillOwned;
                            lock (_stateLock)
                            {
                                stillOwned =
                                    _connectionGeneration == startConnectionGen &&
                                    FindChainIndexByIdLocked(finalSeg.ChainId, startConnectionGen) >= 0 &&
                                    FindChainIndexBySlotTokenLocked(finalSeg.Token, startConnectionGen) >= 0;
                            }
                            if (!stillOwned)
                                return;

                            handedPreallocatedFinalToCommit = true;
                            await SendFinalSegmentCommitIntoChainAsync(
                                finalSeg.ChainId,
                                finalSeg.Token,
                                finalSeg.UtteranceId,
                                startConnectionGen,
                                decision.UtteranceMetrics,
                                preCommitSnapshot,
                                decision.EndpointLatencyMs,
                                decision.SmartTurnProbe,
                                shadowItemId,
                                currentTelemetryUid,
                                commitReason: decision.SmartTurnProbe?.Decision ?? "continuation_final",
                                ct).ConfigureAwait(false);
                        }
                        else
                        {
                            bool stillValid;
                            lock (_stateLock)
                                stillValid = _audioBufferClearEpoch == startClearEpoch && _connectionGeneration == startConnectionGen;
                            if (!stillValid)
                                return;

                            await SendCommitDirectAsync(
                                decision.UtteranceMetrics,
                                preCommitSnapshot,
                                decision.EndpointLatencyMs,
                                decision.SmartTurnProbe,
                                preferredItemId: shadowItemId,
                                ct,
                                startConnectionGen,
                                explicitUtteranceId: currentTelemetryUid).ConfigureAwait(false);
                        }
                    }
                    else if (decision.ShouldClearBuffer)
                    {
                        if (noiseClearChainId is { } ncChainId)
                        {
                            await PromoteChainAndClearResidualAsync(
                                ncChainId,
                                startConnectionGen,
                                decision.EndpointLatencyMs,
                                decision.PreservedTentativeEndpointLatencyMs,
                                promotionReason: "continuation_noise_cleared",
                                clearReason: "continuation_noise_clear",
                                ct).ConfigureAwait(false);

                            lock (_stateLock)
                            {
                                if (ConnectionState == VoiceConnectionState.Ready && !IsLocalVadSpeakingLocked() && !_serverVadSpeechActive)
                                    ResetDirectDormancyTimerLocked();
                            }
                        }
                        else
                        {
                            SpeechDiscardReason discardReason = decision.RejectedAsFarField
                                ? SpeechDiscardReason.FarField
                                : SpeechDiscardReason.ShortBurst;
                            List<(string Uid, SpeechDiscardReason Reason)>? directDiscards = null;
                            lock (_stateLock)
                                QueueDiscardLocked(ref directDiscards, currentTelemetryUid, discardReason);
                            EmitDiscards(directDiscards);

                            if (decision.RejectedAsFarField && decision.UtteranceMetrics is { } farMetrics)
                                FarFieldRejected?.Invoke(farMetrics);
                            else if (decision.DiscardedSpeechMs is { } discarded && discarded > 0)
                                ShortBurstDiscarded?.Invoke((int)Math.Round(discarded), decision.MinSpeechThresholdMs ?? 0);

                            await SendDirectClearCoreAsync(startConnectionGen, ct, "short_burst_clear", rethrowOnFailure: true).ConfigureAwait(false);
                            lock (_stateLock)
                            {
                                if (ConnectionState == VoiceConnectionState.Ready && !IsLocalVadSpeakingLocked() && !_serverVadSpeechActive)
                                    ResetDirectDormancyTimerLocked();
                            }
                        }
                    }
                }
                finally
                {
                    // PR #125 R2 P1-D + R1 P1 #6: Resolve ANY preallocated tentative or final segment token that
                    // was not handed to commit transmission so zero orphan Pending segments can ever leak!
                    if ((!handedPreallocatedTentativeToCommit && preallocatedTentative is not null) ||
                        (!handedPreallocatedFinalToCommit && preallocatedFinalSeg is not null))
                    {
                        ChainTerminalEmission? orphanTerminal1 = null;
                        ChainTerminalEmission? orphanTerminal2 = null;
                        List<(string Uid, SpeechDiscardReason Reason)>? orphanDiscards = null;
                        lock (_stateLock)
                        {
                            if (!handedPreallocatedTentativeToCommit && preallocatedTentative is { } leakedTent)
                            {
                                _ = TryResolveContinuationSegmentLocked(
                                    leakedTent.Token,
                                    ContinuationSegment.Failed("commit_aborted", "Tentative commit aborted before transmission", null),
                                    ref orphanDiscards,
                                    out orphanTerminal1);
                            }
                            if (!handedPreallocatedFinalToCommit && preallocatedFinalSeg is { } leakedFinal)
                            {
                                int cIdx = FindChainIndexBySlotTokenLocked(leakedFinal.Token);
                                if (cIdx >= 0)
                                {
                                    var orphaned = _continuationChains[cIdx];
                                    _continuationChains.RemoveAt(cIdx);
                                    List<CancellationTokenSource>? orphanCancels = null;
                                    foreach (Guid t in orphaned.PendingSlotTokens())
                                        QuarantinePendingCommitSlotLocked(t, ref orphanCancels);
                                    CancelAllCts(orphanCancels);
                                    if (!orphaned.TerminalEmitted)
                                    {
                                        orphaned.TerminalEmitted = true;
                                        QueueDiscardLocked(ref orphanDiscards, orphaned.TelemetryUtteranceId, SpeechDiscardReason.CommitFailed);
                                    }
                                }
                                else
                                {
                                    _ = TryResolveContinuationSegmentLocked(
                                        leakedFinal.Token,
                                        ContinuationSegment.Failed("commit_aborted", "Final continuation commit aborted before transmission", null),
                                        ref orphanDiscards,
                                        out orphanTerminal2);
                                }
                            }
                        }
                        EmitDiscards(orphanDiscards);
                        if (orphanTerminal1 is { } t1)
                            EmitChainTerminalOutcome(t1);
                        if (orphanTerminal2 is { } t2)
                            EmitChainTerminalOutcome(t2);
                    }
                    if (directPendingAudioToken is { } pendingTok)
                    {
                        directPendingAudioToken = null;
                        lock (_stateLock)
                            _pendingDirectHandshakeAudio.RemoveAll(e => e.Token == pendingTok);
                    }
                    sendSlot?.Gate.TrySetResult();
                    bool shouldIsolate;
                    lock (_stateLock)
                        shouldIsolate = ShouldIsolateTaintedGenerationIntoDormancyLocked();
                    if (shouldIsolate)
                        TriggerTaintedGenerationDormancyIsolation();
                }
                break;
            }

            case AzureTurnDetectionMode.ServerVad:
            {
                bool standbySpeech = _hybridVad is not null
                    ? _hybridVad.ObserveStandbyFrame(pcmData)
                    : HybridVoiceActivityDetector.ComputeEnergy(pcmData).Rms >= HybridVadConfiguration.Default.EffectiveStartRms;
                (string Text, string? ItemId, SpeechUtteranceMetrics? Metrics)? stableToEmit = null;
                ulong startGen;
                ulong startClearEpoch;
                DirectCapture? startCapture;
                (Task Previous, TaskCompletionSource Gate)? serverSlot = null;
                lock (_stateLock)
                {
                    if (Muted || Volatile.Read(ref _stopped) != 0)
                        return;
                    startGen = _connectionGeneration;
                    startClearEpoch = _audioBufferClearEpoch;
                    startCapture = _activeDirectCapture;
                    if (IsDirectBufferDirtyLocked(startGen))
                        return;
                    if (standbySpeech)
                    {
                        _activeShadow.RecordVoicedFrame(now);
                        if (!_serverVadSpeechActive)
                            ResetDirectDormancyTimerLocked();
                    }
                    else if (_serverVadSpeechActive)
                    {
                        if (_activeShadow.CheckPartialStability(now, _activeShadow.WallSilenceMs(now)) is { } newlyStable)
                            stableToEmit = TryBuildStablePartialEmissionLocked(newlyStable, _activeShadow.LatestItemId);
                    }
                    serverSlot = ReserveDirectSendSlotLocked();
                }
                try
                {
                    await serverSlot.Value.Previous.ConfigureAwait(false);
                    bool stillValid;
                    bool sameCapture;
                    lock (_stateLock)
                    {
                        stillValid = _connectionGeneration == startGen &&
                                     _audioBufferClearEpoch == startClearEpoch &&
                                     !IsDirectBufferDirtyLocked(startGen) &&
                                     !Muted && Volatile.Read(ref _stopped) == 0;
                        sameCapture = startCapture is not null && ReferenceEquals(_activeDirectCapture, startCapture);
                    }
                    if (!stillValid)
                        return;
                    if (sameCapture && stableToEmit is { } st && Volatile.Read(ref _stopped) == 0)
                    {
                        StablePartialReceived?.Invoke(st.Text, st.ItemId, st.Metrics);
                        // R4 P2 #4: Re-verify mute/clear/gen after external subscriber returns before sending audio!
                        lock (_stateLock)
                        {
                            stillValid = _connectionGeneration == startGen &&
                                         _audioBufferClearEpoch == startClearEpoch &&
                                         !IsDirectBufferDirtyLocked(startGen) &&
                                         !Muted && Volatile.Read(ref _stopped) == 0;
                        }
                        if (!stillValid)
                            return;
                    }
                    await SendAudioAppendDirectAsync(pcmData, ct, startGen).ConfigureAwait(false);
                }
                finally
                {
                    serverSlot.Value.Gate.TrySetResult();
                }
                break;
            }

            case AzureTurnDetectionMode.ManualCommit:
                await SendManualAudioAsync(pcmData, ct).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>Commits the current audio buffer manually and snapshots partial ASR shadow state (PR #48 + PR #125).</summary>
    public async Task CommitAudioBufferAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_turnDetectionMode == AzureTurnDetectionMode.ManualCommit)
        {
            await SendManualAudioAsync(null, ct).ConfigureAwait(false);
            return;
        }
        double now = _nowProvider();
        double? stopLatencyMs = null;
        SpeechUtteranceMetrics? stopMetrics = null;
        PartialASRShadowSnapshot preCommitSnapshot = new();
        SmartTurnShadowTelemetry? manualShadowTelemetry = null;
        string? shadowItemId = null;
        DirectCapture? capture;
        Guid? manualPromotionChainId = null;
        (Guid ChainId, Guid Token, string UtteranceId)? manualFinalSeg = null;
        ulong startGen;
        ulong startClearEpoch;
        (Task Previous, TaskCompletionSource Gate) sendSlot;
        lock (_stateLock)
        {
            if (_hybridVad is { IsDiscardingInterruptedSpeech: true })
                return;
            capture = _activeDirectCapture;
            startGen = _connectionGeneration;
            startClearEpoch = _audioBufferClearEpoch;
            int activeChainIdx = FindActiveContinuationChainIndexLocked();
            if (_turnDetectionMode == AzureTurnDetectionMode.ClientEnergyVad &&
                _hybridVad is { IsSpeaking: true, IsTentativeCommitActive: true } &&
                activeChainIdx >= 0)
            {
                stopLatencyMs = _hybridVad.TrailingSilenceMs;
                stopMetrics = _hybridVad.CurrentUtteranceMetrics;
                manualShadowTelemetry = _hybridVad.TakeShadowTelemetry(didResume: false);
                _hybridVad.Reset();
                _activeShadow.Reset();
                _activeDirectCapture = null;
                var chain = _continuationChains[activeChainIdx];
                chain.Phase = ContinuationChainPhase.Finalized;
                manualPromotionChainId = chain.Id;
                sendSlot = ReserveDirectSendSlotLocked();
            }
            else
            {
                if (_turnDetectionMode == AzureTurnDetectionMode.ClientEnergyVad && _hybridVad is { IsSpeaking: true })
                {
                    stopLatencyMs = _hybridVad.TrailingSilenceMs;
                    stopMetrics = _hybridVad.CurrentUtteranceMetrics;
                    _activeShadow.CheckPartialStability(now, stopLatencyMs.Value);
                    manualShadowTelemetry = _hybridVad.TakeShadowTelemetry(didResume: false);
                    _hybridVad.Reset();
                }
                else
                {
                    _activeShadow.CheckPartialStability(now, _activeShadow.WallSilenceMs(now));
                }
                shadowItemId = _activeShadow.LatestItemId;
                preCommitSnapshot = _activeShadow.MakePreCommitSnapshotAndReset();
                _activeDirectCapture = null;
                if (activeChainIdx >= 0)
                {
                    var chain = _continuationChains[activeChainIdx];
                    Guid finalToken = Guid.NewGuid();
                    string finalUid = AllocateShadowUtteranceIdLocked(shadowItemId);
                    chain.Phase = ContinuationChainPhase.Finalized;
                    chain.Segments.Add(ContinuationSegment.Pending(finalToken, finalUid, stopMetrics));
                    chain.StoppedUtteranceId = finalUid;
                    manualFinalSeg = (chain.Id, finalToken, finalUid);
                }
                sendSlot = ReserveDirectSendSlotLocked();
            }
        }

        bool handedManualFinal = false;
        try
        {
            if (manualShadowTelemetry is not null)
                LogSmartTurnShadowTelemetry(manualShadowTelemetry, "manual_commit", capture?.Uid);

            await sendSlot.Previous.ConfigureAwait(false);
            if (capture is { Phrase.WakeFailed: true } or { Phrase.PrefixAborted: true })
                return;
            if (manualPromotionChainId is { } promoChainId)
            {
                // PR #125 R1 P1 #5 + v1.67 P1 #2: Re-verify chain & segments AFTER sendSlot.Previous completes!
                PromoteFinalizedChainIfAlive(
                    promoChainId,
                    startGen,
                    stopLatencyMs,
                    stopMetrics,
                    smartTurnProbe: null,
                    promotionReason: "manual_commit",
                    now);
                return;
            }
            if (manualFinalSeg is { } mSeg)
            {
                bool stillOwned;
                lock (_stateLock)
                {
                    stillOwned =
                        _connectionGeneration == startGen &&
                        FindChainIndexByIdLocked(mSeg.ChainId, startGen) >= 0 &&
                        FindChainIndexBySlotTokenLocked(mSeg.Token, startGen) >= 0;
                }
                if (!stillOwned)
                    return;

                handedManualFinal = true;
                await SendFinalSegmentCommitIntoChainAsync(
                    mSeg.ChainId,
                    mSeg.Token,
                    mSeg.UtteranceId,
                    startGen,
                    stopMetrics,
                    preCommitSnapshot,
                    stopLatencyMs,
                    smartTurnProbe: null,
                    shadowItemId,
                    capture?.Uid,
                    commitReason: "manual",
                    ct).ConfigureAwait(false);
                return;
            }
            lock (_stateLock)
            {
                if (_audioBufferClearEpoch != startClearEpoch || _connectionGeneration != startGen)
                    return;
            }
            await SendCommitDirectAsync(
                stopMetrics,
                preCommitSnapshot,
                stopLatencyMs,
                smartTurnProbe: null,
                preferredItemId: shadowItemId,
                ct,
                startGen,
                explicitUtteranceId: capture?.Uid).ConfigureAwait(false);
        }
        finally
        {
            if (!handedManualFinal && manualFinalSeg is { } leakedM)
            {
                List<(string Uid, SpeechDiscardReason Reason)>? d = null;
                List<CancellationTokenSource>? c = null;
                lock (_stateLock)
                {
                    int cIdx = FindChainIndexBySlotTokenLocked(leakedM.Token);
                    if (cIdx >= 0)
                    {
                        var orphaned = _continuationChains[cIdx];
                        _continuationChains.RemoveAt(cIdx);
                        foreach (Guid t in orphaned.PendingSlotTokens())
                            QuarantinePendingCommitSlotLocked(t, ref c);
                        if (!orphaned.TerminalEmitted)
                        {
                            orphaned.TerminalEmitted = true;
                            QueueDiscardLocked(ref d, orphaned.TelemetryUtteranceId, SpeechDiscardReason.CommitFailed);
                        }
                    }
                }
                CancelAllCts(c);
                EmitDiscards(d);
            }
            sendSlot.Gate.TrySetResult();
        }
    }

    /// <summary>
    /// Clears only active in-progress capture (local VAD, unsubmitted audio buffer, and any active unpromoted
    /// continuation chain) without wiping already-promoted finalized chains awaiting Finals (PR #125 P1 #5).
    /// </summary>
    public async Task ClearAudioBufferAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        (Task Previous, TaskCompletionSource Gate)? sendSlot = null;
        ulong clearGeneration = 0;
        Task? liveClear = null;
        List<(string Uid, SpeechDiscardReason Reason)>? discards = null;
        List<CancellationTokenSource>? toCancel = null;
        lock (_stateLock)
        {
            unchecked { _audioBufferClearEpoch++; }
            _pendingDirectHandshakeAudio.Clear();
            ResetManualAudioLocked();
            _hybridVad?.Reset();
            if (_activeOutbox is { } outbox)
            {
                Interlocked.Increment(ref _muteEpoch);
                ClearPreRollLocked();
                DiscardUnsentLocked(outbox, SpeechDiscardReason.Cleared, ref discards);
                liveClear = outbox.PendingClear?.Finished.Task;
            }
            else
                _turnDetector.Reset();
            _activeShadow.Reset();

            var cancelledChainUids = CancelAllActiveContinuationChainsLocked(SpeechDiscardReason.Cleared, ref toCancel, ref discards);
            if (_activeDirectCapture is { } capture && !cancelledChainUids.Contains(capture.Uid))
                QueueDiscardLocked(ref discards, capture.Uid, SpeechDiscardReason.Cleared);
            if (_currentAudioUtteranceId is not null && !cancelledChainUids.Contains(_currentAudioUtteranceId))
                QueueDiscardLocked(ref discards, _currentAudioUtteranceId, SpeechDiscardReason.Cleared);

            _activeDirectCapture = null;
            _currentAudioUtteranceId = null;
            _serverVadSpeechActive = false;
            _localAudioLoopSpeaking = false;
            _localAudioLoopTrailingSilenceMs = 0.0;
            _localAudioLoopUtteranceMetrics = null;
            if (_activeOutbox is null && ConnectionState == VoiceConnectionState.Ready)
            {
                clearGeneration = _connectionGeneration;
                sendSlot = ReserveDirectSendSlotLocked();
            }
        }
        CancelAllCts(toCancel);
        EmitDiscards(discards);
        if (liveClear is not null)
            await liveClear.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (sendSlot is { } slot)
            {
                await slot.Previous.ConfigureAwait(false);
                lock (_stateLock)
                    if (_connectionGeneration != clearGeneration)
                        return;
                if (_turnDetectionMode == AzureTurnDetectionMode.ManualCommit)
                    await SendDirectControlAsync("""{"type":"input_audio_buffer.clear"}""", ct, clearGeneration, slot.Gate).ConfigureAwait(false);
                else
                    await SendDirectClearCoreAsync(clearGeneration, ct, "explicit_clear", rethrowOnFailure: true).ConfigureAwait(false);
            }
        }
        finally
        {
            sendSlot?.Gate.TrySetResult();
            bool shouldIsolate;
            lock (_stateLock)
                shouldIsolate = ShouldIsolateTaintedGenerationIntoDormancyLocked();
            if (shouldIsolate)
                TriggerTaintedGenerationDormancyIsolation();
        }
    }

    /// <summary>Forces an active ClientEnergyVad turn to finalize (commit if near-field + minSpeech met, else clear) (PR #48 + PR #120 + PR #125).</summary>
    public async Task FlushTurnIfSpeakingAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_turnDetectionMode != AzureTurnDetectionMode.ClientEnergyVad || _hybridVad is null)
            return;

        double now = _nowProvider();
        HybridVadDecision decision;
        PartialASRShadowSnapshot? preCommitSnapshot = null;
        string? shadowItemId = null;
        string? flushedTelemetryUid = null;
        Guid? flushPromotionChainId = null;
        (Guid ChainId, Guid Token, string UtteranceId)? flushFinalSeg = null;
        Guid? noiseClearChainId = null;
        ulong startGen;
        ulong startClearEpoch;
        (Task Previous, TaskCompletionSource Gate)? sendSlot = null;
        List<(string Uid, SpeechDiscardReason Reason)>? discards = null;
        List<CancellationTokenSource>? toCancel = null;

        // PR #113 + PR #120 + PR #125: Serialize ForceEndTurn + UID freeze/clear + chain promotion/commit + wire slot atomically under _stateLock!
        lock (_stateLock)
        {
            if (_hybridVad.IsDiscardingInterruptedSpeech)
                return;
            startGen = _connectionGeneration;
            startClearEpoch = _audioBufferClearEpoch;
            double trailingBeforeForce = _hybridVad.TrailingSilenceMs;
            decision = _hybridVad.ForceEndTurn();
            int activeChainIdx = FindActiveContinuationChainIndexLocked();
            if (decision.ShouldCommit)
            {
                flushedTelemetryUid = _activeDirectCapture?.Uid;
                _activeDirectCapture = null;
                if (decision.DidPromoteTentativeCommit)
                {
                    _activeShadow.Reset();
                    if (activeChainIdx >= 0)
                    {
                        var chain = _continuationChains[activeChainIdx];
                        chain.Phase = ContinuationChainPhase.Finalized;
                        flushPromotionChainId = chain.Id;
                        sendSlot = ReserveDirectSendSlotLocked();
                    }
                    // else: PR #125 R1 P1 #7: Orphaned promotion without owning chain -> drop cleanly!
                }
                else
                {
                    _activeShadow.CheckPartialStability(now, trailingBeforeForce);
                    shadowItemId = _activeShadow.LatestItemId;
                    preCommitSnapshot = _activeShadow.MakePreCommitSnapshotAndReset();
                    if (ConnectionState == VoiceConnectionState.Ready)
                    {
                        if (activeChainIdx >= 0)
                        {
                            var chain = _continuationChains[activeChainIdx];
                            Guid finalToken = Guid.NewGuid();
                            string finalUid = AllocateShadowUtteranceIdLocked(shadowItemId);
                            chain.Phase = ContinuationChainPhase.Finalized;
                            chain.Segments.Add(ContinuationSegment.Pending(finalToken, finalUid, decision.UtteranceMetrics));
                            chain.StoppedUtteranceId = finalUid;
                            flushFinalSeg = (chain.Id, finalToken, finalUid);
                        }
                        sendSlot = ReserveDirectSendSlotLocked();
                    }
                    else
                    {
                        var cancelledUids = CancelAllActiveContinuationChainsLocked(SpeechDiscardReason.CommitFailed, ref toCancel, ref discards);
                        if (flushedTelemetryUid is not null && !cancelledUids.Contains(flushedTelemetryUid))
                            QueueDiscardLocked(ref discards, flushedTelemetryUid, SpeechDiscardReason.CommitFailed);
                    }
                }
            }
            else if (decision.ShouldClearBuffer)
            {
                _activeShadow.Reset();
                flushedTelemetryUid = _activeDirectCapture?.Uid;
                _activeDirectCapture = null;
                if (activeChainIdx >= 0)
                {
                    var nc = _continuationChains[activeChainIdx];
                    nc.Phase = ContinuationChainPhase.PromotingAfterNoiseClear;
                    noiseClearChainId = nc.Id;
                    if (ConnectionState == VoiceConnectionState.Ready)
                        sendSlot = ReserveDirectSendSlotLocked();
                }
                else
                {
                    SpeechDiscardReason reason = decision.RejectedAsFarField
                        ? SpeechDiscardReason.FarField
                        : SpeechDiscardReason.ShortBurst;
                    QueueDiscardLocked(ref discards, flushedTelemetryUid, reason);
                    if (ConnectionState == VoiceConnectionState.Ready)
                        sendSlot = ReserveDirectSendSlotLocked();
                }
            }
        }
        CancelAllCts(toCancel);
        EmitDiscards(discards);

        bool handedFlushFinal = false;
        try
        {
            if (decision.SmartTurnShadowTelemetry is { } flushShadow)
            {
                string flushOutcome = sendSlot is not null
                    ? (decision.ShouldCommit ? "flush_commit" : "flush_discard")
                    : "flush_not_ready";
                LogSmartTurnShadowTelemetry(flushShadow, flushOutcome, flushedTelemetryUid);
            }

            if (sendSlot is { } slot)
            {
                await slot.Previous.ConfigureAwait(false);

                if (flushPromotionChainId is { } promoChainId)
                {
                    // PR #125 R1 P1 #5 + v1.67 P1 #2: Re-verify chain & segments AFTER sendSlot.Previous completes!
                    PromoteFinalizedChainIfAlive(
                        promoChainId,
                        startGen,
                        decision.EndpointLatencyMs,
                        decision.UtteranceMetrics,
                        decision.SmartTurnProbe,
                        promotionReason: "flush",
                        now);
                }
                else if (decision.ShouldCommit)
                {
                    if (flushFinalSeg is { } fSeg)
                    {
                        bool stillOwned;
                        lock (_stateLock)
                        {
                            stillOwned =
                                _connectionGeneration == startGen &&
                                FindChainIndexByIdLocked(fSeg.ChainId, startGen) >= 0 &&
                                FindChainIndexBySlotTokenLocked(fSeg.Token, startGen) >= 0;
                        }
                        if (!stillOwned)
                            return;

                        handedFlushFinal = true;
                        await SendFinalSegmentCommitIntoChainAsync(
                            fSeg.ChainId,
                            fSeg.Token,
                            fSeg.UtteranceId,
                            startGen,
                            decision.UtteranceMetrics,
                            preCommitSnapshot,
                            decision.EndpointLatencyMs,
                            decision.SmartTurnProbe,
                            shadowItemId,
                            flushedTelemetryUid,
                            commitReason: "flush",
                            ct).ConfigureAwait(false);
                    }
                    else
                    {
                        lock (_stateLock)
                        {
                            if (_audioBufferClearEpoch != startClearEpoch || _connectionGeneration != startGen)
                                return;
                        }
                        await SendCommitDirectAsync(
                            decision.UtteranceMetrics,
                            preCommitSnapshot,
                            decision.EndpointLatencyMs,
                            decision.SmartTurnProbe,
                            preferredItemId: shadowItemId,
                            ct,
                            startGen,
                            explicitUtteranceId: flushedTelemetryUid).ConfigureAwait(false);
                    }
                }
                else if (decision.ShouldClearBuffer)
                {
                    if (noiseClearChainId is { } ncId)
                    {
                        await PromoteChainAndClearResidualAsync(
                            ncId,
                            startGen,
                            decision.EndpointLatencyMs,
                            decision.PreservedTentativeEndpointLatencyMs,
                            promotionReason: "continuation_noise_cleared",
                            clearReason: "flush_continuation_noise_clear",
                            ct).ConfigureAwait(false);
                    }
                    else
                    {
                        lock (_stateLock)
                        {
                            if (_audioBufferClearEpoch != startClearEpoch || _connectionGeneration != startGen)
                                return;
                        }
                        await SendDirectClearCoreAsync(startGen, ct, "flush_clear", rethrowOnFailure: true).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            if (!handedFlushFinal && flushFinalSeg is { } leakedF)
            {
                List<(string Uid, SpeechDiscardReason Reason)>? d = null;
                List<CancellationTokenSource>? c = null;
                lock (_stateLock)
                {
                    int cIdx = FindChainIndexBySlotTokenLocked(leakedF.Token);
                    if (cIdx >= 0)
                    {
                        var orphaned = _continuationChains[cIdx];
                        _continuationChains.RemoveAt(cIdx);
                        foreach (Guid t in orphaned.PendingSlotTokens())
                            QuarantinePendingCommitSlotLocked(t, ref c);
                        if (!orphaned.TerminalEmitted)
                        {
                            orphaned.TerminalEmitted = true;
                            QueueDiscardLocked(ref d, orphaned.TelemetryUtteranceId, SpeechDiscardReason.CommitFailed);
                        }
                    }
                }
                CancelAllCts(c);
                EmitDiscards(d);
            }
            sendSlot?.Gate.TrySetResult();
        }
    }

    /// <summary>Processes a single Voice Live v1 server JSON message deterministically (PR #48 + PR #51).</summary>
    public bool HandleServerEventJson(string rawJson) =>
        HandleServerEventJson(rawJson, connectionGeneration: null);

    /// <summary>
    /// Processes a single Voice Live v1 server JSON message tagged with the <paramref name="connectionGeneration"/>
    /// that produced it; frames from a stale or isolated generation are cleanly dropped (PR #114).
    /// </summary>
    public bool HandleServerEventJson(string rawJson, ulong? connectionGeneration)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return HandleServerMessage(rawJson, connectionGeneration);
    }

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

        var outbound = new VoiceOutbox(_stateLock, _connectOnStart && !IsHybridPredictorLiveMode);

        lock (_stateLock)
        {
            _activeRunCts = runCts;
            _activeOutbox = IsHybridPredictorLiveMode ? null : outbound;
            ClearPreRollLocked();
            _currentAudioUtteranceId = null;
        }

        _turnDetector.Reset();
        TouchActivity();

        Task outboundTask = OutboundLoopAsync(outbound, runToken);
        bool runFaulted = false;
        try
        {
            Task audioTask = AudioLoopAsync(audioStream, outbound, runToken);
            Task finished = await Task.WhenAny(audioTask, outboundTask).ConfigureAwait(false);
            if (ReferenceEquals(finished, outboundTask))
            {
                // Stop capture immediately if the only sender exits.
                try { runCts.Cancel(); } catch { /* ignore */ }
                outbound.Complete();
                await outboundTask.ConfigureAwait(false);
                try { await audioTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { /* expected */ }
            }
            else
            {
                await audioTask.ConfigureAwait(false);
                outbound.Complete();

                // Natural completion of finite audio stream (without stop/cancel): drain outbound & pending finals.
                await outboundTask.ConfigureAwait(false);
                if (!runToken.IsCancellationRequested && Volatile.Read(ref _stopped) == 0)
                    await DrainPendingUtterancesAsync(runToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
        {
            // Clean shutdown.
        }
        catch (Exception ex)
        {
            runFaulted = true;
            // PR #195 R1 P1#2: Atomically revoke active ownership under _stateLock BEFORE cancelling runCts
            // and notifying Faulted so an in-flight handshake can never publish Ready after WASAPI/audio failure.
            lock (_stateLock)
            {
                Interlocked.Exchange(ref _stopped, 1);
                _activeConnectionGeneration = null;
            }
            try { runCts.Cancel(); } catch { /* ignore */ }
            Faulted?.Invoke(ex);
            throw;
        }
        finally
        {
            SpeechDiscardReason shutdownDiscardReason = runFaulted
                ? SpeechDiscardReason.Disconnected
                : SpeechDiscardReason.Cleared;
            Interlocked.Exchange(ref _stopped, 1);
            outbound.Complete();
            try { runCts.Cancel(); } catch { /* ignore */ }

            Task<bool>? wakeToDrain;
            lock (_stateLock)
            {
                CancelSocketDormancyTimerLocked();
                CancelKeepalivePingLoopLocked();
                wakeToDrain = _proactiveWake?.Task;
                _proactiveWake = null;
            }

            CancelAllUtterancesAndClearPreRoll(shutdownDiscardReason);

            try { await outboundTask.ConfigureAwait(false); }
            catch { /* expected on cancellation */ }
            if (wakeToDrain is not null)
            {
                try { await wakeToDrain.ConfigureAwait(false); }
                catch { /* expected on cancellation */ }
            }

            await CloseAndDisposeActiveSocketAsync(VoiceConnectionState.Disconnected, shutdownDiscardReason).ConfigureAwait(false);

            lock (_stateLock)
            {
                if (ReferenceEquals(_activeRunCts, runCts))
                    _activeRunCts = null;
                if (ReferenceEquals(_activeOutbox, outbound))
                    _activeOutbox = null;
                _currentAudioUtteranceId = null;
            }

            _turnDetector.Reset();
            SetConnectionState(VoiceConnectionState.Disconnected);
            Interlocked.Exchange(ref _running, 0);
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? bgTask;
        Task<bool>? wakeTask;
        lock (_stateLock)
        {
            Interlocked.Exchange(ref _stopped, 1);
            _activeConnectionGeneration = null;
            CancelSocketDormancyTimerLocked();
            CancelKeepalivePingLoopLocked();
            cts = _activeRunCts;
            bgTask = _backgroundRunTask;
            wakeTask = _proactiveWake?.Task;
            _proactiveWake = null;
        }

        CancelAllUtterancesAndClearPreRoll();
        if (cts != null)
        {
            try { cts.Cancel(); } catch { /* ignore */ }
        }

        if (wakeTask != null)
        {
            try { await wakeTask.ConfigureAwait(false); }
            catch { /* expected on stop */ }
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
        {
            CancelSocketDormancyTimerLocked();
            CancelKeepalivePingLoopLocked();
            _proactiveWake = null;
            cts = _activeRunCts;
        }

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
        VoiceOutbox outbound,
        CancellationToken ct)
    {
        if (IsHybridPredictorLiveMode)
        {
            await RunHybridVadLiveAudioLoopAsync(audioStream, ct).ConfigureAwait(false);
            return;
        }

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
                inUtterance = false;
                activeUtteranceId = null;
                lock (_stateLock) ClearPreRollLocked();
                _turnDetector.Reset();
                continue;
            }

            for (int offset = 0; offset < chunk.Length;)
            {
                // Only the capture thread owns frameScratch and the detector. Keep
                // tracking a discarded phrase to silence rather than admit its suffix.
                if (!inUtterance && outbound.ResetIdleCapture)
                {
                    frameFilled = 0;
                    _turnDetector.Reset();
                    outbound.ResetIdleCapture = false;
                }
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
                        if (Muted || seenMuteEpoch != _muteEpoch || outbound.ResetIdleCapture)
                            break;
                        if (_preRoll.Count >= PreRollFrameCount)
                            _preRoll.Dequeue();
                        _preRoll.Enqueue(frameCopy);
                    }
                }

                AcousticFrameDecision decision = _turnDetector.ProcessFrame(frameScratch);
                double frameNow = _nowProvider();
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
                                SpeechDiscardReason silenceDiscardReason = decision.RejectedAsFarField
                                    ? SpeechDiscardReason.FarField
                                    : SpeechDiscardReason.ShortBurst;
                                List<(string Uid, SpeechDiscardReason Reason)>? silenceDiscards = null;
                                lock (_stateLock)
                                {
                                    outbound.RemoveUtterance(cancelledId);
                                    RetireUploadLocked(outbound, cancelledId, silenceDiscardReason, ref silenceDiscards);
                                }
                                EmitDiscards(silenceDiscards);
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
                        string utteranceId = _telemetry.AllocateUtteranceId();
                        byte[]? preRollPayload = null;
                        List<(string Uid, SpeechDiscardReason Reason)>? lostOnset = null;
                        lock (_stateLock)
                        {
                            if (Muted || seenMuteEpoch != _muteEpoch || Volatile.Read(ref _stopped) != 0)
                                break;
                            if (outbound.ResetIdleCapture)
                            {
                                // The handshake failed inside ProcessFrame. Track the
                                // phrase locally to its end, but never give it an upload.
                                QueueDiscardLocked(ref lostOnset, utteranceId, SpeechDiscardReason.Disconnected);
                            }
                            else
                            {
                                preRollPayload = DrainPreRollLocked();
                                _currentAudioUtteranceId = utteranceId;
                                _localAudioLoopSpeaking = true;
                                _localAudioLoopTrailingSilenceMs = 0.0;
                                _localAudioLoopUtteranceMetrics = decision.UtteranceMetrics;
                                _activeShadow.Reset();
                                _activeShadow.RecordVoicedFrame(frameNow);
                            }
                        }

                        inUtterance = true;
                        activeUtteranceId = utteranceId;
                        uploadFilled = 0;
                        if (preRollPayload is null)
                        {
                            EmitDiscards(lostOnset);
                            break;
                        }

                        // Fire barge-in / screenshot pre-fetch signal IMMEDIATELY before any network I/O.
                        if (Volatile.Read(ref _stopped) == 0 && !Muted && !ct.IsCancellationRequested)
                        {
                            SpeechStarted?.Invoke(utteranceId);
                            TranscriptReceived?.Invoke(new VoiceTranscriptEvent(
                                utteranceId,
                                string.Empty,
                                IsFinal: false,
                                IsSpeechStart: true,
                                Rms: decision.Rms,
                                Kind: VoiceTranscriptEventKind.SpeechStarted));
                        }

                        EnqueueAudio(outbound, new OutboundCommand(OutboundCommandKind.StartUtterance,
                            utteranceId, preRollPayload, CreatedAt: frameNow, EnqueuedAt: frameNow), seenMuteEpoch);
                        break;
                    }

                    case AcousticState.Speaking:
                    {
                        if (!inUtterance || activeUtteranceId == null)
                            break;

                        (string Text, string? ItemId, SpeechUtteranceMetrics? Metrics)? stableToEmit = null;
                        lock (_stateLock)
                        {
                            // Let VAD reach silence but never upload the suffix of an evicted turn.
                            if (_currentAudioUtteranceId != activeUtteranceId)
                                break;
                            _localAudioLoopSpeaking = true;
                            _localAudioLoopTrailingSilenceMs = decision.TrailingSilenceMs;
                            _localAudioLoopUtteranceMetrics = decision.UtteranceMetrics;
                            if (decision.IsVoiced)
                            {
                                _activeShadow.RecordVoicedFrame(frameNow);
                            }
                            else if (_activeShadow.CheckPartialStability(frameNow, decision.TrailingSilenceMs) is { } newlyStable)
                            {
                                string trimmedStable = newlyStable.Trim();
                                // Enforce identical MinSpeechMs + MinUtterancePeakRms gates on production AudioLoopAsync
                                // before emitting StablePartialReceived so far-field/short noise NEVER triggers speculative LLM turns.
                                bool meetsAcousticGate = true;
                                if (decision.UtteranceMetrics is { } m)
                                {
                                    if (_turnOptions.MinSpeechMs > 0 && m.SpeechDurationMs + 1e-6 < _turnOptions.MinSpeechMs)
                                        meetsAcousticGate = false;
                                    else if (_turnOptions.MinUtterancePeakRms > 0.0 && m.PeakRms < _turnOptions.MinUtterancePeakRms)
                                        meetsAcousticGate = false;
                                }
                                if (trimmedStable.Length > 0 && meetsAcousticGate)
                                    stableToEmit = (trimmedStable, _activeShadow.LatestItemId ?? activeUtteranceId, decision.UtteranceMetrics);
                            }
                        }

                        if (stableToEmit is { } st && Volatile.Read(ref _stopped) == 0 && !Muted && !ct.IsCancellationRequested)
                            StablePartialReceived?.Invoke(st.Text, st.ItemId, st.Metrics);

                        if (decision.SmartTurnProbe is { } holdProbe)
                        {
                            LogSmartTurnProbe(holdProbe, activeUtteranceId);
                            SmartTurnProbed?.Invoke(holdProbe);
                        }

                        TouchActivity();
                        Buffer.BlockCopy(frameScratch, 0, uploadBatch, uploadFilled, FrameBytes20ms);
                        uploadFilled += FrameBytes20ms;
                        if (uploadFilled == ChunkBytes40ms)
                        {
                            var chunkCopy = new byte[ChunkBytes40ms];
                            Buffer.BlockCopy(uploadBatch, 0, chunkCopy, 0, ChunkBytes40ms);
                            uploadFilled = 0;
                            EnqueueAudio(outbound, new OutboundCommand(OutboundCommandKind.AppendAudio,
                                activeUtteranceId, chunkCopy, EnqueuedAt: frameNow), seenMuteEpoch);
                        }
                        break;
                    }

                    case AcousticState.TurnEnded:
                    {
                        if (!inUtterance || activeUtteranceId == null)
                            break;

                        if (decision.SmartTurnProbe is { } endProbe)
                        {
                            LogSmartTurnProbe(endProbe, activeUtteranceId);
                            SmartTurnProbed?.Invoke(endProbe);
                        }

                        Buffer.BlockCopy(frameScratch, 0, uploadBatch, uploadFilled, FrameBytes20ms);
                        uploadFilled += FrameBytes20ms;
                        if (uploadFilled > 0)
                        {
                            var tail = new byte[uploadFilled];
                            Buffer.BlockCopy(uploadBatch, 0, tail, 0, uploadFilled);
                            uploadFilled = 0;
                            EnqueueAudio(outbound, new OutboundCommand(OutboundCommandKind.AppendAudio,
                                activeUtteranceId, tail, EnqueuedAt: frameNow), seenMuteEpoch);
                        }

                        string finishedId = activeUtteranceId;
                        inUtterance = false;
                        activeUtteranceId = null;
                        PartialASRShadowSnapshot preCommitSnapshot;
                        lock (_stateLock)
                        {
                            if (_currentAudioUtteranceId != finishedId)
                                break;
                            double trailingMs = decision.SmartTurnProbe?.TrailingSilenceMs
                                ?? decision.EndpointLatencyMs
                                ?? decision.TrailingSilenceMs;
                            _activeShadow.CheckPartialStability(frameNow, trailingMs);
                            preCommitSnapshot = _activeShadow.MakePreCommitSnapshotAndReset();
                            _localAudioLoopSpeaking = false;
                            _localAudioLoopTrailingSilenceMs = 0.0;
                        }

                        int? localVoicedMs = decision.UtteranceMetrics is { } localM
                            ? (int)Math.Round(localM.SpeechDurationMs)
                            : null;
                        if (Volatile.Read(ref _stopped) == 0 && !Muted && !ct.IsCancellationRequested)
                            LocalSpeechEnded?.Invoke(finishedId, localVoicedMs);

                        EnqueueAudio(outbound,
                            new OutboundCommand(
                                OutboundCommandKind.CommitUtterance,
                                finishedId,
                                null,
                                decision.UtteranceMetrics,
                                preCommitSnapshot,
                                decision.SmartTurnProbe,
                                decision.EndpointLatencyMs),
                            seenMuteEpoch);
                        TouchActivity();
                        break;
                    }
                }
            }
        }
    }

    private async Task OutboundLoopAsync(VoiceOutbox reader, CancellationToken ct)
    {
        if (_connectOnStart && !ct.IsCancellationRequested && Volatile.Read(ref _stopped) == 0)
        {
            try
            {
                await EnsureConnectedAsync(ct, "voice_resume").ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
            {
                return;
            }
            catch (Exception ex)
            {
                // Transient connectOnStart failure degrades cleanly to Hibernating inside EnsureConnectedAsync's
                // _socketGate (do not overwrite a concurrently published Ready state outside the gate).
                _telemetry.RecordEvent("voice.outbound_connect_deferred", 0, new Dictionary<string, object?>
                {
                    ["error"] = ex.Message
                });
                if (ex is AssistantException)
                    TranscriptionErrorReceived?.Invoke("voice_auth_failed", ex.Message, null);
            }
        }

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

                    if (cmd.CreatedAt > 0.0 && _nowProvider() - cmd.CreatedAt > HandshakeTimeout.TotalSeconds)
                    {
                        List<(string Uid, SpeechDiscardReason Reason)>? staleDiscards = null;
                        lock (_stateLock)
                        {
                            reader.RemoveUtterance(cmd.UtteranceId);
                            RetireUploadLocked(reader, cmd.UtteranceId, SpeechDiscardReason.Disconnected, ref staleDiscards);
                        }
                        EmitDiscards(staleDiscards);
                        continue;
                    }

                    try
                    {
                        await SendPreRollWithReconnectRetryAsync(reader, cmd.UtteranceId, cmd.Payload ?? [], cmd.CreatedAt, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        _telemetry.RecordEvent("voice.reconnect_failed", 0, new Dictionary<string, object?>
                        {
                            ["utterance_id"] = cmd.UtteranceId,
                            ["error"] = ex.Message
                        });
                        List<(string Uid, SpeechDiscardReason Reason)>? recDiscards = null;
                        lock (_stateLock)
                        {
                            reader.RemoveUtterance(cmd.UtteranceId);
                            RetireUploadLocked(reader, cmd.UtteranceId, SpeechDiscardReason.Disconnected, ref recDiscards);
                        }
                        EmitDiscards(recDiscards);
                        TranscriptionErrorReceived?.Invoke("voice_reconnect_failed", ex.Message, cmd.UtteranceId);
                    }
                    break;
                }

                case OutboundCommandKind.AppendAudio:
                {
                    if (IsUtteranceCancelled(cmd.UtteranceId) || cmd.Payload is not { Length: > 0 })
                        continue;

                    IVoiceSocketAdapter? socket;
                    long generation;
                    lock (_stateLock)
                    {
                        socket = GetOpenSocketLocked();
                        generation = _socketGeneration;
                    }
                    try
                    {
                        if (socket is null || !await AppendOwnedAudioAsync(socket, generation, cmd.UtteranceId, cmd.Payload, ct).ConfigureAwait(false))
                        {
                            List<(string Uid, SpeechDiscardReason Reason)>? lost = null;
                            lock (_stateLock)
                            {
                                reader.RemoveUtterance(cmd.UtteranceId);
                                RetireUploadLocked(reader, cmd.UtteranceId, SpeechDiscardReason.Disconnected, ref lost);
                            }
                            EmitDiscards(lost);
                        }
                    }
                    catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
                    {
                        if (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
                            return;
                        if (socket is not null)
                            await HandleSocketClosedAsync(socket, generation, isError: true).ConfigureAwait(false);
                    }
                    break;
                }

                case OutboundCommandKind.CommitUtterance:
                {
                    if (IsUtteranceCancelled(cmd.UtteranceId))
                        continue;

                    IVoiceSocketAdapter? socket;
                    long generation;
                    UtteranceContext? committing;
                    List<(string Uid, SpeechDiscardReason Reason)>? dropped = null;
                    int? shortBytes = null;
                    Task? commitWrite = null;
                    using var commitSendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    commitSendCts.CancelAfter(TimeSpan.FromSeconds(_commitFinalTimeoutSeconds > 0.0 ? _commitFinalTimeoutSeconds : 10.0));
                    Guid commitToken = Guid.NewGuid();
                    double commitAt = _nowProvider();
                    PartialASRShadowSnapshot snapshot = (cmd.ShadowSnapshot ?? new PartialASRShadowSnapshot()).WithCommitTimestamp(commitAt);
                    string stoppedPartial = (snapshot.EffectiveStoppedLatestPartial ?? string.Empty).Trim();
                    string? resolvedUttId = null;
                    List<CancellationTokenSource>? evictedCts = null;
                    lock (_stateLock)
                    {
                        socket = GetOpenSocketLocked();
                        generation = _socketGeneration;
                        committing = _activeStreamingUtterance;
                        if (committing is not null && committing.UtteranceId == cmd.UtteranceId && !committing.Cancelled &&
                            socket is not null && committing.SocketGeneration == generation && !Muted &&
                            committing.AppendedBytes >= MinimumCommitBytes && _pendingCommitSlots.Count < MaxTrackedCommittedItemIds)
                        {
                            committing.Metrics = cmd.Metrics;
                            resolvedUttId = !string.IsNullOrWhiteSpace(cmd.UtteranceId)
                                ? cmd.UtteranceId.Trim()
                                : AllocateShadowUtteranceIdLocked(committing.ItemId);
                            if (!string.IsNullOrWhiteSpace(committing.ItemId))
                                StoreUtteranceAliasLocked(committing.ItemId, resolvedUttId);
                            _activeStreamingUtterance = null;
                            RegisterPendingCommitSlotLocked(
                                commitToken,
                                new CommittedTurnContext(resolvedUttId, cmd.Metrics, snapshot, committing),
                                preboundItemId: null,
                                commitAt,
                                commitReason: cmd.SmartTurnProbe?.Decision ?? "silence",
                                ref evictedCts);
                            _lastSpeechStoppedItemId = resolvedUttId;
                            StoreStoppedPartialLocked(resolvedUttId, stoppedPartial);
                            if (cmd.Metrics is not null)
                                _lastSpeechStoppedMetrics = cmd.Metrics;
                            // Registration and handing the commit to the socket are one transition with respect to mute.
                            commitWrite = WriteLiveCommitAsync(socket, commitSendCts.Token);
                        }
                        else
                        {
                            if (committing?.UtteranceId == cmd.UtteranceId && committing.AppendedBytes < MinimumCommitBytes)
                                shortBytes = committing.AppendedBytes;
                            RetireUploadLocked(reader, cmd.UtteranceId,
                                Muted ? SpeechDiscardReason.Cleared : SpeechDiscardReason.CommitFailed, ref dropped);
                            committing = null;
                        }
                    }
                    CancelAllCts(evictedCts);
                    EmitDiscards(dropped);
                    if (shortBytes is { } bytes)
                    {
                        _telemetry.RecordEvent("voice.asr_pending_commit_dropped_empty", 0, new Dictionary<string, object?>
                        {
                            ["utterance_id"] = cmd.UtteranceId, ["buffered_bytes"] = bytes,
                            ["min_commit_bytes"] = MinimumCommitBytes
                        });
                    }
                    if (committing is null || socket is null || commitWrite is null)
                        continue;

                    try
                    {
                        await commitWrite.ConfigureAwait(false);
                        lock (_stateLock)
                            if (_socketGeneration != generation || committing.Cancelled)
                                continue;
                        if (Volatile.Read(ref _stopped) == 0)
                        {
                            if (cmd.Metrics is { } committedMetrics)
                            {
                                LogUtteranceMetrics(committedMetrics, cmd.EndpointLatencyMs, cmd.SmartTurnProbe, resolvedUttId ?? cmd.UtteranceId);
                                UtteranceMetricsCommitted?.Invoke(committedMetrics);
                            }
                            SpeechStoppedWithContext?.Invoke(resolvedUttId ?? cmd.UtteranceId, stoppedPartial, cmd.EndpointLatencyMs, cmd.Metrics, cmd.SmartTurnProbe);
                            SpeechStopped?.Invoke(cmd.EndpointLatencyMs, cmd.Metrics, cmd.SmartTurnProbe);
                        }
                        lock (_stateLock)
                            StartPendingCommitSlotDeadlineLocked(commitToken);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && Volatile.Read(ref _stopped) == 0)
                    {
                        RemovePendingCommitEntryByToken(commitToken);
                        string? timedOutUid = resolvedUttId ?? cmd.UtteranceId;
                        ulong genSnap;
                        lock (_stateLock) genSnap = _connectionGeneration;
                        await HandleSocketClosedAsync(socket, generation, isError: true).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(timedOutUid) && Volatile.Read(ref _stopped) == 0)
                            AsrCommitTimedOut?.Invoke(timedOutUid, null, genSnap, (_nowProvider() - commitAt) * 1000.0);
                    }
                    catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
                    {
                        RemovePendingCommitEntryByToken(commitToken);
                        List<(string Uid, SpeechDiscardReason Reason)>? failDiscards = null;
                        lock (_stateLock)
                            QueueDiscardLocked(ref failDiscards, resolvedUttId ?? cmd.UtteranceId, SpeechDiscardReason.CommitFailed);
                        EmitDiscards(failDiscards);
                        if (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
                            return;
                        await HandleSocketClosedAsync(socket, generation, isError: true).ConfigureAwait(false);
                    }
                    catch
                    {
                        RemovePendingCommitEntryByToken(commitToken);
                        List<(string Uid, SpeechDiscardReason Reason)>? failDiscards = null;
                        lock (_stateLock)
                            QueueDiscardLocked(ref failDiscards, resolvedUttId ?? cmd.UtteranceId, SpeechDiscardReason.CommitFailed);
                        EmitDiscards(failDiscards);
                        throw;
                    }
                    break;
                }

                case OutboundCommandKind.ClearBuffer:
                    await ClearResidualAudioAsync(reader, cmd.Clear!, ct).ConfigureAwait(false);
                    break;
            }
        }
    }

    private async Task SendPreRollWithReconnectRetryAsync(VoiceOutbox outbox, string utteranceId, byte[] preRoll, double createdAt, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            lock (_stateLock)
                if (!outbox.OwnsStart(utteranceId) || _cancelledUtteranceIds.Contains(utteranceId) || Muted)
                    return;

            string connectTrigger = ConnectionState == VoiceConnectionState.Hibernating ||
                                    Volatile.Read(ref _connectCount) > 0
                ? "dormant_wake"
                : "first_audio";
            IVoiceSocketAdapter socket = await EnsureConnectedAsync(ct, connectTrigger).ConfigureAwait(false);
            long gen = 0;
            List<(string Uid, SpeechDiscardReason Reason)>? expiredDiscards = null;
            bool expiredAfterConnect = false;
            lock (_stateLock)
            {
                if (!outbox.OwnsStart(utteranceId) || _cancelledUtteranceIds.Contains(utteranceId) || Muted)
                    return;
                if (createdAt > 0.0 && _nowProvider() - createdAt > HandshakeTimeout.TotalSeconds)
                {
                    outbox.RemoveUtterance(utteranceId);
                    RetireUploadLocked(outbox, utteranceId, SpeechDiscardReason.Disconnected, ref expiredDiscards);
                    expiredAfterConnect = true;
                }
                else if (!ReferenceEquals(socket, GetOpenSocketLocked()))
                {
                    if (attempt == 0)
                        continue;
                    throw new WebSocketException("Speech connection closed before pre-roll.");
                }
                else
                {
                    gen = _socketGeneration;
                    _activeStreamingUtterance = new UtteranceContext(utteranceId, gen);
                    // PR #120 Round-2 P1: Register retrying UID on socket generation BEFORE send so BOTH
                    // ReceiveLoop and SendLoop HandleSocketClosedAsync exempt it during attempt==0 half-open recovery!
                    if (attempt == 0)
                    {
                        _retryingPreRollUid = utteranceId;
                        _retryingPreRollSocketGen = gen;
                    }
                    else
                    {
                        _retryingPreRollUid = null;
                        _retryingPreRollSocketGen = -1;
                    }
                }
            }
            if (expiredAfterConnect)
            {
                EmitDiscards(expiredDiscards);
                return;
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
                    if (!await AppendOwnedAudioAsync(socket, gen, utteranceId, slice, ct).ConfigureAwait(false))
                        break;
                }
                // PR #120 Round-3 P1: Verify socket generation and active utterance context inside the SAME
                // `_stateLock` BEFORE clearing `_retryingPreRollUid`! If ReceiveLoop closed the socket right
                // as the final pre-roll slice completed in the send buffer, ReceiveLoop exempted `utteranceId`
                // from discard while marking it cancelled — we MUST detect that atomically and retry on attempt 1!
                bool socketDiedDuringPreRoll = false;
                lock (_stateLock)
                {
                    if (string.Equals(_retryingPreRollUid, utteranceId, StringComparison.Ordinal))
                    {
                        _retryingPreRollUid = null;
                        _retryingPreRollSocketGen = -1;
                    }

                    if (attempt == 0 &&
                        !Muted &&
                        Volatile.Read(ref _stopped) == 0 &&
                        !ct.IsCancellationRequested)
                    {
                        bool sameOpenSocket =
                            _socketGeneration == gen &&
                            ReferenceEquals(_socket, socket) &&
                            socket.State == WebSocketState.Open;
                        bool locallyDiscarded = !outbox.OwnsStart(utteranceId);
                        // PR #120 Round-4 P1: Retry ONLY on confirmed connection loss (!sameOpenSocket) for an
                        // utterance that was NOT semantically discarded by VAD/mute (ShortBurst/FarField/Cleared)!
                        if (!sameOpenSocket && !locallyDiscarded)
                        {
                            socketDiedDuringPreRoll = true;
                            _cancelledUtteranceIds.Remove(utteranceId);
                        }
                    }
                }

                if (!socketDiedDuringPreRoll)
                    return;

                await HandleSocketClosedAsync(socket, gen, isError: true, excludeRetryingUid: utteranceId).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (!Muted && Volatile.Read(ref _stopped) == 0 && outbox.OwnsStart(utteranceId))
                        _cancelledUtteranceIds.Remove(utteranceId);
                }
                continue;
            }
            catch (Exception ex) when (attempt == 0 && ex is WebSocketException or IOException or ObjectDisposedException)
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
                    throw;
                // PR #120 Round-2 P1: Transparently recover once if an idle socket went half-open just before speech began,
                // keeping utteranceId exempted across BOTH ReceiveLoop and SendLoop teardown until attempt 1 completes!
                await HandleSocketClosedAsync(socket, gen, isError: true, excludeRetryingUid: utteranceId).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (string.Equals(_retryingPreRollUid, utteranceId, StringComparison.Ordinal))
                    {
                        _retryingPreRollUid = null;
                        _retryingPreRollSocketGen = -1;
                    }
                    if (!Muted && Volatile.Read(ref _stopped) == 0 && outbox.OwnsStart(utteranceId))
                        _cancelledUtteranceIds.Remove(utteranceId);
                }
            }
            catch
            {
                lock (_stateLock)
                {
                    if (string.Equals(_retryingPreRollUid, utteranceId, StringComparison.Ordinal))
                    {
                        _retryingPreRollUid = null;
                        _retryingPreRollSocketGen = -1;
                    }
                }
                await HandleSocketClosedAsync(socket, gen, isError: true).ConfigureAwait(false);
                throw;
            }
        }
    }

    private readonly record struct PendingHandshakeMetrics(
        string Trigger,
        double AuthMs,
        double WsOpenMs,
        double SessionUpdatedMs);

    private static double RoundStageMs(double seconds) =>
        Math.Round(Math.Max(0.0, seconds * 1000.0), 1, MidpointRounding.AwayFromZero);

    private async Task<IVoiceSocketAdapter> EnsureConnectedAsync(CancellationToken ct, string trigger = "connect")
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

            // The sender can see CloseReceived before the receive loop retires the old ACK ledger.
            IVoiceSocketAdapter? stale;
            long staleGeneration;
            lock (_stateLock)
            {
                stale = _socket;
                staleGeneration = _socketGeneration;
            }
            if (stale is not null)
                await HandleSocketClosedAsync(stale, staleGeneration, isError: true).ConfigureAwait(false);

            SetConnectionState(VoiceConnectionState.Connecting);

            double connectStart = _nowProvider();

            // Resolve auth headers BEFORE arming the 15s WebSocket HandshakeTimeout so interactive
            // Entra browser sign-in uses AzureConnection's 2-minute login window instead of being
            // silently cancelled mid-login by the socket handshake timer (Issue #2).
            IReadOnlyDictionary<string, string>? headers;
            try
            {
                headers = _headerProvider != null
                    ? await _headerProvider(ct).ConfigureAwait(false)
                    : null;
            }
            catch
            {
                if (Volatile.Read(ref _stopped) != 0 || ct.IsCancellationRequested)
                    SetConnectionState(VoiceConnectionState.Disconnected);
                else
                    SetConnectionState(VoiceConnectionState.Hibernating);
                throw;
            }

            double authEnd = _nowProvider();
            double authMs = RoundStageMs(authEnd - connectStart);

            IVoiceSocketAdapter? socket = null;
            double sessionCreatedAt;
            double sessionUpdatedAt;
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeCts.CancelAfter(HandshakeTimeout);
            var hToken = handshakeCts.Token;

            try
            {
                socket = _socketFactory();
                if (KeepalivePingOverrideForTesting is null && socket is ClientWebSocketAdapter cws)
                    cws.ConfigureKeepAlive(KeepalivePingInterval, KeepalivePingTimeout);

                await socket.ConnectAsync(_endpoint, headers, hToken).ConfigureAwait(false);
                Interlocked.Increment(ref _connectCount);

                (sessionCreatedAt, sessionUpdatedAt) = await PerformHandshakeAsync(socket, hToken).ConfigureAwait(false);
                hToken.ThrowIfCancellationRequested();
            }
            catch
            {
                if (socket is not null)
                {
                    try { await socket.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
                }
                if (Volatile.Read(ref _stopped) != 0 || ct.IsCancellationRequested)
                    SetConnectionState(VoiceConnectionState.Disconnected);
                else
                    SetConnectionState(VoiceConnectionState.Hibernating);
                throw;
            }

            double wsOpenMs = RoundStageMs(sessionCreatedAt - authEnd);
            double sessionUpdatedMs = RoundStageMs(sessionUpdatedAt - sessionCreatedAt);
            var handshakeMetrics = new PendingHandshakeMetrics(
                string.IsNullOrWhiteSpace(trigger) ? "connect" : trigger.Trim(),
                authMs,
                wsOpenMs,
                sessionUpdatedMs);

            // PR #33 Issue #28 race guard: if StopAsync/StopVoiceTranscriptionAsync ran while handshake was in flight,
            // immediately close/dispose the newly opened socket instead of leaking an open WebSocket or emitting .Ready.
            if (Volatile.Read(ref _stopped) != 0 || ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                try { await socket.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
                SetConnectionState(VoiceConnectionState.Disconnected);
                throw new OperationCanceledException(ct);
            }

            CancellationToken runLinkToken;
            lock (_stateLock)
                runLinkToken = _activeRunCts is { IsCancellationRequested: false } runCts ? runCts.Token : CancellationToken.None;
            var socketCts = runLinkToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(runLinkToken)
                : new CancellationTokenSource();
            long generation = 0;
            ulong wsGeneration = 0;
            bool stoppedBeforePublish = false;
            CancellationToken socketToken = CancellationToken.None;
            List<CancellationTokenSource>? staleReconnectCancels = null;
            lock (_stateLock)
            {
                if (Volatile.Read(ref _stopped) != 0 ||
                    Volatile.Read(ref _disposed) != 0 ||
                    ct.IsCancellationRequested ||
                    _activeRunCts is { IsCancellationRequested: true })
                {
                    stoppedBeforePublish = true;
                }
                else
                {
                    // Only cancel an older superseded stall-reconnect CTS (never self-cancel when called BY ScheduleStallReconnect!).
                    if (_stallReconnectCts is { } existingReconnect && existingReconnect.Token != ct)
                        CancelStallReconnectLocked(ref staleReconnectCancels);
                    _socket = socket;
                    _socketCts = socketCts;
                    // Codex R2 P1#2: Capture socketCts.Token BEFORE publishing Ready or invoking external callbacks
                    // so a synchronous DisconnectIfGenerationAsync inside TranscriptionConnected cannot dispose it first!
                    socketToken = socketCts.Token;
                    generation = ++_socketGeneration;
                    wsGeneration = AllocateConnectionGenerationLocked();
                }
            }
            CancelAllCts(staleReconnectCancels);

            if (stoppedBeforePublish)
            {
                socketCts.Dispose();
                try { await socket.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
                SetConnectionState(VoiceConnectionState.Disconnected);
                throw new OperationCanceledException(ct);
            }

            bool wonReady = SetConnectionState(
                VoiceConnectionState.Ready,
                closedGeneration: null,
                expectedConnection: wsGeneration,
                handshakeMetrics: handshakeMetrics,
                deferNotifications: true,
                out VoiceHandshakeTelemetry? publishedHandshake,
                out Action? deferredStateNotify);
            if (wonReady)
            {
                TouchActivity();
                try
                {
                    // PR #195 R1/R2/R3: Record transcription.connected telemetry BEFORE external subscriber
                    // callbacks and isolate every external callback so a throwing ConnectionStateChanged,
                    // DormancyChanged, TelemetrySink, or TranscriptionConnected subscriber can NEVER skip
                    // telemetry, discard the first spoken utterance on wake, or skip ReceiveLoopAsync init!
                    if (publishedHandshake is { } hs)
                    {
                        try
                        {
                            _telemetry.RecordEvent("transcription.connected", 0, new Dictionary<string, object?>
                            {
                                ["model"] = hs.Model,
                                ["vad"] = hs.Vad,
                                ["connect_trigger"] = hs.ConnectTrigger,
                                ["auth_ms"] = hs.AuthMs,
                                ["ws_open_ms"] = hs.WsOpenMs,
                                ["session_updated_ms"] = hs.SessionUpdatedMs,
                                ["buffered_pcm_ms"] = hs.BufferedPcmMs,
                                ["oldest_pcm_age_ms"] = hs.OldestPcmAgeMs,
                                ["connection_generation"] = hs.ConnectionGeneration
                            });
                        }
                        catch
                        {
                            // Telemetry sink failures must never abort live ASR startup or drop utterances.
                        }
                    }
                    if (deferredStateNotify is not null)
                    {
                        try { deferredStateNotify(); }
                        catch { /* Isolate external ConnectionStateChanged/DormancyChanged subscriber exceptions. */ }
                    }
                    if (Volatile.Read(ref _stopped) == 0 && !ct.IsCancellationRequested)
                    {
                        try { TranscriptionConnected?.Invoke(_speechModel, ActiveVadMode); }
                        catch { /* Isolate external TranscriptionConnected subscriber exceptions. */ }
                    }
                }
                finally
                {
                    bool shouldStartLoops;
                    lock (_stateLock)
                    {
                        shouldStartLoops = _socketGeneration == generation &&
                                           _activeConnectionGeneration == wsGeneration &&
                                           ReferenceEquals(_socket, socket) &&
                                           ConnectionState == VoiceConnectionState.Ready &&
                                           !socketToken.IsCancellationRequested;
                    }
                    if (shouldStartLoops)
                    {
                        Task receiveTask = Task.Run(() => ReceiveLoopAsync(socket, generation, wsGeneration, socketToken), CancellationToken.None);
                        lock (_stateLock)
                        {
                            if (_socketGeneration == generation && _activeConnectionGeneration == wsGeneration &&
                                ReferenceEquals(_socket, socket) && ConnectionState == VoiceConnectionState.Ready)
                            {
                                _receiveTask = receiveTask;
                                ScheduleSocketDormancyTimerLocked();
                                StartKeepalivePingLoopLocked(generation, wsGeneration);
                            }
                        }
                    }
                }
            }
            return socket;
        }
        finally
        {
            try { _socketGate.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task<(double SessionCreatedAt, double SessionUpdatedAt)> PerformHandshakeAsync(IVoiceSocketAdapter socket, CancellationToken ct)
    {
        string? createdText = await socket.ReceiveTextAsync(ct).ConfigureAwait(false)
            ?? throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely, "语音连接在握手阶段意外关闭。");

        using (var createdDoc = JsonDocument.Parse(createdText))
        {
            if (GetString(createdDoc.RootElement, "type") != "session.created")
                throw new AssistantException("语音服务握手异常，未收到 session.created。");
        }
        double sessionCreatedAt = _nowProvider();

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
                        transcription = new { model = _speechModel },
                        turn_detection = (object?)null
                    }
                }
            }
        });

        await socket.SendTextAsync(sessionUpdateJson, ct).ConfigureAwait(false);

        string? updatedText = await socket.ReceiveTextAsync(ct).ConfigureAwait(false)
            ?? throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely, "语音连接在等待 session.updated 时关闭。");

        using var updatedDoc = JsonDocument.Parse(updatedText);
        var root = updatedDoc.RootElement;
        string? type = GetString(root, "type");
        if (type is "error" or "session.closed" or "session.cancelled")
        {
            var errElem = GetProperty(root, "error");
            string? code = GetString(errElem, "code");
            string? msg = GetString(errElem, "message");
            string detail = string.Join(" ", new[] { code, msg }.Where(static s => !string.IsNullOrWhiteSpace(s))).Trim();
            if (detail.Length > 200)
                detail = detail[..200];
            string suffix = string.IsNullOrEmpty(detail)
                ? $"（model={_speechModel}）"
                : $"（model={_speechModel}: {detail}）";
            throw new AssistantException("语音服务拒绝了本次转写会话设置。" + suffix);
        }

        var settings = GetProperty(root, "session");
        var input = GetProperty(GetProperty(settings, "audio"), "input");
        var format = GetProperty(input, "format");
        var rate = GetProperty(format, "rate");

        if (type != "session.updated" ||
            GetString(settings, "type") != "transcription" ||
            GetString(GetProperty(input, "transcription"), "model") != _speechModel ||
            GetString(format, "type") != "audio/pcm" ||
            rate.ValueKind != JsonValueKind.Number ||
            !rate.TryGetInt32(out int hz) || hz != SampleRate ||
            GetProperty(input, "turn_detection").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            throw new AssistantException("语音服务未确认本次转写设置，未开启音频上传。");
        }
        return (sessionCreatedAt, _nowProvider());
    }

    private async Task ReceiveLoopAsync(IVoiceSocketAdapter socket, long generation, ulong wsGeneration, CancellationToken ct)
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

                bool sessionClosed = HandleServerMessage(raw, wsGeneration);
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
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // PR #188: Includes .NET 10 ManagedWebSocket KeepAliveTimeout aborts surfacing as OperationCanceledException
            // while ct is NOT cancelled -> silently degrades idle sockets to Hibernating via HandleSocketClosedAsync!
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

    private bool HandleServerMessage(string rawJson, ulong? eventGeneration = null)
    {
        if (Volatile.Read(ref _stopped) != 0)
            return false;

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;
        string? type = GetString(root, "type");
        if (string.IsNullOrEmpty(type))
            return false;

        // PR #114: Drop frames tagged with a stale or isolated WebSocket connectionGeneration!
        if (eventGeneration is { } incomingGen)
        {
            bool staleGen;
            ulong currentGen;
            lock (_stateLock)
            {
                currentGen = _connectionGeneration;
                staleGen = _activeConnectionGeneration is null || incomingGen != _activeConnectionGeneration.Value;
            }
            if (staleGen)
            {
                if (type == TranscriptPrefix + "completed")
                {
                    string? staleItemId = NormalizeItemId(GetString(root, "item_id"));
                    string staleRaw = GetString(root, "transcript") ?? string.Empty;
                    var staleFields = new Dictionary<string, object?>
                    {
                        ["reason"] = "stale_connection_generation",
                        ["event_connection_generation"] = incomingGen,
                        ["current_connection_generation"] = currentGen,
                        ["raw_length"] = staleRaw.Length
                    };
                    if (staleItemId is not null)
                    {
                        staleFields["item_id"] = staleItemId;
                        staleFields["utterance_id"] = staleItemId;
                    }
                    _telemetry.RecordEvent("voice.asr_stale_final_dropped", 0, staleFields);
                }
                return false;
            }
        }

        ManualBatch? inline = null;
        if (_turnDetectionMode == AzureTurnDetectionMode.ManualCommit)
        {
            lock (_stateLock)
                if (_manualSender.Thread == Environment.CurrentManagedThreadId)
                    inline = _manualSender.Batch;
        }

        if (type == "session.created")
        {
            TouchActivity();
            return false;
        }

        if (type == "session.updated")
        {
            TouchActivity();
            if (_turnDetectionMode == AzureTurnDetectionMode.ManualCommit)
                ObserveManualUpdate(eventGeneration, sent: false);
            else if (ConnectionState != VoiceConnectionState.Ready)
                PublishSessionReady();
            return false;
        }

        if (type is "session.closed" or "session.cancelled")
            return true;

        if (type == "input_audio_buffer.speech_started")
        {
            double now = _nowProvider();
            string utteranceId;
            List<(string Uid, SpeechDiscardReason Reason)>? startDiscards = null;
            lock (_stateLock)
            {
                if (IsEventGenerationStaleLocked(eventGeneration) || IsDirectManualLocked ||
                    _hybridVad is { IsDiscardingInterruptedSpeech: true })
                    return false;
                utteranceId = _telemetry.AllocateUtteranceId();
                if (_activeDirectCapture is { } previous)
                    QueueDiscardLocked(ref startDiscards, previous.Uid, SpeechDiscardReason.Cleared);
                _serverVadSpeechActive = true;
                _activeDirectCapture = new(utteranceId);
                _activeShadow.Reset();
                _activeShadow.OnsetItemId = NormalizeItemId(GetString(root, "item_id"));
                _activeShadow.RecordVoicedFrame(now);
                CancelDirectDormancyTimerLocked();
            }
            EmitDiscards(startDiscards);
            TouchActivity();
            if (Volatile.Read(ref _stopped) == 0)
            {
                SpeechStarted?.Invoke(utteranceId);
                TranscriptReceived?.Invoke(new VoiceTranscriptEvent(
                    utteranceId,
                    string.Empty,
                    IsFinal: false,
                    IsSpeechStart: true,
                    Kind: VoiceTranscriptEventKind.SpeechStarted));
            }
            return false;
        }

        if (type == "input_audio_buffer.speech_stopped")
        {
            double now = _nowProvider();
            string? rawServerItemId = NormalizeItemId(GetString(root, "item_id"));
            string utteranceId;
            string stoppedPartial;
            List<CancellationTokenSource>? evictedCts = null;
            lock (_stateLock)
            {
                if (IsEventGenerationStaleLocked(eventGeneration) || IsDirectManualLocked ||
                    _hybridVad is { IsDiscardingInterruptedSpeech: true })
                    return false;
                _serverVadSpeechActive = false;
                if (_turnDetectionMode == AzureTurnDetectionMode.ServerVad)
                {
                    // P1 #5 + R2 P1 #2: Advance _directBufferResetEpoch at the exact server-VAD consumption
                    // boundary so in-flight appends never add consumed bytes back and late ACKs never clobber B!
                    ResetDirectBufferBytesLocked(resetServerVadStopCount: false);
                    _serverVadConsumedBySpeechStoppedCount++;
                }
                string? canonicalUid = _activeDirectCapture?.Uid;
                _activeDirectCapture = null;
                string? serverItemId = rawServerItemId ?? _activeShadow.LatestItemId;
                utteranceId = !string.IsNullOrWhiteSpace(canonicalUid)
                    ? canonicalUid
                    : AllocateShadowUtteranceIdLocked(serverItemId);
                if (!string.IsNullOrWhiteSpace(serverItemId))
                    StoreUtteranceAliasLocked(serverItemId, utteranceId);
                _lastSpeechStoppedItemId = utteranceId;
                if (_turnDetectionMode != AzureTurnDetectionMode.ClientEnergyVad || _activeShadow.HasData)
                {
                    _activeShadow.CheckPartialStability(now, _activeShadow.WallSilenceMs(now));
                    PartialASRShadowSnapshot snapshot = _activeShadow.MakePreCommitSnapshotAndReset().WithCommitTimestamp(now);
                    stoppedPartial = (snapshot.EffectiveStoppedLatestPartial ?? string.Empty).Trim();
                    StoreStoppedPartialLocked(utteranceId, stoppedPartial);
                    Guid svToken = Guid.NewGuid();
                    RegisterPendingCommitSlotLocked(
                        svToken,
                        new CommittedTurnContext(utteranceId, null, snapshot),
                        preboundItemId: rawServerItemId,
                        commitAt: now,
                        commitReason: "server_vad",
                        ref evictedCts,
                        armDeadlineImmediately: true);
                }
                else
                {
                    stoppedPartial = string.Empty;
                    StoreStoppedPartialLocked(utteranceId, string.Empty);
                }
                if (_outboundSenderOverride is not null && ConnectionState == VoiceConnectionState.Ready && !IsLocalVadSpeakingLocked())
                    ResetDirectDormancyTimerLocked();
            }
            CancelAllCts(evictedCts);
            TouchActivity();
            if (Volatile.Read(ref _stopped) == 0)
            {
                SpeechStoppedWithContext?.Invoke(utteranceId, stoppedPartial, null, null, null);
                SpeechStopped?.Invoke(null, null, null);
            }
            return false;
        }

        if (type == "error")
        {
            var (errCode, errMsg) = ExtractErrorInfo(root, "Azure transcription error");
            if (IsCommitError(errCode, errMsg))
            {
                string? failedUtteranceId = null;
                List<CancellationTokenSource>? toCancel = null;
                List<(string Uid, SpeechDiscardReason Reason)>? errDiscards = null;
                ChainTerminalEmission? chainErrTerminal = null;
                bool handledByChain = false;
                lock (_stateLock)
                {
                    if (IsEventGenerationStaleLocked(eventGeneration))
                        return false;
                    // PR #125 R1 P1 #1: Consume leading suppressed unbound commit placeholder BEFORE popping a live slot!
                    if (TryConsumeLeadingSuppressedUnboundCommitLocked())
                        return false;
                    _timedOutCommitRecords.RemoveAll(static r => r.BoundItemId is null);
                    var removed = RemoveOldestPendingCommitSlotLocked(unboundOnly: true, ref toCancel)
                        ?? RemoveOldestPendingCommitSlotLocked(unboundOnly: false, ref toCancel);
                    if (removed is not null)
                    {
                        failedUtteranceId = removed.Context.UtteranceId;
                        handledByChain = TryResolveContinuationSegmentLocked(
                            removed.Token,
                            ContinuationSegment.Failed(errCode, errMsg, removed.BoundItemId),
                            ref errDiscards,
                            out chainErrTerminal);
                    }
                    SettleLiveCommitLocked(removed);
                    if (!handledByChain)
                        QueueDiscardLocked(ref errDiscards, failedUtteranceId, SpeechDiscardReason.ServerError);
                    _lastSpeechStoppedMetrics = null;
                }
                CancelAllCts(toCancel);
                if (inline is null) PublishCommitError();
                else inline.Defer(PublishCommitError, failedUtteranceId);
                return false;

                void PublishCommitError()
                {
                    EmitDiscards(errDiscards);
                    if (chainErrTerminal is { } ce)
                        EmitChainTerminalOutcome(ce);
                    else if (!handledByChain && Volatile.Read(ref _stopped) == 0)
                        TranscriptionErrorReceived?.Invoke(errCode, errMsg, failedUtteranceId);
                }
            }
            if (inline is not null)
                inline.Defer(() => TranscriptionErrorReceived?.Invoke(errCode, errMsg, null));
            else if (Volatile.Read(ref _stopped) == 0)
                TranscriptionErrorReceived?.Invoke(errCode, errMsg, null);
            return true;
        }

        if (type == "input_audio_buffer.cleared")
        {
            lock (_stateLock)
            {
                if (eventGeneration.HasValue && !IsEventGenerationStaleLocked(eventGeneration) &&
                    _activeOutbox?.PendingClear is { Sent: true } clear && clear.Generation == _socketGeneration)
                    clear.Acknowledged.TrySetResult();
            }
            return false;
        }

        if (type == "input_audio_buffer.committed")
        {
            string? itemId = NormalizeItemId(GetString(root, "item_id"));
            if (itemId is null)
                return false;

            List<CancellationTokenSource>? evictedCts = null;
            lock (_stateLock)
            {
                if (IsEventGenerationStaleLocked(eventGeneration) ||
                    (IsDirectManualLocked && (IsStaleCommittedItemIdLocked(itemId) ||
                        !_pendingCommitSlots.Any(slot => slot.BoundItemId is null))) ||
                    (_hybridVad is { IsDiscardingInterruptedSpeech: true } && _pendingCommitSlots.Count == 0))
                    return false;
                bool isKnownOrDuplicateItemId =
                    _committedItemIds.Contains(itemId) ||
                    _completedItemIds.Contains(itemId) ||
                    _recentlyFinishedItemIds.Contains(itemId) ||
                    _suppressedItemIds.Contains(itemId) ||
                    _timedOutItemIds.Contains(itemId);
                CommittedTurnContext? boundContext = RecordCommittedItemIdLocked(itemId, ref evictedCts);
                if (_turnDetectionMode == AzureTurnDetectionMode.ServerVad && !isKnownOrDuplicateItemId)
                {
                    if (_serverVadConsumedBySpeechStoppedCount > 0)
                        _serverVadConsumedBySpeechStoppedCount--;
                    else if (boundContext is null)
                        ResetDirectBufferBytesLocked();
                }

                if (Volatile.Read(ref _running) != 0 && _outboundSenderOverride is null && !IsHybridPredictorLiveMode)
                {
                    // The commit slot is the only FIFO. A duplicate ACK resolves to the same live context.
                    if (boundContext?.Live is { ServerCommitted: false } ctx)
                    {
                        if (!string.IsNullOrWhiteSpace(ctx.ItemId) && ctx.ItemId != itemId)
                            _byItemId.Remove(ctx.ItemId);
                        ctx.ItemId = itemId;
                        ctx.ServerCommitted = true;
                        ctx.Metrics ??= boundContext.Metrics;
                        if (!ctx.Cancelled && !ctx.Finalized)
                            _byItemId[itemId] = ctx;
                        else
                            _completedItemIds.Add(itemId);
                    }
                    else if (boundContext is null && !_byItemId.ContainsKey(itemId))
                        _completedItemIds.Add(itemId);
                }
            }
            CancelAllCts(evictedCts);
            return false;
        }

        if (!type.StartsWith(TranscriptPrefix, StringComparison.Ordinal))
            return false;

        string? eventItemId = NormalizeItemId(GetString(root, "item_id"));
        bool hasError = GetProperty(root, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

        VoiceTranscriptEvent? toEmit = null;
        (string Text, string? ItemId, SpeechUtteranceMetrics? Metrics, bool EmitMetricsBrakePath)? intermediateToEmit = null;
        (string Text, string? ItemId, SpeechUtteranceMetrics? Metrics, bool EmitMetricsBrakePath)? deltaToEmit = null;
        (string Text, string? ItemId, SpeechUtteranceMetrics? Metrics)? stablePartialToEmit = null;
        (string ItemId, string Transcript, SpeechUtteranceMetrics? Metrics)? completedToEmit = null;
        (string? Code, string Message, string? ItemId)? errorToEmit = null;
        List<(string Uid, SpeechDiscardReason Reason)>? serverDiscards = null;
        PartialASRShadowEvaluation? shadowEvalToEmit = null;
        PartialClauseTimelineEvaluation? clauseTimelineToEmit = null;
        string? shadowEvalUtteranceId = null;
        int? emptyCompletedRawLength = null;
        int repairedCharacters = 0;
        TaskCompletionSource? completedToSignal = null;
        Dictionary<string, object?>? staleDropTelemetry = null;
        List<CancellationTokenSource>? deadlineCancels = null;
        ChainTerminalEmission? chainTerminalToEmit = null;
        bool shouldIsolateTaintedDormancy = false;

        bool skippedStaleTranscript = false;
        string? manualTerminalUid = null;
        lock (_stateLock)
        {
            if (Volatile.Read(ref _stopped) != 0)
                return false;

            // PR #114 Round-1 P1 #3: Re-verify eventGeneration inside the exact mutating critical section (zero TOCTOU!).
            if (IsEventGenerationStaleLocked(eventGeneration))
            {
                skippedStaleTranscript = true;
                if (type == TranscriptPrefix + "completed")
                {
                    string staleRaw = GetString(root, "transcript") ?? string.Empty;
                    staleDropTelemetry = new Dictionary<string, object?>
                    {
                        ["reason"] = "stale_connection_generation",
                        ["event_connection_generation"] = eventGeneration!.Value,
                        ["current_connection_generation"] = _connectionGeneration,
                        ["raw_length"] = staleRaw.Length
                    };
                    if (eventItemId is not null)
                    {
                        staleDropTelemetry["item_id"] = eventItemId;
                        staleDropTelemetry["utterance_id"] = eventItemId;
                    }
                }
            }

            if (_hybridVad is { IsDiscardingInterruptedSpeech: true } && _pendingCommitSlots.Count == 0)
                return false;
            if (IsDirectManualLocked)
            {
                if (type is TranscriptPrefix + "completed" or TranscriptPrefix + "failed" or TranscriptPrefix + "cancelled")
                {
                    if (eventItemId is null ||
                        _pendingCommitSlots.FirstOrDefault(slot => slot.BoundItemId == eventItemId) is not { } owned)
                        return false;
                    manualTerminalUid = owned.Context.UtteranceId;
                }
                if (_pendingCommitSlots.Count == 0 &&
                    (!_manualAudioSent || type is not (TranscriptPrefix + "delta" or TranscriptPrefix + "intermediate")))
                    return false;
            }
            if (_activeOutbox?.PendingClear is not null &&
                type is TranscriptPrefix + "delta" or TranscriptPrefix + "intermediate")
                return false;
            if (!skippedStaleTranscript)
            {
            TouchActivity();
            switch (type)
            {
                case TranscriptPrefix + "delta":
                {
                    if (hasError) break;
                    string delta = CleanTranscript(GetString(root, "delta") ?? GetString(root, "transcript"), out repairedCharacters);
                    if (string.IsNullOrEmpty(delta)) break;

                    if (ShouldDropStalePartialEventLocked(eventItemId))
                        break;

                    bool belongsToOlderPendingCommit = IsPartialBelongingToOlderPendingCommitLocked(eventItemId);
                    bool suppressBrakeAndMetrics = belongsToOlderPendingCommit ||
                                                   (string.IsNullOrWhiteSpace(eventItemId) && HasAnyOlderPendingCommitSlotLocked());

                    if (IsShadowTrackingActiveLocked() && !IsStaleCommittedItemIdLocked(eventItemId) && !belongsToOlderPendingCommit)
                    {
                        double now = _nowProvider();
                        BindLivePartialLocked(eventItemId);
                        string? newlyStable = _activeShadow.RecordDelta(delta, eventItemId, now, CurrentTrailingSilenceMsForShadowLocked(now));
                        if (newlyStable is not null)
                            stablePartialToEmit = TryBuildStablePartialEmissionLocked(newlyStable, eventItemId ?? _activeShadow.LatestItemId);
                    }

                    // PR #120 Round-2/3 P1: Ambiguous/older/anonymous-when-multiple partials MUST NEVER borrow newer
                    // utterance B's live RMS OR pass null metrics into the partial-brake path!
                    SpeechUtteranceMetrics? deltaMetrics = suppressBrakeAndMetrics ? null : CurrentPartialMetricsLocked();
                    deltaToEmit = (delta, eventItemId, deltaMetrics, !suppressBrakeAndMetrics);

                    UtteranceContext? ctx = ResolveUtteranceLocked(eventItemId, bindIfActive: !belongsToOlderPendingCommit);
                    if (ctx != null && !ctx.Cancelled && !ctx.Finalized &&
                        ctx.PartialBuffer.ConfirmedPrefix.Length + delta.Length <= MaxTranscriptChars)
                    {
                        string combined = ctx.PartialBuffer.ApplyDelta(delta);
                        toEmit = new VoiceTranscriptEvent(
                            ctx.UtteranceId,
                            combined,
                            IsFinal: false,
                            UtteranceMetrics: deltaMetrics,
                            ItemId: eventItemId,
                            Kind: VoiceTranscriptEventKind.Delta,
                            RawFragment: delta);
                    }
                    break;
                }

                case TranscriptPrefix + "intermediate":
                {
                    if (hasError) break;
                    if (!TryParseIntermediateText(root, out string intermediateText, out repairedCharacters))
                        break;

                    if (ShouldDropStalePartialEventLocked(eventItemId))
                        break;

                    bool belongsToOlderPendingCommit = IsPartialBelongingToOlderPendingCommitLocked(eventItemId);
                    bool suppressBrakeAndMetrics = belongsToOlderPendingCommit ||
                                                   (string.IsNullOrWhiteSpace(eventItemId) && HasAnyOlderPendingCommitSlotLocked());

                    if (IsShadowTrackingActiveLocked() && !IsStaleCommittedItemIdLocked(eventItemId) && !belongsToOlderPendingCommit)
                    {
                        double now = _nowProvider();
                        BindLivePartialLocked(eventItemId);
                        string? newlyStable = _activeShadow.RecordIntermediate(intermediateText, eventItemId, now, CurrentTrailingSilenceMsForShadowLocked(now));
                        if (newlyStable is not null)
                            stablePartialToEmit = TryBuildStablePartialEmissionLocked(newlyStable, eventItemId ?? _activeShadow.LatestItemId);
                    }

                    SpeechUtteranceMetrics? interMetrics = suppressBrakeAndMetrics ? null : CurrentPartialMetricsLocked();
                    intermediateToEmit = (intermediateText, eventItemId, interMetrics, !suppressBrakeAndMetrics);

                    UtteranceContext? ctx = ResolveUtteranceLocked(eventItemId, bindIfActive: !belongsToOlderPendingCommit);
                    if (ctx != null && !ctx.Cancelled && !ctx.Finalized)
                    {
                        string provisional = ctx.PartialBuffer.ConfirmedPrefix + intermediateText;
                        if (provisional.Length <= MaxTranscriptChars)
                        {
                            ctx.PartialBuffer.ApplyIntermediate(intermediateText);
                            toEmit = new VoiceTranscriptEvent(
                                ctx.UtteranceId,
                                provisional,
                                IsFinal: false,
                                UtteranceMetrics: interMetrics,
                                ItemId: eventItemId,
                                Kind: VoiceTranscriptEventKind.IntermediateHypothesis,
                                RawFragment: intermediateText);
                        }
                    }
                    break;
                }

                case TranscriptPrefix + "completed":
                {
                    // PR #48 P1 fix: never unconditionally clear _serverVadSpeechActive here;
                    // an overlapping Server VAD utterance may already be speaking.
                    double completedAt = _nowProvider();
                    string rawTranscriptCheck = GetString(root, "transcript") ?? string.Empty;

                    // PR #114: Quarantine & drop late Finals belonging to already-timed-out utterances!
                    if (DropStaleCompletedIfTimedOutLocked(eventItemId, rawTranscriptCheck, completedAt, out staleDropTelemetry))
                    {
                        if (eventItemId is not null && _byItemId.Remove(eventItemId, out var staleCtx))
                        {
                            staleCtx.Finalized = true;
                            completedToSignal = staleCtx.CompletedTcs;
                        }
                        if (_outboundSenderOverride is not null &&
                            ConnectionState == VoiceConnectionState.Ready &&
                            !IsLocalVadSpeakingLocked() &&
                            !_serverVadSpeechActive)
                        {
                            ResetDirectDormancyTimerLocked();
                        }
                        break;
                    }

                    // PR #125 R1 P1 #2: Deduplicate suppressed & already-completed explicit itemIds BEFORE ANY
                    // slot/index mutation so a duplicate segment-1 Final NEVER pops segment 2's unbound slot!
                    if (eventItemId is not null &&
                        (_suppressedItemIds.Contains(eventItemId) || _completedItemIds.Contains(eventItemId)))
                    {
                        RemoveCommittedItemIdLocked(eventItemId);
                        RecordFinishedItemIdLocked(eventItemId);
                        if (_outboundSenderOverride is not null &&
                            ConnectionState == VoiceConnectionState.Ready &&
                            !IsLocalVadSpeakingLocked() &&
                            !_serverVadSpeechActive)
                        {
                            ResetDirectDormancyTimerLocked();
                        }
                        shouldIsolateTaintedDormancy = ShouldIsolateTaintedGenerationIntoDormancyLocked();
                        break;
                    }

                    bool liveAudioLoopMode = Volatile.Read(ref _running) != 0 && _outboundSenderOverride is null && !IsHybridPredictorLiveMode;

                    if (liveAudioLoopMode)
                    {
                        if (eventItemId is null)
                            break;

                        if (_completedItemIds.Contains(eventItemId))
                            break;

                        if (!_byItemId.TryGetValue(eventItemId, out var ctx) || !ctx.ServerCommitted)
                            break;

                        var (_, matchedSlot) = ConsumeCompletedItemLocked(root, ref deadlineCancels);
                        var turnContext = matchedSlot?.Context;
                        _consecutiveCommitTimeouts = 0;
                        _timedOutCommitRecords.RemoveAll(static r => r.BoundItemId is null);
                        _completedItemIds.Add(eventItemId);
                        RecordFinishedItemIdLocked(eventItemId);
                        _byItemId.Remove(eventItemId);

                        if (turnContext is null && !IsLocalVadSpeakingLocked() && !_serverVadSpeechActive)
                            _activeShadow.Reset();

                        if (ctx.Finalized)
                            break;

                        ctx.Finalized = true;
                        completedToSignal = ctx.CompletedTcs;
                        _inFlightFinalDeliveries.Add(ctx.CompletedTcs.Task);

                        if (ctx.Cancelled || !ctx.ServerCommitted || hasError)
                        {
                            if (hasError && !ctx.Cancelled)
                                QueueDiscardLocked(ref serverDiscards, ctx.UtteranceId, SpeechDiscardReason.ServerError);
                            break;
                        }

                        var statusElem = GetProperty(root, "status");
                        if (statusElem.ValueKind != JsonValueKind.Undefined && GetString(root, "status") != "completed")
                        {
                            QueueDiscardLocked(ref serverDiscards, ctx.UtteranceId, SpeechDiscardReason.ServerError);
                            break;
                        }

                        MarkUtteranceCompletedLocked(ctx.UtteranceId);

                        SpeechUtteranceMetrics? resolvedMetrics = turnContext?.Metrics ?? ctx.Metrics;
                        if (resolvedMetrics is null && _lastSpeechStoppedMetrics is not null)
                        {
                            resolvedMetrics = _lastSpeechStoppedMetrics;
                            _lastSpeechStoppedMetrics = null;
                        }

                        string transcript = CleanTranscript(rawTranscriptCheck, out repairedCharacters);
                        if (repairedCharacters != 0 && resolvedMetrics is not null)
                            resolvedMetrics = resolvedMetrics with { TranscriptRepaired = true };
                        StoreUtteranceAliasLocked(eventItemId, ctx.UtteranceId);
                        if (string.IsNullOrWhiteSpace(transcript))
                        {
                            emptyCompletedRawLength = rawTranscriptCheck.Length;
                            completedToEmit = (eventItemId, string.Empty, resolvedMetrics);
                            break;
                        }

                        string trimmed = transcript.Trim();
                        if (trimmed.Length == 0 || trimmed.Length > MaxTranscriptChars)
                            break;

                        if (turnContext?.ShadowSnapshot is { } shadowSnapshot)
                        {
                            shadowEvalToEmit = PartialASRShadowEvaluator.Evaluate(shadowSnapshot, trimmed, completedAt);
                            clauseTimelineToEmit = PartialASRShadowEvaluator.EvaluateClauseTimeline(shadowSnapshot, trimmed, completedAt);
                            shadowEvalUtteranceId = !string.IsNullOrEmpty(ctx.UtteranceId) ? ctx.UtteranceId : eventItemId;
                        }

                        completedToEmit = (eventItemId, trimmed, resolvedMetrics);
                        toEmit = new VoiceTranscriptEvent(
                            ctx.UtteranceId,
                            trimmed,
                            IsFinal: true,
                            UtteranceMetrics: resolvedMetrics,
                            ItemId: eventItemId,
                            Kind: VoiceTranscriptEventKind.Completed);
                    }
                    else
                    {
                        ulong? suppressedSeq = OldestSuppressedSequenceForCurrentGenerationLocked();
                        var (resolvedItemId, matchedSlot) = ConsumeCompletedItemLocked(
                            root,
                            ref deadlineCancels,
                            maxFallbackSequenceExclusive: suppressedSeq);

                        if (matchedSlot is null && suppressedSeq is not null)
                        {
                            // PR #125 R2/R3: On a generation tainted by an unacknowledged suppressed/muted commit,
                            // any completed event failing exact bound-itemID correlation and not matching an older
                            // pre-suppression slot belongs to the suppressed commit — drop cleanly!
                            if (!string.IsNullOrEmpty(resolvedItemId))
                            {
                                RecordFinishedItemIdLocked(resolvedItemId);
                                RecordSuppressedItemIdLocked(resolvedItemId);
                            }
                            shouldIsolateTaintedDormancy = ShouldIsolateTaintedGenerationIntoDormancyLocked();
                            if (!shouldIsolateTaintedDormancy &&
                                _outboundSenderOverride is not null &&
                                ConnectionState == VoiceConnectionState.Ready &&
                                !IsLocalVadSpeakingLocked() &&
                                !_serverVadSpeechActive)
                            {
                                ResetDirectDormancyTimerLocked();
                            }
                            break;
                        }

                        var turnContext = matchedSlot?.Context;
                        _consecutiveCommitTimeouts = 0;
                        _timedOutCommitRecords.RemoveAll(static r => r.BoundItemId is null);
                        if (!string.IsNullOrEmpty(resolvedItemId))
                        {
                            if (_completedItemIds.Contains(resolvedItemId))
                                break;
                            _completedItemIds.Add(resolvedItemId);
                            RecordFinishedItemIdLocked(resolvedItemId);
                        }

                        if (turnContext is null && !IsLocalVadSpeakingLocked() && !_serverVadSpeechActive)
                            _activeShadow.Reset();

                        if (!hasError)
                        {
                            var statusElem = GetProperty(root, "status");
                            bool statusOk = statusElem.ValueKind == JsonValueKind.Undefined || GetString(root, "status") == "completed";
                            if (statusOk)
                            {
                                SpeechUtteranceMetrics? resolvedMetrics = turnContext?.Metrics;
                                if (resolvedMetrics is null && _lastSpeechStoppedMetrics is not null)
                                {
                                    resolvedMetrics = _lastSpeechStoppedMetrics;
                                    _lastSpeechStoppedMetrics = null;
                                }

                                string trimmed = CleanTranscript(rawTranscriptCheck, out repairedCharacters).Trim();
                                if (repairedCharacters != 0 && resolvedMetrics is not null)
                                    resolvedMetrics = resolvedMetrics with { TranscriptRepaired = true };
                                if (trimmed.Length > 0 && trimmed.Length <= MaxTranscriptChars &&
                                    turnContext?.ShadowSnapshot is { } shadowSnapshot)
                                {
                                    shadowEvalToEmit = PartialASRShadowEvaluator.Evaluate(shadowSnapshot, trimmed, completedAt);
                                    clauseTimelineToEmit = PartialASRShadowEvaluator.EvaluateClauseTimeline(shadowSnapshot, trimmed, completedAt);
                                    shadowEvalUtteranceId = !string.IsNullOrWhiteSpace(turnContext.UtteranceId)
                                        ? turnContext.UtteranceId
                                        : resolvedItemId;
                                }

                                // PR #125: Route continuation chain segment completion through unified ledger!
                                if (matchedSlot is not null &&
                                    TryResolveContinuationSegmentLocked(
                                        matchedSlot.Token,
                                        ContinuationSegment.Ready(
                                            resolvedItemId,
                                            matchedSlot.Commit.UtteranceId,
                                            trimmed.Length <= MaxTranscriptChars ? trimmed : string.Empty,
                                            resolvedMetrics, repairedCharacters != 0),
                                        ref serverDiscards,
                                        out chainTerminalToEmit))
                                {
                                    shouldIsolateTaintedDormancy = ShouldIsolateTaintedGenerationIntoDormancyLocked();
                                    if (!shouldIsolateTaintedDormancy &&
                                        _outboundSenderOverride is not null &&
                                        ConnectionState == VoiceConnectionState.Ready &&
                                        !IsLocalVadSpeakingLocked() &&
                                        !_serverVadSpeechActive)
                                    {
                                        ResetDirectDormancyTimerLocked();
                                    }
                                    break;
                                }

                                // PR #125 R1 P1 #2: While any Hybrid continuation chain is active/pending, never let an
                                // unmatched/orphan Final bypass the chain and emit independently!
                                if (matchedSlot is null && _continuationChains.Count > 0)
                                    break;

                                MarkUtteranceCompletedLocked(turnContext?.UtteranceId ?? resolvedItemId);
                                if (trimmed.Length > 0 && trimmed.Length <= MaxTranscriptChars)
                                {
                                    string canonicalUid = !string.IsNullOrWhiteSpace(turnContext?.UtteranceId)
                                        ? turnContext.UtteranceId
                                        : (resolvedItemId.Length > 0 ? resolvedItemId : _telemetry.AllocateUtteranceId());
                                    if (resolvedItemId.Length > 0)
                                        StoreUtteranceAliasLocked(resolvedItemId, canonicalUid);

                                    completedToEmit = (resolvedItemId, trimmed, resolvedMetrics);
                                    toEmit = new VoiceTranscriptEvent(
                                        canonicalUid,
                                        trimmed,
                                        IsFinal: true,
                                        UtteranceMetrics: resolvedMetrics,
                                        ItemId: resolvedItemId,
                                        Kind: VoiceTranscriptEventKind.Completed);
                                }
                                else if (trimmed.Length == 0)
                                {
                                    emptyCompletedRawLength = rawTranscriptCheck.Length;
                                    completedToEmit = (resolvedItemId, string.Empty, resolvedMetrics);
                                }
                            }
                            else
                            {
                                bool chainFailed = matchedSlot is not null &&
                                    TryResolveContinuationSegmentLocked(
                                        matchedSlot.Token,
                                        ContinuationSegment.Failed("status_not_completed", "Transcription status not completed", resolvedItemId),
                                        ref serverDiscards,
                                        out chainTerminalToEmit);
                                if (!chainFailed)
                                    QueueDiscardLocked(ref serverDiscards, turnContext?.UtteranceId ?? resolvedItemId, SpeechDiscardReason.ServerError);
                            }
                        }
                        else
                        {
                            var (errCode, errMsg) = ExtractErrorInfo(root, "Transcription failed");
                            bool chainFailed = matchedSlot is not null &&
                                TryResolveContinuationSegmentLocked(
                                    matchedSlot.Token,
                                    ContinuationSegment.Failed(errCode, errMsg, resolvedItemId),
                                    ref serverDiscards,
                                    out chainTerminalToEmit);
                            if (!chainFailed)
                                QueueDiscardLocked(ref serverDiscards, turnContext?.UtteranceId ?? resolvedItemId, SpeechDiscardReason.ServerError);
                        }

                        shouldIsolateTaintedDormancy = ShouldIsolateTaintedGenerationIntoDormancyLocked();
                        if (!shouldIsolateTaintedDormancy &&
                            _outboundSenderOverride is not null &&
                            ConnectionState == VoiceConnectionState.Ready &&
                            !IsLocalVadSpeakingLocked() &&
                            !_serverVadSpeechActive)
                        {
                            ResetDirectDormancyTimerLocked();
                        }
                    }
                    break;
                }

                case TranscriptPrefix + "failed":
                case TranscriptPrefix + "cancelled":
                {
                    if (eventItemId is not null &&
                        (_suppressedItemIds.Contains(eventItemId) || _completedItemIds.Contains(eventItemId)))
                    {
                        RemoveCommittedItemIdLocked(eventItemId);
                        RecordFinishedItemIdLocked(eventItemId);
                        shouldIsolateTaintedDormancy = ShouldIsolateTaintedGenerationIntoDormancyLocked();
                        break;
                    }

                    if (ConsumeTimedOutRecordIfMatchingLocked(eventItemId) is not null)
                    {
                        if (eventItemId is not null)
                        {
                            RemoveCommittedItemIdLocked(eventItemId);
                            RecordFinishedItemIdLocked(eventItemId);
                            if (_byItemId.Remove(eventItemId, out var staleFailCtx))
                            {
                                staleFailCtx.Finalized = true;
                                completedToSignal = staleFailCtx.CompletedTcs;
                            }
                        }
                        break;
                    }

                    ulong? suppressedSeq = OldestSuppressedSequenceForCurrentGenerationLocked();
                    PendingCommitSlot? removedSlot = null;
                    string? failedSlotUid = null;
                    if (eventItemId is not null)
                    {
                        _completedItemIds.Add(eventItemId);
                        RemoveCommittedItemIdLocked(eventItemId);
                        RecordFinishedItemIdLocked(eventItemId);
                        removedSlot = RemovePendingCommitSlotLocked(
                            eventItemId,
                            fallbackUnboundOldest: true,
                            ref deadlineCancels,
                            maxFallbackSequenceExclusive: suppressedSeq);
                        if (removedSlot is not null)
                            failedSlotUid = removedSlot.Context.UtteranceId;

                        if (_byItemId.Remove(eventItemId, out var ctx))
                        {
                            failedSlotUid ??= ctx.UtteranceId;
                            ctx.Finalized = true;
                            completedToSignal = ctx.CompletedTcs;
                        }
                    }
                    else
                    {
                        removedSlot = RemoveOldestPendingCommitSlotLocked(
                            unboundOnly: false,
                            ref deadlineCancels,
                            maxSequenceExclusive: suppressedSeq);
                        if (removedSlot is not null)
                            failedSlotUid = removedSlot.Context.UtteranceId;
                    }

                    if (removedSlot is null && suppressedSeq is not null)
                    {
                        if (eventItemId is not null)
                            RecordSuppressedItemIdLocked(eventItemId);
                        shouldIsolateTaintedDormancy = ShouldIsolateTaintedGenerationIntoDormancyLocked();
                        break;
                    }

                    if (removedSlot is null && !IsLocalVadSpeakingLocked() && !_serverVadSpeechActive)
                        _activeShadow.Reset();

                    var (errCode, errMsg) = ExtractErrorInfo(root, "Transcription failed");
                    if (removedSlot is not null &&
                        TryResolveContinuationSegmentLocked(
                            removedSlot.Token,
                            ContinuationSegment.Failed(errCode, errMsg, eventItemId),
                            ref serverDiscards,
                            out chainTerminalToEmit))
                    {
                        shouldIsolateTaintedDormancy = ShouldIsolateTaintedGenerationIntoDormancyLocked();
                        break;
                    }

                    SettleLiveCommitLocked(removedSlot);
                    if (failedSlotUid is not null)
                        QueueDiscardLocked(ref serverDiscards, failedSlotUid, SpeechDiscardReason.ServerError);

                    errorToEmit = (errCode, errMsg, eventItemId);
                    break;
                }
            }
            }
        }

        CancelAllCts(deadlineCancels);
        if (repairedCharacters != 0)
            _telemetry.RecordEvent("voice.asr_replacement_chars_removed", 0, new Dictionary<string, object?>
            {
                ["kind"] = type[TranscriptPrefix.Length..], ["count"] = repairedCharacters
            });
        if (staleDropTelemetry is not null)
            _telemetry.RecordEvent("voice.asr_stale_final_dropped", 0, staleDropTelemetry);
        if (inline is null) PublishTranscript();
        else inline.Defer(PublishTranscript, manualTerminalUid);
        return false;

        void PublishTranscript()
        {
            EmitDiscards(serverDiscards);

            if (chainTerminalToEmit is { } chainTerminal)
                EmitChainTerminalOutcome(chainTerminal);

            if (shouldIsolateTaintedDormancy)
                TriggerTaintedGenerationDormancyIsolation();

            try
            {
                if (Volatile.Read(ref _stopped) == 0)
                {
                    if (shadowEvalToEmit is { } shadowEval)
                    {
                        try
                        {
                            LogPartialShadowEval(shadowEval, shadowEvalUtteranceId);
                            PartialShadowEvaluated?.Invoke(shadowEval);
                        }
                        catch { /* Observation telemetry/subscribers must never block Final transcript delivery. */ }
                    }
                    if (clauseTimelineToEmit is { } clauseTimeline)
                    {
                        try
                        {
                            LogPartialClauseTimeline(clauseTimeline, shadowEvalUtteranceId);
                            PartialClauseTimelineEvaluated?.Invoke(clauseTimeline);
                        }
                        catch { /* Observation telemetry/subscribers must never block Final transcript delivery. */ }
                    }

                    if (intermediateToEmit is { } inter)
                    {
                        IntermediateHypothesisReceived?.Invoke(inter.Text, inter.ItemId);
                        if (inter.EmitMetricsBrakePath)
                            IntermediateHypothesisWithMetricsReceived?.Invoke(inter.Text, inter.ItemId, inter.Metrics);
                    }

                    if (deltaToEmit is { } dlt)
                    {
                        DeltaReceived?.Invoke(dlt.Text, dlt.ItemId);
                        if (dlt.EmitMetricsBrakePath)
                            DeltaWithMetricsReceived?.Invoke(dlt.Text, dlt.ItemId, dlt.Metrics);
                    }

                    if (stablePartialToEmit is { } stable)
                        StablePartialReceived?.Invoke(stable.Text, stable.ItemId, stable.Metrics);

                    if (completedToEmit is { } comp)
                        CompletedTranscriptReceived?.Invoke(comp.ItemId, comp.Transcript, comp.Metrics);

                    if (toEmit != null)
                        TranscriptReceived?.Invoke(toEmit);
                    else if (emptyCompletedRawLength is { } rawLen)
                        EmptyTranscriptCompleted?.Invoke(rawLen);

                    if (errorToEmit is { } err)
                        TranscriptionErrorReceived?.Invoke(err.Code, err.Message, err.ItemId);
                }
            }
            finally
            {
                // Signal completion AFTER TranscriptReceived has been delivered so finite-stream drain never races or hangs!
                if (completedToSignal is not null)
                {
                    completedToSignal.TrySetResult();
                    lock (_stateLock)
                        _inFlightFinalDeliveries.Remove(completedToSignal.Task);
                }
            }
        }
    }

    private IEnumerable<UtteranceContext> PendingLiveAcksLocked()
    {
        foreach (var slot in _pendingCommitSlots)
            if (slot.Context.Live is { ServerCommitted: false, Cancelled: false, Finalized: false } live)
                yield return live;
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
                if (!string.IsNullOrWhiteSpace(active.UtteranceId))
                    StoreUtteranceAliasLocked(itemId, active.UtteranceId);
                return active;
            }

            if (bindIfActive)
            {
                foreach (var pending in PendingLiveAcksLocked())
                {
                    if (!pending.Cancelled && !pending.Finalized && (pending.ItemId is null || pending.ItemId == itemId))
                    {
                        pending.ItemId = itemId;
                        _byItemId[itemId] = pending;
                        if (!string.IsNullOrWhiteSpace(pending.UtteranceId))
                            StoreUtteranceAliasLocked(itemId, pending.UtteranceId);
                        return pending;
                    }
                }
            }

            return null;
        }

        if (!bindIfActive)
            return null;

        if (_activeStreamingUtterance is { Cancelled: false, Finalized: false } current)
            return current;

        foreach (var pending in PendingLiveAcksLocked())
        {
            if (!pending.Cancelled && !pending.Finalized)
                return pending;
        }

        return null;
    }

    private async Task HandleSocketClosedAsync(
        IVoiceSocketAdapter deadSocket,
        long generation,
        bool isError,
        string? excludeRetryingUid = null)
    {
        CancellationTokenSource? oldCts = null;
        List<CancellationTokenSource>? toCancel = null;
        List<(string Uid, SpeechDiscardReason Reason)>? closeDiscards = null;
        bool shouldDispose = false;

        lock (_stateLock)
        {
            if (_socketGeneration == generation && ReferenceEquals(_socket, deadSocket))
            {
                CancelSocketDormancyTimerLocked();
                CancelKeepalivePingLoopLocked();
                _socket = null;
                oldCts = _socketCts;
                _socketCts = null;
                _activeOutbox?.PendingClear?.Acknowledged.TrySetCanceled();
                _socketGeneration++;
                _activeConnectionGeneration = null;
                ResetDirectBufferBytesLocked(clearDirty: true);
                shouldDispose = true;

                // Fail/settle any utterances that were in-flight on this closed socket so nothing hangs
                // (exempting a single utterance currently performing transparent pre-roll retry on this socket generation).
                string? effectiveExclude = excludeRetryingUid;
                if (string.IsNullOrEmpty(effectiveExclude) &&
                    _retryingPreRollSocketGen == generation &&
                    !string.IsNullOrEmpty(_retryingPreRollUid))
                {
                    effectiveExclude = _retryingPreRollUid;
                }
                FailInFlightUtterancesLocked(ref toCancel, ref closeDiscards, SpeechDiscardReason.Disconnected, effectiveExclude);
            }
        }
        CancelAllCts(toCancel);
        EmitDiscards(closeDiscards);

        if (oldCts != null)
        {
            try { oldCts.Cancel(); oldCts.Dispose(); } catch { /* ignore */ }
        }

        if (shouldDispose)
        {
            try { await deadSocket.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }

            var state = Volatile.Read(ref _stopped) != 0 || Volatile.Read(ref _running) == 0
                ? VoiceConnectionState.Disconnected : VoiceConnectionState.Hibernating;
            SetConnectionState(state, closedGeneration: generation);
        }

        _ = isError;
    }

    private async Task CloseAndDisposeActiveSocketAsync(
        VoiceConnectionState finalState,
        SpeechDiscardReason? explicitDiscardReason = null,
        long? expectedSocketGeneration = null,
        ulong? expectedConnectionGeneration = null,
        bool requireIdle = false)
    {
        IVoiceSocketAdapter? socketToClose;
        CancellationTokenSource? socketCts;
        Task? receiveTask;
        List<CancellationTokenSource>? toCancel = null;
        List<(string Uid, SpeechDiscardReason Reason)>? stopDiscards = null;
        long? detachedSocketGen = null;
        SpeechDiscardReason closeReason = explicitDiscardReason ?? (finalState == VoiceConnectionState.Disconnected && Volatile.Read(ref _stopped) != 0
            ? SpeechDiscardReason.Cleared
            : SpeechDiscardReason.Disconnected);

        lock (_stateLock)
        {
            if (expectedSocketGeneration is { } expSock && _socketGeneration != expSock)
                return;
            // Codex R1 P1#1: Strictly require matching ACTIVE live generation (_activeConnectionGeneration == expConn && _socket != null)
            // so a stale DisconnectIfGenerationAsync(gen1) while Hibernating or while gen2 is Connecting is a 100% no-op!
            if (expectedConnectionGeneration is { } expConn &&
                (_activeConnectionGeneration != expConn || _socket is null))
            {
                return;
            }
            if (requireIdle && !IsSocketIdleForDormancyLocked())
                return;

            DetachActiveSocketCoreLocked(
                closeReason,
                clearTracking: !requireIdle,
                out socketToClose,
                out socketCts,
                out receiveTask,
                out long genDetached,
                ref toCancel,
                ref stopDiscards);
            detachedSocketGen = genDetached;
        }
        await FinishDetachedSocketCloseAsync(
            socketToClose, socketCts, receiveTask, detachedSocketGen,
            finalState, requireIdle ? "IdleDormancy" : "Stopped", toCancel, stopDiscards).ConfigureAwait(false);
    }

    private void DetachActiveSocketCoreLocked(
        SpeechDiscardReason closeReason,
        bool clearTracking,
        out IVoiceSocketAdapter? socketToClose,
        out CancellationTokenSource? socketCts,
        out Task? receiveTask,
        out long detachedSocketGen,
        ref List<CancellationTokenSource>? toCancel,
        ref List<(string Uid, SpeechDiscardReason Reason)>? stopDiscards)
    {
        CancelDirectDormancyTimerLocked();
        CancelSocketDormancyTimerLocked();
        CancelKeepalivePingLoopLocked();
        CancelStallReconnectLocked(ref toCancel);
        socketToClose = _socket;
        socketCts = _socketCts;
        receiveTask = _receiveTask;
        _socket = null;
        _socketCts = null;
        _receiveTask = null;
        detachedSocketGen = _socketGeneration;
        _socketGeneration++;
        _activeConnectionGeneration = null;
        if (clearTracking)
        {
            ClearCommitTrackingStateLocked(ref toCancel, ref stopDiscards, closeReason);
            // Codex R2 P1#3: Also revoke any pending outbox pre-roll utterances and pre-roll retry state
            // atomically under _stateLock on explicit Disconnect so stale pre-roll cannot reconnect and replay!
            _retryingPreRollUid = null;
            _retryingPreRollSocketGen = -1;
            if (_activeOutbox is { } activeBox)
                DiscardUnsentLocked(activeBox, closeReason, ref stopDiscards);
            _serverVadSpeechActive = false;
            _localAudioLoopSpeaking = false;
            _localAudioLoopTrailingSilenceMs = 0.0;
            _localAudioLoopUtteranceMetrics = null;
            _lastSpeechStoppedMetrics = null;
        }
    }

    private async Task FinishDetachedSocketCloseAsync(
        IVoiceSocketAdapter? socketToClose,
        CancellationTokenSource? socketCts,
        Task? receiveTask,
        long? detachedSocketGen,
        VoiceConnectionState finalState,
        string closeDescription,
        List<CancellationTokenSource>? toCancel,
        List<(string Uid, SpeechDiscardReason Reason)>? stopDiscards)
    {
        CancelAllCts(toCancel);
        EmitDiscards(stopDiscards);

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
                    closeDescription,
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

        // Guard final state publication by detachedSocketGen so an old async close can NEVER
        // overwrite a newer Ready connection with Hibernating or Disconnected!
        SetConnectionState(finalState, closedGeneration: detachedSocketGen);
    }

    private async Task DrainPendingUtterancesAsync(CancellationToken ct)
    {
        List<Task> pendingTasks;
        bool hasHybridPending;
        Task directTail;
        lock (_stateLock)
        {
            pendingTasks = [];
            foreach (var ctx in PendingLiveAcksLocked())
            {
                if (!ctx.Finalized && !ctx.Cancelled)
                    pendingTasks.Add(ctx.CompletedTcs.Task);
            }
            foreach (var ctx in _byItemId.Values)
            {
                if (!ctx.Finalized && !ctx.Cancelled)
                    pendingTasks.Add(ctx.CompletedTcs.Task);
            }
            foreach (var delivery in _inFlightFinalDeliveries)
            {
                if (!delivery.IsCompleted)
                    pendingTasks.Add(delivery);
            }
            directTail = _directSendTail;
            hasHybridPending = _pendingCommitSlots.Count > 0 ||
                               _continuationChains.Count > 0 ||
                               _inFlightTerminalDispatchCount > 0 ||
                               !directTail.IsCompleted;
        }

        if (pendingTasks.Count == 0 && !hasHybridPending)
            return;

        using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        drainCts.CancelAfter(DrainTimeout);
        var drainToken = drainCts.Token;

        try
        {
            if (pendingTasks.Count > 0)
                await Task.WhenAll(pendingTasks).WaitAsync(drainToken).ConfigureAwait(false);
            if (!directTail.IsCompleted)
                await directTail.WaitAsync(drainToken).ConfigureAwait(false);

            // PR #125 R1/R2 P1 #8: Bounded drain for Hybrid Live pending slots, continuation chains, AND
            // in-flight terminal outcome callbacks after clean EOF!
            while (!drainToken.IsCancellationRequested && Volatile.Read(ref _stopped) == 0)
            {
                bool stillPending;
                lock (_stateLock)
                {
                    stillPending = _pendingCommitSlots.Count > 0 ||
                                   _continuationChains.Count > 0 ||
                                   _inFlightTerminalDispatchCount > 0 ||
                                   !_directSendTail.IsCompleted;
                }
                if (!stillPending)
                    break;
                await Task.Delay(15, drainToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Timed out waiting for late final; proceed to clean close.
        }
        catch (TimeoutException)
        {
            // Timed out waiting for late final; proceed to clean close.
        }
    }

    private void HandleMuteActivated()
    {
        List<(string Uid, SpeechDiscardReason Reason)>? muteDiscards = null;
        List<CancellationTokenSource>? muteDeadlineCancels = null;
        (Task Previous, TaskCompletionSource Gate)? muteClearSendSlot = null;
        ulong muteClearGen = 0;

        lock (_stateLock)
        {
            if (Muted)
                return;
            Volatile.Write(ref _muted, 1);
            Interlocked.Increment(ref _muteEpoch);
            unchecked { _audioBufferClearEpoch++; }
            _pendingDirectHandshakeAudio.Clear();
            ResetManualAudioLocked();
            ClearPreRollLocked();
            _hybridVad?.Reset();
            _activeShadow.Reset();
            _localAudioLoopSpeaking = false;
            _localAudioLoopTrailingSilenceMs = 0.0;
            _localAudioLoopUtteranceMetrics = null;
            if (_activeOutbox is { } outbox)
                DiscardUnsentLocked(outbox, SpeechDiscardReason.Cleared, ref muteDiscards);

            var cancelledChainUids = CancelAllActiveContinuationChainsLocked(
                SpeechDiscardReason.Cleared,
                ref muteDeadlineCancels,
                ref muteDiscards);
            if (_activeDirectCapture is { } capture)
            {
                if (!cancelledChainUids.Contains(capture.Uid))
                    QueueDiscardLocked(ref muteDiscards, capture.Uid, SpeechDiscardReason.Cleared);
                _activeDirectCapture = null;
            }

            // PR #125 R1/R2/R3 P1 #4: Reserve an ordered `input_audio_buffer.clear` on `_directSendTail`
            // STRICTLY when this client sends audio via `_directSendTail` (Direct mode or HybridPredictorLiveMode),
            // never racing against the native voice outbox.
            bool usesDirectSendTail = _outboundSenderOverride is not null || IsHybridPredictorLiveMode || Volatile.Read(ref _running) == 0;
            if (usesDirectSendTail && _hybridVad is not null && ConnectionState == VoiceConnectionState.Ready)
            {
                muteClearGen = _connectionGeneration;
                muteClearSendSlot = ReserveDirectSendSlotLocked();
            }

            if (!string.IsNullOrEmpty(_retryingPreRollUid))
            {
                QueueDiscardLocked(ref muteDiscards, _retryingPreRollUid, SpeechDiscardReason.Cleared);
                _retryingPreRollUid = null;
                _retryingPreRollSocketGen = -1;
            }
        }
        CancelAllCts(muteDeadlineCancels);
        EmitDiscards(muteDiscards);

        if (muteClearSendSlot is { } clearSlot)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await clearSlot.Previous.ConfigureAwait(false);
                    bool sameGen;
                    lock (_stateLock)
                        sameGen = _connectionGeneration == muteClearGen && Volatile.Read(ref _stopped) == 0;
                    if (sameGen)
                    {
                        if (_turnDetectionMode == AzureTurnDetectionMode.ManualCommit)
                            await SendDirectControlAsync("""{"type":"input_audio_buffer.clear"}""", CancellationToken.None, muteClearGen, clearSlot.Gate).ConfigureAwait(false);
                        else
                            await SendDirectClearCoreAsync(muteClearGen, CancellationToken.None, "mute_clear", rethrowOnFailure: false).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (IsDirectTransportFailure(ex))
                {
                    _telemetry.RecordEvent("voice.asr_residual_clear_failed", 0,
                        new Dictionary<string, object?> { ["error"] = ex.GetType().Name, ["reason"] = "mute_clear" });
                }
                finally
                {
                    clearSlot.Gate.TrySetResult();
                    bool isolate;
                    lock (_stateLock)
                        isolate = ShouldIsolateTaintedGenerationIntoDormancyLocked();
                    if (isolate)
                        TriggerTaintedGenerationDormancyIsolation();
                }
            });
        }
    }

    private void CancelAllUtterancesAndClearPreRoll(SpeechDiscardReason? explicitReason = null)
    {
        List<CancellationTokenSource>? toCancel = null;
        List<(string Uid, SpeechDiscardReason Reason)>? discards = null;
        SpeechDiscardReason reason = explicitReason ?? (Volatile.Read(ref _stopped) != 0
            ? SpeechDiscardReason.Cleared
            : SpeechDiscardReason.Disconnected);
        lock (_stateLock)
        {
            ClearPreRollLocked();
            _pendingDirectHandshakeAudio.Clear();
            if (_activeOutbox is { } outbox)
            {
                DiscardUnsentLocked(outbox, reason, ref discards);
                outbox.FinishClear();
            }
            QueueDiscardLocked(ref discards, _currentAudioUtteranceId, reason);
            _currentAudioUtteranceId = null;
            if (!string.IsNullOrEmpty(_retryingPreRollUid))
            {
                _cancelledUtteranceIds.Add(_retryingPreRollUid);
                QueueDiscardLocked(ref discards, _retryingPreRollUid, reason);
                _retryingPreRollUid = null;
                _retryingPreRollSocketGen = -1;
            }
            FailInFlightUtterancesLocked(ref toCancel, ref discards, reason);
        }
        CancelAllCts(toCancel);
        EmitDiscards(discards);
    }

    private void FailInFlightUtterancesLocked(
        ref List<CancellationTokenSource>? toCancel,
        ref List<(string Uid, SpeechDiscardReason Reason)>? discards,
        SpeechDiscardReason reason,
        string? excludeRetryingUid = null)
    {
        if (_activeStreamingUtterance != null)
        {
            if (string.IsNullOrEmpty(excludeRetryingUid) ||
                !string.Equals(_activeStreamingUtterance.UtteranceId, excludeRetryingUid, StringComparison.Ordinal))
            {
                QueueDiscardLocked(ref discards, _activeStreamingUtterance.UtteranceId, reason);
            }
            _activeStreamingUtterance.Cancelled = true;
            _activeStreamingUtterance.Finalized = true;
            _activeStreamingUtterance.CompletedTcs.TrySetResult();
            _cancelledUtteranceIds.Add(_activeStreamingUtterance.UtteranceId);
            _activeStreamingUtterance = null;
        }

        foreach (var (itemId, ctx) in _byItemId)
        {
            if (string.IsNullOrEmpty(excludeRetryingUid) ||
                !string.Equals(ctx.UtteranceId, excludeRetryingUid, StringComparison.Ordinal))
            {
                QueueDiscardLocked(ref discards, ctx.UtteranceId, reason);
            }
            _completedItemIds.Add(itemId);
            ctx.Cancelled = true;
            ctx.Finalized = true;
            ctx.CompletedTcs.TrySetResult();
        }
        _byItemId.Clear();
        ClearCommitTrackingStateLocked(ref toCancel, ref discards, reason, excludeRetryingUid);
        CancelStallReconnectLocked(ref toCancel);
        _serverVadSpeechActive = false;
        _localAudioLoopSpeaking = false;
        _localAudioLoopTrailingSilenceMs = 0.0;
        _localAudioLoopUtteranceMetrics = null;
        _lastSpeechStoppedMetrics = null;
        CancelDirectDormancyTimerLocked();
    }

    private void RemovePendingCommitEntryByToken(Guid token)
    {
        List<CancellationTokenSource>? toCancel = null;
        lock (_stateLock)
            SettleLiveCommitLocked(RemovePendingCommitSlotByTokenLocked(token, ref toCancel));
        CancelAllCts(toCancel);
    }

    private bool IsLocalVadSpeakingLocked() =>
        (_hybridVad?.IsSpeaking ?? false) || _localAudioLoopSpeaking;

    private bool IsShadowTrackingActiveLocked() =>
        IsLocalVadSpeakingLocked() || _serverVadSpeechActive || _turnDetectionMode == AzureTurnDetectionMode.ManualCommit;

    private double CurrentTrailingSilenceMsForShadowLocked(double now)
    {
        if (_turnDetectionMode == AzureTurnDetectionMode.ClientEnergyVad)
        {
            if (_hybridVad is { IsSpeaking: true })
                return _hybridVad.TrailingSilenceMs;
            if (_localAudioLoopSpeaking)
                return _localAudioLoopTrailingSilenceMs;
        }
        return _activeShadow.WallSilenceMs(now);
    }

    private string? UpdateShadowStateForClientVadDecisionLocked(HybridVadDecision decision, double now)
    {
        if (decision.DidStartSpeech || decision.DidContinueAfterTentativeCommit)
        {
            _activeShadow.Reset();
            _activeShadow.RecordVoicedFrame(now);
            return null;
        }
        else if (decision.IsSpeechFrame && (_hybridVad?.IsSpeaking ?? false))
        {
            _activeShadow.RecordVoicedFrame(now);
            return null;
        }
        else if (!decision.IsSpeechFrame && ((_hybridVad?.IsSpeaking ?? false) || decision.DidEndSpeech))
        {
            double trailingSilenceMs = (_hybridVad?.IsSpeaking ?? false)
                ? _hybridVad.TrailingSilenceMs
                : (decision.SmartTurnProbe?.TrailingSilenceMs
                   ?? decision.EndpointLatencyMs
                   ?? _activeShadow.WallSilenceMs(now));
            return _activeShadow.CheckPartialStability(now, trailingSilenceMs);
        }
        return null;
    }

    private (string Text, string? ItemId, SpeechUtteranceMetrics? Metrics)? TryBuildStablePartialEmissionLocked(
        string text,
        string? itemId)
    {
        string trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return null;

        string? canonicalId = _activeDirectCapture?.Uid ?? _currentAudioUtteranceId;
        if (!string.IsNullOrWhiteSpace(canonicalId))
        {
            if (!string.IsNullOrWhiteSpace(itemId) && !string.Equals(itemId, canonicalId, StringComparison.Ordinal))
                StoreUtteranceAliasLocked(itemId, canonicalId);
            itemId = canonicalId;
        }

        if (_turnDetectionMode == AzureTurnDetectionMode.ClientEnergyVad)
        {
            if (_hybridVad is not null)
            {
                var metrics = _hybridVad.CurrentUtteranceMetrics;
                if (metrics is null)
                    return null;
                double minSpeechMs = _hybridVad.Configuration.MinSpeechMs;
                if (metrics.SpeechDurationMs + 1e-6 < minSpeechMs)
                    return null;
                double minPeakRms = _hybridVad.Configuration.MinUtterancePeakRms;
                if (minPeakRms > 0.0 && metrics.PeakRms < minPeakRms)
                    return null;
                return (trimmed, itemId, metrics);
            }

            // Production RunAsync path (_hybridVad == null): enforce the exact same MinSpeechMs &
            // MinUtterancePeakRms gates using live AcousticTurnDetector metrics so ReceiveLoopAsync
            // delta/intermediate arrivals can NEVER bypass far-field or short-burst filtering.
            if (_localAudioLoopUtteranceMetrics is { } localMetrics)
            {
                if (_turnOptions.MinSpeechMs > 0 && localMetrics.SpeechDurationMs + 1e-6 < _turnOptions.MinSpeechMs)
                    return null;
                if (_turnOptions.MinUtterancePeakRms > 0.0 && localMetrics.PeakRms < _turnOptions.MinUtterancePeakRms)
                    return null;
                return (trimmed, itemId, localMetrics);
            }
            if (_localAudioLoopSpeaking)
                return null;
        }

        return (trimmed, itemId, null);
    }

    private string AllocateShadowUtteranceIdLocked(string? preferredServerItemId = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredServerItemId))
            return preferredServerItemId.Trim();
        return _telemetry.AllocateUtteranceId();
    }

    private void StoreUtteranceAliasLocked(string serverItemId, string utteranceId)
    {
        if (string.IsNullOrWhiteSpace(serverItemId) || string.IsNullOrWhiteSpace(utteranceId))
            return;
        string sId = serverItemId.Trim();
        string uId = utteranceId.Trim();
        if (!_utteranceAliasMap.ContainsKey(sId))
            _utteranceAliasOrder.Enqueue(sId);
        _utteranceAliasMap[sId] = uId;
        while (_utteranceAliasOrder.Count > MaxTrackedCommittedItemIds)
        {
            string evicted = _utteranceAliasOrder.Dequeue();
            _utteranceAliasMap.Remove(evicted);
        }
    }

    private static void CancelAllCts(List<CancellationTokenSource>? list)
    {
        if (list is null)
            return;
        foreach (var cts in list)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    private bool IsEventGenerationStaleLocked(ulong? eventGeneration) =>
        eventGeneration is { } evGen &&
        (_activeConnectionGeneration is null || evGen != _activeConnectionGeneration.Value);

    private void ResetDirectBufferBytesLocked(bool clearDirty = false, bool resetServerVadStopCount = true)
    {
        _directOutboundAudioBytes = 0;
        unchecked { _directBufferResetEpoch++; }
        if (resetServerVadStopCount)
            _serverVadConsumedBySpeechStoppedCount = 0;
        if (clearDirty)
            _directDirtyBufferGeneration = null;
    }

    private ulong AllocateConnectionGenerationLocked()
    {
        unchecked { _connectionGeneration++; }
        _activeConnectionGeneration = _connectionGeneration;
        ResetDirectBufferBytesLocked(clearDirty: true);
        return _connectionGeneration;
    }

    private void MarkDirectBufferDirtyIfUnflushedLocked(ulong generation)
    {
        if (_outboundSenderOverride is not null &&
            _connectionGeneration == generation &&
            _directOutboundAudioBytes > 0)
        {
            _directDirtyBufferGeneration = generation;
        }
    }

    private void CancelStallReconnectLocked(ref List<CancellationTokenSource>? toCancel)
    {
        if (_stallReconnectCts is { } cts)
        {
            _stallReconnectCts = null;
            toCancel ??= [];
            toCancel.Add(cts);
        }
    }

    private void RegisterPendingCommitSlotLocked(
        Guid token,
        CommittedTurnContext context,
        string? preboundItemId,
        double commitAt,
        string? commitReason,
        ref List<CancellationTokenSource>? evictedCancels,
        bool armDeadlineImmediately = false)
    {
        string? normalizedPrebound = string.IsNullOrWhiteSpace(preboundItemId) ? null : preboundItemId.Trim();
        ulong commitGen = _connectionGeneration;
        double deadlineSeconds = _commitFinalTimeoutSeconds;
        var commit = new PendingAsrCommit(
            UtteranceId: context.UtteranceId,
            TelemetryUtteranceId: context.UtteranceId,
            ItemId: normalizedPrebound,
            CommitMonotonicTime: commitAt,
            ConnectionGeneration: commitGen,
            DeadlineSeconds: deadlineSeconds,
            CommitReason: commitReason);

        unchecked { _nextCommitSequence++; }
        var slot = new PendingCommitSlot(token, _nextCommitSequence, commit, context, deadlineCts: null);
        _pendingCommitSlots.Add(slot);
        if (normalizedPrebound is not null)
            StoreUtteranceAliasLocked(normalizedPrebound, context.UtteranceId);

        if (armDeadlineImmediately)
            StartPendingCommitSlotDeadlineLocked(token);

        while (_pendingCommitSlots.Count > MaxTrackedCommittedItemIds)
        {
            var evicted = _pendingCommitSlots[0];
            _pendingCommitSlots.RemoveAt(0);
            if (evicted.DeadlineCts is { } c)
            {
                evictedCancels ??= [];
                evictedCancels.Add(c);
            }
            // Playbook A Risk #4: If an evicted slot belonged to a continuation chain, settle it cleanly
            // instead of leaving a permanently Pending orphan segment!
            List<(string Uid, SpeechDiscardReason Reason)>? evictedDiscards = null;
            _ = TryResolveContinuationSegmentLocked(
                evicted.Token,
                ContinuationSegment.Failed("slot_evicted", "Pending commit slot evicted at capacity", evicted.BoundItemId),
                ref evictedDiscards,
                out _,
                trackTerminalDispatch: false);
        }
    }

    /// <summary>
    /// Arms a registered <see cref="PendingCommitSlot"/>'s independent deadline timer strictly AFTER
    /// <c>input_audio_buffer.commit</c> transmission succeeds so <c>AsrCommitTimedOut</c> can NEVER race
    /// ahead of <c>SpeechStopped</c> on slow sends (PR #114 Round-1 P1 #6).
    /// </summary>
    private void StartPendingCommitSlotDeadlineLocked(Guid token)
    {
        for (int i = 0; i < _pendingCommitSlots.Count; i++)
        {
            var slot = _pendingCommitSlots[i];
            if (slot.Token != token)
                continue;
            if (slot.DeadlineCts is not null || slot.Commit.DeadlineSeconds <= 0.0)
                return;

            double deadlineSeconds = slot.Commit.DeadlineSeconds;
            ulong commitGen = slot.Commit.ConnectionGeneration;
            var deadlineCts = new CancellationTokenSource();
            slot.DeadlineCts = deadlineCts;
            var timerToken = deadlineCts.Token;
            var ownedCts = deadlineCts;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(deadlineSeconds), timerToken).ConfigureAwait(false);
                    if (!timerToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                        HandlePendingCommitDeadlineExpired(token, commitGen);
                }
                catch (OperationCanceledException)
                {
                    // Expected on normal Final arrival, failure, cancel, or reconnect.
                }
                finally
                {
                    ownedCts.Dispose();
                }
            }, CancellationToken.None);
            return;
        }
    }

    private void SettleLiveCommitLocked(PendingCommitSlot? slot)
    {
        if (slot?.Context.Live is not { } live)
            return;
        if (live.ItemId is { } id && _byItemId.TryGetValue(id, out var bound) && bound == live)
        {
            _byItemId.Remove(id);
            _completedItemIds.Add(id);
        }
        live.Cancelled = true;
        live.Finalized = true;
        live.CompletedTcs.TrySetResult();
    }

    private (string UtteranceId, string? ItemId)? SettleAllLiveUtteranceContextsOnRecoveryLocked()
    {
        (string UtteranceId, string? ItemId)? cancelledStreaming = null;
        if (_activeStreamingUtterance is { } streaming)
        {
            cancelledStreaming = (streaming.UtteranceId, streaming.ItemId);
            streaming.Cancelled = true;
            streaming.Finalized = true;
            streaming.CompletedTcs.TrySetResult();
            _cancelledUtteranceIds.Add(streaming.UtteranceId);
            _activeStreamingUtterance = null;
        }
        foreach (var slot in _pendingCommitSlots)
            SettleLiveCommitLocked(slot);
        foreach (var (itemId, ctx) in _byItemId)
        {
            _completedItemIds.Add(itemId);
            ctx.Cancelled = true;
            ctx.Finalized = true;
            ctx.CompletedTcs.TrySetResult();
        }
        _byItemId.Clear();
        return cancelledStreaming;
    }

    private PendingCommitSlot? RemovePendingCommitSlotByTokenLocked(
        Guid token,
        ref List<CancellationTokenSource>? toCancel,
        ulong? expectedGeneration = null)
    {
        for (int i = 0; i < _pendingCommitSlots.Count; i++)
        {
            if (_pendingCommitSlots[i].Token == token &&
                (expectedGeneration is null || _pendingCommitSlots[i].Commit.ConnectionGeneration == expectedGeneration.Value))
            {
                var slot = _pendingCommitSlots[i];
                _pendingCommitSlots.RemoveAt(i);
                if (slot.DeadlineCts is { } c)
                {
                    toCancel ??= [];
                    toCancel.Add(c);
                }
                return slot;
            }
        }
        return null;
    }

    private PendingCommitSlot? RemovePendingCommitSlotLocked(
        string itemId,
        bool fallbackUnboundOldest,
        ref List<CancellationTokenSource>? toCancel,
        ulong? maxFallbackSequenceExclusive = null)
    {
        for (int i = 0; i < _pendingCommitSlots.Count; i++)
        {
            var s = _pendingCommitSlots[i];
            if (string.Equals(s.BoundItemId, itemId, StringComparison.Ordinal) ||
                string.Equals(s.Commit.UtteranceId, itemId, StringComparison.Ordinal))
            {
                _pendingCommitSlots.RemoveAt(i);
                if (s.DeadlineCts is { } c)
                {
                    toCancel ??= [];
                    toCancel.Add(c);
                }
                return s;
            }
        }
        return fallbackUnboundOldest
            ? RemoveOldestPendingCommitSlotLocked(unboundOnly: true, ref toCancel, maxFallbackSequenceExclusive)
            : null;
    }

    private PendingCommitSlot? RemoveOldestPendingCommitSlotLocked(
        bool unboundOnly,
        ref List<CancellationTokenSource>? toCancel,
        ulong? maxSequenceExclusive = null)
    {
        int idx = -1;
        if (unboundOnly)
        {
            for (int i = 0; i < _pendingCommitSlots.Count; i++)
            {
                if (_pendingCommitSlots[i].BoundItemId is null)
                {
                    idx = i;
                    break;
                }
            }
        }
        else if (_pendingCommitSlots.Count > 0)
        {
            idx = 0;
        }
        if (idx < 0)
            return null;
        if (maxSequenceExclusive is { } cap && _pendingCommitSlots[idx].CommitSequence >= cap)
            return null;
        var slot = _pendingCommitSlots[idx];
        _pendingCommitSlots.RemoveAt(idx);
        if (slot.DeadlineCts is { } c)
        {
            toCancel ??= [];
            toCancel.Add(c);
        }
        return slot;
    }

    private void RecordTimedOutItemIdLocked(string itemId)
    {
        if (string.IsNullOrEmpty(itemId))
            return;
        if (_timedOutItemIds.Add(itemId))
        {
            _timedOutItemIdOrder.Enqueue(itemId);
            while (_timedOutItemIdOrder.Count > MaxTrackedCommittedItemIds)
                _timedOutItemIds.Remove(_timedOutItemIdOrder.Dequeue());
        }
    }

    private void RecordTimedOutCommitLocked(TimedOutCommitRecord record)
    {
        _timedOutCommitRecords.Add(record);
        while (_timedOutCommitRecords.Count > MaxTrackedCommittedItemIds)
            _timedOutCommitRecords.RemoveAt(0);
        if (!string.IsNullOrEmpty(record.BoundItemId))
            RecordTimedOutItemIdLocked(record.BoundItemId);
    }

    private TimedOutCommitRecord? ConsumeTimedOutRecordIfMatchingLocked(string? explicitItemId)
    {
        if (!string.IsNullOrEmpty(explicitItemId))
        {
            for (int i = 0; i < _timedOutCommitRecords.Count; i++)
            {
                var r = _timedOutCommitRecords[i];
                if (string.Equals(r.BoundItemId, explicitItemId, StringComparison.Ordinal) ||
                    string.Equals(r.UtteranceId, explicitItemId, StringComparison.Ordinal))
                {
                    _timedOutCommitRecords.RemoveAt(i);
                    return r;
                }
            }
            return null;
        }

        for (int i = 0; i < _timedOutCommitRecords.Count; i++)
        {
            var r = _timedOutCommitRecords[i];
            if (r.ConnectionGeneration == _connectionGeneration && r.BoundItemId is null)
            {
                if (_pendingCommitSlots.Count > 0 && r.CommitMonotonicTime > _pendingCommitSlots[0].Commit.CommitMonotonicTime)
                    return null;
                _timedOutCommitRecords.RemoveAt(i);
                return r;
            }
        }
        return null;
    }

    private bool DropStaleCompletedIfTimedOutLocked(
        string? explicitItemId,
        string rawTranscript,
        double completedAt,
        out Dictionary<string, object?>? dropFields)
    {
        dropFields = null;
        if (ConsumeTimedOutRecordIfMatchingLocked(explicitItemId) is { } record)
        {
            if (!string.IsNullOrEmpty(explicitItemId))
            {
                RemoveCommittedItemIdLocked(explicitItemId);
                RecordFinishedItemIdLocked(explicitItemId);
                RecordTimedOutItemIdLocked(explicitItemId);
            }
            double elapsedMs = Math.Max(0.0, (completedAt - record.CommitMonotonicTime) * 1000.0);
            double lateAfterTimeoutMs = Math.Max(0.0, (completedAt - record.TimedOutAt) * 1000.0);
            dropFields = new Dictionary<string, object?>
            {
                ["reason"] = "timed_out_utterance",
                ["utterance_id"] = record.TelemetryUtteranceId ?? record.UtteranceId,
                ["commit_utterance_id"] = record.UtteranceId,
                ["connection_generation"] = record.ConnectionGeneration,
                ["elapsed_ms"] = Math.Round(elapsedMs, 1),
                ["late_after_timeout_ms"] = Math.Round(lateAfterTimeoutMs, 1),
                ["raw_length"] = rawTranscript.Length
            };
            string? resolvedItem = !string.IsNullOrEmpty(explicitItemId) ? explicitItemId : record.BoundItemId;
            if (!string.IsNullOrEmpty(resolvedItem))
                dropFields["item_id"] = resolvedItem;
            return true;
        }

        if (!string.IsNullOrEmpty(explicitItemId) && _timedOutItemIds.Contains(explicitItemId))
        {
            RemoveCommittedItemIdLocked(explicitItemId);
            RecordFinishedItemIdLocked(explicitItemId);
            dropFields = new Dictionary<string, object?>
            {
                ["reason"] = "timed_out_utterance",
                ["utterance_id"] = explicitItemId,
                ["item_id"] = explicitItemId,
                ["connection_generation"] = _connectionGeneration,
                ["raw_length"] = rawTranscript.Length
            };
            return true;
        }

        return false;
    }

    private void HandlePendingCommitDeadlineExpired(Guid token, ulong commitGeneration)
    {
        List<CancellationTokenSource>? toCancel = null;
        Dictionary<string, object?>? timeoutFields = null;
        Dictionary<string, object?>? recoveryFields = null;
        var timedOutNotifications = new List<(string UtteranceId, string? ItemId, ulong Gen, double ElapsedMs)>();
        List<(string Uid, SpeechDiscardReason Reason)>? timeoutDiscards = null;
        ChainTerminalEmission? chainTimeoutTerminal = null;
        IVoiceSocketAdapter? socketToClose = null;
        CancellationTokenSource? socketCtsToClose = null;
        Task? receiveTaskToWait = null;
        double? delayedReconnectSeconds = null;
        bool triggerImmediateLiveReconnect = false;
        ulong? directUpdateGeneration = null;
        string? stallRecoveryReason = null;

        lock (_stateLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _stopped) != 0)
                return;

            bool isLiveGeneration = _activeConnectionGeneration == commitGeneration ||
                (_activeConnectionGeneration is null && commitGeneration == 0 && _connectionGeneration == 0);
            if (!isLiveGeneration)
            {
                // Clean up stale slot if somehow registered during isolation window (Claude P2 #5).
                _ = RemovePendingCommitSlotByTokenLocked(token, ref toCancel);
                return;
            }

            var slot = RemovePendingCommitSlotByTokenLocked(token, ref toCancel, expectedGeneration: commitGeneration);
            if (slot is null)
                return;

            double now = _nowProvider();
            if (!string.IsNullOrEmpty(slot.BoundItemId))
            {
                RemoveCommittedItemIdLocked(slot.BoundItemId);
                RecordFinishedItemIdLocked(slot.BoundItemId);
            }

            RecordTimedOutCommitLocked(new TimedOutCommitRecord(
                slot.Token,
                slot.Commit.UtteranceId,
                slot.Commit.TelemetryUtteranceId,
                slot.BoundItemId,
                slot.Commit.CommitMonotonicTime,
                slot.Commit.ConnectionGeneration,
                now));
            _consecutiveCommitTimeouts++;

            double elapsedMs = Math.Max(0.0, (now - slot.Commit.CommitMonotonicTime) * 1000.0);
            timeoutFields = new Dictionary<string, object?>
            {
                ["utterance_id"] = slot.Commit.TelemetryUtteranceId ?? slot.Commit.UtteranceId,
                ["commit_utterance_id"] = slot.Commit.UtteranceId,
                ["elapsed_ms"] = Math.Round(elapsedMs, 1),
                ["deadline_ms"] = Math.Round(slot.Commit.DeadlineSeconds * 1000.0, 1),
                ["connection_generation"] = slot.Commit.ConnectionGeneration,
                ["pending_count"] = _pendingCommitSlots.Count,
                ["consecutive_timeouts"] = _consecutiveCommitTimeouts
            };
            if (!string.IsNullOrEmpty(slot.BoundItemId))
                timeoutFields["item_id"] = slot.BoundItemId;
            if (!string.IsNullOrEmpty(slot.Commit.CommitReason))
                timeoutFields["commit_reason"] = slot.Commit.CommitReason;

            // Playbook A Risk #4: Resolve continuation chain segment strictly by token WITHOUT calling
            // UID-wide cancellation (which would damage sibling segments!).
            bool handledByChain = TryResolveContinuationSegmentLocked(
                slot.Token,
                ContinuationSegment.TimedOut(slot.Commit.UtteranceId, slot.BoundItemId, slot.Commit.ConnectionGeneration, elapsedMs),
                ref timeoutDiscards,
                out chainTimeoutTerminal);
            if (!handledByChain)
            {
                SettleLiveCommitLocked(slot);
                timedOutNotifications.Add((slot.Commit.UtteranceId, slot.BoundItemId, slot.Commit.ConnectionGeneration, elapsedMs));
            }

            bool wasUnacknowledged = slot.BoundItemId is null;
            bool thresholdReached = _stallRecoveryTimeoutThreshold > 0 &&
                                    _consecutiveCommitTimeouts >= _stallRecoveryTimeoutThreshold;
            if (wasUnacknowledged || thresholdReached)
            {
                string recoveryReason = wasUnacknowledged
                    ? "asr_commit_unacknowledged_timeout"
                    : "asr_commit_backlog_stall";
                stallRecoveryReason = recoveryReason;
                PrepareStallRecoveryLocked(
                    recoveryReason,
                    now,
                    mandatoryGenerationIsolation: wasUnacknowledged,
                    ref toCancel,
                    ref timeoutDiscards,
                    timedOutNotifications,
                    out recoveryFields,
                    out socketToClose,
                    out socketCtsToClose,
                    out receiveTaskToWait,
                    out delayedReconnectSeconds,
                    out triggerImmediateLiveReconnect,
                    out directUpdateGeneration);
            }
        }

        CancelAllCts(toCancel);
        EmitDiscards(timeoutDiscards);
        if (timeoutFields is not null)
            _telemetry.RecordEvent("voice.asr_final_timeout", 0, timeoutFields);
        if (recoveryFields is not null)
            _telemetry.RecordEvent("voice.asr_stall_recovery_triggered", 0, recoveryFields);
        if (chainTimeoutTerminal is { } ctTerminal)
            EmitChainTerminalOutcome(ctTerminal);

        if (Volatile.Read(ref _stopped) == 0 && Volatile.Read(ref _disposed) == 0)
        {
            foreach (var n in timedOutNotifications)
                AsrCommitTimedOut?.Invoke(n.UtteranceId, n.ItemId, n.Gen, n.ElapsedMs);
        }

        if (socketCtsToClose is not null || socketToClose is not null || receiveTaskToWait is not null)
        {
            if (socketCtsToClose is not null)
            {
                try { socketCtsToClose.Cancel(); } catch { }
            }
            _ = Task.Run(async () =>
            {
                if (socketToClose is not null)
                {
                    try { await socketToClose.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                if (receiveTaskToWait is not null)
                {
                    try { await receiveTaskToWait.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
                }
                if (socketCtsToClose is not null)
                {
                    try { socketCtsToClose.Dispose(); } catch { }
                }
            }, CancellationToken.None);
        }

        if (directUpdateGeneration is { } updateGeneration && _outboundSenderOverride is not null && Volatile.Read(ref _stopped) == 0)
        {
            if (_turnDetectionMode == AzureTurnDetectionMode.ManualCommit)
                _ = SendManualSessionUpdateAsync(updateGeneration, recovery: true, CancellationToken.None);
            else
                _outboundSenderOverride(BuildSessionUpdateJson());
        }

        string reconnectReason = stallRecoveryReason ?? "stall_reconnect";
        if (delayedReconnectSeconds is { } waitSec)
            ScheduleStallReconnect(waitSec, commitGeneration, reconnectReason);
        else if (triggerImmediateLiveReconnect)
            ScheduleStallReconnect(0.0, commitGeneration, reconnectReason);
    }

    private void PrepareStallRecoveryLocked(
        string reason,
        double now,
        bool mandatoryGenerationIsolation,
        ref List<CancellationTokenSource>? toCancel,
        ref List<(string Uid, SpeechDiscardReason Reason)>? discards,
        List<(string UtteranceId, string? ItemId, ulong Gen, double ElapsedMs)> notifications,
        out Dictionary<string, object?>? recoveryFields,
        out IVoiceSocketAdapter? socketToClose,
        out CancellationTokenSource? socketCtsToClose,
        out Task? receiveTaskToWait,
        out double? delayedReconnectSeconds,
        out bool triggerImmediateLiveReconnect,
        out ulong? directUpdateGeneration)
    {
        recoveryFields = null;
        socketToClose = null;
        socketCtsToClose = null;
        receiveTaskToWait = null;
        delayedReconnectSeconds = null;
        triggerImmediateLiveReconnect = false;
        directUpdateGeneration = null;

        // PR #114 Round-1 P1 #4: Mandatory generation isolation on unacknowledged timeout NEVER returns early
        // just because a previous delayed reconnect CTS is still armed!
        if (!mandatoryGenerationIsolation && (_stallReconnectCts is not null || ConnectionState != VoiceConnectionState.Ready))
            return;

        double remainingCooldown = 0.0;
        if (_lastStallRecoveryAt is { } lastRecovery && _stallRecoveryCooldownSeconds > 0.0)
            remainingCooldown = Math.Max(0.0, _stallRecoveryCooldownSeconds - (now - lastRecovery));

        if (!mandatoryGenerationIsolation && remainingCooldown > 0.0)
            return;

        ulong previousGen = _connectionGeneration;
        int remainingPending = 0;
        foreach (var s in _pendingCommitSlots)
        {
            if (s.Commit.ConnectionGeneration == previousGen)
                remainingPending++;
        }
        int timeoutsBeforeRecovery = _consecutiveCommitTimeouts;

        CancelDirectDormancyTimerLocked();
        ResetManualAudioLocked(recovering: true);
        _serverVadSpeechActive = false;
        _activeConnectionGeneration = null;
        socketToClose = _socket;
        socketCtsToClose = _socketCts;
        receiveTaskToWait = _receiveTask;
        _socket = null;
        _socketCts = null;
        _receiveTask = null;
        _socketGeneration++;

        // PR #114 Round-1/2 P1 #1/#2: Settle all live UtteranceContexts (active stream, commit slots, item IDs)
        // and notify foreground if an actively streaming utterance B was interrupted by A's stall recovery!
        if (SettleAllLiveUtteranceContextsOnRecoveryLocked() is { } cancelledStreaming)
            notifications.Add((cancelledStreaming.UtteranceId, cancelledStreaming.ItemId, previousGen, 0.0));

        // A's timeout can sever B before B has a single commit slot. Only the interrupted
        // direct capture needs a discard here; the chain loop owns any tentative segments.
        if (_turnDetectionMode == AzureTurnDetectionMode.ClientEnergyVad && _hybridVad is { HasUnfinishedSpeech: true } vad)
        {
            unchecked { _audioBufferClearEpoch++; }
            if (FindActiveContinuationChainIndexLocked() < 0)
                QueueDiscardLocked(ref discards, _activeDirectCapture?.Uid, SpeechDiscardReason.Disconnected);
            vad.ResetAfterTransportLoss();
            _activeDirectCapture = null;
        }

        // PR #125: Settle all continuation chains owned by `previousGen` so no pending chain orphans after stall recovery!
        var handledChainTokens = new HashSet<Guid>();
        for (int i = _continuationChains.Count - 1; i >= 0; i--)
        {
            var chain = _continuationChains[i];
            if (chain.ConnectionGeneration != previousGen)
                continue;
            _continuationChains.RemoveAt(i);
            foreach (Guid t in chain.PendingSlotTokens())
                handledChainTokens.Add(t);
            string stopId = chain.TelemetryUtteranceId ?? chain.StoppedUtteranceId ?? chain.LatestTentativeUtteranceId ?? string.Empty;
            double chainElapsed = chain.LatestTentativeCommittedAt is { } ca ? Math.Max(0.0, (now - ca) * 1000.0) : 0.0;
            notifications.Add((stopId, null, previousGen, chainElapsed));
        }

        for (int i = _pendingCommitSlots.Count - 1; i >= 0; i--)
        {
            var slot = _pendingCommitSlots[i];
            if (slot.Commit.ConnectionGeneration != previousGen)
                continue;
            _pendingCommitSlots.RemoveAt(i);
            if (slot.DeadlineCts is { } c)
            {
                toCancel ??= [];
                toCancel.Add(c);
            }
            if (!string.IsNullOrEmpty(slot.BoundItemId))
            {
                RemoveCommittedItemIdLocked(slot.BoundItemId);
                RecordFinishedItemIdLocked(slot.BoundItemId);
                RecordTimedOutItemIdLocked(slot.BoundItemId);
            }
            if (handledChainTokens.Contains(slot.Token))
                continue;
            double elapsedMs = Math.Max(0.0, (now - slot.Commit.CommitMonotonicTime) * 1000.0);
            notifications.Add((slot.Commit.UtteranceId, slot.BoundItemId, previousGen, elapsedMs));
        }
        if (_pendingCommitSlots.Count == 0)
        {
            _committedItemIds.Clear();
            _lastCommittedItemId = null;
        }
        _activeShadow.Reset();
        _consecutiveCommitTimeouts = 0;

        if (remainingCooldown > 0.0)
        {
            SetConnectionState(VoiceConnectionState.Connecting);
            recoveryFields = new Dictionary<string, object?>
            {
                ["reason"] = reason,
                ["previous_connection_generation"] = previousGen,
                ["connection_generation"] = unchecked(previousGen + 1),
                ["consecutive_timeouts"] = timeoutsBeforeRecovery,
                ["pending_count"] = remainingPending,
                ["throttled_by_cooldown"] = true,
                ["cooldown_remaining_s"] = Math.Round(remainingCooldown, 2)
            };
            delayedReconnectSeconds = remainingCooldown;
            return;
        }

        _lastStallRecoveryAt = now;
        Interlocked.Increment(ref _reconnectCount);

        ulong nextGen;
        if (_outboundSenderOverride is not null)
        {
            nextGen = AllocateConnectionGenerationLocked();
            SetConnectionState(VoiceConnectionState.Connecting);
            directUpdateGeneration = nextGen;
        }
        else
        {
            nextGen = unchecked(previousGen + 1);
            SetConnectionState(VoiceConnectionState.Connecting);
            triggerImmediateLiveReconnect = true;
        }

        recoveryFields = new Dictionary<string, object?>
        {
            ["reason"] = reason,
            ["previous_connection_generation"] = previousGen,
            ["connection_generation"] = nextGen,
            ["consecutive_timeouts"] = timeoutsBeforeRecovery,
            ["pending_count"] = remainingPending
        };
    }

    private void ScheduleStallReconnect(double delaySeconds, ulong stalledGeneration, string reason = "stall_reconnect")
    {
        // A timeout callback can reconnect before scheduling as well as during the cooldown.
        bool StillIsolatedLocked() => _connectionGeneration == stalledGeneration &&
            _activeConnectionGeneration is null && ConnectionState == VoiceConnectionState.Connecting;

        CancellationTokenSource cts;
        List<CancellationTokenSource>? oldCancel = null;
        lock (_stateLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _stopped) != 0 || !StillIsolatedLocked())
                return;
            CancelStallReconnectLocked(ref oldCancel);
            cts = _activeRunCts is { IsCancellationRequested: false } runCts
                ? CancellationTokenSource.CreateLinkedTokenSource(runCts.Token)
                : new CancellationTokenSource();
            _stallReconnectCts = cts;
        }
        CancelAllCts(oldCancel);

        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                if (delaySeconds > 0.0)
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), token).ConfigureAwait(false);
                if (token.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _stopped) != 0)
                    return;

                if (_outboundSenderOverride is not null)
                {
                    ulong updateGeneration;
                    lock (_stateLock)
                    {
                        if (!ReferenceEquals(_stallReconnectCts, cts) || !StillIsolatedLocked())
                            return;
                        _lastStallRecoveryAt = _nowProvider();
                        Interlocked.Increment(ref _reconnectCount);
                        updateGeneration = AllocateConnectionGenerationLocked();
                    }
                    if (_turnDetectionMode == AzureTurnDetectionMode.ManualCommit)
                        await SendManualSessionUpdateAsync(updateGeneration, recovery: true, token).ConfigureAwait(false);
                    else
                        _outboundSenderOverride(BuildSessionUpdateJson());
                }
                else
                {
                    // PR #114 Round-1 P1 #3A: Keep _stallReconnectCts registered across EnsureConnectedAsync
                    // so StopAsync()/Dispose() can cancel an in-flight 10s handshake cleanly!
                    lock (_stateLock)
                    {
                        if (!ReferenceEquals(_stallReconnectCts, cts) || !StillIsolatedLocked())
                            return;
                        if (delaySeconds > 0.0)
                        {
                            _lastStallRecoveryAt = _nowProvider();
                            Interlocked.Increment(ref _reconnectCount);
                        }
                    }
                    try { _ = await EnsureConnectedAsync(token, reason).ConfigureAwait(false); }
                    catch { /* reconnect retried cleanly on next utterance */ }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on stop/dispose/manual reconnect/superseding connection.
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_stallReconnectCts, cts))
                        _stallReconnectCts = null;
                }
                cts.Dispose();
            }
        }, CancellationToken.None);
    }

    private CommittedTurnContext? RecordCommittedItemIdLocked(string itemId, ref List<CancellationTokenSource>? evictedCancels)
    {
        if (_suppressedItemIds.Contains(itemId) || _completedItemIds.Contains(itemId))
            return null;

        // PR #125 R2 P1 #1: Idempotently match an ALREADY-BOUND live slot BEFORE consuming any suppressed
        // unbound placeholder so a duplicate server ACK for A NEVER steals B's suppressed placeholder!
        for (int i = 0; i < _pendingCommitSlots.Count; i++)
        {
            if (string.Equals(_pendingCommitSlots[i].BoundItemId, itemId, StringComparison.Ordinal))
            {
                var existingBound = _pendingCommitSlots[i].Context;
                StoreUtteranceAliasLocked(itemId, existingBound.UtteranceId);
                return existingBound;
            }
        }

        // R4 P1 #2: Deduplicate already-committed/finished/timed-out unbound itemIds BEFORE consuming any
        // suppressed placeholder or binding a newer utterance B's unbound FIFO commit slot!
        if (_committedItemIds.Contains(itemId) ||
            _recentlyFinishedItemIds.Contains(itemId) ||
            _timedOutItemIds.Contains(itemId))
            return null;

        // PR #125 R1 P1 #1: Exact ordered merge between quarantined unbound commits and live unbound slots —
        // supports arbitrary interleaved non-contiguous mutes (A, B-muted, C, D-muted) without ever swallowing C!
        if (TryConsumeLeadingSuppressedUnboundCommitLocked())
        {
            RecordSuppressedItemIdLocked(itemId);
            RecordFinishedItemIdLocked(itemId);
            return null;
        }

        _lastCommittedItemId = itemId;
        if (!_committedItemIds.Contains(itemId))
            _committedItemIds.Add(itemId);

        CommittedTurnContext? bound = null;
        // Bind FIFO to oldest unbound active commit on current synchronized generation.
        for (int i = 0; i < _pendingCommitSlots.Count; i++)
        {
            if (_pendingCommitSlots[i].BoundItemId is null &&
                _pendingCommitSlots[i].Commit.ConnectionGeneration == _connectionGeneration)
            {
                var slot = _pendingCommitSlots[i];
                slot.Commit = slot.Commit with { ItemId = itemId };
                bound = slot.Context;
                StoreUtteranceAliasLocked(itemId, bound.UtteranceId);
                break;
            }
        }

        while (_committedItemIds.Count > MaxTrackedCommittedItemIds)
        {
            string evicted = _committedItemIds[0];
            _committedItemIds.RemoveAt(0);
            for (int i = 0; i < _pendingCommitSlots.Count; i++)
            {
                if (string.Equals(_pendingCommitSlots[i].BoundItemId, evicted, StringComparison.Ordinal))
                {
                    var oldSlot = _pendingCommitSlots[i];
                    _pendingCommitSlots.RemoveAt(i);
                    if (oldSlot.DeadlineCts is { } c)
                    {
                        evictedCancels ??= [];
                        evictedCancels.Add(c);
                    }
                    break;
                }
            }
        }
        return bound;
    }

    private void RemoveCommittedItemIdLocked(string itemId)
    {
        int idx = _committedItemIds.IndexOf(itemId);
        if (idx >= 0)
            _committedItemIds.RemoveAt(idx);
    }

    private (string ItemId, PendingCommitSlot? Slot) ConsumeCompletedItemLocked(
        JsonElement root,
        ref List<CancellationTokenSource>? toCancel,
        ulong? maxFallbackSequenceExclusive = null)
    {
        string? explicitId = NormalizeItemId(GetString(root, "item_id"));
        string itemId;
        if (explicitId is not null)
        {
            RemoveCommittedItemIdLocked(explicitId);
            itemId = explicitId;
        }
        else if (_committedItemIds.Count > 0)
        {
            itemId = _committedItemIds[0];
            _committedItemIds.RemoveAt(0);
        }
        else
        {
            itemId = _lastCommittedItemId ?? string.Empty;
        }

        if (itemId.Length > 0 &&
            RemovePendingCommitSlotLocked(itemId, fallbackUnboundOldest: true, ref toCancel, maxFallbackSequenceExclusive) is { } matched)
        {
            StoreUtteranceAliasLocked(itemId, matched.Context.UtteranceId);
            return (itemId, matched);
        }

        if (itemId.Length == 0 &&
            RemoveOldestPendingCommitSlotLocked(unboundOnly: false, ref toCancel, maxFallbackSequenceExclusive) is { } oldest)
        {
            return (itemId, oldest);
        }

        return (itemId, null);
    }

    private bool HasAnyOlderPendingCommitSlotLocked()
    {
        string? activeUid = _activeDirectCapture?.Uid ?? _currentAudioUtteranceId;
        if (_activeStreamingUtterance is not null && PendingLiveAcksLocked().Any())
            return true;
        if (_pendingCommitSlots.Count > 0)
        {
            if (string.IsNullOrEmpty(activeUid) && _pendingCommitSlots.Count > 1)
                return true;
            foreach (var slot in _pendingCommitSlots)
            {
                if (!string.IsNullOrEmpty(activeUid) &&
                    !string.Equals(slot.Context.UtteranceId, activeUid, StringComparison.Ordinal))
                    return true;
            }
        }
        if (_byItemId.Count > 0 && !string.IsNullOrEmpty(activeUid))
        {
            foreach (var kv in _byItemId)
            {
                if (!kv.Value.Finalized && !kv.Value.Cancelled &&
                    !string.Equals(kv.Value.UtteranceId, activeUid, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    private bool IsPartialBelongingToOlderPendingCommitLocked(string? eventItemId)
    {
        string? activeUid = _activeDirectCapture?.Uid ?? _currentAudioUtteranceId;
        // PR #120 Round-3 P1: When an older utterance is still awaiting commit ACK / unbound while a newer
        // utterance is speaking, an anonymous partial (`eventItemId` missing) is genuinely ambiguous and MUST
        // NEVER enter shadow, associate with the newer utterance, borrow its live RMS, or trigger partial brake!
        if (string.IsNullOrWhiteSpace(eventItemId))
        {
            if (_activeStreamingUtterance is not null && PendingLiveAcksLocked().Any())
                return true;
            if (_pendingCommitSlots.Count > 0)
            {
                int unboundCount = 0;
                foreach (var slot in _pendingCommitSlots)
                {
                    if (slot.BoundItemId is not null)
                        continue;
                    unboundCount++;
                    if (!string.IsNullOrEmpty(activeUid) &&
                        !string.Equals(slot.Context.UtteranceId, activeUid, StringComparison.Ordinal))
                        return true;
                }
                if (string.IsNullOrEmpty(activeUid) && unboundCount > 1)
                    return true;
            }
            return false;
        }

        if (_utteranceAliasMap.TryGetValue(eventItemId, out string? aliasedUid) &&
            !string.Equals(aliasedUid, activeUid, StringComparison.Ordinal))
        {
            return true;
        }
        if (_activeStreamingUtterance is { ItemId: null } && PendingLiveAcksLocked().Any())
        {
            return true;
        }
        if (_pendingCommitSlots.Count > 0 && !string.IsNullOrEmpty(activeUid))
        {
            foreach (var slot in _pendingCommitSlots)
            {
                if (!string.Equals(slot.Context.UtteranceId, activeUid, StringComparison.Ordinal) &&
                    (slot.BoundItemId is null || string.Equals(slot.BoundItemId, eventItemId, StringComparison.Ordinal)))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private void ClearCommitTrackingStateLocked(
        ref List<CancellationTokenSource>? toCancel,
        ref List<(string Uid, SpeechDiscardReason Reason)>? discards,
        SpeechDiscardReason reason,
        string? excludeRetryingUid = null)
    {
        unchecked { _audioBufferClearEpoch++; }
        ResetManualAudioLocked();
        var notifiedUids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in _pendingCommitSlots)
        {
            SettleLiveCommitLocked(slot);
            int chainIndex = FindChainIndexBySlotTokenLocked(slot.Token);
            string uid = chainIndex >= 0
                ? _continuationChains[chainIndex].TelemetryUtteranceId ?? slot.Context.UtteranceId
                : slot.Context.UtteranceId;
            if ((string.IsNullOrEmpty(excludeRetryingUid) ||
                !string.Equals(uid, excludeRetryingUid, StringComparison.Ordinal)) &&
                !string.IsNullOrEmpty(uid) && notifiedUids.Add(uid))
            {
                QueueDiscardLocked(ref discards, uid, reason);
            }
            if (slot.DeadlineCts is { } c)
            {
                toCancel ??= [];
                toCancel.Add(c);
            }
        }
        foreach (var chain in _continuationChains)
        {
            if (!string.IsNullOrEmpty(chain.TelemetryUtteranceId) &&
                (string.IsNullOrEmpty(excludeRetryingUid) ||
                 !string.Equals(chain.TelemetryUtteranceId, excludeRetryingUid, StringComparison.Ordinal)) &&
                notifiedUids.Add(chain.TelemetryUtteranceId))
            {
                QueueDiscardLocked(ref discards, chain.TelemetryUtteranceId, reason);
            }
        }
        _continuationChains.Clear();
        if (_activeDirectCapture is { } capture &&
            (string.IsNullOrEmpty(excludeRetryingUid) ||
             !string.Equals(capture.Uid, excludeRetryingUid, StringComparison.Ordinal)) &&
            notifiedUids.Add(capture.Uid))
        {
            QueueDiscardLocked(ref discards, capture.Uid, reason);
        }
        _pendingCommitSlots.Clear();
        _committedItemIds.Clear();
        _recentlyFinishedItemIds.Clear();
        _suppressedItemIds.Clear();
        _suppressedItemIdOrder.Clear();
        _oldestUnacknowledgedSuppressedCommit = null;
        _suppressedUnboundCommitQueue.Clear();
        if (reason == SpeechDiscardReason.Disconnected && Volatile.Read(ref _stopped) == 0 &&
            _turnDetectionMode == AzureTurnDetectionMode.ClientEnergyVad)
            _hybridVad?.ResetAfterTransportLoss();
        else
            _hybridVad?.Reset();
        _timedOutCommitRecords.Clear();
        _timedOutItemIds.Clear();
        _timedOutItemIdOrder.Clear();
        _consecutiveCommitTimeouts = 0;
        _utteranceAliasMap.Clear();
        _utteranceAliasOrder.Clear();
        _lastSpeechStoppedPartials.Clear();
        _lastSpeechStoppedPartialOrder.Clear();
        _activeDirectCapture = null;
        _lastSpeechStoppedItemId = null;
        _activeShadow.Reset();
        _lastCommittedItemId = null;
    }

    private void ClearCommitTrackingStateLocked(ref List<CancellationTokenSource>? toCancel)
    {
        List<(string Uid, SpeechDiscardReason Reason)>? unused = null;
        ClearCommitTrackingStateLocked(ref toCancel, ref unused, SpeechDiscardReason.Disconnected);
    }

    private SpeechUtteranceMetrics? CurrentPartialMetricsLocked()
    {
        if (_turnDetectionMode == AzureTurnDetectionMode.ClientEnergyVad &&
            _hybridVad is { IsSpeaking: true } &&
            _activeDirectCapture is not null)
        {
            return _hybridVad.CurrentUtteranceMetrics;
        }
        if (_localAudioLoopSpeaking)
            return _localAudioLoopUtteranceMetrics;
        return null;
    }

    private void MarkUtteranceCompletedLocked(string? uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
            return;
        string trimmed = uid.Trim();
        if (_settledDiscardUtteranceIds.Add(trimmed))
        {
            _settledDiscardUtteranceOrder.Enqueue(trimmed);
            while (_settledDiscardUtteranceOrder.Count > 128)
                _settledDiscardUtteranceIds.Remove(_settledDiscardUtteranceOrder.Dequeue());
        }
    }

    private void QueueDiscardLocked(
        ref List<(string Uid, SpeechDiscardReason Reason)>? discards,
        string? uid,
        SpeechDiscardReason reason)
    {
        if (string.IsNullOrWhiteSpace(uid))
            return;
        string trimmed = uid.Trim();
        if (!_settledDiscardUtteranceIds.Add(trimmed))
            return;
        _settledDiscardUtteranceOrder.Enqueue(trimmed);
        while (_settledDiscardUtteranceOrder.Count > 128)
            _settledDiscardUtteranceIds.Remove(_settledDiscardUtteranceOrder.Dequeue());
        discards ??= [];
        discards.Add((trimmed, reason));
    }

    private void EmitDiscards(List<(string Uid, SpeechDiscardReason Reason)>? discards)
    {
        if (discards is null || discards.Count == 0 || Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var (uid, reason) in discards)
            SpeechDiscarded?.Invoke(uid, reason);
    }

    private bool IsStaleCommittedItemIdLocked(string? itemId)
    {
        if (string.IsNullOrEmpty(itemId))
            return false;
        return _pendingCommitSlots.Any(s => string.Equals(s.BoundItemId, itemId, StringComparison.Ordinal))
            || _committedItemIds.Contains(itemId)
            || _recentlyFinishedItemIds.Contains(itemId)
            || _suppressedItemIds.Contains(itemId)
            || _timedOutItemIds.Contains(itemId);
    }

    private bool ShouldDropStalePartialEventLocked(string? itemId)
    {
        if (string.IsNullOrEmpty(itemId))
            return false;
        if (_recentlyFinishedItemIds.Contains(itemId))
            return true;
        return (IsLocalVadSpeakingLocked() || _serverVadSpeechActive) && IsStaleCommittedItemIdLocked(itemId);
    }

    private void RecordFinishedItemIdLocked(string itemId)
    {
        if (string.IsNullOrEmpty(itemId))
            return;
        _recentlyFinishedItemIds.Add(itemId);
        while (_recentlyFinishedItemIds.Count > MaxTrackedCommittedItemIds)
            _recentlyFinishedItemIds.RemoveAt(0);
    }

    private void CancelDirectDormancyTimerLocked()
    {
        CancellationTokenSource? old = _directDormancyCts;
        _directDormancyCts = null;
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
        }
    }

    private void ResetDirectDormancyTimerLocked()
    {
        CancelDirectDormancyTimerLocked();
        // PR #125 R1 P1 #9: Direct dormancy timer applies ONLY to override/direct mode; Live RunAsync sockets
        // are managed exclusively by IdleDormancyMonitorAsync which actually closes and disposes `_socket`!
        if (_outboundSenderOverride is null || _manualAudioSent || _manualPrefixBytes != 0 || _manualSetup is not null)
            return;
        TimeSpan timeout = IdleDormancyTimeout;
        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
            return;
        if (Volatile.Read(ref _stopped) != 0 || Volatile.Read(ref _disposed) != 0)
            return;

        var cts = new CancellationTokenSource();
        _directDormancyCts = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(timeout, token).ConfigureAwait(false);
                bool enterDormant = false;
                lock (_stateLock)
                {
                    if (!token.IsCancellationRequested &&
                        ReferenceEquals(_directDormancyCts, cts) &&
                        ConnectionState == VoiceConnectionState.Ready &&
                        !IsLocalVadSpeakingLocked() &&
                        !_serverVadSpeechActive &&
                        Volatile.Read(ref _stopped) == 0 &&
                        Volatile.Read(ref _disposed) == 0)
                    {
                        _directDormancyCts = null;
                        enterDormant = true;
                    }
                }
                if (enterDormant)
                    SetConnectionState(VoiceConnectionState.Hibernating);
            }
            catch (OperationCanceledException)
            {
                // Cancelled cleanly by new speech/activity/stop.
            }
            finally
            {
                try { cts.Dispose(); } catch { }
            }
        }, CancellationToken.None);
    }

    private static bool IsDirectTransportFailure(Exception ex) =>
        ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException;

    private async Task<bool> SendRawJsonDirectAsync(string json, CancellationToken ct, ulong? expectedGeneration = null,
        ManualBatch? manual = null, bool closeLiveSocketOnError = true)
    {
        if (_outboundSenderOverride is not null)
        {
            if (_turnDetectionMode != AzureTurnDetectionMode.ManualCommit || expectedGeneration is not { } manualGeneration)
            {
                if (expectedGeneration is { } gen)
                {
                    lock (_stateLock)
                    {
                        if (_connectionGeneration != gen || Volatile.Read(ref _stopped) != 0)
                            return false;
                    }
                }
                _outboundSenderOverride(json);
                return true;
            }
            ArgumentNullException.ThrowIfNull(manual);
            lock (_stateLock)
            {
                if (_activeConnectionGeneration != manualGeneration || Volatile.Read(ref _stopped) != 0)
                    throw new InvalidOperationException("The manual transcription connection changed before dispatch.");
                _manualSender = (Environment.CurrentManagedThreadId, manual);
            }
            bool sent = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                _outboundSenderOverride(json);
                sent = true;
            }
            finally
            {
                lock (_stateLock)
                    _manualSender = default;
                if (!sent)
                    IsolateManualSender(manualGeneration, manual.Gate);
            }
            return true;
        }
        if (expectedGeneration is null || _turnDetectionMode == AzureTurnDetectionMode.ServerVad)
        {
            IVoiceSocketAdapter? direct;
            lock (_stateLock)
            {
                if (expectedGeneration is { } gen && _connectionGeneration != gen)
                    return false;
                direct = GetOpenSocketLocked();
            }
            if (direct is not null)
            {
                await direct.SendTextAsync(json, ct).ConfigureAwait(false);
                return true;
            }
            return false;
        }

        // Retire only the transport that owned this write, even if receive has already
        // observed CloseReceived or a replacement socket opens before the exception.
        IVoiceSocketAdapter socket;
        long generation;
        lock (_stateLock)
        {
            if (_activeConnectionGeneration != expectedGeneration || _socket is null)
                throw new WebSocketException("The audio connection changed before dispatch.");
            socket = _socket;
            generation = _socketGeneration;
        }
        try
        {
            if (socket.State != WebSocketState.Open)
                throw new WebSocketException("The audio connection closed before dispatch.");
            await socket.SendTextAsync(json, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (IsDirectTransportFailure(ex))
        {
            if (closeLiveSocketOnError && Volatile.Read(ref _stopped) == 0)
                await HandleSocketClosedAsync(socket, generation, isError: true).ConfigureAwait(false);
            throw;
        }
    }

    private async Task SendDirectResidualClearAsync(
        ulong expectedGeneration,
        string reason,
        CancellationToken ct,
        Func<Task>? onFailureBeforeLiveClose = null)
    {
        bool hasUnflushedAudio;
        lock (_stateLock)
            hasUnflushedAudio = _connectionGeneration == expectedGeneration && _directOutboundAudioBytes > 0;
        if (!hasUnflushedAudio)
            return;

        await SendDirectClearCoreAsync(expectedGeneration, ct, reason, rethrowOnFailure: false, onFailureBeforeLiveClose).ConfigureAwait(false);
    }

    private async Task SendDirectClearCoreAsync(
        ulong expectedGeneration,
        CancellationToken ct,
        string reason,
        bool rethrowOnFailure,
        Func<Task>? onFailureBeforeLiveClose = null)
    {
        int bytesBeforeClear;
        lock (_stateLock)
            bytesBeforeClear = _connectionGeneration == expectedGeneration ? _directOutboundAudioBytes : 0;

        try
        {
            bool sent = await SendRawJsonDirectAsync(
                """{"type":"input_audio_buffer.clear"}""",
                ct,
                expectedGeneration,
                closeLiveSocketOnError: onFailureBeforeLiveClose is null).ConfigureAwait(false);
            if (sent)
            {
                lock (_stateLock)
                {
                    if (_connectionGeneration == expectedGeneration)
                        ResetDirectBufferBytesLocked(clearDirty: _directDirtyBufferGeneration == expectedGeneration);
                }
            }
        }
        catch (Exception ex)
        {
            try
            {
                if (onFailureBeforeLiveClose is not null)
                    await onFailureBeforeLiveClose().ConfigureAwait(false);
            }
            finally
            {
                int remainingBytes = 0;
                IVoiceSocketAdapter? dirtyLiveSocket = null;
                long dirtySocketGen = 0;
                lock (_stateLock)
                {
                    if (_connectionGeneration == expectedGeneration && _directOutboundAudioBytes > 0)
                    {
                        remainingBytes = _directOutboundAudioBytes;
                        if (_outboundSenderOverride is not null)
                        {
                            _directDirtyBufferGeneration = expectedGeneration;
                        }
                        else if (_socket is not null && _activeConnectionGeneration == expectedGeneration)
                        {
                            dirtyLiveSocket = _socket;
                            dirtySocketGen = _socketGeneration;
                        }
                    }
                }
                if (dirtyLiveSocket is not null && Volatile.Read(ref _stopped) == 0)
                    await HandleSocketClosedAsync(dirtyLiveSocket, dirtySocketGen, isError: true).ConfigureAwait(false);
                int reportedBytes = remainingBytes > 0 ? remainingBytes : bytesBeforeClear;
                if (reportedBytes > 0)
                {
                    _telemetry.RecordEvent("voice.asr_residual_clear_failed", 0, new Dictionary<string, object?>
                    {
                        ["buffered_bytes"] = reportedBytes,
                        ["reason"] = reason,
                        ["connection_generation"] = expectedGeneration,
                        ["error"] = ex.GetType().Name
                    });
                }
            }
            if (rethrowOnFailure)
                throw;
        }
    }

    private async Task SendAudioAppendDirectAsync(byte[] pcmBytes, CancellationToken ct, ulong? expectedGeneration = null,
        ManualBatch? manual = null)
    {
        ulong bufferEpochBeforeSend = 0;
        if (manual is null)
        {
            lock (_stateLock)
            {
                if (expectedGeneration is { } checkGen &&
                    (_connectionGeneration != checkGen || IsDirectBufferDirtyLocked(checkGen)))
                    return;
                bufferEpochBeforeSend = _directBufferResetEpoch;
            }
        }

        string json = JsonSerializer.Serialize(new
        {
            type = "input_audio_buffer.append",
            audio = Convert.ToBase64String(pcmBytes)
        });
        bool sent = await SendRawJsonDirectAsync(json, ct, expectedGeneration, manual).ConfigureAwait(false);
        if (sent && manual is null)
        {
            lock (_stateLock)
            {
                if ((expectedGeneration is null || _connectionGeneration == expectedGeneration.Value) &&
                    _directBufferResetEpoch == bufferEpochBeforeSend)
                {
                    long updated = (long)_directOutboundAudioBytes + pcmBytes.Length;
                    _directOutboundAudioBytes = updated > int.MaxValue ? int.MaxValue : (int)updated;
                }
            }
        }
    }

    private async Task SendCommitDirectAsync(
        SpeechUtteranceMetrics? metrics,
        PartialASRShadowSnapshot? preCommitSnapshot,
        double? endpointLatencyMs,
        SmartTurnProbeResult? smartTurnProbe,
        string? preferredItemId,
        CancellationToken ct,
        ulong expectedGeneration,
        string? explicitUtteranceId = null,
        ManualBatch? manual = null)
    {
        Guid token = Guid.NewGuid();
        double commitAt = _nowProvider();
        PartialASRShadowSnapshot snapshot = (preCommitSnapshot ?? new PartialASRShadowSnapshot()).WithCommitTimestamp(commitAt);
        string stoppedPartial = (snapshot.EffectiveStoppedLatestPartial ?? string.Empty).Trim();
        string commitReason = manual is not null ? "manual" : smartTurnProbe?.Decision ?? "direct";
        string utteranceId = string.Empty;
        List<CancellationTokenSource>? evictedCts = null;
        List<(string Uid, SpeechDiscardReason Reason)>? preCheckDiscards = null;
        int? droppedShortBytes = null;
        bool dirtyRejected = false;
        bool registered = false;
        lock (_stateLock)
        {
            if (_connectionGeneration != expectedGeneration ||
                (manual is not null && (_audioBufferClearEpoch != manual.Epoch || _activeConnectionGeneration != expectedGeneration)))
                return;

            if (manual is null && IsDirectBufferDirtyLocked(expectedGeneration))
            {
                dirtyRejected = true;
                if (!string.IsNullOrWhiteSpace(explicitUtteranceId))
                    QueueDiscardLocked(ref preCheckDiscards, explicitUtteranceId.Trim(), SpeechDiscardReason.CommitFailed);
            }
            else if (manual is null && _directOutboundAudioBytes < MinimumCommitBytes)
            {
                droppedShortBytes = _directOutboundAudioBytes;
                if (!string.IsNullOrWhiteSpace(explicitUtteranceId))
                {
                    utteranceId = explicitUtteranceId.Trim();
                    QueueDiscardLocked(ref preCheckDiscards, utteranceId, SpeechDiscardReason.ShortBurst);
                }
            }
            else
            {
                // PR #113 Round-1 P1 #2: NEVER re-read _activeDirectCapture here (all callers freeze & release
                // their UID before await so a concurrent next utterance's UID can never be stolen!).
                utteranceId = !string.IsNullOrWhiteSpace(explicitUtteranceId)
                    ? explicitUtteranceId.Trim()
                    : AllocateShadowUtteranceIdLocked(preferredItemId);
                if (!string.IsNullOrWhiteSpace(preferredItemId))
                    StoreUtteranceAliasLocked(preferredItemId, utteranceId);
                RegisterPendingCommitSlotLocked(
                    token,
                    new CommittedTurnContext(utteranceId, metrics, snapshot),
                    preboundItemId: null,
                    commitAt,
                    commitReason: commitReason,
                    ref evictedCts);
                _lastSpeechStoppedItemId = utteranceId;
                StoreStoppedPartialLocked(utteranceId, stoppedPartial);
                if (metrics is not null)
                    _lastSpeechStoppedMetrics = metrics;
                registered = true;
            }
        }
        CancelAllCts(evictedCts);
        EmitDiscards(preCheckDiscards);

        if (dirtyRejected)
            return;

        if (droppedShortBytes is { } shortBytes)
        {
            RecordDroppedEmptyCommitTelemetry(shortBytes, commitReason, string.IsNullOrEmpty(utteranceId) ? null : utteranceId);
            if (shortBytes > 0)
                await SendDirectResidualClearAsync(expectedGeneration, "short_direct_commit", ct).ConfigureAwait(false);
            return;
        }
        if (!registered)
            return;

        bool sent;
        try
        {
            double sendTimeoutSec = _commitFinalTimeoutSeconds > 0.0 ? _commitFinalTimeoutSeconds : 10.0;
            using var commitSendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            commitSendCts.CancelAfter(TimeSpan.FromSeconds(sendTimeoutSec));
            sent = await SendRawJsonDirectAsync("""{"type":"input_audio_buffer.commit"}""", commitSendCts.Token, expectedGeneration, manual).ConfigureAwait(false);
        }
        catch
        {
            RemovePendingCommitEntryByToken(token);
            List<(string Uid, SpeechDiscardReason Reason)>? commitErrDiscards = null;
            lock (_stateLock)
            {
                QueueDiscardLocked(ref commitErrDiscards, utteranceId, SpeechDiscardReason.CommitFailed);
                if (manual is null)
                    MarkDirectBufferDirtyIfUnflushedLocked(expectedGeneration);
            }
            EmitDiscards(commitErrDiscards);
            throw;
        }

        if (!sent)
        {
            RemovePendingCommitEntryByToken(token);
            List<(string Uid, SpeechDiscardReason Reason)>? unsentDiscards = null;
            lock (_stateLock)
            {
                QueueDiscardLocked(ref unsentDiscards, utteranceId, SpeechDiscardReason.CommitFailed);
                if (manual is null)
                    MarkDirectBufferDirtyIfUnflushedLocked(expectedGeneration);
            }
            EmitDiscards(unsentDiscards);
            return;
        }

        if (manual is null)
        {
            lock (_stateLock)
            {
                if (_connectionGeneration == expectedGeneration)
                    ResetDirectBufferBytesLocked();
            }
        }

        if (manual is not null)
            manual.AfterSend += PublishCommit;
        else
            PublishCommit();

        void PublishCommit()
        {
            if (manual is not null)
            {
                lock (_stateLock)
                    if (_activeConnectionGeneration != expectedGeneration)
                        return;
            }
            if (Volatile.Read(ref _stopped) == 0)
            {
                if (metrics is not null)
                {
                    LogUtteranceMetrics(metrics, endpointLatencyMs, smartTurnProbe, utteranceId);
                    UtteranceMetricsCommitted?.Invoke(metrics);
                }
                SpeechStoppedWithContext?.Invoke(utteranceId, stoppedPartial, endpointLatencyMs, metrics, smartTurnProbe);
                SpeechStopped?.Invoke(endpointLatencyMs, metrics, smartTurnProbe);
            }

            lock (_stateLock)
                StartPendingCommitSlotDeadlineLocked(token);
        }
    }

    private string BuildSessionUpdateJson()
    {
        object? turnDetection = _turnDetectionMode == AzureTurnDetectionMode.ServerVad
            ? new { type = "server_vad" }
            : null;
        return JsonSerializer.Serialize(new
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
                        transcription = new { model = _speechModel },
                        turn_detection = turnDetection
                    }
                }
            }
        });
    }

    private void LogSmartTurnProbe(SmartTurnProbeResult probe, string? utteranceId = null)
    {
        var fields = new Dictionary<string, object?>
        {
            ["infer_ms"] = Math.Round(probe.InferenceMs, 2),
            ["trailing_silence_ms"] = Math.Round(probe.TrailingSilenceMs, 1),
            ["decision"] = probe.Decision,
            ["early_stepped_commit"] = probe.EarlySteppedCommit
        };
        if (!string.IsNullOrWhiteSpace(utteranceId))
            fields["utterance_id"] = utteranceId.Trim();
        if (probe.Probability is { } prob)
        {
            double rounded = Math.Round(prob, 4);
            fields["prob"] = rounded;
            fields["smart_turn_prob"] = rounded;
        }
        _telemetry.RecordEvent("smart_turn.probe", 0, fields);
    }

    private void LogSmartTurnShadowTelemetry(
        SmartTurnShadowTelemetry shadow,
        string outcome,
        string? utteranceId = null)
    {
        var fields = new Dictionary<string, object?>
        {
            ["did_resume_after_shadow"] = shadow.DidResumeAfterShadow,
            ["outcome"] = outcome
        };
        if (!string.IsNullOrWhiteSpace(utteranceId))
            fields["utterance_id"] = utteranceId.Trim();
        if (shadow.Shadow240msProb is { } p240)
            fields["shadow_240ms_prob"] = Math.Round(p240, 4);
        if (shadow.Shadow240ActualMs is { } actual240)
            fields["shadow_240_actual_ms"] = Math.Round(actual240, 1);
        if (shadow.Shadow240InferMs is { } infer240)
            fields["shadow_240_infer_ms"] = Math.Round(infer240, 2);
        if (shadow.Shadow320msProb is { } p320)
            fields["shadow_320ms_prob"] = Math.Round(p320, 4);
        if (shadow.Shadow320ActualMs is { } actual320)
            fields["shadow_320_actual_ms"] = Math.Round(actual320, 1);
        if (shadow.Shadow320InferMs is { } infer320)
            fields["shadow_320_infer_ms"] = Math.Round(infer320, 2);
        _telemetry.RecordEvent("smart_turn.shadow", 0, fields);
    }

    private void LogUtteranceMetrics(
        SpeechUtteranceMetrics metrics,
        double? endpointLatencyMs,
        SmartTurnProbeResult? smartTurnProbe,
        string? utteranceId = null)
    {
        var fields = new Dictionary<string, object?>
        {
            ["detector"] = _hybridVad?.SpeechDetector?.Name ?? "energy",
            ["peak_rms"] = Math.Round(metrics.PeakRms, 4),
            ["mean_rms"] = Math.Round(metrics.MeanRms, 4),
            ["duration_ms"] = Math.Round(metrics.SpeechDurationMs, 1),
            ["frame_count"] = metrics.FrameCount,
            ["early_stepped_commit"] = smartTurnProbe?.EarlySteppedCommit ?? false
        };
        if (!string.IsNullOrWhiteSpace(utteranceId))
            fields["utterance_id"] = utteranceId.Trim();
        if (endpointLatencyMs is { } lat)
            fields["endpoint_latency_ms"] = Math.Round(lat, 1);
        double? trailing = smartTurnProbe?.TrailingSilenceMs ?? endpointLatencyMs;
        if (trailing is { } trailMs)
            fields["trailing_silence_ms"] = Math.Round(trailMs, 1);
        if (smartTurnProbe?.Probability is { } prob)
            fields["smart_turn_prob"] = Math.Round(prob, 4);
        _telemetry.RecordEvent("vad.utterance_metrics", 0, fields);
    }

    private void LogPartialShadowEval(PartialASRShadowEvaluation eval, string? utteranceId = null)
    {
        var fields = new Dictionary<string, object?>
        {
            ["had_stable_partial"] = eval.HadStablePartial,
            ["had_stopped_partial"] = eval.HadStoppedPartial,
            ["stable_partial_revised"] = eval.StablePartialRevised,
            ["exact_match"] = eval.ExactMatch,
            ["prefix_match"] = eval.PrefixMatch,
            ["stable_strict_match"] = eval.StableStrictMatch,
            ["stopped_strict_match"] = eval.StoppedStrictMatch,
            ["first_stable_partial_chars"] = eval.FirstStablePartialChars,
            ["stopped_latest_partial_chars"] = eval.StoppedLatestPartialChars,
            ["final_chars"] = eval.FinalChars,
            ["speculative_lead_ms"] = Math.Round(eval.SpeculativeLeadMs, 1)
        };
        if (!string.IsNullOrWhiteSpace(utteranceId))
            fields["utterance_id"] = utteranceId.Trim();
        if (eval.StrictDiffKind is { } kind)
            fields["strict_diff_kind"] = kind.ToTelemetryTag();
        if (eval.StableStrictDiffKind is { } stableKind)
            fields["stable_strict_diff_kind"] = stableKind.ToTelemetryTag();
        if (eval.StoppedStrictDiffKind is { } stoppedKind)
            fields["stopped_strict_diff_kind"] = stoppedKind.ToTelemetryTag();
        if (eval.CommitToFinalMs is { } commitMs)
            fields["commit_to_final_ms"] = Math.Round(commitMs, 1);
        if (eval.LastVoicedToFinalMs is { } voicedMs)
            fields["last_voiced_to_final_ms"] = Math.Round(voicedMs, 1);
        _telemetry.RecordEvent("voice.partial_shadow_eval", 0, fields);
    }

    private void LogPartialClauseTimeline(PartialClauseTimelineEvaluation timeline, string? utteranceId = null)
    {
        var fields = new Dictionary<string, object?>
        {
            ["partial_revision_count"] = timeline.PartialRevisionCount,
            ["had_actionable_clause"] = timeline.FirstActionableClauseAt.HasValue,
            ["had_stable_partial"] = timeline.HadStablePartial,
            ["clause_prefix_chars"] = timeline.ClausePrefixChars,
            ["clause_prefix_matched_final"] = timeline.ClausePrefixMatchedFinal
        };
        if (!string.IsNullOrWhiteSpace(utteranceId))
            fields["utterance_id"] = utteranceId.Trim();
        if (timeline.FirstPartialAt is { } firstPartialAt)
            fields["first_partial_at"] = Math.Round(firstPartialAt, 3);
        if (timeline.FirstActionableClauseAt is { } firstActionableAt)
            fields["first_actionable_clause_at"] = Math.Round(firstActionableAt, 3);
        if (timeline.FirstActionablePrefixBeforeAcousticEosMs is { } acousticLeadMs)
            fields["first_actionable_prefix_before_acoustic_eos_ms"] = Math.Round(acousticLeadMs, 1);
        if (timeline.FirstActionablePrefixBeforeCommitMs is { } commitLeadMs)
            fields["first_actionable_prefix_before_commit_ms"] = Math.Round(commitLeadMs, 1);
        if (timeline.FirstActionablePrefixBeforeEosMs is { } eosLeadMs)
            fields["first_actionable_prefix_before_eos_ms"] = Math.Round(eosLeadMs, 1);
        if (timeline.UtteranceDurationMs is { } durationMs)
            fields["utterance_duration_ms"] = Math.Round(durationMs, 1);
        if (!string.IsNullOrEmpty(timeline.ClausePrefixCandidate))
        {
            string candidate = timeline.ClausePrefixCandidate;
            fields["clause_prefix_candidate"] = _telemetry.KeepText
                ? (candidate.Length > 120 ? candidate[..120] : candidate)
                : $"<redacted:{candidate.Length}>";
        }
        _telemetry.RecordEvent("voice.partial_clause_timeline", 0, fields);
    }

    private static (string? Code, string Message) ExtractErrorInfo(JsonElement root, string fallbackMessage)
    {
        var errObj = GetProperty(root, "error");
        string? code = GetString(errObj, "code");
        string? message = GetString(errObj, "message") ?? GetString(root, "message");
        return (string.IsNullOrWhiteSpace(code) ? null : code.Trim(),
                string.IsNullOrWhiteSpace(message) ? fallbackMessage : message.Trim());
    }

    private static string? NormalizeItemId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        return raw.Trim();
    }

    private bool IsUtteranceCancelled(string utteranceId)
    {
        lock (_stateLock)
            return _cancelledUtteranceIds.Contains(utteranceId);
    }

    private IVoiceSocketAdapter? GetOpenSocketLocked() =>
        _socket is { State: WebSocketState.Open } s ? s : null;

    private IVoiceSocketAdapter? GetOpenSocket()
    {
        lock (_stateLock)
            return GetOpenSocketLocked();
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

    private void TouchActivity()
    {
        Volatile.Write(ref _lastActivityUtcTicks, DateTimeOffset.UtcNow.Ticks);
        Volatile.Write(ref _lastActivityMonoTimestamp, Stopwatch.GetTimestamp());
    }

    private bool IsSocketIdleForDormancyLocked()
    {
        if (_socket is null || ConnectionState != VoiceConnectionState.Ready)
            return false;
        if (_manualAudioSent || _manualPrefixBytes != 0 || _manualSetup is not null)
            return false;
        return _activeOutbox?.HasWork != true &&
               _activeStreamingUtterance is null &&
               _currentAudioUtteranceId is null &&
               !_serverVadSpeechActive &&
               !IsLocalVadSpeakingLocked() &&
               _byItemId.Count == 0 &&
               _pendingCommitSlots.Count == 0 &&
               _continuationChains.Count == 0 &&
               _directSendTail.IsCompleted;
    }

    private void CancelSocketDormancyTimerLocked()
    {
        CancellationTokenSource? old = _socketDormancyCts;
        _socketDormancyCts = null;
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Zero-polling event-driven one-shot monotonic dormancy scheduler (Codex Playbook A P1).
    /// Arms a single deadline timer ONLY while Ready with a positive finite <see cref="IdleDormancyTimeout"/>;
    /// zero periodic wakeups when Hibernating, Disconnected, or disabled!
    /// </summary>
    private void ScheduleSocketDormancyTimerLocked()
    {
        CancelSocketDormancyTimerLocked();
        TimeSpan timeout = _idleDormancyTimeout;
        if (_socket is null ||
            ConnectionState != VoiceConnectionState.Ready ||
            Volatile.Read(ref _stopped) != 0 ||
            Volatile.Read(ref _disposed) != 0 ||
            timeout <= TimeSpan.Zero ||
            timeout == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        long targetSocketGen = _socketGeneration;
        ulong? targetConnGen = _activeConnectionGeneration;
        long lastMono = Volatile.Read(ref _lastActivityMonoTimestamp);
        if (lastMono == 0)
        {
            lastMono = Stopwatch.GetTimestamp();
            Volatile.Write(ref _lastActivityMonoTimestamp, lastMono);
        }
        double elapsedSec = Math.Max(0.0, (Stopwatch.GetTimestamp() - lastMono) / (double)Stopwatch.Frequency);
        TimeSpan delay = timeout - TimeSpan.FromSeconds(elapsedSec);
        if (delay < TimeSpan.FromMilliseconds(1))
            delay = TimeSpan.FromMilliseconds(1);

        var cts = new CancellationTokenSource();
        _socketDormancyCts = cts;
        CancellationToken token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || Volatile.Read(ref _stopped) != 0 || Volatile.Read(ref _disposed) != 0)
                    return;

                // Codex R1 P1#2: Atomically verify CTS identity, generation, current timeout, monotonic elapsed,
                // idle invariants, AND detach the socket inside ONE SINGLE _stateLock (zero two-lock TOCTOU!).
                IVoiceSocketAdapter? socketToClose = null;
                CancellationTokenSource? socketCts = null;
                Task? receiveTask = null;
                long? detachedSocketGen = null;
                List<CancellationTokenSource>? toCancel = null;
                List<(string Uid, SpeechDiscardReason Reason)>? stopDiscards = null;
                bool detached = false;
                lock (_stateLock)
                {
                    if (!ReferenceEquals(_socketDormancyCts, cts) ||
                        _socketGeneration != targetSocketGen ||
                        _activeConnectionGeneration != targetConnGen ||
                        ConnectionState != VoiceConnectionState.Ready ||
                        _socket is null)
                    {
                        return;
                    }

                    TimeSpan currentTimeout = _idleDormancyTimeout;
                    if (currentTimeout <= TimeSpan.Zero || currentTimeout == Timeout.InfiniteTimeSpan)
                    {
                        CancelSocketDormancyTimerLocked();
                        return;
                    }

                    double latestElapsedSec = Math.Max(0.0,
                        (Stopwatch.GetTimestamp() - Volatile.Read(ref _lastActivityMonoTimestamp)) / (double)Stopwatch.Frequency);
                    if (latestElapsedSec + 0.005 < currentTimeout.TotalSeconds || !IsSocketIdleForDormancyLocked())
                    {
                        if (latestElapsedSec + 0.005 >= currentTimeout.TotalSeconds)
                            Volatile.Write(ref _lastActivityMonoTimestamp, Stopwatch.GetTimestamp());
                        ScheduleSocketDormancyTimerLocked();
                        return;
                    }

                    DetachActiveSocketCoreLocked(
                        SpeechDiscardReason.Disconnected,
                        clearTracking: false,
                        out socketToClose,
                        out socketCts,
                        out receiveTask,
                        out long genDetached,
                        ref toCancel,
                        ref stopDiscards);
                    detachedSocketGen = genDetached;
                    detached = true;
                }

                if (detached)
                {
                    await FinishDetachedSocketCloseAsync(
                        socketToClose, socketCts, receiveTask, detachedSocketGen,
                        VoiceConnectionState.Hibernating, "IdleDormancy", toCancel, stopDiscards).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on activity, dormancy, or shutdown.
            }
        }, CancellationToken.None);
    }

    private void CancelKeepalivePingLoopLocked()
    {
        CancellationTokenSource? old = _keepalivePingCts;
        _keepalivePingCts = null;
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
        }
    }

    private void StartKeepalivePingLoopLocked(long targetSocketGen, ulong targetConnGen)
    {
        CancelKeepalivePingLoopLocked();
        Func<CancellationToken, Task>? pingOverride = KeepalivePingOverrideForTesting;
        TimeSpan interval = KeepalivePingInterval;
        // Real ClientWebSocketAdapter uses native .NET 10 KeepAliveInterval + KeepAliveTimeout (zero duplicate timer);
        // only spawn an application-level ping loop when a deterministic KeepalivePingOverrideForTesting is injected!
        if (pingOverride is null || interval <= TimeSpan.Zero || interval == Timeout.InfiniteTimeSpan)
            return;

        var cts = new CancellationTokenSource();
        _keepalivePingCts = cts;
        CancellationToken token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested &&
                       Volatile.Read(ref _stopped) == 0 &&
                       Volatile.Read(ref _disposed) == 0)
                {
                    await Task.Delay(interval, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested)
                        return;

                    IVoiceSocketAdapter? activeSocket;
                    bool isIdleForPing;
                    lock (_stateLock)
                    {
                        if (!ReferenceEquals(_keepalivePingCts, cts) ||
                            _socketGeneration != targetSocketGen ||
                            _activeConnectionGeneration != targetConnGen ||
                            ConnectionState != VoiceConnectionState.Ready ||
                            _socket is null)
                        {
                            return;
                        }
                        activeSocket = _socket;
                        isIdleForPing = IsSocketIdleForDormancyLocked();
                    }

                    // Active speech or uncommitted manual audio already keeps the socket active; skip app-level ping.
                    if (!isIdleForPing)
                        continue;

                    try
                    {
                        await pingOverride(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        bool stale;
                        bool idleOnFailure;
                        lock (_stateLock)
                        {
                            stale = !ReferenceEquals(_keepalivePingCts, cts) ||
                                    _socketGeneration != targetSocketGen ||
                                    _activeConnectionGeneration != targetConnGen ||
                                    ConnectionState != VoiceConnectionState.Ready ||
                                    !ReferenceEquals(_socket, activeSocket);
                            idleOnFailure = !stale && IsSocketIdleForDormancyLocked();
                        }
                        if (stale)
                            return;

                        _telemetry.RecordEvent("transcription.keepalive_ping_failed", 0, new Dictionary<string, object?>
                        {
                            ["error"] = ex.GetType().Name,
                            ["connection_generation"] = targetConnGen
                        });

                        if (idleOnFailure)
                        {
                            await CloseAndDisposeActiveSocketAsync(
                                VoiceConnectionState.Hibernating,
                                expectedSocketGeneration: targetSocketGen,
                                expectedConnectionGeneration: targetConnGen,
                                requireIdle: true).ConfigureAwait(false);
                        }
                        else if (activeSocket is not null)
                        {
                            await HandleSocketClosedAsync(activeSocket, targetSocketGen, isError: true).ConfigureAwait(false);
                        }
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on dormancy or shutdown.
            }
        }, CancellationToken.None);
    }

    private void PublishSessionReady(ulong? manualGeneration = null)
    {
        SetConnectionState(VoiceConnectionState.Ready, expectedConnection: manualGeneration);
        if (manualGeneration.HasValue)
        {
            _ = FlushManualSetupAsync(manualGeneration.Value);
            lock (_stateLock)
                if (IsEventGenerationStaleLocked(manualGeneration) || ConnectionState != VoiceConnectionState.Ready)
                    return;
        }
        if (Volatile.Read(ref _stopped) == 0)
            TranscriptionConnected?.Invoke(_speechModel, ActiveVadMode);
        if (_outboundSenderOverride is not null)
        {
            lock (_stateLock)
                if (!IsEventGenerationStaleLocked(manualGeneration) && !IsLocalVadSpeakingLocked() && !_serverVadSpeechActive)
                    ResetDirectDormancyTimerLocked();
        }
    }

    private void SetConnectionState(VoiceConnectionState state, long? closedGeneration = null, ulong? expectedConnection = null) =>
        _ = SetConnectionState(state, closedGeneration, expectedConnection, handshakeMetrics: null, deferNotifications: false, out _, out _);

    private bool SetConnectionState(
        VoiceConnectionState state,
        long? closedGeneration,
        ulong? expectedConnection,
        PendingHandshakeMetrics? handshakeMetrics,
        bool deferNotifications,
        out VoiceHandshakeTelemetry? publishedHandshake,
        out Action? deferredStateNotify)
    {
        int prev;
        publishedHandshake = null;
        deferredStateNotify = null;
        List<(string Uid, SpeechDiscardReason Reason)>? startupDiscards = null;
        // PR #195 R1 P1#2: Sample _nowProvider() BEFORE acquiring _stateLock so no external delegate executes
        // inside the critical section and revocation/Ready commit remain strictly atomic under _stateLock.
        double now = state == VoiceConnectionState.Ready ? _nowProvider() : 0.0;
        lock (_stateLock)
        {
            if (expectedConnection.HasValue && expectedConnection != _connectionGeneration)
                return false;
            if (expectedConnection.HasValue && state == VoiceConnectionState.Ready &&
                (_activeConnectionGeneration != expectedConnection ||
                 Volatile.Read(ref _stopped) != 0 ||
                 Volatile.Read(ref _disposed) != 0 ||
                 _activeRunCts is { IsCancellationRequested: true } ||
                 (handshakeMetrics.HasValue && _socket is null)))
                return false;
            if (closedGeneration.HasValue && (_socketGeneration != closedGeneration.Value + 1 ||
                _socket is not null || ConnectionState == VoiceConnectionState.Connecting))
                return false;
            if (_activeOutbox is { } activeBox && state == VoiceConnectionState.Ready)
                DiscardExpiredLocked(activeBox, now, HandshakeTimeout.TotalSeconds, ref startupDiscards);
            if (_activeOutbox is { Starting: true } startup &&
                state is VoiceConnectionState.Ready or VoiceConnectionState.Hibernating)
            {
                if (state == VoiceConnectionState.Hibernating)
                {
                    startup.ResetIdleCapture = true;
                    ClearPreRollLocked();
                    DiscardUnsentLocked(startup, SpeechDiscardReason.Disconnected, ref startupDiscards);
                }
                startup.FinishStartup();
            }
            if (state == VoiceConnectionState.Ready && handshakeMetrics is { } hm)
            {
                int totalBufferedBytes = 0;
                double? oldestEnqueuedAt = null;
                if (_activeOutbox is { } outboxSnapshot)
                {
                    (int outboxBytes, double? outboxOldest) = outboxSnapshot.GetBufferedAudioSnapshot();
                    totalBufferedBytes += outboxBytes;
                    if (outboxOldest.HasValue && (!oldestEnqueuedAt.HasValue || outboxOldest.Value < oldestEnqueuedAt.Value))
                        oldestEnqueuedAt = outboxOldest.Value;
                }
                int currentMuteEpoch = Volatile.Read(ref _muteEpoch);
                if (!Muted)
                {
                    for (int i = 0; i < _pendingDirectHandshakeAudio.Count; i++)
                    {
                        var entry = _pendingDirectHandshakeAudio[i];
                        if (entry.Bytes <= 0 ||
                            entry.ClearEpoch != _audioBufferClearEpoch ||
                            entry.MuteEpoch != currentMuteEpoch)
                        {
                            continue;
                        }
                        totalBufferedBytes += entry.Bytes;
                        if (!oldestEnqueuedAt.HasValue || entry.EnqueuedAt < oldestEnqueuedAt.Value)
                            oldestEnqueuedAt = entry.EnqueuedAt;
                    }
                }

                double bytesPerMs = SampleRate * sizeof(short) / 1000.0;
                double bufferedPcmMs = Math.Round(totalBufferedBytes / bytesPerMs, 1, MidpointRounding.AwayFromZero);
                double oldestPcmAgeMs = oldestEnqueuedAt.HasValue
                    ? RoundStageMs(now - oldestEnqueuedAt.Value)
                    : 0.0;

                publishedHandshake = new VoiceHandshakeTelemetry(
                    Model: _speechModel,
                    Vad: ActiveVadMode,
                    ConnectTrigger: hm.Trigger,
                    AuthMs: hm.AuthMs,
                    WsOpenMs: hm.WsOpenMs,
                    SessionUpdatedMs: hm.SessionUpdatedMs,
                    BufferedPcmMs: bufferedPcmMs,
                    OldestPcmAgeMs: oldestPcmAgeMs,
                    ConnectionGeneration: expectedConnection ?? _connectionGeneration);
                _lastHandshakeTelemetry = publishedHandshake;
            }
            prev = Interlocked.Exchange(ref _connectionState, (int)state);
        }
        if (deferNotifications)
        {
            deferredStateNotify = () =>
            {
                try { EmitDiscards(startupDiscards); } catch { }
                if (prev != (int)state)
                {
                    try { ConnectionStateChanged?.Invoke(state); } catch { }
                    bool wasDormant = prev == (int)VoiceConnectionState.Hibernating;
                    bool isDormant = state == VoiceConnectionState.Hibernating;
                    if (wasDormant != isDormant)
                    {
                        try { DormancyChanged?.Invoke(isDormant); } catch { }
                    }
                }
            };
        }
        else
        {
            EmitDiscards(startupDiscards);
            if (prev != (int)state)
            {
                ConnectionStateChanged?.Invoke(state);
                bool wasDormant = prev == (int)VoiceConnectionState.Hibernating;
                bool isDormant = state == VoiceConnectionState.Hibernating;
                if (wasDormant != isDormant)
                    DormancyChanged?.Invoke(isDormant);
            }
        }
        return true;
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
        ClearBuffer
    }

    private readonly record struct OutboundCommand(
        OutboundCommandKind Kind,
        string UtteranceId,
        byte[]? Payload,
        SpeechUtteranceMetrics? Metrics = null,
        PartialASRShadowSnapshot? ShadowSnapshot = null,
        SmartTurnProbeResult? SmartTurnProbe = null,
        double? EndpointLatencyMs = null,
        ResidualClear? Clear = null,
        double CreatedAt = 0.0,
        double? EnqueuedAt = null);

    private sealed record CommittedTurnContext(
        string UtteranceId,
        SpeechUtteranceMetrics? Metrics,
        PartialASRShadowSnapshot? ShadowSnapshot,
        UtteranceContext? Live = null);

    private sealed class PendingCommitSlot(
        Guid token,
        ulong commitSequence,
        PendingAsrCommit commit,
        CommittedTurnContext context,
        CancellationTokenSource? deadlineCts)
    {
        public Guid Token { get; } = token;
        public ulong CommitSequence { get; } = commitSequence;
        public PendingAsrCommit Commit { get; set; } = commit;
        public CommittedTurnContext Context { get; set; } = context;
        public CancellationTokenSource? DeadlineCts { get; set; } = deadlineCts;
        public string? BoundItemId => Commit.ItemId;
    }

    private sealed record TimedOutCommitRecord(
        Guid Token,
        string UtteranceId,
        string? TelemetryUtteranceId,
        string? BoundItemId,
        double CommitMonotonicTime,
        ulong ConnectionGeneration,
        double TimedOutAt);

    private struct ActiveUtteranceShadowState
    {
        public double? SpeechStartedAt;
        public double? LastVoicedFrameAt;
        public string? LatestPartialText;
        public string? LatestItemId;
        public string? OnsetItemId;
        public string? BoundUid;
        public bool AmbiguousIdentity;
        public string? LastPartialNormalized;
        public double? LastPartialChangedAt;
        public double? FirstPartialAt;
        public int PartialRevisionCount;
        public double? FirstActionableClauseAt;
        public string? ClausePrefixCandidate;
        public double? FirstStablePartialAt;
        public string? StablePartialText;
        public string? StablePartialNormalized;
        public bool StablePartialRevised;
        public StreamingPartialTranscriptBuffer PartialBuffer;

        public readonly bool HasData =>
            SpeechStartedAt.HasValue || LastVoicedFrameAt.HasValue || LatestPartialText is not null || !PartialBuffer.IsEmpty;

        public void Reset()
        {
            SpeechStartedAt = null;
            LastVoicedFrameAt = null;
            LatestPartialText = null;
            LatestItemId = null;
            OnsetItemId = null;
            BoundUid = null;
            AmbiguousIdentity = false;
            LastPartialNormalized = null;
            LastPartialChangedAt = null;
            FirstPartialAt = null;
            PartialRevisionCount = 0;
            FirstActionableClauseAt = null;
            ClausePrefixCandidate = null;
            FirstStablePartialAt = null;
            StablePartialText = null;
            StablePartialNormalized = null;
            StablePartialRevised = false;
            PartialBuffer.Reset();
        }

        public void RecordVoicedFrame(double now)
        {
            SpeechStartedAt ??= now;
            LastVoicedFrameAt = now;
            // Resuming speech invalidates any earlier mid-sentence pause stability.
            FirstStablePartialAt = null;
            StablePartialText = null;
            StablePartialNormalized = null;
            StablePartialRevised = false;
        }

        public readonly double WallSilenceMs(double now) =>
            LastVoicedFrameAt is { } voicedAt ? Math.Max(0.0, (now - voicedAt) * 1000.0) : 0.0;

        public string? RecordIntermediate(string text, string? itemId, double now, double trailingSilenceMs)
        {
            if (!string.IsNullOrWhiteSpace(itemId))
                LatestItemId = itemId.Trim();
            string combined = PartialBuffer.ApplyIntermediate(text);
            return ApplyPartialText(combined, now, trailingSilenceMs);
        }

        public string? RecordDelta(string delta, string? itemId, double now, double trailingSilenceMs)
        {
            if (!string.IsNullOrWhiteSpace(itemId))
                LatestItemId = itemId.Trim();
            string combined = PartialBuffer.ApplyDelta(delta);
            return ApplyPartialText(combined, now, trailingSilenceMs);
        }

        public string? CheckPartialStability(double now, double trailingSilenceMs)
        {
            if (FirstStablePartialAt.HasValue ||
                LatestPartialText is null ||
                string.IsNullOrEmpty(LastPartialNormalized) ||
                LastPartialChangedAt is not { } changedAt)
            {
                return null;
            }
            const double epsilonMs = 1e-6;
            double minDurationMs = PartialASRShadowEvaluator.StablePartialMinDurationMs;
            double unchangedMs = Math.Max(0.0, (now - changedAt) * 1000.0);
            if (trailingSilenceMs + epsilonMs >= minDurationMs && unchangedMs + epsilonMs >= minDurationMs)
            {
                FirstStablePartialAt = now;
                StablePartialText = LatestPartialText;
                StablePartialNormalized = LastPartialNormalized;
                StablePartialRevised = false;
                return LatestPartialText;
            }
            return null;
        }

        public PartialASRShadowSnapshot MakePreCommitSnapshotAndReset()
        {
            // P1 #1: Never publish cross-UID ambiguous partial clause timeline fields on a different utterance's Final!
            bool timelineValid = !AmbiguousIdentity;
            string? candidatePartial = StablePartialText ?? LatestPartialText;
            var snapshot = new PartialASRShadowSnapshot(
                LastVoicedFrameAt: LastVoicedFrameAt,
                SmartTurnCommitAt: null,
                FirstStablePartialAt: FirstStablePartialAt,
                PartialTranscript: candidatePartial,
                StablePartialRevised: StablePartialRevised,
                FirstStablePartial: StablePartialText,
                StoppedLatestPartial: LatestPartialText ?? string.Empty,
                SpeechStartedAt: SpeechStartedAt,
                FirstPartialAt: timelineValid ? FirstPartialAt : null,
                PartialRevisionCount: timelineValid ? PartialRevisionCount : 0,
                FirstActionableClauseAt: timelineValid ? FirstActionableClauseAt : null,
                ClausePrefixCandidate: timelineValid ? ClausePrefixCandidate : null);
            Reset();
            return snapshot;
        }

        private string? ApplyPartialText(string text, double now, double trailingSilenceMs)
        {
            string trimmed = (text ?? string.Empty).Trim();
            string normalized = PartialASRShadowEvaluator.Normalize(trimmed);
            if (normalized.Length == 0)
            {
                LatestPartialText = null;
                LastPartialNormalized = null;
                LastPartialChangedAt = null;
                if (FirstStablePartialAt.HasValue)
                    StablePartialRevised = true;
                return null;
            }

            if (AmbiguousIdentity)
            {
                FirstActionableClauseAt = null;
                ClausePrefixCandidate = null;
            }
            else
            {
                FirstPartialAt ??= now;
                if (!FirstActionableClauseAt.HasValue &&
                    PartialASRShadowEvaluator.ExtractActionableClausePrefix(trimmed) is { } clausePrefix)
                {
                    FirstActionableClauseAt = now;
                    ClausePrefixCandidate = clausePrefix;
                }
            }

            LatestPartialText = trimmed;
            if (!string.Equals(normalized, LastPartialNormalized, StringComparison.Ordinal))
            {
                if (!AmbiguousIdentity)
                    PartialRevisionCount++;
                LastPartialNormalized = normalized;
                LastPartialChangedAt = now;
                if (FirstStablePartialAt.HasValue &&
                    !string.Equals(normalized, StablePartialNormalized, StringComparison.Ordinal))
                {
                    // Lock the first stable snapshot during continuous trailing silence so
                    // Phase-2 speculation hit-rate telemetry has zero survivor bias.
                    StablePartialRevised = true;
                }
                return null;
            }
            else
            {
                return CheckPartialStability(now, trailingSilenceMs);
            }
        }
    }

    private sealed class UtteranceContext(string utteranceId, long socketGeneration)
    {
        public string UtteranceId { get; } = utteranceId;
        public long SocketGeneration { get; } = socketGeneration;
        public int AppendedBytes { get; set; }
        public string? ItemId { get; set; }
        public SpeechUtteranceMetrics? Metrics { get; set; }
        public StreamingPartialTranscriptBuffer PartialBuffer;
        public bool ServerCommitted { get; set; }
        public bool Finalized { get; set; }
        public bool Cancelled { get; set; }
        public TaskCompletionSource CompletedTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
