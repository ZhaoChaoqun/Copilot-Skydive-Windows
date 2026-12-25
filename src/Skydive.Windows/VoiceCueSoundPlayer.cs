using System.Diagnostics;
using System.IO;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Non-blocking, zero-persistent-audio-graph Windows tactile voice cue player backed by short-lived
/// shared-mode <see cref="WasapiOut"/> and in-memory <see cref="VoiceCueSynthesizer"/> PCM16 WAV buffers
/// (aligned with macOS PR #57 + #59 <c>VoiceCueSoundPlayer</c> &amp; 3-way Windows roundtable consensus).
/// </summary>
public sealed class VoiceCueSoundPlayer : IDisposable
{
    public delegate bool CueBackendPlayDelegate(
        VoiceCueKind cue,
        byte[] wavData,
        float volume,
        Action onPlaybackStarted,
        CancellationToken ct);

    private readonly object _gate = new();
    private readonly Func<double> _clock;
    private readonly CueBackendPlayDelegate _backendPlayer;
    private readonly IReadOnlyDictionary<VoiceCueKind, byte[]> _wavCache;
    private readonly Channel<(VoiceCueKind Cue, ulong Generation, float Volume)> _channel;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _workerTask;

    private bool _isEnabled;
    // Windows shared-mode WASAPI Multimedia plays at full media gain (unlike macOS NSSound alert attenuation);
    // keep default tactile cue volume subtle and non-intrusive (~0.34f).
    private float _volume = 0.34f;
    private ulong _playbackGeneration;
    private double _visualMeterGuardUntil;
    private double _echoGuardUntil;
    private CancellationTokenSource? _activePlayCts;
    private bool _disposed;

    public VoiceCueSoundPlayer(
        bool? enabledOverride = null,
        Func<double>? clock = null,
        CueBackendPlayDelegate? backendPlayerOverride = null)
    {
        _clock = clock ?? DefaultMonotonicSeconds;
        _isEnabled = enabledOverride ?? SkydiveEnvConfig.ResolveVoiceCueSoundsEnabled();
        _backendPlayer = backendPlayerOverride ?? PlayViaShortLivedWasapi;
        _wavCache = new Dictionary<VoiceCueKind, byte[]>
        {
            [VoiceCueKind.StartListening] = VoiceCueSynthesizer.SynthesizeWav(VoiceCueKind.StartListening),
            [VoiceCueKind.StopListening] = VoiceCueSynthesizer.SynthesizeWav(VoiceCueKind.StopListening),
            [VoiceCueKind.Interrupt] = VoiceCueSynthesizer.SynthesizeWav(VoiceCueKind.Interrupt)
        };
        _channel = Channel.CreateBounded<(VoiceCueKind, ulong, float)>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _workerTask = Task.Run(WorkerLoopAsync);
    }

    private static double DefaultMonotonicSeconds() =>
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    public bool IsEnabled
    {
        get { lock (_gate) return _isEnabled; }
        set
        {
            CancellationTokenSource? toCancel = null;
            lock (_gate)
            {
                if (_isEnabled == value)
                    return;
                _isEnabled = value;
                if (!value)
                {
                    unchecked { _playbackGeneration++; }
                    _visualMeterGuardUntil = 0.0;
                    _echoGuardUntil = 0.0;
                    toCancel = _activePlayCts;
                    _activePlayCts = null;
                }
            }
            TryCancel(toCancel);
        }
    }

    public float Volume
    {
        get { lock (_gate) return _volume; }
        set
        {
            if (float.IsFinite(value))
                lock (_gate) _volume = Math.Clamp(value, 0.0f, 1.0f);
        }
    }

    /// <summary>
    /// True while a short cue chime is playing so visual audio meters stay calm (0, 0) without ever dropping
    /// raw PCM16 uplink audio frames to ASR/VAD (PR #59).
    /// </summary>
    public bool IsWithinVisualMeterGuardWindow
    {
        get
        {
            double now = _clock();
            lock (_gate)
                return _isEnabled && now < _visualMeterGuardUntil;
        }
    }

    public bool IsWithinEchoGuardWindow
    {
        get
        {
            double now = _clock();
            lock (_gate)
                return _isEnabled && now < _echoGuardUntil;
        }
    }

    /// <summary>
    /// Synchronously pre-arms the visual meter guard window and atomically schedules latest-wins off-UI playback.
    /// Rolls back the guard if playback fails or is disabled/superseded before starting.
    /// </summary>
    public bool Play(VoiceCueKind cue)
    {
        bool queued;
        CancellationTokenSource? prevCts;
        double now = _clock();

        lock (_gate)
        {
            if (_disposed || !_isEnabled)
                return false;
            unchecked { _playbackGeneration++; }
            ulong gen = _playbackGeneration;
            float vol = _volume;
            prevCts = _activePlayCts;
            _activePlayCts = null;
            _visualMeterGuardUntil = Math.Max(_visualMeterGuardUntil, now + cue.VisualMeterGuardSeconds());
            _echoGuardUntil = Math.Max(_echoGuardUntil, now + cue.EchoGuardWindowSeconds());
            // Enqueue inside _gate (DropOldest bounded channel TryWrite is O(1) non-blocking) so concurrent Play()
            // calls can never enqueue an older generation after a newer generation.
            queued = _channel.Writer.TryWrite((cue, gen, vol));
        }

        TryCancel(prevCts);
        return queued;
    }

