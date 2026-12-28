using System.Buffers.Binary;

namespace Skydive.Core;

public sealed class AcousticTurnOptions
{
    /// <summary>
    /// Default cheap linear RMS pre-gate threshold in [0, 1] (~ -48 dBFS) applied before heavier VAD evaluation
    /// while not speaking and no onset streak is active (aligned 1:1 with macOS PR #26 `defaultSileroRMSPreGateThreshold`).
    /// </summary>
    public const double DefaultRmsPreGateThreshold = 0.004;

    public int SampleRate { get; set; } = VoiceLive.SampleRate;
    public int FrameMs { get; set; } = 20;
    public int OnsetWindowFrames { get; set; } = 12;
    public int OnsetRequiredVoicedFrames { get; set; } = 8;
    public int ShortPauseGraceMs { get; set; } = 450;
    public int EndSilenceMs { get; set; } = 700;
    public int MinSpeechMs { get; set; } = 120;
    public int MaxUtteranceMs { get; set; } = 60_000;
    public double MinSpeechRms { get; set; } = 320.0;
    public double NoiseFloorMultiplier { get; set; } = 2.6;
    public bool RejectKeyboardTransients { get; set; } = true;
    /// <summary>
    /// Normalized linear RMS pre-gate threshold in [0, 1] before running heavier speech detection while idle.
    /// Set &lt;= 0 to disable pre-gating and evaluate unconditionally on every frame.
    /// </summary>
    public double RmsPreGateThreshold { get; set; } = DefaultRmsPreGateThreshold;
    /// <summary>
    /// Minimum utterance peak linear RMS in [0, 0.5] required to commit a completed utterance to ASR
    /// (aligned with macOS PR #39 Issue #18 `SKYDIVE_VAD_MIN_UTTERANCE_PEAK_RMS`, default 0.015; set 0 to disable).
    /// </summary>
    public double MinUtterancePeakRms { get; set; } = SkydiveEnvConfig.DefaultVadMinUtterancePeakRms;
    public float SpeechStartProbabilityThreshold { get; set; } = 0.50f;
    public float SpeechStopProbabilityThreshold { get; set; } = 0.35f;

    public int FrameSamples => Math.Max(1, SampleRate * FrameMs / 1000);
    public int FrameBytes => FrameSamples * 2;
    public int ShortPauseGraceFrames => Math.Max(0, ShortPauseGraceMs / Math.Max(1, FrameMs));
    public int EndSilenceFrames => Math.Max(1, (int)Math.Ceiling(EndSilenceMs / (double)Math.Max(1, FrameMs)));
    public int MaxUtteranceFrames => Math.Max(1, MaxUtteranceMs / Math.Max(1, FrameMs));
}

public sealed class AcousticTurnDetector : IAcousticTurnDetector
{
    private const double NoiseFloorRiseAlpha = 0.08;
    private const double NoiseFloorFallAlpha = 0.12;
    private const double MaxTrackedNoiseFloorRms = 4_000.0;

    private readonly AcousticTurnOptions _options;
    private readonly ISpeechActivityDetector? _speechDetector;
    private readonly bool _hasTurnPredictor;
    private readonly bool[] _onsetRing;
    private readonly double[] _onsetRmsRing;
    private readonly int _requiredOnsetFrames;
    private readonly int _minZeroCrossings;
    private readonly int _maxZeroCrossings;
    private readonly int _shortPauseGraceFrames;
    private readonly int _endSilenceFrames;
    private readonly int _maxUtteranceFrames;

    private int _onsetIndex;
    private int _onsetVoicedCount;
    private bool _inSpeech;
    private bool _speechDetectorDirty;
    private int _utteranceFrames;
    private int _voicedFramesInUtterance;
    private double _utterancePeakNormRms;
    private double _utteranceNormRmsSum;
    private int _utteranceVoicedMetricCount;
    private int _trailingSilenceFrames;
    private int _resumeVoicedStreak;
    private double _noiseFloorRms;
    private bool _noiseFloorInitialized;

