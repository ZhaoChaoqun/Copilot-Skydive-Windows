using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Skydive.Core;

namespace Skydive.Windows;

public sealed class AudioCaptureEngine
{
    public const int TargetSampleRate = VoiceLive.SampleRate;
    public const int ChunkMs = 40;
    public const int ChunkBytes = TargetSampleRate * 2 * ChunkMs / 1000; // 1,920 bytes @ 24kHz mono PCM16

    /// <summary>
    /// Linear RMS floor aligned with <see cref="AcousticTurnOptions.DefaultRmsPreGateThreshold"/> (`0.004`, ~= -48 dBFS).
    /// Room noise below this floor gates cleanly to 0.0 instead of being expanded by `pow(rms * 5.6, 0.70)` (PR #26).
    /// </summary>
    public const float VisualLevelLinearRmsFloor = (float)AcousticTurnOptions.DefaultRmsPreGateThreshold;

    /// <summary>
    /// Maps linear microphone RMS in [0, 1] to a compressed visual level in [0, 1],
    /// returning 0.0 for room noise below <paramref name="linearRmsFloor"/> (0.004).
    /// </summary>
    public static float ComputeVisualLevel(float linearRms, float linearRmsFloor = VisualLevelLinearRmsFloor)
    {
        if (!float.IsFinite(linearRms) || linearRms < linearRmsFloor || linearRms <= 0f)
            return 0f;
        return MathF.Min(1f, MathF.Pow(linearRms * 5.6f, 0.70f));
    }

    /// <summary>
    /// Advances smoothed visual audio level with fast attack (0.58) / gentle decay (0.24) and snaps
    /// decayed silence cleanly to exact 0.0 below <see cref="AudioMeterModel.SilenceDeadbandThreshold"/> (0.005).
    /// </summary>
    public static float StepSmoothedVisualLevel(float previousSmoothed, float linearRms, bool muted = false)
    {
        if (muted)
            return 0f;

        float prev = float.IsFinite(previousSmoothed) ? Math.Clamp(previousSmoothed, 0f, 1f) : 0f;
        float compressed = ComputeVisualLevel(linearRms);
        float alpha = compressed > prev ? 0.58f : 0.24f;
        float next = prev + (compressed - prev) * alpha;
        if (compressed == 0f && next < AudioMeterModel.SilenceDeadbandThreshold)
            next = 0f;
        return Math.Clamp(next, 0f, 1f);
    }

    private const uint AudclntEDeviceInvalidated = 0x88890004;
    private const int MaxHotPlugRetries = 1;
    private const int HotPlugRetryDelayMs = 250;
    private const int StableSessionChunkThreshold = 75; // ~3 seconds of healthy 40ms chunks resets retry budget

    private static readonly Guid KsDataFormatSubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid KsDataFormatSubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");

    private readonly Func<CancellationToken, IAsyncEnumerable<byte[]>>? _chunkSourceOverride;

    public AudioCaptureEngine(Func<CancellationToken, IAsyncEnumerable<byte[]>>? chunkSourceOverride = null)
    {
        _chunkSourceOverride = chunkSourceOverride;
    }

    private readonly object _deviceStateGate = new();
    private AudioDeviceBucket _activeDeviceBucket = AudioDeviceBucket.Unknown;
    private ulong _activeRouteEpoch;
    private long _muteEpoch;
    private volatile bool _isMutedForTap;

    public string? ActiveDeviceName { get; private set; }
    public AudioDeviceBucket ActiveDeviceBucket
    {
        get { lock (_deviceStateGate) return _activeDeviceBucket; }
        private set { lock (_deviceStateGate) _activeDeviceBucket = value; }
    }
    /// <summary>
    /// Monotonic route epoch incremented on every successful <c>StartRecording()</c> open/hot-plug reopen,
    /// enabling <see cref="VoiceSpeakerAudioTap"/> to isolate cross-route utterances even across identical bucket kinds.
    /// </summary>
    public ulong ActiveRouteEpoch
    {
        get { lock (_deviceStateGate) return _activeRouteEpoch; }
    }
    public string? NativeFormatSummary { get; private set; }

    /// <summary>
    /// Notifies the capture engine of a voice mute/unmute transition so any 40 ms PCM frames buffered
    /// before or during mute are stamped with an older mute epoch and NEVER forwarded to <see cref="PcmChunkTap"/>.
    /// </summary>
    public void NotifyMuteStateChanged(bool muted)
    {
        _isMutedForTap = muted;
        Interlocked.Increment(ref _muteEpoch);
    }

