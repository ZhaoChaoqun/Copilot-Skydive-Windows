using System.Buffers.Binary;
using System.Diagnostics;

namespace Skydive.Core;

/// <summary>
/// Turn detection strategy for Azure Voice Live v1 transcription sessions (PR #39).
/// </summary>
public enum AzureTurnDetectionMode
{
    ClientEnergyVad,
    ServerVad,
    ManualCommit
}

/// <summary>
/// Thread-safe monotonic generation gate preventing trailing audio callbacks and stop-&gt;restart races
/// across voice session transitions (aligned 1:1 with macOS PR #33 `VoiceForwardingGate`).
/// </summary>
public sealed class VoiceForwardingGate
{
    private readonly object _gate = new();
    private bool _enabled;
    private long _generation;

    public long CurrentGeneration
    {
        get
        {
            lock (_gate)
                return _generation;
        }
    }

    public long DisableAndAdvance()
    {
        lock (_gate)
        {
            _enabled = false;
            return ++_generation;
        }
    }

    public long BeginStart()
    {
        lock (_gate)
        {
            _enabled = false;
            return ++_generation;
        }
    }

    public bool TryDisableAndAdvanceIfCurrent(long expectedGeneration, out long nextGeneration)
    {
        lock (_gate)
        {
            if (_generation != expectedGeneration)
            {
                nextGeneration = _generation;
                return false;
            }
            _enabled = false;
            nextGeneration = ++_generation;
            return true;
        }
    }

    public bool TryBeginStartIfMatching(long expectedGeneration, out long nextGeneration)
    {
        lock (_gate)
        {
            if (_generation != expectedGeneration)
            {
                nextGeneration = _generation;
                return false;
            }
            _enabled = false;
            nextGeneration = ++_generation;
            return true;
        }
    }

    public bool EnableIfMatching(long expectedGeneration)
    {
        lock (_gate)
        {
            if (_generation != expectedGeneration)
                return false;
            _enabled = true;
            return true;
        }
    }

    public bool TryGetActiveGeneration(out long generation)
    {
        lock (_gate)
        {
            if (_enabled)
            {
                generation = _generation;
                return true;
            }
            generation = 0;
            return false;
        }
    }

    public bool IsCurrent(long expectedGeneration)
    {
        lock (_gate)
            return _generation == expectedGeneration;
    }

    public bool IsEnabled(long expectedGeneration)
    {
        lock (_gate)
            return _enabled && _generation == expectedGeneration;
    }
}

public sealed record SmartTurnProbeResult(
    double? Probability,
    double InferenceMs,
    double TrailingSilenceMs,
    string Decision,
    bool EarlySteppedCommit = false);

/// <summary>
/// Observation-only passive Smart-Turn probe evaluated at <c>240</c> ms or <c>320</c> ms trailing silence (PR #113).
/// Strictly telemetry-only — never triggers an early commit or clears the audio buffer.
/// </summary>
public sealed record SmartTurnShadowProbe(
    int MilestoneMs,
    double? Probability,
    double InferenceMs,
    double TrailingSilenceMs);

/// <summary>
/// Aggregated opt-in passive shadow telemetry (<c>240</c> ms / <c>320</c> ms) emitted once a silence streak resolves
/// via speech resumption (<c>DidResumeAfterShadow == true</c>) or utterance end (<c>DidResumeAfterShadow == false</c>) (PR #113).
/// Presence of <see cref="Shadow240ActualMs"/> / <see cref="Shadow320ActualMs"/> distinguishes a probed milestone
/// returning <c>null</c> from an unprobed milestone.
/// </summary>
public sealed record SmartTurnShadowTelemetry(
    double? Shadow240msProb = null,
    double? Shadow240ActualMs = null,
    double? Shadow240InferMs = null,
    double? Shadow320msProb = null,
    double? Shadow320ActualMs = null,
    double? Shadow320InferMs = null,
    bool DidResumeAfterShadow = false)
{
    public bool HasShadowSample => Shadow240ActualMs.HasValue || Shadow320ActualMs.HasValue;
}

public sealed class HybridVadConfiguration
{
    public const double DefaultSileroRmsPreGateThreshold = AcousticTurnOptions.DefaultRmsPreGateThreshold;
    public const double DefaultMinUtterancePeakRms = SkydiveEnvConfig.DefaultVadMinUtterancePeakRms;
    public const int DefaultSmartTurnProbeSilenceMs = SkydiveEnvConfig.DefaultSmartTurnProbeSilenceMs;
    public const int DefaultSmartTurnRecheckIntervalMs = SkydiveEnvConfig.DefaultSmartTurnRecheckIntervalMs;
    public const int DefaultEarlySmartTurnMinSilenceMs = SkydiveEnvConfig.DefaultSmartTurnEarlyMinSilenceMs;
    public const double DefaultEarlySmartTurnThreshold = SkydiveEnvConfig.DefaultSmartTurnEarlyThreshold;
    public const int DefaultSmartTurnTentativeCommitMs = SkydiveEnvConfig.DefaultSmartTurnTentativeCommitMs;
    public const bool DefaultSmartTurnShadowProbesEnabled = SkydiveEnvConfig.DefaultSmartTurnShadowProbesEnabled;
    public static readonly (int First, int Second) ShadowProbeMilestonesMs = (240, 320);

    private double? _earlySmartTurnThresholdOverride;

    public int SampleRate { get; init; } = VoiceLive.SampleRate;
    public double SpeechStartThreshold { get; init; } = 0.018;
    public double? SpeechStopThreshold { get; init; } = 0.010;
    public int SilenceDurationMs { get; init; } = 600;
    public int MinSpeechMs { get; init; } = 120;
    public double MaxTurnSeconds { get; init; } = 30.0;
    public int PreRollChunks { get; init; } = 5;
    public int MinOnsetFrames { get; init; } = 2;
    public double MaxOnsetCrestFactor { get; init; } = 4.5;
    public double NoiseFloorMultiplier { get; init; } = 2.5;
    public int SmartTurnProbeSilenceMs { get; init; } = DefaultSmartTurnProbeSilenceMs;
    public int SmartTurnRecheckIntervalMs { get; init; } = DefaultSmartTurnRecheckIntervalMs;
    public double SmartTurnThreshold { get; init; } = 0.50;
    /// <summary>
    /// Minimum trailing silence duration (ms) before running a stepped high-confidence early
    /// Smart-Turn probe (default <c>380</c> ms, 40ms-aligned <c>400</c> ms, clearing 240-360ms comma pauses).
    /// Active only when <c>&gt; 0</c> and <c>&lt; SmartTurnProbeSilenceMs</c> (PR #48 + PR #86 + PR #113).
    /// </summary>
    public int EarlySmartTurnMinSilenceMs { get; init; } = DefaultEarlySmartTurnMinSilenceMs;
    /// <summary>
    /// Stricter completion probability threshold in <c>[0, 1]</c> required to commit early during
    /// <c>[EarlySmartTurnMinSilenceMs, SmartTurnProbeSilenceMs)</c> (default <c>0.91</c>, never below <see cref="ClampedSmartTurnThreshold"/>).
    /// Backed by an explicit optional override so <c>SKYDIVE_SMART_TURN_EARLY_THRESHOLD</c> env overrides apply cleanly
    /// even when <see cref="SmartTurnThreshold"/> exceeds <see cref="DefaultEarlySmartTurnThreshold"/> (PR #113).
    /// </summary>
    public double EarlySmartTurnThreshold
    {
        get
        {
            double standard = ClampedSmartTurnThreshold;
            double raw = _earlySmartTurnThresholdOverride ?? DefaultEarlySmartTurnThreshold;
            if (!double.IsFinite(raw))
                return standard;
            return Math.Max(standard, Math.Clamp(raw, 0.0, 1.0));
        }
        init
        {
            _earlySmartTurnThresholdOverride = double.IsFinite(value)
                ? Math.Clamp(value, 0.0, 1.0)
                : double.NaN;
        }
    }
    internal bool HasExplicitEarlySmartTurnThreshold => _earlySmartTurnThresholdOverride.HasValue;
    /// <summary>
    /// Enables opt-in observation-only passive Smart-Turn shadow probes at <c>240</c> ms and <c>320</c> ms trailing silence
    /// (default <c>false</c>). Records telemetry only and NEVER commits early (PR #113).
    /// </summary>
    public bool SmartTurnShadowProbesEnabled { get; init; } = DefaultSmartTurnShadowProbesEnabled;
    public int SmartTurnMaxSilenceMs { get; init; } = 1200;
    /// <summary>
    /// Trailing silence duration (ms) at which a tentative cloud ASR commit starts while keeping the
    /// parallel continuation guard active until <see cref="SmartTurnMaxSilenceMs"/> (default <c>800</c> ms; <c>0</c> disables).
    /// Active strictly when <c>SmartTurnProbeSilenceMs &lt; SmartTurnTentativeCommitMs &lt; SmartTurnMaxSilenceMs</c> (PR #125).
    /// </summary>
    public int SmartTurnTentativeCommitMs { get; init; } = DefaultSmartTurnTentativeCommitMs;
    public float SileroStartThreshold { get; init; } = 0.50f;
    public float SileroStopThreshold { get; init; } = 0.35f;
    public int NeuralMinSpeechMs { get; init; } = 80;
    public int NeuralMinOnsetFrames { get; init; } = 1;
    public double SileroRmsPreGateThreshold { get; init; } = DefaultSileroRmsPreGateThreshold;
    public double MinUtterancePeakRms { get; init; } = DefaultMinUtterancePeakRms;