    public void Stop()
    {
        CancellationTokenSource? toCancel;
        lock (_gate)
        {
            unchecked { _playbackGeneration++; }
            _visualMeterGuardUntil = 0.0;
            _echoGuardUntil = 0.0;
            toCancel = _activePlayCts;
            _activePlayCts = null;
        }
        TryCancel(toCancel);
    }

    private void RefreshGuardWindowForActiveGeneration(VoiceCueKind cue, ulong gen)
    {
        double now = _clock();
        lock (_gate)
        {
            if (_disposed || !_isEnabled || _playbackGeneration != gen)
                return;
            _visualMeterGuardUntil = Math.Max(_visualMeterGuardUntil, now + cue.VisualMeterGuardSeconds());
            _echoGuardUntil = Math.Max(_echoGuardUntil, now + cue.EchoGuardWindowSeconds());
        }
    }

    private async Task WorkerLoopAsync()
    {
        try
        {
            await foreach (var (cue, gen, vol) in _channel.Reader.ReadAllAsync(_disposeCts.Token).ConfigureAwait(false))
            {
                CancellationTokenSource? playCts = null;
                lock (_gate)
                {
                    if (_disposed || !_isEnabled || _playbackGeneration != gen)
                        continue;
                    playCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                    _activePlayCts = playCts;
                }

                bool played = false;
                try
                {
                    byte[] wav = _wavCache[cue];
                    played = _backendPlayer(
                        cue,
                        wav,
                        vol,
                        () => RefreshGuardWindowForActiveGeneration(cue, gen),
                        playCts.Token);
                }
                catch
                {
                    played = false;
                }
                finally
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_activePlayCts, playCts))
                            _activePlayCts = null;
                        if (!played && _playbackGeneration == gen)
                        {
                            _visualMeterGuardUntil = 0.0;
                            _echoGuardUntil = 0.0;
                        }
                    }
                    playCts.Dispose();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown.
        }
    }

    /// <summary>
    /// Short-lived shared-mode WASAPI render session resolved against the live default audio endpoint
    /// (tolerates Bluetooth A2DP/HFP switches and immediately releases the session upon cue completion).
    /// Scales sample gain strictly in software via <see cref="VolumeSampleProvider"/> — NEVER writes
    /// <see cref="WasapiOut.Volume"/>, which in NAudio mutates the Windows global endpoint master volume!
    /// </summary>
    private static bool PlayViaShortLivedWasapi(
        VoiceCueKind cue,
        byte[] wavData,
        float volume,
        Action onPlaybackStarted,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested || wavData.Length <= VoiceCueSynthesizer.WavHeaderSize)
            return false;

        try
        {
            using var ms = new MemoryStream(wavData, writable: false);
            using var reader = new WaveFileReader(ms);
            var scaled = new VolumeSampleProvider(reader.ToSampleProvider())
            {
                Volume = Math.Clamp(volume, 0.0f, 1.0f)
            };

            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            using var output = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 30);

            var stoppedTcs = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnPlaybackStopped(object? _, StoppedEventArgs e) => stoppedTcs.TrySetResult(e.Exception);

            output.PlaybackStopped += OnPlaybackStopped;
            try
            {
                output.Init(scaled);
                if (ct.IsCancellationRequested)
                    return false;

                // Refresh guard window right as sound begins so >200ms WASAPI/Bluetooth cold-init
                // never lets the visual-meter guard expire before the chime actually plays.
                onPlaybackStarted();
                output.Play();

                int maxWaitMs = Math.Max(400, cue.DurationMs() + 350);
                // Keep the cancellation callback strictly non-blocking so UI-thread Play()/Stop()
                // never blocks waiting for WASAPI teardown; the worker thread performs Stop()/Dispose().
                using var cancelReg = ct.Register(() => stoppedTcs.TrySetCanceled(ct));

                bool completed = stoppedTcs.Task.Wait(maxWaitMs);
                if (!completed || ct.IsCancellationRequested)
                {
                    try { output.Stop(); } catch { }
                    return false;
                }

                return stoppedTcs.Task.IsCompletedSuccessfully && stoppedTcs.Task.Result is null;
            }
            catch (AggregateException)
            {
                try { output.Stop(); } catch { }
                return false;
            }
            catch (OperationCanceledException)
            {
                try { output.Stop(); } catch { }
                return false;
            }
            finally
            {
                output.PlaybackStopped -= OnPlaybackStopped;
            }
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? active;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            unchecked { _playbackGeneration++; }
            active = _activePlayCts;
            _activePlayCts = null;
        }
        TryCancel(active);
        _channel.Writer.TryComplete();
        TryCancel(_disposeCts);
        try { _workerTask.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        _disposeCts.Dispose();
    }

    private static void TryCancel(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
    }
}