    /// <summary>
    /// Optional non-blocking synchronous tap invoked once per 40 ms 24 kHz mono PCM16 chunk alongside ASR uplink
    /// with the exact <c>(chunk, routeEpoch, deviceBucket)</c> captured for that open endpoint.
    /// </summary>
    public Action<ReadOnlyMemory<byte>, ulong, AudioDeviceBucket>? PcmChunkTap { get; set; }

    /// <summary>Raised once per 40ms chunk with normalized (Rms, Peak) in [0.0, 1.0] for HUD orb reactivity.</summary>
    public event Action<double, double>? LevelChanged;

    /// <summary>Raised when a real WASAPI (or QA fixture) capture session has actively started recording.</summary>
    public event Action? CaptureStarted;

    /// <summary>Raised on non-fatal audio diagnostics such as hot-plug recovery or silent downmix anomalies.</summary>
    public event Action<string>? DiagnosticMessage;

    private const string DeviceHResultDataKey = "Skydive.AudioDeviceHResult";

    internal static bool IsMicrophoneAccessDenied(Exception? error) => error switch
    {
        UnauthorizedAccessException => true,
        COMException com => unchecked((uint)com.HResult) == 0x80070005,
        AssistantException ae when ae.Data[DeviceHResultDataKey] is int hr => unchecked((uint)hr) == 0x80070005,
        _ => false
    };

    /// <summary>
    /// Strict audio-device-originated 0x80070005 classifier for aggregated transport fault handlers
    /// (never misclassifying unrelated file/telemetry <see cref="UnauthorizedAccessException"/> as mic revocation).
    /// </summary>
    internal static bool IsMicrophoneDeviceAccessDenied(Exception? error) =>
        error is AssistantException ae &&
        ae.Data[DeviceHResultDataKey] is int hr &&
        unchecked((uint)hr) == 0x80070005;

    public static void RequireInputDevice()
    {
        try
        {
            using var devices = new MMDeviceEnumerator();
            using var input = devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException)
        {
            throw DeviceError(error.HResult);
        }
    }

    public static AssistantException DeviceError(int code)
    {
        var ex = new AssistantException((unchecked((uint)code) switch
        {
            0x80070490 => "Windows 找不到默认麦克风。请在“设置 → 系统 → 声音 → 输入”选择设备，或接入 USB 麦克风。",
            0x80070005 => "Windows 拒绝访问麦克风。请在“隐私和安全性 → 麦克风”中允许桌面应用访问。",
            0x88890004 => "麦克风已断开或默认设备发生变化。请重新选择输入设备。",
            0x88890008 => "麦克风不支持所需的音频格式，请尝试其他输入设备。",
            0x8889000A => "麦克风正被其他应用独占，请关闭占用它的应用后重试。",
            0x8007000E => "Windows 音频内存不足，请稍后重试。",
            0x88890010 => "Windows 音频服务未运行，请检查系统声音设置。",
            _ => "麦克风初始化或录音失败，请检查输入设备和音频驱动。"
        }) + $" (0x{code:X8})");
        ex.Data[DeviceHResultDataKey] = code;
        return ex;
    }