    public static HybridVadConfiguration Default { get; } = new();

    public int ClampedSmartTurnProbeSilenceMs => Math.Max(0, SmartTurnProbeSilenceMs);
    public int ClampedSmartTurnRecheckIntervalMs => Math.Max(1, SmartTurnRecheckIntervalMs);
    public int ClampedEarlySmartTurnMinSilenceMs => Math.Max(0, EarlySmartTurnMinSilenceMs);
    public int ClampedSmartTurnMaxSilenceMs => Math.Max(ClampedSmartTurnProbeSilenceMs, Math.Max(0, SmartTurnMaxSilenceMs));
    public int ClampedSmartTurnTentativeCommitMs => Math.Max(0, SmartTurnTentativeCommitMs);
    public double ClampedSmartTurnThreshold =>
        double.IsFinite(SmartTurnThreshold) ? Math.Clamp(SmartTurnThreshold, 0.0, 1.0) : 0.50;

    /// <summary>Whether stepped early Smart-Turn probing is active (<c>0 &lt; EarlySmartTurnMinSilenceMs &lt; SmartTurnProbeSilenceMs</c>).</summary>
    public bool HasEarlySteppedProbe =>
        ClampedEarlySmartTurnMinSilenceMs > 0 && ClampedEarlySmartTurnMinSilenceMs < ClampedSmartTurnProbeSilenceMs;

    /// <summary>Whether decoupled tentative ASR commit + parallel continuation guard is active (<c>SmartTurnProbeSilenceMs &lt; SmartTurnTentativeCommitMs &lt; SmartTurnMaxSilenceMs</c>, PR #125).</summary>
    public bool HasTentativeCommit =>
        ClampedSmartTurnTentativeCommitMs > ClampedSmartTurnProbeSilenceMs &&
        ClampedSmartTurnTentativeCommitMs < ClampedSmartTurnMaxSilenceMs;

    /// <summary>Effective high-confidence threshold applied during the early stepped zone, never lower than <see cref="ClampedSmartTurnThreshold"/>.</summary>
    public double EffectiveEarlySmartTurnThreshold => EarlySmartTurnThreshold;

    public double EffectiveStartRms => ResolveRmsThreshold(SpeechStartThreshold);
    public double EffectiveStopRms => Math.Min(EffectiveStartRms, ResolveRmsThreshold(SpeechStopThreshold ?? SpeechStartThreshold));

    public double ClampedSileroRmsPreGateThreshold =>
        double.IsFinite(SileroRmsPreGateThreshold) ? Math.Clamp(SileroRmsPreGateThreshold, 0.0, 1.0) : 0.0;

    public double ClampedMinUtterancePeakRms =>
        double.IsFinite(MinUtterancePeakRms) ? Math.Clamp(MinUtterancePeakRms, 0.0, SkydiveEnvConfig.MaxVadPeakRmsThreshold) : 0.0;