    public AcousticTurnDetector(
        AcousticTurnOptions? options = null,
        ISpeechActivityDetector? speechDetector = null,
        bool hasTurnPredictor = false)
    {
        _options = options ?? new AcousticTurnOptions();
        _speechDetector = speechDetector;
        _hasTurnPredictor = hasTurnPredictor;
        int windowFrames = Math.Max(1, _options.OnsetWindowFrames);
        _onsetRing = new bool[windowFrames];
        _onsetRmsRing = new double[windowFrames];
        _requiredOnsetFrames = Math.Clamp(_options.OnsetRequiredVoicedFrames, 1, windowFrames);

        double frameScale = Math.Max(1, _options.FrameMs) / 20.0;
        _minZeroCrossings = Math.Max(2, (int)Math.Round(2.0 * frameScale));
        _maxZeroCrossings = Math.Max(_minZeroCrossings + 1, (int)Math.Round(145.0 * frameScale));

        _shortPauseGraceFrames = _options.ShortPauseGraceFrames;
        _endSilenceFrames = _options.EndSilenceFrames;
        _maxUtteranceFrames = _options.MaxUtteranceFrames;
    }

    public AcousticTurnOptions Options => _options;
    public double NoiseFloorRms => _noiseFloorRms;
    public double CurrentThresholdRms => Math.Max(_options.MinSpeechRms, _noiseFloorRms * _options.NoiseFloorMultiplier);
    public int PreGateBypassCount { get; private set; }
    public string VadModeTag => PersistentVoiceClient.ResolveVadModeTag("client_energy", _speechDetector is not null, _hasTurnPredictor);

    /// <summary>
    /// Pure pre-gate decision determining whether a PCM chunk should invoke heavier speech detection
    /// (aligned 1:1 with macOS PR #26 `ClientEnergyVAD.shouldRunNeuralSpeechDetector`).
    /// Always returns <c>true</c> while speaking or inside an active onset streak.
    /// </summary>
    public static bool ShouldRunHeavyDetector(
        double normalizedRms,
        bool isSpeaking,
        bool hasPendingOnset = false,
        double preGateThreshold = AcousticTurnOptions.DefaultRmsPreGateThreshold)
    {
        if (isSpeaking || hasPendingOnset)
            return true;
        if (!double.IsFinite(preGateThreshold) || preGateThreshold <= 0.0)
            return true;
        return double.IsFinite(normalizedRms) && normalizedRms >= preGateThreshold;
    }

    public void Reset()
    {
        ResetTurnState();
        _noiseFloorRms = 0;
        _noiseFloorInitialized = false;
        PreGateBypassCount = 0;
        _speechDetectorDirty = false;
        _speechDetector?.Reset();
    }

    public double EffectiveNeuralOnsetRmsFloor
    {
        get
        {
            double minPeak = double.IsFinite(_options.MinUtterancePeakRms)
                ? Math.Clamp(_options.MinUtterancePeakRms, 0.0, SkydiveEnvConfig.MaxVadPeakRmsThreshold)
                : 0.0;
            if (minPeak <= 0.0)
                return 0.0;
            double noiseNorm = _noiseFloorRms / 32768.0;
            double staticFloor = Math.Min(minPeak * 0.65, 0.010);
            return Math.Max(noiseNorm * 1.6, staticFloor);
        }
    }