    /// <summary>
    /// Continuously captures audio from the default Windows capture endpoint in shared mode using
    /// the device's native WaveFormat, safely downmixes and resamples to 24kHz mono PCM16, and yields
    /// exact 40ms (1,920-byte) chunks for PersistentVoiceClient.
    /// </summary>
    public async IAsyncEnumerable<byte[]> Capture40msChunksAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        // Opt-in QA fixture audio source override (PR #69): bypasses physical microphone hardware while
        // feeding 24kHz mono 40ms PCM16 chunks through the exact production RMS/Peak & LevelChanged pipeline.
        if (_chunkSourceOverride is not null)
        {
            ActiveDeviceName = "QA Audio Fixture Source";
            ulong qaEpoch;
            lock (_deviceStateGate)
            {
                _activeDeviceBucket = AudioDeviceBucket.Unknown;
                qaEpoch = ++_activeRouteEpoch;
            }
            NativeFormatSummary = $"{TargetSampleRate}Hz 1ch 16-bit PCM (QA Fixture)";
            float overrideSmoothed = 0f;
            try
            {
                await foreach (byte[] chunk in _chunkSourceOverride(ct).WithCancellation(ct).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    long chunkMuteEpoch = Volatile.Read(ref _muteEpoch);
                    if (_isMutedForTap)
                    {
                        overrideSmoothed = 0f;
                        LevelChanged?.Invoke(0, 0);
                        continue;
                    }
                    (double rms, double peak) = PcmResampler.ComputeRmsAndPeak(chunk);
                    overrideSmoothed = StepSmoothedVisualLevel(overrideSmoothed, (float)rms);
                    double peakOut = Math.Min(1.0, peak * 1.4);
                    LevelChanged?.Invoke(overrideSmoothed, peakOut);
                    if (_isMutedForTap || Volatile.Read(ref _muteEpoch) != chunkMuteEpoch)
                    {
                        overrideSmoothed = 0f;
                        LevelChanged?.Invoke(0, 0);
                        continue;
                    }
                    PcmChunkTap?.Invoke(chunk, qaEpoch, AudioDeviceBucket.Unknown);
                    if (_isMutedForTap || Volatile.Read(ref _muteEpoch) != chunkMuteEpoch)
                        continue;
                    yield return chunk;
                }
            }
            finally
            {
                LevelChanged?.Invoke(0, 0);
            }
            yield break;
        }

        int hotPlugRetries = 0;