    /// <summary>
    /// Applies explicit Smart-Turn environment overrides (<c>SKYDIVE_SMART_TURN_PROBE_SILENCE_MS</c>,
    /// <c>SKYDIVE_SMART_TURN_RECHECK_INTERVAL_MS</c>, <c>SKYDIVE_SMART_TURN_EARLY_MIN_SILENCE_MS</c>,
    /// <c>SKYDIVE_SMART_TURN_EARLY_THRESHOLD</c>, <c>SKYDIVE_SMART_TURN_SHADOW_PROBES</c>) when the base
    /// configuration leaves those fields at their defaults (PR #48 + PR #86 + PR #113).
    /// </summary>
    public static HybridVadConfiguration ResolveWithEnvironment(
        HybridVadConfiguration baseConfig,
        Func<string, string?>? envReader = null)
    {
        ArgumentNullException.ThrowIfNull(baseConfig);
        int probeSilenceMs = baseConfig.SmartTurnProbeSilenceMs;
        int recheckIntervalMs = baseConfig.SmartTurnRecheckIntervalMs;
        int maxSilenceMs = baseConfig.SmartTurnMaxSilenceMs;
        int earlyMinMs = baseConfig.EarlySmartTurnMinSilenceMs;
        double? earlyThresholdOverride = baseConfig._earlySmartTurnThresholdOverride;
        bool shadowProbesEnabled = baseConfig.SmartTurnShadowProbesEnabled;
        int tentativeCommitMs = baseConfig.SmartTurnTentativeCommitMs;
        bool changed = false;

        if (probeSilenceMs == DefaultSmartTurnProbeSilenceMs &&
            SkydiveEnvConfig.ResolveSmartTurnProbeSilenceMsOverride(envReader) is { } envProbeMs)
        {
            probeSilenceMs = envProbeMs;
            maxSilenceMs = Math.Max(maxSilenceMs, envProbeMs);
            changed = true;
        }

        if (recheckIntervalMs == DefaultSmartTurnRecheckIntervalMs &&
            SkydiveEnvConfig.ResolveSmartTurnRecheckIntervalMsOverride(envReader) is { } envRecheckMs)
        {
            recheckIntervalMs = envRecheckMs;
            changed = true;
        }

        if (earlyMinMs == DefaultEarlySmartTurnMinSilenceMs &&
            SkydiveEnvConfig.ResolveSmartTurnEarlyMinSilenceMsOverride(envReader) is { } envMinMs)
        {
            earlyMinMs = envMinMs;
            changed = true;
        }

        if (!baseConfig.HasExplicitEarlySmartTurnThreshold &&
            SkydiveEnvConfig.ResolveSmartTurnEarlyThresholdOverride(envReader) is { } envThreshold)
        {
            earlyThresholdOverride = envThreshold;
            changed = true;
        }

        if (shadowProbesEnabled == DefaultSmartTurnShadowProbesEnabled &&
            SkydiveEnvConfig.ResolveSmartTurnShadowProbesEnabledOverride(envReader) is { } envShadow &&
            envShadow != shadowProbesEnabled)
        {
            shadowProbesEnabled = envShadow;
            changed = true;
        }

        if (tentativeCommitMs == DefaultSmartTurnTentativeCommitMs &&
            SkydiveEnvConfig.ResolveSmartTurnTentativeCommitMsOverride(envReader) is { } envTentativeMs)
        {
            tentativeCommitMs = envTentativeMs;
            changed = true;
        }

        if (!changed)
            return baseConfig;

        var resolved = new HybridVadConfiguration
        {
            SampleRate = baseConfig.SampleRate,
            SpeechStartThreshold = baseConfig.SpeechStartThreshold,
            SpeechStopThreshold = baseConfig.SpeechStopThreshold,
            SilenceDurationMs = baseConfig.SilenceDurationMs,
            MinSpeechMs = baseConfig.MinSpeechMs,
            MaxTurnSeconds = baseConfig.MaxTurnSeconds,
            PreRollChunks = baseConfig.PreRollChunks,
            MinOnsetFrames = baseConfig.MinOnsetFrames,
            MaxOnsetCrestFactor = baseConfig.MaxOnsetCrestFactor,
            NoiseFloorMultiplier = baseConfig.NoiseFloorMultiplier,
            SmartTurnProbeSilenceMs = Math.Max(0, probeSilenceMs),
            SmartTurnRecheckIntervalMs = Math.Max(1, recheckIntervalMs),
            SmartTurnThreshold = baseConfig.SmartTurnThreshold,
            EarlySmartTurnMinSilenceMs = Math.Max(0, earlyMinMs),
            SmartTurnShadowProbesEnabled = shadowProbesEnabled,
            SmartTurnMaxSilenceMs = Math.Max(Math.Max(0, probeSilenceMs), Math.Max(0, maxSilenceMs)),
            SmartTurnTentativeCommitMs = Math.Max(0, tentativeCommitMs),
            SileroStartThreshold = baseConfig.SileroStartThreshold,
            SileroStopThreshold = baseConfig.SileroStopThreshold,
            NeuralMinSpeechMs = baseConfig.NeuralMinSpeechMs,
            NeuralMinOnsetFrames = baseConfig.NeuralMinOnsetFrames,
            SileroRmsPreGateThreshold = baseConfig.SileroRmsPreGateThreshold,
            MinUtterancePeakRms = baseConfig.MinUtterancePeakRms
        };
        if (earlyThresholdOverride is { } explicitEarly)
            resolved._earlySmartTurnThresholdOverride = Math.Clamp(explicitEarly, 0.0, 1.0);
        return resolved;
    }

    private static double ResolveRmsThreshold(double value) =>
        value < 0.0 ? HybridVoiceActivityDetector.DbfsToNormalizedRms(value) : Math.Clamp(value, 0.0, 1.0);
}

public sealed record HybridVadDecision(
    double Rms,
    double Dbfs,
    double CrestFactor,
    bool IsSpeechFrame,
    bool IsSpeaking,
    bool DidStartSpeech,
    bool DidEndSpeech,
    bool ShouldCommit,
    bool ShouldClearBuffer,
    IReadOnlyList<byte[]> ChunksToSend,
    SmartTurnProbeResult? SmartTurnProbe = null,
    double? EndpointLatencyMs = null,
    float? SpeechProbability = null,
    double? DiscardedSpeechMs = null,
    int? MinSpeechThresholdMs = null,
    SpeechUtteranceMetrics? UtteranceMetrics = null,
    bool RejectedAsFarField = false,
    SmartTurnShadowProbe? SmartTurnShadowProbe = null,
    SmartTurnShadowTelemetry? SmartTurnShadowTelemetry = null,
    bool ShouldTentativeCommit = false,
    bool DidPromoteTentativeCommit = false,
    bool DidContinueAfterTentativeCommit = false,
    double? TentativeResumePauseMs = null,
    double? PreservedTentativeEndpointLatencyMs = null);

/// <summary>
/// 3-stage local Voice Activity &amp; End-of-Utterance detector for 24 kHz mono PCM16 frames
/// (aligned 1:1 with macOS PR #39 `HybridVoiceActivityDetector`):
/// 1. Cheap linear RMS pre-gate + adaptive near-field neural onset floor + energy/crest-factor fallback
/// 2. Optional neural speech classifier (<see cref="ISpeechActivityDetector"/>, e.g. Silero VAD)
/// 3. Optional semantic end-of-turn predictor (<see cref="IAcousticTurnPredictor"/>) + near-field utterance peak RMS gate
///    (<c>MinUtterancePeakRms</c>, default 0.015) rejecting far-field speech before ASR commit.
/// </summary>
public sealed class HybridVoiceActivityDetector
{
    private readonly object _gate = new();
    private readonly Queue<byte[]> _preRoll = new();
    private readonly Queue<byte[]> _tentativeGuardPreRoll = new();
    private readonly List<byte[]> _pendingOnsetChunks = [];
    private readonly List<double> _pendingOnsetFrameRms = [];
    private readonly List<byte> _turnAudioBytes = [];

    private bool _isSpeaking;
    private bool _tentativeCommitActive;
    private double? _cutSpeechSilenceMs;
    private bool _discardInterruptedSpeech;
    private double _speechDurationMs;
    private double _trailingSilenceMs;
    private double _turnDurationMs;
    private double? _tentativeSpeechEndMs;
    private double _noiseFloorRms;
    private int _neuralPreGateBypassCount;
    private bool _neuralDetectorDirty;
    private double _pendingOnsetDurationMs;
    private double _utterancePeakRms;
    private double _utteranceRmsSum;
    private int _utteranceSpeechFrameCount;
    private double? _nextSmartTurnProbeSilenceMs;
    private SmartTurnShadowProbe? _streakShadow240Probe;
    private SmartTurnShadowProbe? _streakShadow320Probe;

    private const int MaxTurnAudioBytes = 24_000 * 8 * 2; // 8 seconds @ 24kHz PCM16

    public HybridVadConfiguration Configuration { get; }
    public ISpeechActivityDetector? SpeechDetector { get; }
    public IAcousticTurnPredictor? Predictor { get; }

    public HybridVoiceActivityDetector(
        HybridVadConfiguration? configuration = null,
        IAcousticTurnPredictor? predictor = null,
        ISpeechActivityDetector? speechDetector = null)
    {
        Configuration = configuration ?? HybridVadConfiguration.Default;
        Predictor = predictor;
        SpeechDetector = speechDetector;
    }