    /// <summary>Feed a 20ms mono PCM16 frame (960 bytes @ 24kHz). Returns transition event.</summary>
    public AcousticFrameDecision ProcessFrame(ReadOnlySpan<byte> pcm16Frame)
    {
        int sampleCount = pcm16Frame.Length / 2;
        if (sampleCount == 0)
            return new AcousticFrameDecision(_inSpeech ? AcousticState.Speaking : AcousticState.Silence, 0, false);

        // PR #26 + PR #39 cheap linear RMS pre-gate (plus adaptive near-field neural onset floor when neural detector is attached):
        // bypass heavier ZCR/transient/neural evaluation on idle silent or faint far-field frames while preserving noise-floor tracking.
        double fastRmsInt16 = ComputeFastLinearRmsInt16(pcm16Frame, sampleCount);
        double fastNormalizedRms = fastRmsInt16 / 32768.0;
        double neuralOnsetFloor = _speechDetector is not null ? EffectiveNeuralOnsetRmsFloor : 0.0;
        double effectiveIdlePreGate = Math.Max(_options.RmsPreGateThreshold, neuralOnsetFloor);
        if (!_inSpeech && _onsetVoicedCount == 0 &&
            !ShouldRunHeavyDetector(fastNormalizedRms, isSpeaking: false, hasPendingOnset: false, effectiveIdlePreGate))
        {
            PreGateBypassCount++;
            ResetSpeechDetectorIfDirty();
            UpdateNoiseFloor(fastRmsInt16);
            AdvanceOnsetRing(isVoiced: false, normalizedRms: 0.0);
            return new AcousticFrameDecision(AcousticState.Silence, fastRmsInt16, false);
        }

        double rms;
        bool isVoiced;
        if (_speechDetector is not null)
        {
            _speechDetectorDirty = true;
            var eval = _speechDetector.Evaluate(
                pcm16Frame,
                _options.SpeechStartProbabilityThreshold,
                _options.SpeechStopProbabilityThreshold,
                _inSpeech);
            if (eval is { } neural)
            {
                rms = fastRmsInt16;
                isVoiced = _inSpeech
                    ? neural.IsSpeech
                    : (neural.IsSpeech && (neuralOnsetFloor <= 0.0 || fastNormalizedRms >= neuralOnsetFloor));
            }
            else
            {
                AnalyzeFrameAndClassify(pcm16Frame, sampleCount, out rms, out isVoiced);
            }
        }
        else
        {
            AnalyzeFrameAndClassify(pcm16Frame, sampleCount, out rms, out isVoiced);
        }

        double normalizedRms = rms / 32768.0;

        if (!_inSpeech)
        {
            if (!isVoiced)
                UpdateNoiseFloor(rms);

            AdvanceOnsetRing(isVoiced, isVoiced ? normalizedRms : 0.0);

            if (_onsetVoicedCount >= _requiredOnsetFrames)
            {
                double onsetPeak = 0.0;
                double onsetSum = 0.0;
                int onsetMetricsCount = 0;
                for (int i = 0; i < _onsetRing.Length; i++)
                {
                    if (_onsetRing[i])
                    {
                        double val = _onsetRmsRing[i];
                        if (val > onsetPeak) onsetPeak = val;
                        onsetSum += val;
                        onsetMetricsCount++;
                    }
                }

                Array.Clear(_onsetRing);
                Array.Clear(_onsetRmsRing);
                _onsetIndex = 0;
                _onsetVoicedCount = 0;
                _inSpeech = true;
                _utteranceFrames = _requiredOnsetFrames;
                _voicedFramesInUtterance = _requiredOnsetFrames;
                _utterancePeakNormRms = onsetPeak;
                _utteranceNormRmsSum = onsetSum;
                _utteranceVoicedMetricCount = onsetMetricsCount;
                _trailingSilenceFrames = 0;
                _resumeVoicedStreak = 0;
                int onsetFrameMs = Math.Max(1, _options.FrameMs);
                var onsetMetrics = new SpeechUtteranceMetrics(
                    PeakRms: onsetPeak,
                    MeanRms: onsetMetricsCount > 0 ? onsetSum / onsetMetricsCount : 0.0,
                    SpeechDurationMs: _requiredOnsetFrames * onsetFrameMs,
                    FrameCount: onsetMetricsCount);
                return new AcousticFrameDecision(AcousticState.SpeechStarted, rms, isVoiced, UtteranceMetrics: onsetMetrics);
            }

            return new AcousticFrameDecision(AcousticState.Silence, rms, isVoiced);
        }

        _utteranceFrames++;
        if (isVoiced)
        {
            _voicedFramesInUtterance++;
            if (normalizedRms > _utterancePeakNormRms)
                _utterancePeakNormRms = normalizedRms;
            _utteranceNormRmsSum += normalizedRms;
            _utteranceVoicedMetricCount++;

            if (_trailingSilenceFrames <= _shortPauseGraceFrames)
            {
                _trailingSilenceFrames = 0;
                _resumeVoicedStreak = 0;
            }
            else
            {
                _resumeVoicedStreak++;
                if (_resumeVoicedStreak >= 2)
                {
                    _trailingSilenceFrames = 0;
                    _resumeVoicedStreak = 0;
                }
            }
        }
        else
        {
            _resumeVoicedStreak = 0;
            _trailingSilenceFrames++;
        }

        if (_trailingSilenceFrames >= _endSilenceFrames || _utteranceFrames >= _maxUtteranceFrames)
        {
            int frameMs = Math.Max(1, _options.FrameMs);
            int voicedMs = _voicedFramesInUtterance * frameMs;
            double trailingSilenceMs = _trailingSilenceFrames * frameMs;
            var metrics = new SpeechUtteranceMetrics(
                PeakRms: _utterancePeakNormRms,
                MeanRms: _utteranceVoicedMetricCount > 0 ? _utteranceNormRmsSum / _utteranceVoicedMetricCount : 0.0,
                SpeechDurationMs: voicedMs,
                FrameCount: _utteranceVoicedMetricCount);

            ResetTurnState();

            if (_options.MinSpeechMs > 0 && voicedMs < _options.MinSpeechMs)
            {
                return new AcousticFrameDecision(
                    AcousticState.Silence,
                    rms,
                    isVoiced,
                    DiscardedSpeechMs: voicedMs,
                    MinSpeechThresholdMs: _options.MinSpeechMs,
                    UtteranceMetrics: metrics,
                    RejectedAsFarField: false,
                    EndpointLatencyMs: trailingSilenceMs,
                    TrailingSilenceMs: trailingSilenceMs);
            }

            double minPeakRms = double.IsFinite(_options.MinUtterancePeakRms)
                ? Math.Clamp(_options.MinUtterancePeakRms, 0.0, SkydiveEnvConfig.MaxVadPeakRmsThreshold)
                : 0.0;
            if (minPeakRms > 0.0 && metrics.PeakRms < minPeakRms)
            {
                return new AcousticFrameDecision(
                    AcousticState.Silence,
                    rms,
                    isVoiced,
                    DiscardedSpeechMs: 0,
                    MinSpeechThresholdMs: 0,
                    UtteranceMetrics: metrics,
                    RejectedAsFarField: true,
                    EndpointLatencyMs: trailingSilenceMs,
                    TrailingSilenceMs: trailingSilenceMs);
            }

            return new AcousticFrameDecision(
                AcousticState.TurnEnded,
                rms,
                isVoiced,
                UtteranceMetrics: metrics,
                RejectedAsFarField: false,
                EndpointLatencyMs: trailingSilenceMs,
                TrailingSilenceMs: trailingSilenceMs);
        }

        int activeFrameMs = Math.Max(1, _options.FrameMs);
        var runningMetrics = new SpeechUtteranceMetrics(
            PeakRms: _utterancePeakNormRms,
            MeanRms: _utteranceVoicedMetricCount > 0 ? _utteranceNormRmsSum / _utteranceVoicedMetricCount : 0.0,
            SpeechDurationMs: _voicedFramesInUtterance * activeFrameMs,
            FrameCount: _utteranceVoicedMetricCount);

        return new AcousticFrameDecision(
            AcousticState.Speaking,
            rms,
            isVoiced,
            UtteranceMetrics: runningMetrics,
            TrailingSilenceMs: _trailingSilenceFrames * activeFrameMs);
    }

