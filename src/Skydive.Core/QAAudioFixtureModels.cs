using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Skydive.Core;

// MARK: - Opt-In Launch Configuration (PR #69 Windows Parity)

/// <summary>
/// Strictly opt-in launch configuration for the in-app QA Audio-Fixture IPC bridge.
/// Returns <see langword="null"/> in normal launches unless BOTH <c>SKYDIVE_QA_AUDIO_IPC=1</c>
/// AND <c>--qa-control-socket &lt;path-or-pipe&gt;</c> are explicitly supplied.
/// </summary>
public sealed record QAAudioFixtureConfiguration(
    string EndpointPath,
    bool SandboxMode = false)
{
    public const string EnvFlagName = "SKYDIVE_QA_AUDIO_IPC";
    public const string SocketArgName = "--qa-control-socket";
    public const string SandboxArgName = "--qa-sandbox-mode";
    public const int MaxUnixSocketPathUtf8Bytes = 103;
    public const string NamedPipePrefix = @"\\.\pipe\";

    public bool IsNamedPipe =>
        EndpointPath.StartsWith(NamedPipePrefix, StringComparison.OrdinalIgnoreCase);

    public string PipeName =>
        IsNamedPipe ? EndpointPath[NamedPipePrefix.Length..] : string.Empty;

    public static QAAudioFixtureConfiguration? Resolve(
        IReadOnlyList<string>? arguments = null,
        Func<string, string?>? envReader = null)
    {
        var readEnv = envReader ?? Environment.GetEnvironmentVariable;
        if (!string.Equals(readEnv(EnvFlagName)?.Trim(), "1", StringComparison.Ordinal))
            return null;

        IReadOnlyList<string> args = arguments ?? Environment.GetCommandLineArgs();
        int flagIdx = -1;
        for (int i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], SocketArgName, StringComparison.Ordinal))
            {
                flagIdx = i;
                break;
            }
        }
        if (flagIdx < 0 || flagIdx + 1 >= args.Count)
            return null;

        string rawEndpoint = (args[flagIdx + 1] ?? string.Empty).Trim();
        if (rawEndpoint.Length == 0 || rawEndpoint.StartsWith('-'))
            return null;

        bool isPipe = rawEndpoint.StartsWith(NamedPipePrefix, StringComparison.OrdinalIgnoreCase);
        if (isPipe)
        {
            string pipeName = rawEndpoint[NamedPipePrefix.Length..];
            if (string.IsNullOrWhiteSpace(pipeName) || pipeName.Contains('\\') || pipeName.Contains('/'))
                return null;
        }
        else if (Encoding.UTF8.GetByteCount(rawEndpoint) > MaxUnixSocketPathUtf8Bytes)
        {
            return null;
        }

        bool sandbox = false;
        for (int i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], SandboxArgName, StringComparison.Ordinal))
            {
                sandbox = true;
                break;
            }
        }

        return new QAAudioFixtureConfiguration(rawEndpoint, sandbox);
    }

    public static string SandboxRootDirectory =>
        Path.GetFullPath(Path.Combine(Path.GetTempPath(), "skydive-qa-sandbox"));

    public static string MakeIsolatedVfsDirectory(int? pid = null, string? runNonce = null)
    {
        int resolvedPid = pid ?? Environment.ProcessId;
        string nonce = string.IsNullOrWhiteSpace(runNonce)
            ? Guid.NewGuid().ToString("N")[..8]
            : runNonce.Trim();
        return Path.GetFullPath(Path.Combine(SandboxRootDirectory, $"vfs-{resolvedPid}-{nonce}"));
    }

    public static string MakeIsolatedTelemetryDirectory(int? pid = null, string? runNonce = null)
    {
        int resolvedPid = pid ?? Environment.ProcessId;
        string nonce = string.IsNullOrWhiteSpace(runNonce)
            ? Guid.NewGuid().ToString("N")[..8]
            : runNonce.Trim();
        return Path.GetFullPath(Path.Combine(SandboxRootDirectory, $"telemetry-{resolvedPid}-{nonce}"));
    }
}