    public bool IsSpeaking { get { lock (_gate) return _isSpeaking; } }
    public bool IsTentativeCommitActive { get { lock (_gate) return _tentativeCommitActive; } }
    internal bool HasUnfinishedSpeech { get { lock (_gate) return _isSpeaking || _cutSpeechSilenceMs.HasValue; } }
    internal bool IsDiscardingInterruptedSpeech { get { lock (_gate) return _discardInterruptedSpeech; } }
    public double SpeechDurationMs { get { lock (_gate) return _speechDurationMs; } }
    public double TrailingSilenceMs { get { lock (_gate) return _trailingSilenceMs; } }
    public double TurnDurationMs { get { lock (_gate) return _turnDurationMs; } }
    public double NoiseFloorRms { get { lock (_gate) return _noiseFloorRms; } }
    public int NeuralPreGateBypassCount { get { lock (_gate) return _neuralPreGateBypassCount; } }
    public int PreRollCount { get { lock (_gate) return _preRoll.Count; } }
    public int PendingOnsetCount { get { lock (_gate) return _pendingOnsetChunks.Count; } }
    public int EffectiveMinSpeechMs => SpeechDetector is not null ? Math.Max(0, Configuration.NeuralMinSpeechMs) : Math.Max(0, Configuration.MinSpeechMs);
    public int EffectiveMinOnsetFrames => SpeechDetector is not null ? Math.Max(1, Configuration.NeuralMinOnsetFrames) : Math.Max(1, Configuration.MinOnsetFrames);

    public SpeechUtteranceMetrics? CurrentUtteranceMetrics
    {
        get
        {
            lock (_gate)
                return _isSpeaking ? BuildUtteranceMetricsLocked() : null;
        }
    }

    public double EffectiveOnsetThreshold
    {
        get
        {
            lock (_gate)
                return EffectiveOnsetThresholdLocked();
        }
    }

    /// <summary>
    /// Adaptive near-field onset RMS floor applied to neural speech onset &amp; dormant wake when
    /// <c>MinUtterancePeakRms &gt; 0</c>: <c>max(noiseFloorRms * 1.6, min(minUtterancePeakRms * 0.65, 0.010))</c>;
    /// returns <c>0</c> when <c>MinUtterancePeakRms == 0</c>.
    /// </summary>
    public double EffectiveNeuralOnsetRmsFloor
    {
        get
        {
            lock (_gate)
                return EffectiveNeuralOnsetRmsFloorLocked();
        }
    }

    public static double DbfsToNormalizedRms(double dbfs) =>
        dbfs >= 0.0 ? 1.0 : Math.Pow(10.0, dbfs / 20.0);

    public static double NormalizedRmsToDbfs(double rms) =>
        rms <= 0.0 ? -120.0 : Math.Max(-120.0, 20.0 * Math.Log10(rms));

    public static (double Rms, double Peak, double CrestFactor, double Dbfs) ComputeEnergyMetrics(ReadOnlySpan<byte> pcm16Data)
    {
        int sampleCount = pcm16Data.Length / 2;
        if (sampleCount <= 0)
            return (0.0, 0.0, 0.0, -120.0);

        double sumSq = 0.0;
        double maxAbs = 0.0;
        for (int i = 0; i < sampleCount; i++)
        {
            short sample = BinaryPrimitives.ReadInt16LittleEndian(pcm16Data.Slice(i * 2, 2));
            double norm = sample / 32768.0;
            double abs = Math.Abs(norm);
            if (abs > maxAbs)
                maxAbs = abs;
            sumSq += norm * norm;
        }

        double rms = Math.Sqrt(sumSq / sampleCount);
        double crest = rms > 1e-9 ? maxAbs / rms : 0.0;
        return (rms, maxAbs, crest, NormalizedRmsToDbfs(rms));
    }

    public static (double Rms, double Dbfs) ComputeEnergy(ReadOnlySpan<byte> pcm16Data)
    {
        var m = ComputeEnergyMetrics(pcm16Data);
        return (m.Rms, m.Dbfs);
    }

    public static bool ShouldRunNeuralSpeechDetector(
        double rms,
        bool isSpeaking,
        bool hasPendingOnset = false,
        double preGateThreshold = HybridVadConfiguration.DefaultSileroRmsPreGateThreshold)
    {
        if (isSpeaking || hasPendingOnset)
            return true;
        if (!double.IsFinite(preGateThreshold) || preGateThreshold <= 0.0)
            return true;
        return double.IsFinite(rms) && rms >= preGateThreshold;
    }