    private void AnalyzeFrameAndClassify(ReadOnlySpan<byte> pcm16Frame, int sampleCount, out double rms, out bool isVoiced)
    {
        AnalyzeFrame(pcm16Frame, sampleCount, out rms, out double peak, out int zeroCrossings, out double quarterConcentratedRatio);

        bool zcrOk = zeroCrossings >= _minZeroCrossings && zeroCrossings <= _maxZeroCrossings;
        double onsetThreshold = CurrentThresholdRms;
        double continuationThreshold = Math.Max(
            _options.MinSpeechRms * 0.70,
            _noiseFloorRms * Math.Max(1.6, _options.NoiseFloorMultiplier * 0.72));
        double threshold = _inSpeech ? continuationThreshold : onsetThreshold;

        bool isTransient = false;
        if (_options.RejectKeyboardTransients && rms > 1e-6)
        {
            double crestFactor = peak / rms;
            // Mechanical key clicks and sharp taps produce very high crest factor or energy concentrated
            // in a single 5ms sub-frame while the remainder of the 20ms frame stays near silent.
            isTransient = crestFactor > 7.0 || (crestFactor > 5.2 && quarterConcentratedRatio < 0.14);
        }

        isVoiced = zcrOk && !isTransient && rms >= threshold;
    }

    private void AdvanceOnsetRing(bool isVoiced, double normalizedRms)
    {
        bool oldest = _onsetRing[_onsetIndex];
        if (oldest) _onsetVoicedCount--;
        _onsetRing[_onsetIndex] = isVoiced;
        _onsetRmsRing[_onsetIndex] = isVoiced ? normalizedRms : 0.0;
        if (isVoiced) _onsetVoicedCount++;
        _onsetIndex = (_onsetIndex + 1) % _onsetRing.Length;
    }