        while (!ct.IsCancellationRequested)
        {
            ActiveDeviceBucket = AudioDeviceBucket.Unknown;
            MMDevice device;
            WasapiCapture capture;
            AudioDeviceBucket resolvedBucket;

            try
            {
                (device, capture, resolvedBucket) = OpenDefaultSharedCapture();
            }
            catch (COMException ex) when (unchecked((uint)ex.HResult) == AudclntEDeviceInvalidated &&
                                          hotPlugRetries < MaxHotPlugRetries && !ct.IsCancellationRequested)
            {
                ActiveDeviceBucket = AudioDeviceBucket.Unknown;
                hotPlugRetries++;
                DiagnosticMessage?.Invoke("麦克风设备发生变化，正在重新连接到默认输入设备。");
                await Task.Delay(HotPlugRetryDelayMs, ct).ConfigureAwait(false);
                continue;
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
            {
                ActiveDeviceBucket = AudioDeviceBucket.Unknown;
                throw DeviceError(ex.HResult);
            }

            WaveFormat nativeFormat = capture.WaveFormat;
            int sourceSampleRate = nativeFormat.SampleRate;
            int sourceChannels = nativeFormat.Channels;
            int sourceBitsPerSample = nativeFormat.BitsPerSample;
            bool sourceIsFloat = IsIeeeFloatFormat(nativeFormat);

            NativeFormatSummary =
                $"{sourceSampleRate}Hz {sourceChannels}ch {sourceBitsPerSample}-bit {(sourceIsFloat ? "float" : "PCM")}";

            var channel = Channel.CreateBounded<(byte[] Chunk, long MuteEpoch)>(new BoundedChannelOptions(64)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });

            var accumulator = new byte[ChunkBytes];
            int filled = 0;
            long accumulatorMuteEpoch = Volatile.Read(ref _muteEpoch);
            int closing = 0;
            int anomalyReported = 0;
            SessionFailure? failure = null;

            void RecordFailure(int? hresult, AssistantException exception)
            {
                Interlocked.Exchange(ref closing, 1);
                Interlocked.CompareExchange(ref failure, new SessionFailure(hresult, exception), null);
                channel.Writer.TryComplete();
            }

            int consecutiveAnomalies = 0;

            capture.DataAvailable += (_, data) =>
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref closing) != 0 || data.BytesRecorded <= 0)
                    return;

                long epochBefore = Volatile.Read(ref _muteEpoch);
                if (_isMutedForTap || epochBefore != accumulatorMuteEpoch)
                {
                    // Discard any partial pre-mute / muted samples so a 40ms frame NEVER spans a mute boundary!
                    filled = 0;
                    accumulatorMuteEpoch = epochBefore;
                }
                if (_isMutedForTap)
                    return;

                try
                {
                    PcmResampleResult converted = PcmResampler.ConvertTo24kMonoPcm16(
                        data.Buffer.AsSpan(0, data.BytesRecorded),
                        sourceSampleRate,
                        sourceChannels,
                        sourceBitsPerSample,
                        sourceIsFloat);

                    if (converted.SilentDownmixAnomaly)
                    {
                        if (Interlocked.Increment(ref consecutiveAnomalies) >= 10 &&
                            Interlocked.Exchange(ref anomalyReported, 1) == 0)
                        {
                            DiagnosticMessage?.Invoke("检测到多声道混音输出异常静音，请检查麦克风通道配置。");
                        }
                    }
                    else
                    {
                        Interlocked.Exchange(ref consecutiveAnomalies, 0);
                    }

                    long epochAfter = Volatile.Read(ref _muteEpoch);
                    if (_isMutedForTap || epochAfter != epochBefore)
                    {
                        filled = 0;
                        accumulatorMuteEpoch = epochAfter;
                        return;
                    }

                    byte[] pcm = converted.Pcm16;
                    for (int offset = 0; offset < pcm.Length;)
                    {
                        int take = Math.Min(ChunkBytes - filled, pcm.Length - offset);
                        Buffer.BlockCopy(pcm, offset, accumulator, filled, take);
                        filled += take;
                        offset += take;

                        if (filled == ChunkBytes)
                        {
                            var chunk = new byte[ChunkBytes];
                            Buffer.BlockCopy(accumulator, 0, chunk, 0, ChunkBytes);
                            filled = 0;
                            long stamp = (_isMutedForTap || Volatile.Read(ref _muteEpoch) != epochAfter) ? -1L : epochAfter;
                            if (stamp >= 0)
                                channel.Writer.TryWrite((chunk, stamp));
                        }
                    }
                }
                catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
                {
                    RecordFailure(null, new AssistantException($"不支持的麦克风音频格式：{NativeFormatSummary}。"));
                    try { capture.StopRecording(); } catch { /* ignore */ }
                }
            };

            capture.RecordingStopped += (_, args) =>
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref closing) != 0)
                {
                    channel.Writer.TryComplete();
                    return;
                }

                if (args.Exception != null)
                {
                    int hr = args.Exception.HResult;
                    RecordFailure(hr, DeviceError(hr));
                }
                else
                {
                    RecordFailure(null, new AssistantException("麦克风连接中断，已停止语音。"));
                }
            };

            bool startFailedHotPlug = false;
            ulong sessionRouteEpoch = 0;
            try
            {
                ct.ThrowIfCancellationRequested();
                capture.StartRecording();
                lock (_deviceStateGate)
                {
                    _activeDeviceBucket = resolvedBucket;
                    sessionRouteEpoch = ++_activeRouteEpoch;
                }
                CaptureStarted?.Invoke();
            }
            catch (COMException ex) when (unchecked((uint)ex.HResult) == AudclntEDeviceInvalidated &&
                                          hotPlugRetries < MaxHotPlugRetries && !ct.IsCancellationRequested)
            {
                ActiveDeviceBucket = AudioDeviceBucket.Unknown;
                startFailedHotPlug = true;
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
            {
                ActiveDeviceBucket = AudioDeviceBucket.Unknown;
                SafeDisposeCapture(capture, device);
                throw DeviceError(ex.HResult);
            }
            catch
            {
                ActiveDeviceBucket = AudioDeviceBucket.Unknown;
                SafeDisposeCapture(capture, device);
                throw;
            }

            if (startFailedHotPlug)
            {
                ActiveDeviceBucket = AudioDeviceBucket.Unknown;
                SafeDisposeCapture(capture, device);
                hotPlugRetries++;
                DiagnosticMessage?.Invoke("麦克风设备发生变化，正在重新连接到默认输入设备。");
                await Task.Delay(HotPlugRetryDelayMs, ct).ConfigureAwait(false);
                continue;
            }

            int chunksInSession = 0;
            CancellationTokenRegistration cancelReg = ct.Register(() =>
            {
                Interlocked.Exchange(ref closing, 1);
                try { capture.StopRecording(); } catch { /* ignore */ }
                channel.Writer.TryComplete();
            });

            float smoothedVisualLevel = 0f;
            try
            {
                while (Volatile.Read(ref failure) is null &&
                       await channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                {
                    while (Volatile.Read(ref failure) is null &&
                           channel.Reader.TryRead(out var item))
                    {
                        byte[] chunk = item.Chunk;
                        ct.ThrowIfCancellationRequested();
                        if (Volatile.Read(ref failure) is not null)
                            break;
                        chunksInSession++;
                        if (chunksInSession >= StableSessionChunkThreshold)
                            hotPlugRetries = 0;

                        long currentMuteEpoch = Volatile.Read(ref _muteEpoch);
                        if (_isMutedForTap || item.MuteEpoch < 0 || item.MuteEpoch != currentMuteEpoch)
                        {
                            // Drop stale pre-mute / muted frames from BOTH PcmChunkTap AND ASR uplink!
                            smoothedVisualLevel = 0f;
                            LevelChanged?.Invoke(0, 0);
                            continue;
                        }

                        (double rms, double peak) = PcmResampler.ComputeRmsAndPeak(chunk);
                        smoothedVisualLevel = StepSmoothedVisualLevel(smoothedVisualLevel, (float)rms);
                        double peakOut = Math.Min(1.0, peak * 1.4);
                        LevelChanged?.Invoke(smoothedVisualLevel, peakOut);
                        // Re-verify original mute epoch & failure state AFTER LevelChanged callback and right
                        // BEFORE tap & ASR yield so a mute toggle or 0x80070005 revocation can NEVER forward queued PCM!
                        if (Volatile.Read(ref failure) is not null)
                            break;
                        if (_isMutedForTap || item.MuteEpoch != Volatile.Read(ref _muteEpoch))
                        {
                            smoothedVisualLevel = 0f;
                            LevelChanged?.Invoke(0, 0);
                            continue;
                        }
                        PcmChunkTap?.Invoke(chunk, sessionRouteEpoch, resolvedBucket);
                        if (Volatile.Read(ref failure) is not null)
                            break;
                        if (_isMutedForTap || item.MuteEpoch != Volatile.Read(ref _muteEpoch))
                            continue;
                        yield return chunk;
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref closing, 1);
                cancelReg.Dispose();
                SafeDisposeCapture(capture, device);
                channel.Writer.TryComplete();
                ActiveDeviceBucket = AudioDeviceBucket.Unknown;
                LevelChanged?.Invoke(0, 0);
            }

            if (ct.IsCancellationRequested)
                yield break;

            SessionFailure? exitFailure = Volatile.Read(ref failure);
            bool isDeviceInvalidated = exitFailure?.HResult is int code &&
                                       unchecked((uint)code) == AudclntEDeviceInvalidated;

            if (isDeviceInvalidated && hotPlugRetries < MaxHotPlugRetries)
            {
                ActiveDeviceBucket = AudioDeviceBucket.Unknown;
                hotPlugRetries++;
                DiagnosticMessage?.Invoke("麦克风设备已断开或切换，正在重试默认输入设备。");
                await Task.Delay(HotPlugRetryDelayMs, ct).ConfigureAwait(false);
                continue;
            }

            throw exitFailure?.Exception ?? new AssistantException("麦克风连接中断，已停止语音。");
        }
    }

    private (MMDevice Device, WasapiCapture Capture, AudioDeviceBucket ResolvedBucket) OpenDefaultSharedCapture()
    {
        using var enumerator = new MMDeviceEnumerator();
        MMDevice device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
        try
        {
            try { ActiveDeviceName = device.FriendlyName; }
            catch { ActiveDeviceName = null; }
            AudioDeviceBucket resolvedBucket = WasapiAudioDeviceBucketResolver.ResolveFromDevice(device);

            // Shared mode at the device's native WaveFormat avoids 0x88890008 on 48kHz / multi-channel mics.
            var capture = new WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: ChunkMs)
            {
                ShareMode = AudioClientShareMode.Shared
            };
            return (device, capture, resolvedBucket);
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    private static bool IsIeeeFloatFormat(WaveFormat format)
    {
        if (format.Encoding == WaveFormatEncoding.IeeeFloat)
            return true;
        if (format.Encoding == WaveFormatEncoding.Pcm)
            return false;

        if (format is WaveFormatExtensible extensible)
        {
            if (extensible.SubFormat == KsDataFormatSubtypeIeeeFloat)
                return true;
            if (extensible.SubFormat == KsDataFormatSubtypePcm)
                return false;
        }

        // WASAPI shared-mode extensible mix format is 32-bit IEEE float by Windows convention.
        return format.Encoding == WaveFormatEncoding.Extensible && format.BitsPerSample == 32;
    }

    private static void SafeDisposeCapture(WasapiCapture capture, MMDevice device)
    {
        try { capture.StopRecording(); } catch { /* ignore */ }
        try { capture.Dispose(); } catch { /* ignore */ }
        try { device.Dispose(); } catch { /* ignore */ }
    }

    private sealed record SessionFailure(int? HResult, AssistantException Exception);
}