    public HybridVadDecision Process(byte[] pcmData)
    {
        ArgumentNullException.ThrowIfNull(pcmData);
        lock (_gate)
        {
            int sampleCount = pcmData.Length / 2;
            if (sampleCount <= 0)
            {
                return new HybridVadDecision(
                    0.0, -120.0, 0.0, false, _isSpeaking, false, false, false, false, Array.Empty<byte[]>());
            }

            var (rms, _, crestFactor, dbfs) = ComputeEnergyMetrics(pcmData);
            int sampleRate = Math.Max(1, Configuration.SampleRate);
            double chunkDurationMs = sampleCount / (double)sampleRate * 1000.0;
            double neuralOnsetFloor = EffectiveNeuralOnsetRmsFloorLocked();
            double effectiveIdlePreGate = Math.Max(Configuration.ClampedSileroRmsPreGateThreshold, neuralOnsetFloor);

            SpeechActivityEvaluation? neuralEval = null;
            bool bypassedByPreGate = false;
            bool trackSpeech = _isSpeaking || _discardInterruptedSpeech;
            if (SpeechDetector is not null)
            {
                if (ShouldRunNeuralSpeechDetector(rms, trackSpeech, _pendingOnsetChunks.Count > 0, effectiveIdlePreGate))
                {
                    _neuralDetectorDirty = true;
                    neuralEval = SpeechDetector.Evaluate(
                        pcmData,
                        Math.Clamp(Configuration.SileroStartThreshold, 0f, 1f),
                        Math.Clamp(Configuration.SileroStopThreshold, 0f, Math.Clamp(Configuration.SileroStartThreshold, 0f, 1f)),
                        trackSpeech);
                }
                else
                {
                    ResetNeuralDetectorIfDirtyLocked();
                    bypassedByPreGate = true;
                    _neuralPreGateBypassCount++;
                }
            }

            float? speechProb = bypassedByPreGate ? 0.0f : neuralEval?.Probability;
            bool continuesSpeech = neuralEval?.IsSpeech ?? (rms >= Configuration.EffectiveStopRms && rms > 0.0);
            int quietBoundaryMs = Predictor is null ? Math.Max(0, Configuration.SilenceDurationMs) : Configuration.ClampedSmartTurnMaxSilenceMs;
            if (_cutSpeechSilenceMs is { } elapsed)
            {
                double quietMs = continuesSpeech ? 0 : elapsed + chunkDurationMs;
                bool boundary = !continuesSpeech && quietMs + 1e-6 >= quietBoundaryMs;
                if (boundary)
                {
                    // The cold handshake may still be pending. A sub-onset tail from the
                    // clipped phrase must not enter a later upload through either queue.
                    ResetActiveTurnStateLocked();
                    _preRoll.Clear();
                    ResetNeuralDetectorIfDirtyLocked();
                    _cutSpeechSilenceMs = null;
                    _discardInterruptedSpeech = false;
                }
                else
                    _cutSpeechSilenceMs = quietMs;
                if (boundary || _discardInterruptedSpeech)
                    return new HybridVadDecision(rms, dbfs, crestFactor, continuesSpeech, false, false, false,
                        false, false, Array.Empty<byte[]>(), SpeechProbability: speechProb);
            }
            int activeMinSpeechMs = (neuralEval.HasValue || bypassedByPreGate)
                ? Math.Max(0, Configuration.NeuralMinSpeechMs)
                : Math.Max(0, Configuration.MinSpeechMs);
            int activeMinOnsetFrames = (neuralEval.HasValue || bypassedByPreGate)
                ? Math.Max(1, Configuration.NeuralMinOnsetFrames)
                : Math.Max(1, Configuration.MinOnsetFrames);

            bool didStartSpeech = false;
            bool didEndSpeech = false;
            bool shouldCommit = false;
            bool shouldClearBuffer = false;
            bool rejectedAsFarField = false;
            bool shouldTentativeCommit = false;
            bool didPromoteTentativeCommit = false;
            bool didContinueAfterTentativeCommit = false;
            double? tentativeResumePauseMs = null;
            double? preservedLatencyMs = null;
            double? discardedSpeechMs = null;
            int? minSpeechThresholdMs = null;
            SpeechUtteranceMetrics? utteranceMetrics = null;
            var chunksToSend = new List<byte[]>();
            SmartTurnProbeResult? smartTurnProbe = null;
            SmartTurnShadowProbe? smartTurnShadowProbe = null;
            SmartTurnShadowTelemetry? smartTurnShadowTelemetry = null;
            bool isSpeechFrame;

            if (!_isSpeaking)
            {
                bool passesCrest = Configuration.MaxOnsetCrestFactor <= 0.0 || crestFactor <= Configuration.MaxOnsetCrestFactor;
                bool isQualifiedOnset;
                if (bypassedByPreGate)
                {
                    isQualifiedOnset = false;
                }
                else if (neuralEval is { } eval)
                {
                    isQualifiedOnset = eval.IsSpeech && (neuralOnsetFloor <= 0.0 || rms >= neuralOnsetFloor);
                }
                else
                {
                    double onsetThreshold = EffectiveOnsetThresholdLocked();
                    isQualifiedOnset = rms >= onsetThreshold && rms > 0.0 && passesCrest;
                }

                isSpeechFrame = isQualifiedOnset;
                if (isQualifiedOnset)
                {
                    _pendingOnsetChunks.Add(pcmData);
                    _pendingOnsetFrameRms.Add(rms);
                    _pendingOnsetDurationMs += chunkDurationMs;

                    if (_pendingOnsetChunks.Count < activeMinOnsetFrames)
                    {
                        return new HybridVadDecision(
                            rms, dbfs, crestFactor, true, false, false, false, false, false,
                            Array.Empty<byte[]>(), SpeechProbability: speechProb);
                    }

                    _isSpeaking = true;
                    _cutSpeechSilenceMs = null;
                    didStartSpeech = true;
                    _speechDurationMs = _pendingOnsetDurationMs;
                    _trailingSilenceMs = 0.0;
                    _turnDurationMs = _pendingOnsetDurationMs;
                    _utterancePeakRms = _pendingOnsetFrameRms.Count > 0 ? _pendingOnsetFrameRms.Max() : 0.0;
                    _utteranceRmsSum = _pendingOnsetFrameRms.Sum();
                    _utteranceSpeechFrameCount = _pendingOnsetFrameRms.Count;
                    _nextSmartTurnProbeSilenceMs = InitialSmartTurnProbeSilenceMsLocked();

                    chunksToSend.Capacity = _preRoll.Count + _pendingOnsetChunks.Count;
                    chunksToSend.AddRange(_preRoll);
                    chunksToSend.AddRange(_pendingOnsetChunks);
                    if (Predictor is not null)
                    {
                        _turnAudioBytes.Clear();
                        foreach (var c in _preRoll)
                            AppendTurnAudioLocked(c);
                        foreach (var c in _pendingOnsetChunks)
                            AppendTurnAudioLocked(c);
                    }
                    _preRoll.Clear();
                    _pendingOnsetChunks.Clear();
                    _pendingOnsetFrameRms.Clear();
                    _pendingOnsetDurationMs = 0.0;
                }
                else
                {
                    if (_pendingOnsetChunks.Count > 0)
                    {
                        foreach (var pending in _pendingOnsetChunks)
                            AppendPreRollLocked(pending);
                        _pendingOnsetChunks.Clear();
                        _pendingOnsetFrameRms.Clear();
                        _pendingOnsetDurationMs = 0.0;
                    }
                    AppendPreRollLocked(pcmData);
                    if (passesCrest)
                        UpdateNoiseFloorLocked(rms);
                    return new HybridVadDecision(
                        rms, dbfs, crestFactor, false, false, false, false, false, false,
                        Array.Empty<byte[]>(), SpeechProbability: speechProb);
                }
            }
            else
            {
                isSpeechFrame = continuesSpeech;

                _turnDurationMs += chunkDurationMs;
                if (isSpeechFrame)
                {
                    if (_trailingSilenceMs > 0.0)
                        smartTurnShadowTelemetry = TakeStreakShadowTelemetryLocked(didResume: true);
                    if (_tentativeCommitActive)
                    {
                        // PR #125: Voiced resumption inside [tentativeCommitMs, maxSilenceMs) guard window.
                        // Flush buffered guard silence + new frame as segment 2, resetting segment-level speech
                        // duration and RMS while preserving cumulative _turnDurationMs and _turnAudioBytes!
                        didContinueAfterTentativeCommit = true;
                        tentativeResumePauseMs = _trailingSilenceMs;
                        _tentativeCommitActive = false;
                        while (_tentativeGuardPreRoll.Count > 0)
                            chunksToSend.Add(_tentativeGuardPreRoll.Dequeue());
                        _speechDurationMs = chunkDurationMs;
                        _utterancePeakRms = rms;
                        _utteranceRmsSum = rms;
                        _utteranceSpeechFrameCount = 1;
                    }
                    else
                    {
                        _speechDurationMs += chunkDurationMs;
                        _utterancePeakRms = Math.Max(_utterancePeakRms, rms);
                        _utteranceRmsSum += rms;
                        _utteranceSpeechFrameCount++;
                    }
                    _trailingSilenceMs = 0.0;
                    _nextSmartTurnProbeSilenceMs = InitialSmartTurnProbeSilenceMsLocked();
                    chunksToSend.Add(pcmData);
                }
                else
                {
                    _trailingSilenceMs += chunkDurationMs;
                    if (_tentativeCommitActive)
                        AppendTentativeGuardPreRollLocked(pcmData);
                    else
                        chunksToSend.Add(pcmData);
                }

                if (Predictor is not null)
                    AppendTurnAudioLocked(pcmData);
            }

            const double epsilon = 1e-6;
            double maxTurnMs = Math.Max(0.1, Configuration.MaxTurnSeconds) * 1000.0;
            bool hitMaxTurnLimit = _turnDurationMs + epsilon >= maxTurnMs;
            double? measuredEndpointLatencyMs = null;
            double minPeakRms = Configuration.ClampedMinUtterancePeakRms;

            void FinalizeEndingUtterance(double endpointLatency)
            {
                smartTurnShadowTelemetry ??= TakeStreakShadowTelemetryLocked(didResume: false);
                var metrics = BuildUtteranceMetricsLocked();
                utteranceMetrics = metrics;
                didEndSpeech = true;
                measuredEndpointLatencyMs = endpointLatency;
                if (_tentativeCommitActive)
                {
                    didPromoteTentativeCommit = true;
                    shouldCommit = true;
                    chunksToSend.Clear();
                }
                else if (_speechDurationMs < activeMinSpeechMs)
                {
                    shouldClearBuffer = true;
                    discardedSpeechMs = _speechDurationMs;
                    minSpeechThresholdMs = activeMinSpeechMs;
                    chunksToSend.Clear();
                }
                else if (minPeakRms > 0.0 && metrics.PeakRms < minPeakRms)
                {
                    shouldCommit = false;
                    shouldClearBuffer = true;
                    rejectedAsFarField = true;
                    chunksToSend.Clear();
                }
                else
                {
                    shouldCommit = true;
                }
                if (shouldClearBuffer)
                    preservedLatencyMs = _turnDurationMs - _tentativeSpeechEndMs;
                // A duration cap ends an upload, not necessarily the spoken phrase. Keep the
                // acoustic boundary available if its last append or commit loses the connection.
                if (hitMaxTurnLimit && (isSpeechFrame || _trailingSilenceMs + epsilon < quietBoundaryMs))
                    _cutSpeechSilenceMs = _trailingSilenceMs;
                ResetActiveTurnStateLocked();
            }

            if (Predictor is not null)
            {
                int silenceMs = Math.Max(0, Configuration.SilenceDurationMs);
                int smartMaxSilenceMs = Math.Max(Math.Max(0, Configuration.SmartTurnProbeSilenceMs), Configuration.SmartTurnMaxSilenceMs);
                if (hitMaxTurnLimit)
                {
                    FinalizeEndingUtterance(_trailingSilenceMs);
                }
                else if (!isSpeechFrame)
                {
                    if (_speechDurationMs < activeMinSpeechMs)
                    {
                        if (_trailingSilenceMs + epsilon >= silenceMs)
                            FinalizeEndingUtterance(_trailingSilenceMs);
                    }
                    else if (_trailingSilenceMs + epsilon >= smartMaxSilenceMs)
                    {
                        double probeTrailingSilenceMs = _trailingSilenceMs;
                        FinalizeEndingUtterance(probeTrailingSilenceMs);
                        smartTurnProbe = new SmartTurnProbeResult(
                            null,
                            0.0,
                            probeTrailingSilenceMs,
                            shouldCommit ? "max_silence_commit" : "far_field_rejected",
                            EarlySteppedCommit: false);
                    }
                    else
                    {
                        double probeTargetMs = _nextSmartTurnProbeSilenceMs ?? InitialSmartTurnProbeSilenceMsLocked();
                        bool passesNearFieldFloor = minPeakRms <= 0.0 || _utterancePeakRms >= minPeakRms;
                        if (_trailingSilenceMs + epsilon >= probeTargetMs)
                        {
                            double probeTrailingSilenceMs = _trailingSilenceMs;
                            int standardProbeMs = Configuration.ClampedSmartTurnProbeSilenceMs;
                            bool isEarlySteppedZone = Configuration.HasEarlySteppedProbe &&
                                                      (probeTrailingSilenceMs + epsilon < standardProbeMs);
                            if (isEarlySteppedZone && !passesNearFieldFloor)
                            {
                                // PR #48 P1 fix: Never early-commit or early-clear weak audio in the early..<standard window;
                                // defer to the standard Smart-Turn probe so a quiet start can continue louder.
                                _nextSmartTurnProbeSilenceMs = standardProbeMs;
                            }
                            else
                            {
                                double effectiveThreshold = isEarlySteppedZone
                                    ? Configuration.EffectiveEarlySmartTurnThreshold
                                    : Configuration.ClampedSmartTurnThreshold;
                                double nextHoldTarget = isEarlySteppedZone
                                    ? standardProbeMs
                                    : probeTrailingSilenceMs + Configuration.ClampedSmartTurnRecheckIntervalMs;
                                byte[] audio = _turnAudioBytes.ToArray();
                                var pred = Predictor.PredictEndOfTurn(audio);
                                if (pred is { } p)
                                {
                                    if (p.Probability >= effectiveThreshold)
                                    {
                                        FinalizeEndingUtterance(probeTrailingSilenceMs + p.InferenceMs);
                                        smartTurnProbe = new SmartTurnProbeResult(
                                            p.Probability,
                                            p.InferenceMs,
                                            probeTrailingSilenceMs,
                                            shouldCommit ? "commit" : "far_field_rejected",
                                            EarlySteppedCommit: isEarlySteppedZone && shouldCommit);
                                    }
                                    else
                                    {
                                        smartTurnProbe = new SmartTurnProbeResult(
                                            p.Probability,
                                            p.InferenceMs,
                                            probeTrailingSilenceMs,
                                            "hold",
                                            EarlySteppedCommit: false);
                                        _nextSmartTurnProbeSilenceMs = nextHoldTarget;
                                    }
                                }
                                else
                                {
                                    bool hitFallback = !isEarlySteppedZone && (probeTrailingSilenceMs + epsilon >= silenceMs);
                                    if (hitFallback)
                                    {
                                        FinalizeEndingUtterance(probeTrailingSilenceMs);
                                        smartTurnProbe = new SmartTurnProbeResult(
                                            null,
                                            0.0,
                                            probeTrailingSilenceMs,
                                            shouldCommit ? "fallback_commit" : "far_field_rejected",
                                            EarlySteppedCommit: false);
                                    }
                                    else
                                    {
                                        smartTurnProbe = new SmartTurnProbeResult(
                                            null,
                                            0.0,
                                            probeTrailingSilenceMs,
                                            "fallback_hold",
                                            EarlySteppedCommit: false);
                                        _nextSmartTurnProbeSilenceMs = nextHoldTarget;
                                    }
                                }
                            }
                        }
                        else if (Configuration.SmartTurnShadowProbesEnabled && passesNearFieldFloor)
                        {
                            // PR #113: Opt-in observation-only passive shadow probes at 240 ms and 320 ms
                            // (strictly below the first commit probe target). Never triggers commit or alters VAD state.
                            double initialCommitTargetMs = InitialSmartTurnProbeSilenceMsLocked();
                            if (_trailingSilenceMs + epsilon < initialCommitTargetMs)
                            {
                                int firstMilestone = HybridVadConfiguration.ShadowProbeMilestonesMs.First;
                                int secondMilestone = HybridVadConfiguration.ShadowProbeMilestonesMs.Second;
                                int? milestoneToProbe = null;
                                if (_streakShadow320Probe is null &&
                                    secondMilestone + epsilon < initialCommitTargetMs &&
                                    _trailingSilenceMs + epsilon >= secondMilestone)
                                {
                                    milestoneToProbe = secondMilestone;
                                }
                                else if (_streakShadow240Probe is null &&
                                         _streakShadow320Probe is null &&
                                         firstMilestone + epsilon < initialCommitTargetMs &&
                                         _trailingSilenceMs + epsilon >= firstMilestone)
                                {
                                    milestoneToProbe = firstMilestone;
                                }

                                if (milestoneToProbe is { } milestone)
                                {
                                    byte[] audio = _turnAudioBytes.ToArray();
                                    long startTicks = Stopwatch.GetTimestamp();
                                    var pred = Predictor.PredictEndOfTurn(audio);
                                    double elapsedMs = Math.Max(0.0, (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency);
                                    double? validProb = pred is { } p && double.IsFinite(p.Probability) ? p.Probability : null;
                                    double inferMs = pred is { } p2 && double.IsFinite(p2.InferenceMs) && p2.InferenceMs >= 0.0
                                        ? p2.InferenceMs
                                        : elapsedMs;
                                    var shadowProbe = new SmartTurnShadowProbe(
                                        milestone,
                                        validProb,
                                        inferMs,
                                        _trailingSilenceMs);
                                    if (milestone == firstMilestone)
                                        _streakShadow240Probe = shadowProbe;
                                    else
                                        _streakShadow320Probe = shadowProbe;
                                    smartTurnShadowProbe = shadowProbe;
                                }
                            }
                        }

                        // PR #125: Independent of recheck cadence, start a tentative cloud ASR commit once trailing
                        // silence reaches SmartTurnTentativeCommitMs (default 800ms) while keeping the parallel
                        // continuation guard active up to SmartTurnMaxSilenceMs (1200ms). Same-frame didEndSpeech wins.
                        if (!didEndSpeech &&
                            !_tentativeCommitActive &&
                            Configuration.HasTentativeCommit &&
                            passesNearFieldFloor &&
                            _trailingSilenceMs + epsilon >= Configuration.ClampedSmartTurnTentativeCommitMs)
                        {
                            _tentativeCommitActive = true;
                            _tentativeSpeechEndMs = _turnDurationMs - _trailingSilenceMs;
                            shouldTentativeCommit = true;
                            utteranceMetrics = BuildUtteranceMetricsLocked();
                            measuredEndpointLatencyMs = _trailingSilenceMs + (smartTurnProbe?.InferenceMs ?? 0.0);
                        }
                    }
                }
            }
            else
            {
                bool hitSilenceLimit = !isSpeechFrame && _trailingSilenceMs + epsilon >= Math.Max(0, Configuration.SilenceDurationMs);
                if (hitSilenceLimit || hitMaxTurnLimit)
                    FinalizeEndingUtterance(_trailingSilenceMs);
            }

            return new HybridVadDecision(
                rms,
                dbfs,
                crestFactor,
                isSpeechFrame,
                _isSpeaking,
                didStartSpeech,
                didEndSpeech,
                shouldCommit,
                shouldClearBuffer,
                chunksToSend,
                smartTurnProbe,
                measuredEndpointLatencyMs,
                speechProb,
                discardedSpeechMs,
                minSpeechThresholdMs,
                utteranceMetrics,
                rejectedAsFarField,
                smartTurnShadowProbe,
                smartTurnShadowTelemetry,
                shouldTentativeCommit,
                didPromoteTentativeCommit,
                didContinueAfterTentativeCommit,
                tentativeResumePauseMs,
                preservedLatencyMs);
        }
    }

    public HybridVadDecision ForceEndTurn()
    {
        lock (_gate)
        {
            if (!_isSpeaking)
            {
                _pendingOnsetChunks.Clear();
                _pendingOnsetFrameRms.Clear();
                _pendingOnsetDurationMs = 0.0;
                ResetNeuralDetectorIfDirtyLocked();
                return new HybridVadDecision(0.0, -120.0, 0.0, false, false, false, false, false, false, Array.Empty<byte[]>());
            }

            int minThresholdMs = EffectiveMinSpeechMs;
            double accumulatedSpeechMs = _speechDurationMs;
            bool wasTentativeActive = _tentativeCommitActive;
            var metrics = BuildUtteranceMetricsLocked();
            double measuredMs = _trailingSilenceMs;
            double? preservedLatencyMs = _turnDurationMs - _tentativeSpeechEndMs;
            var shadowTelemetry = TakeStreakShadowTelemetryLocked(didResume: false);
            ResetActiveTurnStateLocked();
            ResetNeuralDetectorIfDirtyLocked();

            if (wasTentativeActive)
            {
                return new HybridVadDecision(
                    0.0, -120.0, 0.0, false, false, false, true, true, false, Array.Empty<byte[]>(),
                    EndpointLatencyMs: measuredMs,
                    UtteranceMetrics: metrics,
                    RejectedAsFarField: false,
                    SmartTurnShadowTelemetry: shadowTelemetry,
                    DidPromoteTentativeCommit: true);
            }

            if (accumulatedSpeechMs < minThresholdMs)
            {
                return new HybridVadDecision(
                    0.0, -120.0, 0.0, false, false, false, true, false, true, Array.Empty<byte[]>(),
                    EndpointLatencyMs: measuredMs,
                    DiscardedSpeechMs: accumulatedSpeechMs,
                    MinSpeechThresholdMs: minThresholdMs,
                    UtteranceMetrics: metrics,
                    RejectedAsFarField: false,
                    SmartTurnShadowTelemetry: shadowTelemetry,
                    PreservedTentativeEndpointLatencyMs: preservedLatencyMs);
            }

            double minPeakRms = Configuration.ClampedMinUtterancePeakRms;
            if (minPeakRms > 0.0 && metrics.PeakRms < minPeakRms)
            {
                return new HybridVadDecision(
                    0.0, -120.0, 0.0, false, false, false, true, false, true, Array.Empty<byte[]>(),
                    EndpointLatencyMs: measuredMs,
                    UtteranceMetrics: metrics,
                    RejectedAsFarField: true,
                    SmartTurnShadowTelemetry: shadowTelemetry,
                    PreservedTentativeEndpointLatencyMs: preservedLatencyMs);
            }

            return new HybridVadDecision(
                0.0, -120.0, 0.0, false, false, false, true, true, false, Array.Empty<byte[]>(),
                EndpointLatencyMs: measuredMs,
                UtteranceMetrics: metrics,
                RejectedAsFarField: false,
                SmartTurnShadowTelemetry: shadowTelemetry);
        }
    }

    public bool ObserveStandbyFrame(byte[] pcmData)
    {
        ArgumentNullException.ThrowIfNull(pcmData);
        lock (_gate)
        {
            if (pcmData.Length < 2)
                return false;

            AppendPreRollLocked(pcmData);
            var (rms, _, crestFactor, _) = ComputeEnergyMetrics(pcmData);
            bool passesCrest = Configuration.MaxOnsetCrestFactor <= 0.0 || crestFactor <= Configuration.MaxOnsetCrestFactor;
            double neuralOnsetFloor = EffectiveNeuralOnsetRmsFloorLocked();
            double effectivePreGate = Math.Max(Configuration.ClampedSileroRmsPreGateThreshold, neuralOnsetFloor);

            if (SpeechDetector is not null)
            {
                if (!ShouldRunNeuralSpeechDetector(rms, false, false, effectivePreGate))
                {
                    ResetNeuralDetectorIfDirtyLocked();
                    _neuralPreGateBypassCount++;
                    if (passesCrest)
                        UpdateNoiseFloorLocked(rms);
                    return false;
                }
                _neuralDetectorDirty = true;
                var eval = SpeechDetector.Evaluate(pcmData, Configuration.SileroStartThreshold, Configuration.SileroStopThreshold, false);
                if (eval is { } neural)
                {
                    bool isSpeech = neural.IsSpeech && (neuralOnsetFloor <= 0.0 || rms >= neuralOnsetFloor);
                    if (!isSpeech && passesCrest)
                        UpdateNoiseFloorLocked(rms);
                    return isSpeech;
                }
            }

            bool energySpeech = rms >= EffectiveOnsetThresholdLocked() && rms > 0.0 && passesCrest;
            if (!energySpeech && passesCrest)
                UpdateNoiseFloorLocked(rms);
            return energySpeech;
        }
    }

    public IReadOnlyList<byte[]>? EvaluateDormantWakeFrame(byte[] pcmData)
    {
        ArgumentNullException.ThrowIfNull(pcmData);
        lock (_gate)
        {
            if (pcmData.Length < 2)
                return null;

            var (rms, _, crestFactor, _) = ComputeEnergyMetrics(pcmData);
            bool passesCrest = Configuration.MaxOnsetCrestFactor <= 0.0 || crestFactor <= Configuration.MaxOnsetCrestFactor;
            double neuralOnsetFloor = EffectiveNeuralOnsetRmsFloorLocked();
            double effectivePreGate = Math.Max(Configuration.ClampedSileroRmsPreGateThreshold, neuralOnsetFloor);

            bool isSpeech;
            if (SpeechDetector is not null)
            {
                if (!ShouldRunNeuralSpeechDetector(rms, false, false, effectivePreGate))
                {
                    ResetNeuralDetectorIfDirtyLocked();
                    _neuralPreGateBypassCount++;
                    if (passesCrest)
                        UpdateNoiseFloorLocked(rms);
                    AppendPreRollLocked(pcmData);
                    return null;
                }
                _neuralDetectorDirty = true;
                var eval = SpeechDetector.Evaluate(pcmData, Configuration.SileroStartThreshold, Configuration.SileroStopThreshold, false);
                if (eval is { } neural)
                {
                    isSpeech = neural.IsSpeech && (neuralOnsetFloor <= 0.0 || rms >= neuralOnsetFloor);
                    if (!isSpeech && passesCrest)
                        UpdateNoiseFloorLocked(rms);
                }
                else
                {
                    isSpeech = rms >= EffectiveOnsetThresholdLocked() && rms > 0.0 && passesCrest;
                    if (!isSpeech && passesCrest)
                        UpdateNoiseFloorLocked(rms);
                }
            }
            else
            {
                isSpeech = rms >= EffectiveOnsetThresholdLocked() && rms > 0.0 && passesCrest;
                if (!isSpeech && passesCrest)
                    UpdateNoiseFloorLocked(rms);
            }

            if (!isSpeech)
            {
                AppendPreRollLocked(pcmData);
                return null;
            }

            var wakeChunks = new List<byte[]>(_preRoll.Count + 1);
            wakeChunks.AddRange(_preRoll);
            wakeChunks.Add(pcmData);
            _preRoll.Clear();
            return wakeChunks;
        }
    }

    /// <summary>
    /// Extracts and clears any accumulated passive shadow streak telemetry for the active utterance
    /// (used by explicit <c>CommitAudioBufferAsync</c> before <see cref="Reset"/>, PR #113).
    /// </summary>
    public SmartTurnShadowTelemetry? TakeShadowTelemetry(bool didResume = false)
    {
        lock (_gate)
            return TakeStreakShadowTelemetryLocked(didResume);
    }

    internal void ResetAfterTransportLoss()
    {
        lock (_gate)
        {
            if (_discardInterruptedSpeech)
                return;
            if (_isSpeaking)
                _cutSpeechSilenceMs = _trailingSilenceMs;
            if (!_cutSpeechSilenceMs.HasValue)
            {
                Reset();
                return;
            }
            _discardInterruptedSpeech = true;
            ResetActiveTurnStateLocked();
            _preRoll.Clear();
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            ResetActiveTurnStateLocked();
            _cutSpeechSilenceMs = null;
            _discardInterruptedSpeech = false;
            _noiseFloorRms = 0.0;
            _neuralPreGateBypassCount = 0;
            _neuralDetectorDirty = false;
            _preRoll.Clear();
            SpeechDetector?.Reset();
        }
    }

    private double InitialSmartTurnProbeSilenceMsLocked() =>
        Configuration.HasEarlySteppedProbe
            ? Configuration.ClampedEarlySmartTurnMinSilenceMs
            : Configuration.ClampedSmartTurnProbeSilenceMs;

    private double EffectiveOnsetThresholdLocked()
    {
        double staticThreshold = Configuration.EffectiveStartRms;
        if (Configuration.NoiseFloorMultiplier <= 0.0)
            return staticThreshold;
        return Math.Max(staticThreshold, _noiseFloorRms * Configuration.NoiseFloorMultiplier);
    }

    private double EffectiveNeuralOnsetRmsFloorLocked()
    {
        double minPeak = Configuration.ClampedMinUtterancePeakRms;
        if (minPeak <= 0.0)
            return 0.0;
        double staticFloor = Math.Min(minPeak * 0.65, 0.010);
        return Math.Max(_noiseFloorRms * 1.6, staticFloor);
    }

    private SpeechUtteranceMetrics BuildUtteranceMetricsLocked()
    {
        double mean = _utteranceSpeechFrameCount > 0
            ? _utteranceRmsSum / _utteranceSpeechFrameCount
            : 0.0;
        return new SpeechUtteranceMetrics(_utterancePeakRms, mean, _speechDurationMs, _utteranceSpeechFrameCount);
    }

    private void ResetNeuralDetectorIfDirtyLocked()
    {
        if (!_neuralDetectorDirty)
            return;
        SpeechDetector?.Reset();
        _neuralDetectorDirty = false;
    }

    private SmartTurnShadowTelemetry? TakeStreakShadowTelemetryLocked(bool didResume)
    {
        var p240 = _streakShadow240Probe;
        var p320 = _streakShadow320Probe;
        ResetStreakShadowStateLocked();
        if (p240 is null && p320 is null)
            return null;
        return new SmartTurnShadowTelemetry(
            Shadow240msProb: p240?.Probability,
            Shadow240ActualMs: p240?.TrailingSilenceMs,
            Shadow240InferMs: p240?.InferenceMs,
            Shadow320msProb: p320?.Probability,
            Shadow320ActualMs: p320?.TrailingSilenceMs,
            Shadow320InferMs: p320?.InferenceMs,
            DidResumeAfterShadow: didResume);
    }

    private void ResetStreakShadowStateLocked()
    {
        _streakShadow240Probe = null;
        _streakShadow320Probe = null;
    }

    private void ResetActiveTurnStateLocked()
    {
        _isSpeaking = false;
        _speechDurationMs = 0.0;
        _trailingSilenceMs = 0.0;
        _turnDurationMs = 0.0;
        _tentativeSpeechEndMs = null;
        _utterancePeakRms = 0.0;
        _utteranceRmsSum = 0.0;
        _utteranceSpeechFrameCount = 0;
        _pendingOnsetChunks.Clear();
        _pendingOnsetFrameRms.Clear();
        _pendingOnsetDurationMs = 0.0;
        _nextSmartTurnProbeSilenceMs = null;
        _tentativeCommitActive = false;
        _tentativeGuardPreRoll.Clear();
        ResetStreakShadowStateLocked();
        _turnAudioBytes.Clear();
    }

    private void UpdateNoiseFloorLocked(double rms)
    {
        double cap = Math.Max(Configuration.EffectiveStartRms * 1.5, 0.04);
        double sample = Math.Clamp(rms, 0.0, cap);
        double alpha = sample < _noiseFloorRms ? 0.25 : 0.06;
        _noiseFloorRms += (sample - _noiseFloorRms) * alpha;
    }

    private void AppendPreRollLocked(byte[] chunk)
    {
        int maxPreRoll = Math.Max(0, Configuration.PreRollChunks);
        if (maxPreRoll == 0)
            return;
        _preRoll.Enqueue(chunk);
        while (_preRoll.Count > maxPreRoll)
            _preRoll.Dequeue();
    }

    private void AppendTentativeGuardPreRollLocked(byte[] chunk)
    {
        int maxPreRoll = Math.Max(0, Configuration.PreRollChunks);
        if (maxPreRoll == 0)
            return;
        _tentativeGuardPreRoll.Enqueue(chunk);
        while (_tentativeGuardPreRoll.Count > maxPreRoll)
            _tentativeGuardPreRoll.Dequeue();
    }

    private void AppendTurnAudioLocked(byte[] chunk)
    {
        _turnAudioBytes.AddRange(chunk);
        if (_turnAudioBytes.Count > MaxTurnAudioBytes)
            _turnAudioBytes.RemoveRange(0, _turnAudioBytes.Count - MaxTurnAudioBytes);
    }
}