    private void ResetSpeechDetectorIfDirty()
    {
        if (!_speechDetectorDirty)
            return;
        _speechDetector?.Reset();
        _speechDetectorDirty = false;
    }

    private static double ComputeFastLinearRmsInt16(ReadOnlySpan<byte> pcm16Frame, int sampleCount)
    {
        double sumSq = 0;
        for (int i = 0; i < sampleCount; i++)
        {
            double s = BinaryPrimitives.ReadInt16LittleEndian(pcm16Frame.Slice(i * 2, 2));
            sumSq += s * s;
        }
        return Math.Sqrt(sumSq / sampleCount);
    }

    private void ResetTurnState()
    {
        Array.Clear(_onsetRing);
        Array.Clear(_onsetRmsRing);
        _onsetIndex = 0;
        _onsetVoicedCount = 0;
        _inSpeech = false;
        _utteranceFrames = 0;
        _voicedFramesInUtterance = 0;
        _utterancePeakNormRms = 0.0;
        _utteranceNormRmsSum = 0.0;
        _utteranceVoicedMetricCount = 0;
        _trailingSilenceFrames = 0;
        _resumeVoicedStreak = 0;
    }

    private void UpdateNoiseFloor(double rms)
    {
        double clamped = Math.Min(rms, MaxTrackedNoiseFloorRms);
        if (!_noiseFloorInitialized && rms < _options.MinSpeechRms)
        {
            _noiseFloorRms = clamped;
            _noiseFloorInitialized = true;
            return;
        }

        _noiseFloorInitialized = true;
        double alpha = clamped > _noiseFloorRms ? NoiseFloorRiseAlpha : NoiseFloorFallAlpha;
        _noiseFloorRms += alpha * (clamped - _noiseFloorRms);
    }