// MARK: - Windows QA Safety Sandbox Policy (`--qa-sandbox-mode`)

public readonly record struct QASandboxDecision(bool Allowed, string? Reason = null)
{
    public static QASandboxDecision Allow => new(true, null);
    public static QASandboxDecision Deny(string reason) => new(false, reason);
}

/// <summary>
/// Opt-in Windows runtime safety fence activated strictly under <c>--qa-sandbox-mode</c>.
/// Blocks desktop control actions targeting real communication/system applications (Outlook, New Outlook <c>olk</c>,
/// Teams/<c>ms-teams</c>, Slack, WeChat/<c>Weixin</c>, System Settings) and blocks typing banned app names into
/// Windows Search (<c>SearchHost</c> / <c>StartMenuExperienceHost</c>).
/// </summary>
public sealed class QASandboxPolicy
{
    public static readonly IReadOnlySet<string> BlockedProcessNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "outlook",
        "olk",
        "hxoutlook",
        "hxmail",
        "teams",
        "ms-teams",
        "msteams",
        "slack",
        "wechat",
        "weixin",
        "systemsettings",
        "control",
        "mail"
    };

    public static readonly IReadOnlySet<string> BlockedAppKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "outlook",
        "mail",
        "邮件",
        "messages",
        "信息",
        "microsoft teams",
        "teams",
        "slack",
        "wechat",
        "weixin",
        "微信",
        "system settings",
        "settings",
        "系统设置",
        "控制面板"
    };

    public static readonly IReadOnlySet<string> SearchLauncherProcessNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "searchhost",
        "searchapp",
        "searchui",
        "startmenuexperiencehost",
        "shellexperiencehost"
    };

    private readonly object _gate = new();
    private bool _isEnabled;

    public QASandboxPolicy(bool enabled = false)
    {
        _isEnabled = enabled;
    }

    public bool IsEnabled
    {
        get { lock (_gate) return _isEnabled; }
        set { lock (_gate) _isEnabled = value; }
    }

    public static string NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return string.Empty;
        string trimmed = processName.Trim();
        int slash = trimmed.LastIndexOfAny(['\\', '/']);
        if (slash >= 0 && slash + 1 < trimmed.Length)
            trimmed = trimmed[(slash + 1)..];
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        return trimmed.Trim();
    }

    public static bool IsBlockedApp(string? processName, string? windowTitle = null)
    {
        string normProc = NormalizeProcessName(processName);
        if (normProc.Length > 0 && BlockedProcessNames.Contains(normProc))
            return true;

        if (!string.IsNullOrWhiteSpace(windowTitle))
        {
            string title = windowTitle.Trim();
            foreach (string keyword in BlockedAppKeywords)
            {
                if (title.Equals(keyword, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    public static bool IsSearchLauncherProcess(string? processName)
    {
        string normProc = NormalizeProcessName(processName);
        return normProc.Length > 0 && SearchLauncherProcessNames.Contains(normProc);
    }

    public static bool ContainsBlockedLauncherQuery(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        string normalized = text.Trim().ToLowerInvariant();
        foreach (string kw in BlockedAppKeywords)
        {
            if (normalized.Contains(kw.ToLowerInvariant(), StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public QASandboxDecision CheckTargetProcess(string? processName, string? windowTitle = null)
    {
        if (!IsEnabled)
            return QASandboxDecision.Allow;

        if (IsBlockedApp(processName, windowTitle))
        {
            string label = NormalizeProcessName(processName);
            if (label.Length == 0) label = windowTitle ?? "unknown";
            return QASandboxDecision.Deny($"QA sandbox blocked desktop action targeting protected app '{label}'.");
        }
        return QASandboxDecision.Allow;
    }

    public QASandboxDecision CheckTextTyping(string? text, string? foregroundProcessName, string? foregroundTitle = null)
    {
        if (!IsEnabled)
            return QASandboxDecision.Allow;

        var targetCheck = CheckTargetProcess(foregroundProcessName, foregroundTitle);
        if (!targetCheck.Allowed)
            return targetCheck;

        if (IsSearchLauncherProcess(foregroundProcessName) && ContainsBlockedLauncherQuery(text))
            return QASandboxDecision.Deny($"QA sandbox blocked launching protected app via Windows Search ('{text?.Trim()}').");

        return QASandboxDecision.Allow;
    }
}

// MARK: - 24kHz WAV Fixture Decoder & Monotonic 40ms Audio Fixture Producer

public sealed record QAPlaybackOutcome(
    string PlaybackId,
    bool Ok,
    bool Cancelled,
    int TotalFrames,
    int DeliveredFrames,
    int LateFrames,
    int DroppedFrames,
    double MediaDurationMs,
    double WallDurationMs,
    long StartMonoNs,
    long EndMonoNs,
    string? Error = null);

public static class QAWavFixtureDecoder
{
    public const int TargetSampleRate = VoiceLive.SampleRate; // 24000 Hz
    public const int ChunkMs = 40;
    public const int ChunkSamples = TargetSampleRate * ChunkMs / 1000; // 960 samples
    public const int ChunkBytes = ChunkSamples * 2; // 1,920 bytes

    /// <summary>
    /// Decodes a standard RIFF/WAVE file (PCM16 or 32-bit IEEE float, mono or stereo, any sample rate such as
    /// 16kHz / 24kHz / 44.1kHz / 48kHz) into exact 40ms 24kHz mono PCM16 chunks (<c>1,920 bytes</c> each).
    /// </summary>
    public static IReadOnlyList<byte[]> DecodeTo24kMono40msChunks(ReadOnlySpan<byte> wavBytes)
    {
        if (wavBytes.Length < 44)
            throw new AssistantException("WAV fixture is smaller than 44-byte RIFF header.");
        if (!wavBytes[..4].SequenceEqual("RIFF"u8) || !wavBytes[8..12].SequenceEqual("WAVE"u8))
            throw new AssistantException("Fixture file is not a valid RIFF/WAVE container.");

        ushort audioFormat = 0;
        ushort channels = 0;
        int sampleRate = 0;
        ushort bitsPerSample = 0;
        int dataOffset = -1;
        int dataLength = 0;

        int pos = 12;
        while (pos + 8 <= wavBytes.Length)
        {
            var chunkId = wavBytes.Slice(pos, 4);
            int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(wavBytes.Slice(pos + 4, 4));
            pos += 8;
            if (chunkSize < 0 || pos + chunkSize > wavBytes.Length)
                chunkSize = Math.Max(0, wavBytes.Length - pos);

            if (chunkId.SequenceEqual("fmt "u8) && chunkSize >= 16)
            {
                audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.Slice(pos, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.Slice(pos + 2, 2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(wavBytes.Slice(pos + 4, 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.Slice(pos + 14, 2));
                // Handle WAVE_FORMAT_EXTENSIBLE (0xFFFE) subformat GUID
                if (audioFormat == 0xFFFE && chunkSize >= 40)
                {
                    ushort subFormat = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.Slice(pos + 24, 2));
                    audioFormat = subFormat;
                }
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                dataOffset = pos;
                dataLength = chunkSize;
                break;
            }

            pos += chunkSize + (chunkSize & 1);
        }

        if (dataOffset < 0 || sampleRate <= 0 || channels == 0 || (audioFormat != 1 && audioFormat != 3))
            throw new AssistantException($"Unsupported WAV fixture format (fmt={audioFormat}, ch={channels}, sr={sampleRate}, bits={bitsPerSample}).");

        bool isFloat = audioFormat == 3;
        if (!isFloat && bitsPerSample != 16)
            throw new AssistantException($"Unsupported PCM bit depth {bitsPerSample}; expected 16-bit PCM or 32-bit float.");
        if (isFloat && bitsPerSample != 32)
            throw new AssistantException($"Unsupported IEEE float bit depth {bitsPerSample}; expected 32-bit float.");

        byte[] pcm24k = PcmResampler.ConvertTo24kMonoPcm16(
            wavBytes.Slice(dataOffset, dataLength),
            sampleRate,
            channels,
            bitsPerSample,
            isFloat).Pcm16;
        if (pcm24k.Length == 0)
            return [];

        int chunkCount = (pcm24k.Length + ChunkBytes - 1) / ChunkBytes;
        var chunks = new List<byte[]>(chunkCount);
        for (int i = 0; i < chunkCount; i++)
        {
            var chunk = new byte[ChunkBytes];
            int srcOffset = i * ChunkBytes;
            int copyLen = Math.Min(ChunkBytes, pcm24k.Length - srcOffset);
            Buffer.BlockCopy(pcm24k, srcOffset, chunk, 0, copyLen);
            chunks.Add(chunk);
        }
        return chunks;
    }

    /// <summary>
    /// Generates a deterministic 40ms 24kHz mono PCM16 room noise floor chunk at approximately -55 dBFS
    /// (linear RMS ~0.00178, safely below the 0.004 visual/VAD noise floor) so Voice Live receives
    /// realistic continuous microphone energy rather than digital zeros.
    /// </summary>
    public static byte[] GenerateRoomNoiseFloorChunk(ref uint prngState)
    {
        // -55 dBFS peak ~ 10^(-55/20) * 32767 * sqrt(3) ~ 100 LSB; uniform [-96, +96] yields RMS ~ 55.4 LSB (~0.00169, -55.4 dBFS)
        var chunk = new byte[ChunkBytes];
        uint s = prngState == 0 ? 0x517CC1B7u : prngState;
        for (int i = 0; i < ChunkSamples; i++)
        {
            s = unchecked(s * 1664525u + 1013904223u);
            // Map top 16 bits to [-96, +96]
            int sample = (int)((s >> 16) % 193u) - 96;
            BinaryPrimitives.WriteInt16LittleEndian(chunk.AsSpan(i * 2, 2), (short)sample);
        }
        prngState = s;
        return chunk;
    }
}

/// <summary>
/// Monotonic 40ms audio-fixture chunk producer feeding queued WAV fixtures + continuous -55 dBFS room noise floor
/// directly into <c>AudioCaptureEngine</c>'s production metering &amp; <c>PersistentVoiceClient</c> pipeline (PR #69).
/// </summary>
public sealed class QAAudioFixtureSource
{
    private sealed class QueuedPlayback
    {
        public required string PlaybackId { get; init; }
        public required IReadOnlyList<byte[]> Chunks { get; init; }
        public required TaskCompletionSource<QAPlaybackOutcome> Completion { get; init; }
        public int NextIndex;
        public int DeliveredFrames;
        public int LateFrames;
        public long StartMonoNs;
        public volatile bool Cancelled;
    }

    private readonly object _gate = new();
    private readonly Queue<QueuedPlayback> _queue = new();
    private QueuedPlayback? _active;
    private bool _captureActive;
    private ulong _captureGeneration;
    private uint _noisePrng = 0x517CC1B7u;
    private readonly double _chunkPeriodSeconds;

    public QAAudioFixtureSource(double chunkPeriodSeconds = 0.040)
    {
        _chunkPeriodSeconds = double.IsFinite(chunkPeriodSeconds) && chunkPeriodSeconds > 0
            ? chunkPeriodSeconds
            : 0.040;
    }

    public bool IsCaptureActive { get { lock (_gate) return _captureActive; } }

    public bool TryGetActiveCaptureGeneration(out ulong generation)
    {
        lock (_gate)
        {
            generation = _captureGeneration;
            return _captureActive;
        }
    }

    public static long MonotonicNowNs() =>
        (long)(Stopwatch.GetTimestamp() * (1_000_000_000.0 / Stopwatch.Frequency));

    public Task<QAPlaybackOutcome> EnqueueWavChunks(
        string playbackId,
        IReadOnlyList<byte[]> chunks,
        ulong? expectedCaptureGeneration = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playbackId);
        ArgumentNullException.ThrowIfNull(chunks);

        long nowNs = MonotonicNowNs();
        if (chunks.Count == 0)
        {
            return Task.FromResult(new QAPlaybackOutcome(
                playbackId, Ok: true, Cancelled: false, TotalFrames: 0, DeliveredFrames: 0,
                LateFrames: 0, DroppedFrames: 0, MediaDurationMs: 0, WallDurationMs: 0,
                StartMonoNs: nowNs, EndMonoNs: nowNs));
        }

        var tcs = new TaskCompletionSource<QAPlaybackOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new QueuedPlayback
        {
            PlaybackId = playbackId.Trim(),
            Chunks = chunks,
            Completion = tcs
        };
        lock (_gate)
        {
            // PR #69 P0/P1 (Claude+Codex): refuse play_wav when voice capture is inactive OR restarted
            // across WAV decode so callers never hang and stale fixtures never leak into a new session!
            if (!_captureActive || (expectedCaptureGeneration is { } exp && _captureGeneration != exp))
            {
                string err = !_captureActive ? "voice_capture_inactive" : "voice_capture_restarted";
                return Task.FromResult(new QAPlaybackOutcome(
                    playbackId.Trim(), Ok: false, Cancelled: false, TotalFrames: chunks.Count, DeliveredFrames: 0,
                    LateFrames: 0, DroppedFrames: chunks.Count,
                    MediaDurationMs: chunks.Count * (double)QAWavFixtureDecoder.ChunkMs,
                    WallDurationMs: 0, StartMonoNs: nowNs, EndMonoNs: nowNs,
                    Error: err));
            }
            _queue.Enqueue(item);
        }
        return tcs.Task;
    }

    public bool CancelPlayback(string playbackId)
    {
        if (string.IsNullOrWhiteSpace(playbackId))
            return false;
        string target = playbackId.Trim();
        QueuedPlayback? cancelled = null;

        lock (_gate)
        {
            if (_active is not null && string.Equals(_active.PlaybackId, target, StringComparison.Ordinal))
            {
                _active.Cancelled = true;
                cancelled = _active;
                _active = null;
            }
            else if (_queue.Count > 0)
            {
                int count = _queue.Count;
                for (int i = 0; i < count; i++)
                {
                    var item = _queue.Dequeue();
                    if (cancelled is null && string.Equals(item.PlaybackId, target, StringComparison.Ordinal))
                    {
                        item.Cancelled = true;
                        cancelled = item;
                    }
                    else
                    {
                        _queue.Enqueue(item);
                    }
                }
            }
        }

        if (cancelled is not null)
        {
            CompletePlayback(cancelled, ok: false, error: "cancelled");
            return true;
        }
        return false;
    }

    public async IAsyncEnumerable<byte[]> Capture40msChunksAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        ulong myCaptureGen;
        lock (_gate)
        {
            unchecked { _captureGeneration++; }
            myCaptureGen = _captureGeneration;
            _captureActive = true;
        }

        var sw = Stopwatch.StartNew();
        long frameIndex = 0;
        double lateToleranceSec = Math.Max(0.012, _chunkPeriodSeconds * 0.35);
        QueuedPlayback? pendingCompletionAfterYield = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                double targetSec = frameIndex * _chunkPeriodSeconds;
                double remainingSec = targetSec - sw.Elapsed.TotalSeconds;
                if (remainingSec > 0.003)
                {
                    // Coarse sleep leaves ~2ms headroom so Windows 15.6ms timer granularity doesn't overshoot.
                    int coarseMs = Math.Max(1, (int)((remainingSec - 0.002) * 1000.0));
                    await Task.Delay(coarseMs, ct).ConfigureAwait(false);
                }
                while (sw.Elapsed.TotalSeconds < targetSec && !ct.IsCancellationRequested)
                    Thread.SpinWait(64);

                ct.ThrowIfCancellationRequested();
                bool isLate = (sw.Elapsed.TotalSeconds - targetSec) > lateToleranceSec;
                frameIndex++;

                byte[] chunk;
                pendingCompletionAfterYield = null;
                lock (_gate)
                {
                    if (_active is null && _queue.Count > 0)
                    {
                        _active = _queue.Dequeue();
                        _active.StartMonoNs = MonotonicNowNs();
                    }

                    if (_active is not null)
                    {
                        if (_active.Cancelled)
                        {
                            pendingCompletionAfterYield = _active;
                            _active = null;
                            chunk = QAWavFixtureDecoder.GenerateRoomNoiseFloorChunk(ref _noisePrng);
                        }
                        else
                        {
                            chunk = _active.Chunks[_active.NextIndex++];
                            _active.DeliveredFrames++;
                            if (isLate)
                                _active.LateFrames++;
                            if (_active.NextIndex >= _active.Chunks.Count)
                            {
                                pendingCompletionAfterYield = _active;
                                _active = null;
                            }
                        }
                    }
                    else
                    {
                        chunk = QAWavFixtureDecoder.GenerateRoomNoiseFloorChunk(ref _noisePrng);
                    }
                }

                yield return chunk;

                if (pendingCompletionAfterYield is { } completed)
                {
                    pendingCompletionAfterYield = null;
                    CompletePlayback(completed, ok: !completed.Cancelled, error: completed.Cancelled ? "cancelled" : null);
                }
            }
        }
        finally
        {
            // Codex P1: if consumer exited immediately after yielding the final frame, still finalize it cleanly!
            if (pendingCompletionAfterYield is { } yieldedFinal)
            {
                pendingCompletionAfterYield = null;
                CompletePlayback(yieldedFinal, ok: !yieldedFinal.Cancelled, error: yieldedFinal.Cancelled ? "cancelled" : null);
            }

            List<QueuedPlayback> pendingToAbort = [];
            lock (_gate)
            {
                if (_captureGeneration == myCaptureGen)
                    _captureActive = false;

                if (_active is not null)
                {
                    _active.Cancelled = true;
                    pendingToAbort.Add(_active);
                    _active = null;
                }
                while (_queue.Count > 0)
                {
                    var item = _queue.Dequeue();
                    item.Cancelled = true;
                    pendingToAbort.Add(item);
                }
            }
            foreach (var item in pendingToAbort)
                CompletePlayback(item, ok: false, error: "capture_stopped");
        }
    }

    private static void CompletePlayback(QueuedPlayback item, bool ok, string? error)
    {
        long endNs = MonotonicNowNs();
        long startNs = item.StartMonoNs > 0 ? item.StartMonoNs : endNs;
        double wallMs = Math.Max(0.0, (endNs - startNs) / 1_000_000.0);
        double mediaMs = item.Chunks.Count * (double)QAWavFixtureDecoder.ChunkMs;
        int dropped = Math.Max(0, item.Chunks.Count - item.DeliveredFrames);
        item.Completion.TrySetResult(new QAPlaybackOutcome(
            PlaybackId: item.PlaybackId,
            Ok: ok,
            Cancelled: item.Cancelled,
            TotalFrames: item.Chunks.Count,
            DeliveredFrames: item.DeliveredFrames,
            LateFrames: item.LateFrames,
            DroppedFrames: dropped,
            MediaDurationMs: mediaMs,
            WallDurationMs: Math.Round(wallMs, 2),
            StartMonoNs: startNs,
            EndMonoNs: endNs,
            Error: error));
    }
}

// MARK: - UI Snapshot & Transport-Agnostic JSON-Lines RPC Dispatcher

public sealed record QAUISnapshot(
    [property: JsonPropertyName("hud_mode")] string HudMode,
    [property: JsonPropertyName("voice_active")] bool VoiceActive,
    [property: JsonPropertyName("voice_muted")] bool VoiceMuted,
    [property: JsonPropertyName("agent_state")] string AgentState,
    [property: JsonPropertyName("status_pill_visible")] bool StatusPillVisible,
    [property: JsonPropertyName("status_pill_label")] string StatusPillLabel,
    [property: JsonPropertyName("stop_button_visible")] bool StopButtonVisible,
    [property: JsonPropertyName("unmute_button_visible")] bool UnmuteButtonVisible,
    [property: JsonPropertyName("error_card_visible")] bool ErrorCardVisible,
    [property: JsonPropertyName("error_text")] string ErrorText,
    [property: JsonPropertyName("transcript_feedback_visible")] bool TranscriptFeedbackVisible,
    [property: JsonPropertyName("transcript_feedback_text")] string TranscriptFeedbackText,
    [property: JsonPropertyName("editor_visible")] bool EditorVisible,
    [property: JsonPropertyName("visible_overlay_summary")] string VisibleOverlaySummary,
    [property: JsonPropertyName("sandbox_mode")] bool SandboxMode,
    [property: JsonPropertyName("mono_ns")] long MonoNs);

public interface IQARpcHostActions
{
    bool SandboxMode { get; }
    string? TelemetryEventsPath { get; }
    string? IsolatedVfsDirectory { get; }
    Task StartVoiceAsync(CancellationToken ct);
    Task StopVoiceAsync(CancellationToken ct);
    Task<bool> ToggleMuteAsync(CancellationToken ct);
    Task InterruptAsync(CancellationToken ct);
    Task StopAllAsync(CancellationToken ct);
    Task ResetSessionAsync(CancellationToken ct);
    Task<QAUISnapshot> CaptureUISnapshotAsync(CancellationToken ct);
    Task<QAPlaybackOutcome> PlayWavAsync(string wavPath, string playbackId, CancellationToken ct);
    bool CancelPlayback(string playbackId);
}

public sealed class QARpcDispatcher
{
    public const int MaxLineBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IQARpcHostActions _host;

    public QARpcDispatcher(IQARpcHostActions host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public async Task<string> HandleRequestLineAsync(string rawLine, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
            return SerializeError(null, "invalid_request", "Empty RPC request line.");
        if (Encoding.UTF8.GetByteCount(rawLine) > MaxLineBytes)
            return SerializeError(null, "request_too_large", $"RPC line exceeds {MaxLineBytes} bytes.");

        string? requestId = null;
        try
        {
            using var doc = JsonDocument.Parse(rawLine);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return SerializeError(null, "invalid_request", "RPC request must be a JSON object.");

            if (doc.RootElement.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                requestId = idProp.GetString();

            string? cmd = null;
            if (doc.RootElement.TryGetProperty("cmd", out var cmdProp) && cmdProp.ValueKind == JsonValueKind.String)
                cmd = cmdProp.GetString()?.Trim().ToLowerInvariant();
            else if (doc.RootElement.TryGetProperty("method", out var methodProp) && methodProp.ValueKind == JsonValueKind.String)
                cmd = methodProp.GetString()?.Trim().ToLowerInvariant();

            if (string.IsNullOrWhiteSpace(cmd))
                return SerializeError(requestId, "missing_cmd", "RPC request missing 'cmd' field.");

            switch (cmd)
            {
                case "ping":
                    return JsonSerializer.Serialize(new
                    {
                        id = requestId,
                        ok = true,
                        platform = "windows",
                        pid = Environment.ProcessId,
                        sandbox_mode = _host.SandboxMode,
                        telemetry_events_path = _host.TelemetryEventsPath,
                        isolated_vfs_dir = _host.IsolatedVfsDirectory,
                        mono_ns = QAAudioFixtureSource.MonotonicNowNs()
                    }, JsonOptions);

                case "start_voice":
                    await _host.StartVoiceAsync(ct).ConfigureAwait(false);
                    return SerializeOk(requestId, cmd);

                case "stop_voice":
                    await _host.StopVoiceAsync(ct).ConfigureAwait(false);
                    return SerializeOk(requestId, cmd);

                case "toggle_mute":
                {
                    bool muted = await _host.ToggleMuteAsync(ct).ConfigureAwait(false);
                    return JsonSerializer.Serialize(new
                    {
                        id = requestId,
                        ok = true,
                        cmd,
                        voice_muted = muted,
                        mono_ns = QAAudioFixtureSource.MonotonicNowNs()
                    }, JsonOptions);
                }

                case "interrupt":
                    await _host.InterruptAsync(ct).ConfigureAwait(false);
                    return SerializeOk(requestId, cmd);

                case "stop_all":
                    await _host.StopAllAsync(ct).ConfigureAwait(false);
                    return SerializeOk(requestId, cmd);

                case "reset_session":
                    await _host.ResetSessionAsync(ct).ConfigureAwait(false);
                    return SerializeOk(requestId, cmd);

                case "ui_snapshot":
                {
                    var snap = await _host.CaptureUISnapshotAsync(ct).ConfigureAwait(false);
                    return JsonSerializer.Serialize(new
                    {
                        id = requestId,
                        ok = true,
                        cmd,
                        snapshot = snap
                    }, JsonOptions);
                }

                case "play_wav":
                {
                    string? wavPath = doc.RootElement.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String
                        ? p.GetString()
                        : (doc.RootElement.TryGetProperty("wav_path", out var wp) && wp.ValueKind == JsonValueKind.String ? wp.GetString() : null);
                    if (string.IsNullOrWhiteSpace(wavPath))
                        return SerializeError(requestId, "invalid_args", "play_wav requires 'path' or 'wav_path'.");

                    string playbackId = doc.RootElement.TryGetProperty("playback_id", out var pidProp) && pidProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(pidProp.GetString())
                        ? pidProp.GetString()!.Trim()
                        : $"pb-{Guid.NewGuid():N}"[..11];

                    var outcome = await _host.PlayWavAsync(wavPath.Trim(), playbackId, ct).ConfigureAwait(false);
                    return JsonSerializer.Serialize(new
                    {
                        id = requestId,
                        ok = outcome.Ok,
                        cmd,
                        playback = outcome
                    }, JsonOptions);
                }

                case "cancel_playback":
                {
                    string? playbackId = doc.RootElement.TryGetProperty("playback_id", out var pidProp) && pidProp.ValueKind == JsonValueKind.String
                        ? pidProp.GetString()
                        : null;
                    if (string.IsNullOrWhiteSpace(playbackId))
                        return SerializeError(requestId, "invalid_args", "cancel_playback requires 'playback_id'.");
                    bool cancelled = _host.CancelPlayback(playbackId.Trim());
                    return JsonSerializer.Serialize(new
                    {
                        id = requestId,
                        ok = true,
                        cmd,
                        playback_id = playbackId.Trim(),
                        cancelled
                    }, JsonOptions);
                }

                default:
                    return SerializeError(requestId, "unknown_cmd", $"Unsupported RPC command '{cmd}'.");
            }
        }
        catch (JsonException ex)
        {
            return SerializeError(requestId, "invalid_json", ex.Message);
        }
        catch (OperationCanceledException)
        {
            return SerializeError(requestId, "cancelled", "RPC request cancelled.");
        }
        catch (Exception ex)
        {
            return SerializeError(requestId, "rpc_error", ex.Message);
        }
    }

    private static string SerializeOk(string? id, string cmd) =>
        JsonSerializer.Serialize(new
        {
            id,
            ok = true,
            cmd,
            mono_ns = QAAudioFixtureSource.MonotonicNowNs()
        }, JsonOptions);

    private static string SerializeError(string? id, string code, string message) =>
        JsonSerializer.Serialize(new
        {
            id,
            ok = false,
            error = code,
            message,
            mono_ns = QAAudioFixtureSource.MonotonicNowNs()
        }, JsonOptions);
}