    private static void AnalyzeFrame(
        ReadOnlySpan<byte> pcm16Frame,
        int sampleCount,
        out double rms,
        out double peak,
        out int zeroCrossings,
        out double quietQuartersToPeakQuarterRatio)
    {
        double sum = 0;
        for (int i = 0; i < sampleCount; i++)
            sum += BinaryPrimitives.ReadInt16LittleEndian(pcm16Frame.Slice(i * 2, 2));

        double mean = sum / sampleCount;

        double sumSq = 0;
        peak = 0;
        zeroCrossings = 0;
        double prev = 0;

        int quarterLen = Math.Max(1, sampleCount / 4);
        double q0 = 0, q1 = 0, q2 = 0, q3 = 0;
        int c0 = 0, c1 = 0, c2 = 0, c3 = 0;

        for (int i = 0; i < sampleCount; i++)
        {
            double s = BinaryPrimitives.ReadInt16LittleEndian(pcm16Frame.Slice(i * 2, 2)) - mean;
            double sq = s * s;
            sumSq += sq;

            double abs = Math.Abs(s);
            if (abs > peak) peak = abs;

            if (i > 0 && ((s < 0 && prev >= 0) || (s >= 0 && prev < 0)))
                zeroCrossings++;
            prev = s;

            int q = i / quarterLen;
            if (q == 0) { q0 += sq; c0++; }
            else if (q == 1) { q1 += sq; c1++; }
            else if (q == 2) { q2 += sq; c2++; }
            else { q3 += sq; c3++; }
        }

        rms = Math.Sqrt(sumSq / sampleCount);

        double r0 = c0 > 0 ? Math.Sqrt(q0 / c0) : 0;
        double r1 = c1 > 0 ? Math.Sqrt(q1 / c1) : 0;
        double r2 = c2 > 0 ? Math.Sqrt(q2 / c2) : 0;
        double r3 = c3 > 0 ? Math.Sqrt(q3 / c3) : 0;

        double maxQ = Math.Max(Math.Max(r0, r1), Math.Max(r2, r3));
        if (maxQ <= 1e-6)
        {
            quietQuartersToPeakQuarterRatio = 1.0;
            return;
        }

        // Mean of the other three quarters relative to the loudest quarter.
        double otherMean = (r0 + r1 + r2 + r3 - maxQ) / 3.0;
        quietQuartersToPeakQuarterRatio = otherMean / maxQ;
    }
}

public readonly record struct PcmResampleResult(
    byte[] Pcm16,
    bool HasInputEnergy,
    bool HasOutputEnergy,
    double InputPeak = 0,
    double OutputPeak = 0)
{
    /// <summary>
    /// True only when genuine speech-level input (>= -36 dBFS) collapses to near-silent output (< -66 dBFS),
    /// preventing false alarms from sub-LSB room/ADC noise on quiet multi-channel microphone arrays.
    /// </summary>
    public bool SilentDownmixAnomaly => InputPeak >= 0.015 && OutputPeak < 0.0005;
}

public static class PcmResampler
{
    public const int TargetSampleRate = VoiceLive.SampleRate;
    private const double EnergyThreshold = 1e-4;

    /// <summary>
    /// Safely downmixes any channel layout (1ch, 2ch, 4ch, 8ch, 9ch mic arrays) to mono using
    /// an energy-preserving active-channel mix with phase-cancellation recovery, then linearly
    /// resamples to 24,000 Hz mono signed PCM16 with anti-clipping clamping.
    /// </summary>
    public static PcmResampleResult ConvertTo24kMonoPcm16(
        ReadOnlySpan<byte> input,
        int sourceSampleRate,
        int channels,
        int bitsPerSample,
        bool isIeeeFloat)
    {
        if (sourceSampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sourceSampleRate), "Sample rate must be positive.");
        if (channels <= 0)
            throw new ArgumentOutOfRangeException(nameof(channels), "Channel count must be positive.");

        ValidateFormat(bitsPerSample, isIeeeFloat);

        if (input.IsEmpty)
            return new PcmResampleResult([], false, false, 0, 0);

        int bytesPerSample = bitsPerSample / 8;
        int frameStride = bytesPerSample * channels;
        int sourceFrames = input.Length / frameStride;
        if (sourceFrames == 0)
            return new PcmResampleResult([], false, false, 0, 0);

        float[] mono = DownmixToMono(
            input,
            sourceFrames,
            channels,
            bytesPerSample,
            bitsPerSample,
            isIeeeFloat,
            out double inputPeak);

        byte[] pcm16 = ResampleAndEncodePcm16(mono, sourceSampleRate, out double outputPeak);

        bool hasInputEnergy = inputPeak > EnergyThreshold;
        bool hasOutputEnergy = outputPeak > EnergyThreshold;
        return new PcmResampleResult(pcm16, hasInputEnergy, hasOutputEnergy, inputPeak, outputPeak);
    }

    /// <summary>
    /// Computes normalized RMS and Peak amplitude in [0.0, 1.0] for a mono PCM16 little-endian buffer.
    /// </summary>
    public static (double Rms, double Peak) ComputeRmsAndPeak(ReadOnlySpan<byte> pcm16)
    {
        int sampleCount = pcm16.Length / 2;
        if (sampleCount == 0) return (0, 0);

        double sumSq = 0;
        double peak = 0;
        for (int i = 0; i < sampleCount; i++)
        {
            double s = BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(i * 2, 2)) / 32768.0;
            sumSq += s * s;
            double abs = Math.Abs(s);
            if (abs > peak) peak = abs;
        }

        return (Math.Sqrt(sumSq / sampleCount), Math.Min(1.0, peak));
    }

    private static void ValidateFormat(int bitsPerSample, bool isIeeeFloat)
    {
        if (isIeeeFloat)
        {
            if (bitsPerSample is not (32 or 64))
                throw new NotSupportedException($"Unsupported IEEE float bit depth: {bitsPerSample}.");
        }
        else
        {
            if (bitsPerSample is not (8 or 16 or 24 or 32))
                throw new NotSupportedException($"Unsupported PCM bit depth: {bitsPerSample}.");
        }
    }

    private static float[] DownmixToMono(
        ReadOnlySpan<byte> input,
        int sourceFrames,
        int channels,
        int bytesPerSample,
        int bitsPerSample,
        bool isIeeeFloat,
        out double inputPeak)
    {
        var mono = new float[sourceFrames];
        int frameStride = bytesPerSample * channels;
        inputPeak = 0;

        if (channels == 1)
        {
            for (int f = 0; f < sourceFrames; f++)
            {
                float s = ReadSampleNormalized(input.Slice(f * frameStride, bytesPerSample), bitsPerSample, isIeeeFloat);
                double abs = Math.Abs(s);
                if (abs > inputPeak) inputPeak = abs;
                mono[f] = s;
            }
            return mono;
        }

        // Pass 1: inspect per-channel peak and energy across ALL channels so sparse mic arrays
        // (e.g. 9-channel array where speech is only on channel 6) never lose or dilute speech.
        var channelPeaks = new double[channels];
        var channelSumSq = new double[channels];
        for (int f = 0; f < sourceFrames; f++)
        {
            int frameOffset = f * frameStride;
            for (int c = 0; c < channels; c++)
            {
                float s = ReadSampleNormalized(
                    input.Slice(frameOffset + c * bytesPerSample, bytesPerSample),
                    bitsPerSample,
                    isIeeeFloat);
                double abs = Math.Abs(s);
                if (abs > channelPeaks[c]) channelPeaks[c] = abs;
                if (abs > inputPeak) inputPeak = abs;
                channelSumSq[c] += (double)s * s;
            }
        }

        if (inputPeak <= EnergyThreshold)
            return mono;

        // Determine active channels (within -26 dB of the loudest channel and above silence floor)
        // so dead or thermal-noise-only channels in 4ch/8ch/9ch arrays never dilute active speech.
        double activeThreshold = Math.Max(EnergyThreshold, inputPeak * 0.05);
        var active = new bool[channels];
        int activeCount = 0;
        int loudestChannel = 0;
        double loudestEnergy = -1;
        for (int c = 0; c < channels; c++)
        {
            if (channelSumSq[c] > loudestEnergy)
            {
                loudestEnergy = channelSumSq[c];
                loudestChannel = c;
            }
            if (channelPeaks[c] >= activeThreshold)
            {
                active[c] = true;
                activeCount++;
            }
        }

        if (activeCount == 0)
            activeCount = channels;

        // Pass 2: mix all active channels by averaging over activeCount (energy-preserving for sparse arrays,
        // peak-safe for coherent multi-channel mics).
        double mixedPeak = 0;
        for (int f = 0; f < sourceFrames; f++)
        {
            int frameOffset = f * frameStride;
            double acc = 0;
            for (int c = 0; c < channels; c++)
            {
                if (!active[c]) continue;
                acc += ReadSampleNormalized(
                    input.Slice(frameOffset + c * bytesPerSample, bytesPerSample),
                    bitsPerSample,
                    isIeeeFloat);
            }

            float mixed = (float)(acc / activeCount);
            double abs = Math.Abs(mixed);
            if (abs > mixedPeak) mixedPeak = abs;
            mono[f] = mixed;
        }

        // Phase-cancellation guard: if inverted-polarity channels cancelled each other out,
        // fall back to the highest-energy active channel so speech is never silently dropped.
        if (inputPeak > 1e-3 && mixedPeak < inputPeak * 0.05)
        {
            mixedPeak = 0;
            for (int f = 0; f < sourceFrames; f++)
            {
                float s = ReadSampleNormalized(
                    input.Slice(f * frameStride + loudestChannel * bytesPerSample, bytesPerSample),
                    bitsPerSample,
                    isIeeeFloat);
                double abs = Math.Abs(s);
                if (abs > mixedPeak) mixedPeak = abs;
                mono[f] = s;
            }
        }

        // Peak-safe normalization if floating-point input exceeded full scale.
        if (mixedPeak > 1.0)
        {
            float scale = (float)(1.0 / mixedPeak);
            for (int f = 0; f < sourceFrames; f++)
                mono[f] *= scale;
        }

        return mono;
    }

    private static byte[] ResampleAndEncodePcm16(float[] mono, int sourceSampleRate, out double outputPeak)
    {
        int sourceFrames = mono.Length;
        outputPeak = 0;

        if (sourceSampleRate == TargetSampleRate)
        {
            var direct = new byte[sourceFrames * 2];
            for (int i = 0; i < sourceFrames; i++)
            {
                short s16 = ClampToInt16(mono[i]);
                BinaryPrimitives.WriteInt16LittleEndian(direct.AsSpan(i * 2, 2), s16);
                double abs = Math.Abs(s16) / 32768.0;
                if (abs > outputPeak) outputPeak = abs;
            }
            return direct;
        }

        int outputFrames = Math.Max(1, (int)Math.Round(sourceFrames * (double)TargetSampleRate / sourceSampleRate));
        var output = new byte[outputFrames * 2];
        double ratio = (double)sourceSampleRate / TargetSampleRate;

        for (int i = 0; i < outputFrames; i++)
        {
            double srcPos = i * ratio;
            int idx0 = (int)srcPos;
            double sample;
            if (idx0 >= sourceFrames - 1)
            {
                sample = mono[sourceFrames - 1];
            }
            else
            {
                double frac = srcPos - idx0;
                sample = mono[idx0] * (1.0 - frac) + mono[idx0 + 1] * frac;
            }

            short s16 = ClampToInt16(sample);
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(i * 2, 2), s16);
            double abs = Math.Abs(s16) / 32768.0;
            if (abs > outputPeak) outputPeak = abs;
        }

        return output;
    }

    private static float ReadSampleNormalized(ReadOnlySpan<byte> sampleBytes, int bitsPerSample, bool isIeeeFloat)
    {
        if (isIeeeFloat)
        {
            double val = bitsPerSample == 32
                ? BinaryPrimitives.ReadSingleLittleEndian(sampleBytes)
                : BinaryPrimitives.ReadDoubleLittleEndian(sampleBytes);
            return double.IsFinite(val) ? (float)val : 0f;
        }

        return bitsPerSample switch
        {
            8 => (sampleBytes[0] - 128) / 128.0f,
            16 => BinaryPrimitives.ReadInt16LittleEndian(sampleBytes) / 32768.0f,
            24 => ReadInt24LittleEndian(sampleBytes) / 8388608.0f,
            32 => BinaryPrimitives.ReadInt32LittleEndian(sampleBytes) / 2147483648.0f,
            _ => 0f
        };
    }

    private static int ReadInt24LittleEndian(ReadOnlySpan<byte> bytes) =>
        bytes[0] | (bytes[1] << 8) | ((sbyte)bytes[2] << 16);

    private static short ClampToInt16(double sample)
    {
        if (!double.IsFinite(sample)) return 0;
        double clamped = Math.Clamp(sample, -1.0, 1.0);
        int scaled = (int)Math.Round(clamped * 32767.0);
        return (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
    }
}
