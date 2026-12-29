using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Skydive.Core;

namespace Skydive.Core.Tests;

internal static class V161SpeakerEmbeddingAndProfileTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestEnvConfigParsingAndHardFloors(check);
        TestMathResamplingAndKaldiScale(check);
        TestProximityEstimatorDynamicScaling(check);
        await TestEngineSlidingWindowAndAvailabilityAsync(check);
        TestWindowsEndpointBucketClassification(check);
        await TestProfileStoreIsolationSafetyAndConcurrencyAsync(check);
    }

    private static float[] MakeUnitEmbedding(int primaryIndex, int secondaryIndex = -1, float secondaryWeight = 0.0f)
    {
        var vec = new float[SpeakerEmbeddingMath.EmbeddingDimension];
        vec[primaryIndex % vec.Length] = 1.0f;
        if (secondaryIndex >= 0)
            vec[secondaryIndex % vec.Length] += secondaryWeight;
        return SpeakerEmbeddingMath.L2Normalize(vec)!;
    }

    private static float[] MakeSine16k(int sampleCount, float amplitude, double freqHz = 440.0, double phaseOffset = 0.0)
    {
        var buf = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++)
            buf[i] = amplitude * MathF.Sin((float)(2.0 * Math.PI * freqHz * i / SpeakerEmbeddingMath.SampleRate16k + phaseOffset));
        return buf;
    }

    private static float[] MakeSyllabicSpeech16k(int sampleCount, float peakAmp, float valleyAmp)
    {
        var buf = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            // 4 Hz syllable modulation: crisp peaks alternating with quiet valleys (dry near-field speech).
            double env = 0.5 * (1.0 + Math.Sin(2.0 * Math.PI * 4.0 * i / SpeakerEmbeddingMath.SampleRate16k));
            float amp = valleyAmp + (peakAmp - valleyAmp) * (float)(env * env);
            float carrier =
                0.6f * MathF.Sin((float)(2.0 * Math.PI * 300.0 * i / SpeakerEmbeddingMath.SampleRate16k)) +
                0.4f * MathF.Sin((float)(2.0 * Math.PI * 1900.0 * i / SpeakerEmbeddingMath.SampleRate16k));
            buf[i] = amp * carrier;
        }
        return buf;
    }

    private static void TestEnvConfigParsingAndHardFloors(Action<bool, string> check)
    {
        string? Empty(string _) => null;
        check(
            SkydiveEnvConfig.ResolveSpeakerEmbeddingEnabled(Empty) &&
            SkydiveEnvConfig.ResolveSpeakerEmbeddingModelsDir(Empty) is null &&
            MathF.Abs(SkydiveEnvConfig.ResolveSpeakerOwnerHighThreshold(Empty) - 0.62f) < 1e-6f &&
            MathF.Abs(SkydiveEnvConfig.ResolveSpeakerOwnerMediumThreshold(Empty) - 0.48f) < 1e-6f &&
            MathF.Abs(SkydiveEnvConfig.ResolveSpeakerOverlapCosineThreshold(Empty) - 0.35f) < 1e-6f &&
            Math.Abs(SkydiveEnvConfig.ResolveSpeakerAutoEnrollMinSnrDb(Empty) - 15.0) < 1e-9,
            "v1.61 #136: EnvConfig speaker defaults match macOS PR #136");

        var overrides = new Dictionary<string, string?>
        {
            [SkydiveEnvConfig.SpeakerEmbeddingEnvVar] = "false",
            [SkydiveEnvConfig.SpeakerEmbeddingModelsDirEnvVar] = @"  C:\models\campp  ",
            [SkydiveEnvConfig.SpeakerOwnerHighThresholdEnvVar] = "0.99",
            [SkydiveEnvConfig.SpeakerOwnerMediumThresholdEnvVar] = "0.98",
            [SkydiveEnvConfig.SpeakerOverlapCosineThresholdEnvVar] = "-2.5",
            [SkydiveEnvConfig.SpeakerAutoEnrollMinSnrDbEnvVar] = "5.0"
        };
        string? Read(string k) => overrides.TryGetValue(k, out string? v) ? v : null;

        check(
            !SkydiveEnvConfig.ResolveSpeakerEmbeddingEnabled(Read) &&
            SkydiveEnvConfig.ResolveSpeakerEmbeddingModelsDir(Read) == @"C:\models\campp" &&
            MathF.Abs(SkydiveEnvConfig.ResolveSpeakerOwnerHighThreshold(Read) - 0.99f) < 1e-6f &&
            MathF.Abs(SkydiveEnvConfig.ResolveSpeakerOwnerMediumThreshold(Read) - 0.95f) < 1e-6f &&
            MathF.Abs(SkydiveEnvConfig.ResolveSpeakerOverlapCosineThreshold(Read) - (-1.0f)) < 1e-6f &&
            Math.Abs(SkydiveEnvConfig.ResolveSpeakerAutoEnrollMinSnrDb(Read) - 15.0) < 1e-9,
            "v1.61 #136: EnvConfig clamps medium <= min(high, 0.95) and never weakens 15.0 dB SNR hard floor");

        overrides[SkydiveEnvConfig.SpeakerAutoEnrollMinSnrDbEnvVar] = "22.5";
        overrides[SkydiveEnvConfig.SpeakerOwnerHighThresholdEnvVar] = "0.50";
        overrides[SkydiveEnvConfig.SpeakerOwnerMediumThresholdEnvVar] = "0.75";
        check(
            Math.Abs(SkydiveEnvConfig.ResolveSpeakerAutoEnrollMinSnrDb(Read) - 22.5) < 1e-9 &&
            MathF.Abs(SkydiveEnvConfig.ResolveSpeakerOwnerMediumThreshold(Read) - 0.50f) < 1e-6f,
            "v1.61 #136: EnvConfig permits tightening SNR floor and clamps medium <= high");

        IReadOnlyList<string> dirs = SpeakerModelPaths.ResolveCandidateModelDirectories(
            Read,
            localAppDataDir: @"C:\Users\Test\AppData\Local",
            userProfileDir: @"C:\Users\Test");
        check(
            dirs.Count == 3 &&
            dirs[0].EndsWith(@"models\campp", StringComparison.OrdinalIgnoreCase) &&
            dirs[1].EndsWith(@"CopilotSkydive\models", StringComparison.OrdinalIgnoreCase) &&
            dirs[2].EndsWith(@".copilot-skydive\models", StringComparison.OrdinalIgnoreCase),
            "v1.61 #136: SpeakerModelPaths preserves explicit -> LocalAppData -> UserProfile precedence");
    }

    private static void TestMathResamplingAndKaldiScale(Action<bool, string> check)
    {
        // 1. Non-zero offset ReadOnlySpan<byte> decode + odd trailing byte truncation + extremes
        byte[] rawPadded = new byte[12];
        rawPadded[0] = 0xAA; // odd 1-byte prefix to guarantee non-zero unaligned slice offset!
        BinaryPrimitives.WriteInt16LittleEndian(rawPadded.AsSpan(1, 2), short.MinValue);
        BinaryPrimitives.WriteInt16LittleEndian(rawPadded.AsSpan(3, 2), short.MaxValue);
        BinaryPrimitives.WriteInt16LittleEndian(rawPadded.AsSpan(5, 2), short.MaxValue);
        BinaryPrimitives.WriteInt16LittleEndian(rawPadded.AsSpan(7, 2), 16_384);
        rawPadded[9] = 0xFF; // trailing odd byte must be safely ignored
        ReadOnlySpan<byte> shiftedOddSlice = rawPadded.AsSpan(1, 9);

        short[] decoded = SpeakerEmbeddingMath.DecodeLittleEndianPcm16(shiftedOddSlice);
        float[] resampledFromBytes = SpeakerEmbeddingMath.Resample24kPcm16To16kFloat(shiftedOddSlice);
        float[] resampledFromShorts = SpeakerEmbeddingMath.Resample24kPcm16To16kFloat(decoded);
        // 4 samples @ 24k -> floor(2 * 4 / 3) = 2 samples @ 16k:
        // y[0] = -32768 / 32768 = -1.0
        // y[1] = (32767 + 32767) * (0.5 / 32768) = 32767 / 32768 (no Int16 overflow!)
        bool resampleExact =
            decoded.SequenceEqual(new short[] { short.MinValue, short.MaxValue, short.MaxValue, 16_384 }) &&
            resampledFromBytes.Length == 2 &&
            resampledFromShorts.Length == 2 &&
            MathF.Abs(resampledFromBytes[0] - (-1.0f)) < 1e-6f &&
            MathF.Abs(resampledFromBytes[1] - (32_767.0f / 32_768.0f)) < 1e-6f &&
            MathF.Abs(resampledFromBytes[0] - resampledFromShorts[0]) < 1e-7f &&
            MathF.Abs(resampledFromBytes[1] - resampledFromShorts[1]) < 1e-7f;

        // Odd output length check: 5 input samples -> floor(10/3) = 3 output samples
        float[] resampled5 = SpeakerEmbeddingMath.Resample24kPcm16To16kFloat(new short[] { 0, 16_384, 16_384, -16_384, 8_192 });
        bool oddOutExact =
            resampled5.Length == 3 &&
            MathF.Abs(resampled5[0] - 0.0f) < 1e-6f &&
            MathF.Abs(resampled5[1] - 0.5f) < 1e-6f &&
            MathF.Abs(resampled5[2] - (-0.5f)) < 1e-6f;
        check(resampleExact && oddOutExact,
            "v1.61 #136/#155: Non-zero offset odd-length PCM16 decode & exact 3:2 Int32-safe 24k->16k resampling");

        // 2. PR #143 Kaldi int16 (* 32768.0) scaling strictly isolated from caller waveform
        bool scaleEdges =
            SpeakerEmbeddingEngine.PreprocessorWaveformScale == 32_768.0f &&
            SpeakerEmbeddingMath.ScalePreprocessorSample(0.5f) == 16_384.0f &&
            SpeakerEmbeddingMath.ScalePreprocessorSample(-0.25f) == -8_192.0f &&
            SpeakerEmbeddingMath.ScalePreprocessorSample(2.5f) == 32_768.0f &&
            SpeakerEmbeddingMath.ScalePreprocessorSample(-3.0f) == -32_768.0f &&
            SpeakerEmbeddingMath.ScalePreprocessorSample(float.NaN) == 0.0f &&
            SpeakerEmbeddingMath.ScalePreprocessorSample(float.PositiveInfinity) == 0.0f &&
            SpeakerEmbeddingMath.ScalePreprocessorSample(float.NegativeInfinity) == 0.0f;

        float[] tooShort399 = new float[399];
        float[] exact400 = new float[400];
        exact400[0] = 0.5f;
        exact400[1] = float.NaN;
        exact400[399] = -1.5f;
        float[] snapshotBefore = (float[])exact400.Clone();
        float[]? scaled400 = SpeakerEmbeddingMath.BuildPreprocessorWaveform16k(exact400);
        // Over-60s waveform retains trailing 960_000 samples only
        float[] longWave = new float[SpeakerEmbeddingMath.MaxWaveformSamples + 5];
        longWave[0] = 0.9f;
        longWave[5] = 0.25f;
        longWave[^1] = -0.5f;
        float[]? scaledLong = SpeakerEmbeddingMath.BuildPreprocessorWaveform16k(longWave);

        check(
            scaleEdges &&
            SpeakerEmbeddingMath.BuildPreprocessorWaveform16k(tooShort399) is null &&
            scaled400 is { Length: 400 } &&
            scaled400[0] == 16_384.0f &&
            scaled400[1] == 0.0f &&
            scaled400[399] == -32_768.0f &&
            exact400[0] == snapshotBefore[0] &&
            float.IsNaN(exact400[1]) &&
            exact400[399] == snapshotBefore[399] &&
            scaledLong is { Length: SpeakerEmbeddingMath.MaxWaveformSamples } &&
            scaledLong[0] == 8_192.0f &&
            scaledLong[^1] == -16_384.0f,
            "v1.61 #143: Kaldi * 32768.0 scaling enforces [400, 960000] trailing clamp, NaN/Inf->0, and preserves source waveform");

        // 3. MeanNormalizeFbank bounds (31 rejected, 32 accepted, 5999 clamped to 5998, non-finite rejected)
        float[] fbank31 = new float[31 * 80];
        float[] fbank32 = new float[32 * 80];
        for (int t = 0; t < 32; t++)
            for (int b = 0; b < 80; b++)
                fbank32[t * 80 + b] = b + (t < 16 ? 1.0f : 3.0f); // mean = b + 2.0
        float[]? norm32 = SpeakerEmbeddingMath.MeanNormalizeFbank(fbank32, 32);
        bool norm32Ok = norm32 is { Length: 32 * 80 } &&
                        MathF.Abs(norm32[0] - (-1.0f)) < 1e-5f &&
                        MathF.Abs(norm32[16 * 80 + 79] - 1.0f) < 1e-5f;
        fbank32[5] = float.NaN;
        float[] fbank5999 = new float[5_999 * 80];
        float[]? norm5999 = SpeakerEmbeddingMath.MeanNormalizeFbank(fbank5999, 5_999);
        check(
            SpeakerEmbeddingMath.MeanNormalizeFbank(fbank31, 31) is null &&
            norm32Ok &&
            SpeakerEmbeddingMath.MeanNormalizeFbank(fbank32, 32) is null &&
            norm5999 is { Length: 5_998 * 80 },
            "v1.61 #136: MeanNormalizeFbank enforces [32, 5998] frame bounds and rejects non-finite inputs");

        // 4. L2Normalize, CosineSimilarity (individual tiny norms), and AverageEmbeddings
        float[] tiny = [1e-10f, 0f, 0f]; // norm 1e-10 > 1e-12 -> valid!
        float[] tooTiny = [1e-13f, 0f, 0f]; // norm 1e-13 <= 1e-12 -> rejected!
        float[] unitA = [1f, 0f, 0f];
        float[] unitB = [0f, 1f, 0f];
        float[]? avg = SpeakerEmbeddingMath.AverageEmbeddings([unitA, unitB, [float.NaN, 0f, 0f], [1f, 0f]]);
        check(
            SpeakerEmbeddingMath.L2Normalize(tiny) is { Length: 3 } &&
            SpeakerEmbeddingMath.L2Normalize(tooTiny) is null &&
            MathF.Abs(SpeakerEmbeddingMath.CosineSimilarity(tiny, unitA) - 1.0f) < 1e-5f &&
            SpeakerEmbeddingMath.CosineSimilarity(tooTiny, unitA) == 0.0f &&
            SpeakerEmbeddingMath.CosineSimilarity(unitA, [1f, 0f]) == 0.0f &&
            avg is { Length: 3 } &&
            MathF.Abs(avg[0] - MathF.Sqrt(0.5f)) < 1e-5f &&
            MathF.Abs(avg[1] - MathF.Sqrt(0.5f)) < 1e-5f,
            "v1.61 #136: L2Normalize, CosineSimilarity (per-vector norm), and AverageEmbeddings handle tiny/non-finite/mismatched vectors");
    }

    private static void TestProximityEstimatorDynamicScaling(Action<bool, string> check)
    {
        var est = new AcousticProximityEstimator();
        // Asymmetric EMA: downward adaptation (0.20) is faster than upward adaptation (0.04)
        est.ObserveAmbientFrame(0.010); // first observation sets floor directly
        double afterFirst = est.CurrentNoiseFloorRms;
        est.ObserveAmbientFrame(0.020); // upward: 0.010 * 0.96 + 0.020 * 0.04 = 0.0104
        double afterUp = est.CurrentNoiseFloorRms;
        est.ObserveAmbientFrame(0.002); // downward: 0.0104 * 0.80 + 0.002 * 0.20 = 0.00872
        double afterDown = est.CurrentNoiseFloorRms;

        // Quiet room (floor = 0.001) + moderate dry speech (peak 0.030 -> active RMS ~0.0085, SNR ~18.5 dB) -> Near!
        float[] quietDrySpeech = MakeSyllabicSpeech16k(16_000, peakAmp: 0.030f, valleyAmp: 0.001f);
        AcousticProximityMetrics quietMetrics = AcousticProximityEstimator.ComputeMetrics(quietDrySpeech, noiseFloorRms: 0.001);

        // Noisy office (floor = 0.025) + same 0.030 speech -> Far! (proves no flat RMS threshold)
        AcousticProximityMetrics noisyFarMetrics = AcousticProximityEstimator.ComputeMetrics(quietDrySpeech, noiseFloorRms: 0.025);

        // Mid-range speech (floor = 0.010, peak 0.11 -> active RMS ~0.033, SNR ~10.4 dB, DRR >= 2 dB) -> Mid!
        float[] midSpeech = MakeSyllabicSpeech16k(16_000, peakAmp: 0.11f, valleyAmp: 0.012f);
        AcousticProximityMetrics midMetrics = AcousticProximityEstimator.ComputeMetrics(midSpeech, noiseFloorRms: 0.010);

        // Short (< 320 samples) or silent returns Unknown; Reset restores initial floor
        AcousticProximityMetrics shortMetrics = est.Estimate(new float[100]);
        est.Reset();

        check(
            Math.Abs(afterFirst - 0.010) < 1e-9 &&
            Math.Abs(afterUp - 0.0104) < 1e-9 &&
            Math.Abs(afterDown - 0.00872) < 1e-9 &&
            quietMetrics.Proximity == AcousticProximityBand.Near && quietMetrics.SnrDb >= 15.0 &&
            noisyFarMetrics.Proximity == AcousticProximityBand.Far &&
            midMetrics.Proximity == AcousticProximityBand.Mid &&
            shortMetrics == AcousticProximityMetrics.Unknown &&
            Math.Abs(est.CurrentNoiseFloorRms - AcousticProximityEstimator.Configuration.Default.InitialNoiseFloorRms) < 1e-9,
            $"v1.61 #136: AcousticProximityEstimator tracks asymmetric EMA floor and classifies Near/Mid/Far dynamically (quiet={quietMetrics.Proximity}/{quietMetrics.SnrDb:F1}dB/drr={quietMetrics.DrrProxyDb:F1}, noisy={noisyFarMetrics.Proximity}/{noisyFarMetrics.SnrDb:F1}dB, mid={midMetrics.Proximity}/{midMetrics.SnrDb:F1}dB/drr={midMetrics.DrrProxyDb:F1})");
    }

    private static async Task TestEngineSlidingWindowAndAvailabilityAsync(Action<bool, string> check)
    {
        // 1. Default unavailable degradation
        var unavail = SpeakerEmbeddingEngine.FromEnv(_ => null);
        check(
            !unavail.IsAvailable &&
            unavail.ExtractEmbedding(new float[16_000]) is null &&
            unavail.AnalyzeUtterance(new float[32_000], voicedDurationMs: 2_000) is null,
            "v1.61 #136: Default SpeakerEmbeddingEngine degrades cleanly with IsAvailable == false");

        // 2. IsAvailable never blocks while inferenceLock is held (strictly verified BEFORE releasing gate!)
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        float[] embOwner = MakeUnitEmbedding(0);
        var blockingBackend = new ClosureSpeakerEmbeddingBackend(_ =>
        {
            entered.Set();
            release.Wait();
            return embOwner;
        });
        var blockingEngine = new SpeakerEmbeddingEngine(blockingBackend);
        Task<SpeakerWindowAnalysis?> bg = blockingEngine.AnalyzeUtteranceAsync(new float[16_000], voicedDurationMs: 1_000);
        bool enteredOk = entered.Wait(TimeSpan.FromSeconds(3));
        bool availableWhileBusy = false;
        bool probeCompletedWhileHeld = false;
        bool workerStillBlockedBeforeRelease = false;
        bool queuedCancelPrompt = false;
        try
        {
            Task<bool> probeTask = Task.Run(() => blockingEngine.IsAvailable);
            probeCompletedWhileHeld = probeTask.Wait(TimeSpan.FromMilliseconds(500));
            if (probeCompletedWhileHeld)
                availableWhileBusy = probeTask.Result;

            // Queued task B canceled while task A holds the serial worker MUST cancel immediately (never wait for A)!
            using var cancelQueuedCts = new CancellationTokenSource();
            Task<SpeakerWindowAnalysis?> queuedB = blockingEngine.AnalyzeUtteranceAsync(new float[16_000], voicedDurationMs: 1_000, ct: cancelQueuedCts.Token);
            cancelQueuedCts.Cancel();
            bool canceledFast = false;
            try
            {
                await queuedB.WaitAsync(TimeSpan.FromMilliseconds(500));
            }
            catch (OperationCanceledException)
            {
                canceledFast = true;
            }
            queuedCancelPrompt = canceledFast && queuedB.IsCanceled;
            workerStillBlockedBeforeRelease = !bg.IsCompleted;
        }
        finally
        {
            release.Set();
        }
        SpeakerWindowAnalysis? bgResult = await bg;
        check(
            enteredOk && probeCompletedWhileHeld && availableWhileBusy && workerStillBlockedBeforeRelease && queuedCancelPrompt &&
            bgResult is { WindowCount: 1, HasCompleteWindowCoverage: true },
            "v1.61 #136: IsAvailable is truly non-blocking during inference and queued canceled async requests cancel immediately");

        // 2b. Mid-window cancellation cancels cleanly (never returns a valid result or faults) and failed task never stalls next task!
        using var midWindowCts = new CancellationTokenSource();
        int midWindowCalls = 0;
        var midCancelEngine = new SpeakerEmbeddingEngine(new ClosureSpeakerEmbeddingBackend(_ =>
        {
            midWindowCalls++;
            if (midWindowCalls == 1)
                midWindowCts.Cancel();
            return embOwner;
        }));
        bool midWindowCanceled = false;
        try
        {
            _ = await midCancelEngine.AnalyzeUtteranceAsync(new float[48_000], voicedDurationMs: 3_000, ct: midWindowCts.Token);
        }
        catch (OperationCanceledException)
        {
            midWindowCanceled = true;
        }

        int faultCalls = 0;
        var faultRecoveryEngine = new SpeakerEmbeddingEngine(new ClosureSpeakerEmbeddingBackend(_ =>
        {
            if (++faultCalls == 1)
                throw new InvalidOperationException("Simulated backend fault");
            return embOwner;
        }));
        bool firstFaulted = false;
        try
        {
            _ = await faultRecoveryEngine.AnalyzeUtteranceAsync(new float[16_000], voicedDurationMs: 1_000);
        }
        catch (InvalidOperationException)
        {
            firstFaulted = true;
        }
        SpeakerWindowAnalysis? secondAfterFault = await faultRecoveryEngine.AnalyzeUtteranceAsync(new float[16_000], voicedDurationMs: 1_000);
        check(
            midWindowCanceled && midWindowCalls == 1 && firstFaulted && secondAfterFault is { WindowCount: 1 },
            "v1.61 #136: Mid-window cancellation halts remaining windows cleanly and backend faults never stall subsequent queued work");

        // 2c. Codex R2 P2: Single-window async request canceled while waiting for _inferenceLock MUST NOT invoke backend!
        using var syncEntered = new ManualResetEventSlim(false);
        using var syncRelease = new ManualResetEventSlim(false);
        int lockWaitCalls = 0;
        var lockWaitEngine = new SpeakerEmbeddingEngine(new ClosureSpeakerEmbeddingBackend(_ =>
        {
            int c = Interlocked.Increment(ref lockWaitCalls);
            if (c == 1)
            {
                syncEntered.Set();
                syncRelease.Wait();
            }
            return embOwner;
        }));
        Task<float[]?> syncHolder = Task.Run(() => lockWaitEngine.ExtractEmbedding(new float[16_000]));
        bool syncHeld = syncEntered.Wait(TimeSpan.FromSeconds(3));
        bool asyncSingleCanceledBeforeBackend = false;
        try
        {
            using var singleWaitCts = new CancellationTokenSource();
            Task<SpeakerWindowAnalysis?> blockedSingle = lockWaitEngine.AnalyzeUtteranceAsync(new float[16_000], voicedDurationMs: 1_000, ct: singleWaitCts.Token);
            // Give the async worker a moment to dequeue and block on _inferenceLock, then cancel before releasing syncHolder
            await Task.Delay(60);
            singleWaitCts.Cancel();
            syncRelease.Set();
            try
            {
                _ = await blockedSingle;
            }
            catch (OperationCanceledException)
            {
                asyncSingleCanceledBeforeBackend = true;
            }
        }
        finally
        {
            syncRelease.Set();
        }
        _ = await syncHolder;
        check(syncHeld && asyncSingleCanceledBeforeBackend && lockWaitCalls == 1,
            "v1.61 #136: Single-window async request canceled while awaiting _inferenceLock never invokes backend");

        // 3. Sliding-window boundaries: 1999ms = single pass; 2000ms (2.0s) = 2 windows with tail alignment detecting late speaker switch;
        //    inflated VAD > audioDurationMs is rejected as unverified & clamped; custom stride > windowDuration is clamped <= windowDuration!
        float[] embOther = MakeUnitEmbedding(1);
        var switchBackend = new ClosureSpeakerEmbeddingBackend(wave =>
        {
            double sum = 0;
            for (int i = 0; i < wave.Length; i++) sum += wave[i];
            return (sum / wave.Length) >= 0 ? embOwner : embOther;
        });
        var engine = new SpeakerEmbeddingEngine(switchBackend);

        float[] wave2s = new float[32_000]; // 2.0 s @ 16 kHz
        Array.Fill(wave2s, 0.5f, 0, 14_000);
        Array.Fill(wave2s, -0.5f, 14_000, 18_000);

        SpeakerWindowAnalysis? under2s = engine.AnalyzeUtterance(wave2s, voicedDurationMs: 1_999);
        SpeakerWindowAnalysis? exact2s = engine.AnalyzeUtterance(wave2s, voicedDurationMs: 2_000);
        SpeakerWindowAnalysis? omittedVad = engine.AnalyzeUtterance(wave2s, voicedDurationMs: null);
        // 1.0s waveform claiming 2000ms VAD MUST NOT report verified 2000ms!
        SpeakerWindowAnalysis? inflatedVad = engine.AnalyzeUtterance(new float[16_000], voicedDurationMs: 2_000);
        // Contradictory manual SpeakerWindowAnalysis (both 1/3 AND reversed 3/1) MUST auto-force HasCompleteWindowCoverage = false!
        var contradictory = new SpeakerWindowAnalysis(embOwner, windowCount: 1, expectedWindowCount: 3, voicedDurationMs: 2_000, audioDurationMs: 2_000);
        var reversedCounts = new SpeakerWindowAnalysis(embOwner, windowCount: 3, expectedWindowCount: 1, voicedDurationMs: 2_000, audioDurationMs: 2_000);
        var wideStrideCfg = new SpeakerEmbeddingEngine.Configuration(windowDurationSeconds: 1.5, windowStrideSeconds: 3.0);

        check(
            under2s is { WindowCount: 1, ExpectedWindowCount: 1, IsMixedSpeaker: false, HasVerifiedVoicedDuration: true, VoicedDurationMs: 1_999 } &&
            exact2s is { WindowCount: 2, ExpectedWindowCount: 2, HasCompleteWindowCoverage: true, IsMixedSpeaker: true, OverlapDetected: true } &&
            exact2s.MinAdjacentCosine < 0.35f &&
            omittedVad is { VoicedDurationMs: 0, HasVerifiedVoicedDuration: false, IsMixedSpeaker: true, AudioDurationMs: 2_000 } &&
            inflatedVad is { HasVerifiedVoicedDuration: false, VoicedDurationMs: 1_000, AudioDurationMs: 1_000 } &&
            !contradictory.HasCompleteWindowCoverage &&
            reversedCounts is { WindowCount: 3, ExpectedWindowCount: 1, HasCompleteWindowCoverage: false } &&
            wideStrideCfg.WindowStrideSeconds <= wideStrideCfg.WindowDurationSeconds,
            "v1.61 #136: Sliding window enforces 2000ms tail coverage, rejects inflated VAD & forward/reversed contradictory counts, and clamps stride <= window");

        // 4. Failed middle window must NEVER bridge slots (0, 2) and must set HasCompleteWindowCoverage = false!
        int callIdx = 0;
        var partialFailBackend = new ClosureSpeakerEmbeddingBackend(_ =>
        {
            int idx = callIdx++;
            if (idx == 0) return embOwner;
            if (idx == 1) return null; // middle window fails
            return embOther;           // slot 2 is orthogonal to slot 0, but NOT adjacent to slot 0!
        });
        var partialEngine = new SpeakerEmbeddingEngine(partialFailBackend);
        // 3.0 s = 48,000 samples -> 3 windows: [0..24000), [12000..36000), [24000..48000)
        SpeakerWindowAnalysis? partial = partialEngine.AnalyzeUtterance(new float[48_000], voicedDurationMs: 3_000);
        check(
            partial is { ExpectedWindowCount: 3, WindowCount: 2, HasCompleteWindowCoverage: false, MinAdjacentCosine: null, IsMixedSpeaker: false },
            "v1.61 #136: Failed middle sliding window does not bridge across gaps and marks HasCompleteWindowCoverage=false");
    }

    private static void TestWindowsEndpointBucketClassification(Action<bool, string> check)
    {
        // Zero default is Unknown
        AudioDeviceBucket defaultBucket = default;
        check(defaultBucket.IsUnknown && defaultBucket.BucketKey == "unknown_device",
            "v1.61 #136: AudioDeviceBucket default value is fail-closed Unknown");

        // 1. COM/query failure or blank ID or FriendlyName-only -> Unknown (NEVER BuiltInMic!)
        var comFailed = AudioDeviceBucket.ClassifyWindowsEndpoint(new WindowsAudioEndpointMetadata(
            QuerySucceeded: false,
            EndpointId: "{0.0.1.00000000}.{aaa}",
            FriendlyName: "Built-in Internal Microphone Array"));
        var friendlyNameOnly = AudioDeviceBucket.ClassifyWindowsEndpoint(new WindowsAudioEndpointMetadata(
            QuerySucceeded: true,
            EndpointId: "{0.0.1.00000000}.{bbb}",
            InstanceId: @"SWD\MMDEVAPI\{0.0.1.00000000}.{bbb}",
            FriendlyName: "Internal Built-in Microphone",
            FormFactor: WindowsAudioEndpointFormFactor.Microphone));
        var emptyEndpointId = AudioDeviceBucket.ClassifyWindowsEndpoint(new WindowsAudioEndpointMetadata(
            QuerySucceeded: true,
            EndpointId: "   ",
            EnumeratorName: "INTELAUDIO",
            FormFactor: WindowsAudioEndpointFormFactor.Microphone,
            ConnectorType: WindowsAudioConnectorType.PhysicalInternal));
        check(comFailed.IsUnknown && friendlyNameOnly.IsUnknown && emptyEndpointId.IsUnknown,
            "v1.61 #136: COM failure, blank endpoint ID, or FriendlyName-only fails closed to Unknown");

        // 2. Positive BuiltInMic requires onboard bus + mic form factor + internal/fixed connector
        var builtIn = AudioDeviceBucket.ClassifyWindowsEndpoint(new WindowsAudioEndpointMetadata(
            QuerySucceeded: true,
            EndpointId: "{0.0.1.00000000}.{builtin}",
            ControllerDeviceId: @"INTELAUDIO\CTLR_DEV_A0C8&LINKTYPE_02\4&1234",
            EnumeratorName: "INTELAUDIO",
            FormFactor: WindowsAudioEndpointFormFactor.Microphone,
            ConnectorType: WindowsAudioConnectorType.PhysicalInternal));
        var onboardExternalJack = AudioDeviceBucket.ClassifyWindowsEndpoint(new WindowsAudioEndpointMetadata(
            QuerySucceeded: true,
            EndpointId: "{0.0.1.00000000}.{35mmjack}",
            ControllerDeviceId: @"HDAUDIO\FUNC_01&VEN_10EC\4&5678",
            EnumeratorName: "HDAUDIO",
            FormFactor: WindowsAudioEndpointFormFactor.Microphone,
            ConnectorType: WindowsAudioConnectorType.PhysicalExternal));
        var onboardMissingConnector = AudioDeviceBucket.ClassifyWindowsEndpoint(new WindowsAudioEndpointMetadata(
            QuerySucceeded: true,
            EndpointId: "{0.0.1.00000000}.{ambig}",
            ControllerDeviceId: @"HDAUDIO\FUNC_01&VEN_10EC\4&5678",
            EnumeratorName: "HDAUDIO",
            FormFactor: WindowsAudioEndpointFormFactor.Microphone,
            ConnectorType: WindowsAudioConnectorType.Unknown));
        // Codex R1 P1 #4: SoftwareFixed + Headset + generic KSNODETYPE_MICROPHONE MUST fail closed to Unknown!
        var onboardConflictingHeadset = AudioDeviceBucket.ClassifyWindowsEndpoint(new WindowsAudioEndpointMetadata(
            QuerySucceeded: true,
            EndpointId: "{0.0.1.00000000}.{conflict}",
            ControllerDeviceId: @"HDAUDIO\FUNC_01&VEN_10EC\4&5678",
            EnumeratorName: "HDAUDIO",
            FormFactor: WindowsAudioEndpointFormFactor.Headset,
            JackSubTypeGuid: "{DFF21BE1-F70F-11D0-B917-00A0C9223196}",
            ConnectorType: WindowsAudioConnectorType.SoftwareFixed));
        var onboardSpeakersWithArrayGuid = AudioDeviceBucket.ClassifyWindowsEndpoint(new WindowsAudioEndpointMetadata(
            QuerySucceeded: true,
            EndpointId: "{0.0.1.00000000}.{speakers}",
            ControllerDeviceId: @"HDAUDIO\FUNC_01&VEN_10EC\4&5678",
            EnumeratorName: "HDAUDIO",
            FormFactor: WindowsAudioEndpointFormFactor.OtherNonMicrophone,
            JackSubTypeGuid: "{DFF21BE5-F70F-11D0-B917-00A0C9223196}",
            ConnectorType: WindowsAudioConnectorType.PhysicalInternal));
        check(
            builtIn == AudioDeviceBucket.BuiltInMic &&
            builtIn.BucketKey == "built_in_mic" &&
            onboardExternalJack.Kind == AudioDeviceBucketKind.VirtualOrOther &&
            onboardMissingConnector.IsUnknown &&
            onboardConflictingHeadset.IsUnknown &&
            onboardSpeakersWithArrayGuid.IsUnknown,
            "v1.61 #136: BuiltInMic requires onboard bus + non-conflicting mic + PhysicalInternal; SoftwareFixed/Headset/Speakers/missing fail closed");

        // 3. Bluetooth HFP precision: USB serial with '00001108' or 'BTHHFPAUDIO' stays ExternalUsb; truncated BT GUID & BTHLE without HFP fail closed!
        var btDongle = AudioDeviceBucket.ClassifyWindowsEndpoint(new WindowsAudioEndpointMetadata(
            QuerySucceeded: true,
            EndpointId: "{0.0.1.00000000}.{airpods}",
            EnumeratorName: "BTHHFENUM",
            FormFactor: WindowsAudioEndpointFormFactor.Headset,
            PnpAncestorDeviceIds: [@"BTHHFENUM\BthHFPAudio\8&111", @"USB\VID_8087&PID_0033\5&222"]));
        var usbWith1108Serial = AudioDeviceBucket.ClassifyWindowsEndpoint(new WindowsAudioEndpointMetadata(
            QuerySucceeded: true,
            EndpointId: "{0.0.1.00000000}.{usb1108}",
            ControllerDeviceId: @"USB\VID_0BDA&PID_402E\000011089999",
            EnumeratorName: "USB",
            FormFactor: WindowsAudioEndpointFormFactor.Microphone));
        var usbWithBthNameSerial = AudioDeviceBucket.ClassifyWindowsEndpoint(new WindowsAudioEndpointMetadata(
            QuerySucceeded: true,
            EndpointId: "{0.0.1.00000000}.{usbbth}",
            ControllerDeviceId: @"USB\VID_0BDA&PID_402E\SN_BTHHFPAUDIO_01",
            EnumeratorName: "USB",
            FormFactor: WindowsAudioEndpointFormFactor.Microphone));
        var btTruncatedUuid = AudioDeviceBucket.ClassifyWindowsEndpoint(new WindowsAudioEndpointMetadata(
            QuerySucceeded: true,
            EndpointId: "{0.0.1.00000000}.{bttrunc}",
            ControllerDeviceId: @"BTHENUM\{0000111E-1234-5678-9999-AABBCCDDEEFF}\7&1",
            EnumeratorName: "BTHENUM",
            FormFactor: WindowsAudioEndpointFormFactor.Headset));
        var bthLeHeadsetNoHfp = AudioDeviceBucket.ClassifyWindowsEndpoint(new WindowsAudioEndpointMetadata(
            QuerySucceeded: true,
            EndpointId: "{0.0.1.00000000}.{bthle}",
            EnumeratorName: "BTHLE",
            FormFactor: WindowsAudioEndpointFormFactor.Headset,
            PnpAncestorDeviceIds: [@"BTHLE\DEV_AABBCC\7&1", @"USB\VID_8087&PID_0033\5&222"]));
        check(
            btDongle == AudioDeviceBucket.BluetoothHfp && btDongle.BucketKey == "bluetooth_hfp" &&
            usbWith1108Serial.Kind == AudioDeviceBucketKind.ExternalUsb &&
            usbWithBthNameSerial.Kind == AudioDeviceBucketKind.ExternalUsb &&
            btTruncatedUuid.IsUnknown &&
            bthLeHeadsetNoHfp.IsUnknown,
            "v1.61 #136: Bluetooth HFP requires BT namespace + full standard UUID; USB serials stay ExternalUsb and unconfirmed BT fails closed");

        // 4. Two USB mics with identical FriendlyName but different EndpointIds get distinct hashed ExternalUsb buckets
        var usbA = AudioDeviceBucket.ClassifyWindowsEndpoint(new WindowsAudioEndpointMetadata(
            QuerySucceeded: true,
            EndpointId: "{0.0.1.00000000}.{11111111-1111-1111-1111-111111111111}",
            ControllerDeviceId: @"USB\VID_0BDA&PID_402E&MI_00\7&aaa",
            FriendlyName: "Realtek USB Audio"));
        var usbB = AudioDeviceBucket.ClassifyWindowsEndpoint(new WindowsAudioEndpointMetadata(
            QuerySucceeded: true,
            EndpointId: "{0.0.1.00000000}.{22222222-2222-2222-2222-222222222222}",
            ControllerDeviceId: @"USB\VID_0BDA&PID_402E&MI_00\7&bbb",
            FriendlyName: "Realtek USB Audio"));
        check(
            usbA.Kind == AudioDeviceBucketKind.ExternalUsb &&
            usbB.Kind == AudioDeviceBucketKind.ExternalUsb &&
            usbA != usbB &&
            !usbA.BucketKey.Contains("11111111", StringComparison.OrdinalIgnoreCase),
            "v1.61 #136: Same-name USB dock/mic endpoints get distinct privacy-hashed ExternalUsb keys");

        // 5. Virtual/remote endpoints classify as VirtualOrOther
        var vbCable = AudioDeviceBucket.ClassifyWindowsEndpoint(new WindowsAudioEndpointMetadata(
            QuerySucceeded: true,
            EndpointId: "{0.0.1.00000000}.{vbcable}",
            ControllerDeviceId: @"ROOT\MEDIA\0001",
            EnumeratorName: "ROOT",
            FriendlyName: "CABLE Output (VB-Audio Virtual Cable)"));
        check(vbCable.Kind == AudioDeviceBucketKind.VirtualOrOther && vbCable.BucketKey.StartsWith("other:", StringComparison.Ordinal),
            "v1.61 #136: Virtual audio cables classify as VirtualOrOther");
    }

    private sealed class ControlledTestStorage : ISpeakerProfileFileStorage
    {
        public byte[]? Bytes { get; set; }
        public bool FailRead { get; set; }
        public bool FailWrite { get; set; }
        public bool FailDelete { get; set; }
        public ManualResetEventSlim? WriteEntered { get; set; }
        public ManualResetEventSlim? AllowWriteFinish { get; set; }

        public byte[]? ReadAllBytesIfExists(string path)
        {
            if (FailRead)
                throw new IOException("Simulated locked file read failure");
            return Bytes is null ? null : (byte[])Bytes.Clone();
        }

        public void WriteAtomicPrivate(string path, byte[] payload)
        {
            WriteEntered?.Set();
            AllowWriteFinish?.Wait();
            if (FailWrite)
                throw new IOException("Simulated disk flush failure");
            Bytes = (byte[])payload.Clone();
        }

        public void DeleteIfExists(string path)
        {
            if (FailDelete)
                throw new IOException("Simulated locked file delete failure");
            Bytes = null;
        }
    }

    private static async Task TestProfileStoreIsolationSafetyAndConcurrencyAsync(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"skydive-v161-core-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string storagePath = Path.Combine(tempDir, "speaker-profiles.json");
            float[] ownerA = MakeUnitEmbedding(0);
            float[] ownerA2 = MakeUnitEmbedding(0, 1, 0.25f); // cos ~0.97 (>= 0.85 EMA merge)
            float[] bystanderCos40 = MakeUnitEmbedding(0, 2, 2.2912878f); // cos ~= 0.40
            float[] nonOwner = MakeUnitEmbedding(10);
            float[] nonOwner2 = MakeUnitEmbedding(11);

            var store = new SpeakerProfileStore(storagePath, loadFromDisk: false);

            // 1. Unknown bucket NEVER calibrates, enrolls, or persists
            bool enrolledUnknown = store.EnrollOwnerPrototype(ownerA, AudioDeviceBucket.Unknown);
            bool autoUnknown = store.RecordAutoEnrollmentCandidate(ownerA, AudioDeviceBucket.Unknown, 2_000, 20.0, isWakeConfirmed: true, hasCompleteWindowCoverage: true);
            SpeakerMatchResult scoreUnknown = store.Score(ownerA, AudioDeviceBucket.Unknown, 2_000);
            check(!enrolledUnknown && !autoUnknown && !store.IsCalibrated(AudioDeviceBucket.Unknown) &&
                  scoreUnknown.SpeakerLabel == SpeakerLabel.Unknown && scoreUnknown.Confidence == SpeakerMatchConfidence.Low &&
                  !File.Exists(storagePath),
                "v1.61 #136: Unknown bucket refuses enrollment/calibration and never creates a profile file");

            // 2. Auto-enrollment hard safety gates (1499 vs 1500ms, 14.99 vs 15.0 dB, wake required, mixed blocked, omitted coverage at 2000ms fail-closed)
            bool failShort = store.RecordAutoEnrollmentCandidate(ownerA, AudioDeviceBucket.BuiltInMic, 1_499, 20.0, isWakeConfirmed: true);
            bool failSnr = store.RecordAutoEnrollmentCandidate(ownerA, AudioDeviceBucket.BuiltInMic, 1_500, 14.99, isWakeConfirmed: true);
            bool failWake = store.RecordAutoEnrollmentCandidate(ownerA, AudioDeviceBucket.BuiltInMic, 1_500, 20.0, isWakeConfirmed: false);
            bool failMixed = store.RecordAutoEnrollmentCandidate(ownerA, AudioDeviceBucket.BuiltInMic, 2_000, 20.0, isWakeConfirmed: true, isMixedSpeaker: true, hasCompleteWindowCoverage: true);
            bool failOmittedCov2000 = store.RecordAutoEnrollmentCandidate(ownerA, AudioDeviceBucket.BuiltInMic, 2_000, 20.0, isWakeConfirmed: true, isMixedSpeaker: false, hasCompleteWindowCoverage: null);
            bool failUnverifiedVad = store.RecordAutoEnrollmentCandidate(
                new SpeakerWindowAnalysis(ownerA, 1, 1, true, null, false, voicedDurationMs: 0, hasVerifiedVoicedDuration: false, audioDurationMs: 2_500),
                AudioDeviceBucket.BuiltInMic,
                20.0,
                isWakeConfirmed: true);
            bool pass1500 = store.RecordAutoEnrollmentCandidate(ownerA, AudioDeviceBucket.BuiltInMic, 1_500, 15.0, isWakeConfirmed: true);
            check(!failShort && !failSnr && !failWake && !failMixed && !failOmittedCov2000 && !failUnverifiedVad && pass1500 &&
                  store.IsCalibrated(AudioDeviceBucket.BuiltInMic) && !store.IsCalibrated(AudioDeviceBucket.BluetoothHfp),
                "v1.61 #136: Auto-enrollment enforces 1500ms/15dB/wake/single-speaker/fail-closed-coverage floors & per-device isolation");

            // 3. Bystander anti-poisoning (cos 0.40 rejected on calibrated bucket) + EMA merge (>= 0.85) + K=5 cap
            bool bystanderRejected = !store.RecordAutoEnrollmentCandidate(bystanderCos40, AudioDeviceBucket.BuiltInMic, 2_000, 25.0, isWakeConfirmed: true, hasCompleteWindowCoverage: true);
            bool emaMerged = store.RecordAutoEnrollmentCandidate(ownerA2, AudioDeviceBucket.BuiltInMic, 1_800, 22.0, isWakeConfirmed: true);
            IReadOnlyList<OwnerVoicePrototype> afterMerge = store.GetOwnerPrototypes(AudioDeviceBucket.BuiltInMic);
            // Explicitly enroll 5 distinct prototypes to verify K=5 replacement cap
            for (int k = 1; k <= 5; k++)
                store.EnrollOwnerPrototype(MakeUnitEmbedding(20 + k), AudioDeviceBucket.BluetoothHfp, qualityScore: 0.5f + 0.05f * k);
            store.EnrollOwnerPrototype(MakeUnitEmbedding(30), AudioDeviceBucket.BluetoothHfp, qualityScore: 0.99f);
            check(
                bystanderRejected &&
                emaMerged &&
                afterMerge.Count == 1 && afterMerge[0].SampleCount == 2 &&
                store.GetOwnerPrototypes(AudioDeviceBucket.BluetoothHfp).Count == 5,
                "v1.61 #136: Calibrated bucket blocks cosine 0.40 bystander poisoning, EMA-merges >=0.85, and enforces K=5 cap");

            // 4. Scoring safety invariants: 999ms -> Low (no other_N pollution), 1000ms -> High (creates other_1), omitted coverage at 2000ms -> Low
            SpeakerMatchResult shortOwner = store.Score(ownerA, AudioDeviceBucket.BuiltInMic, 999);
            SpeakerMatchResult reliableOwner = store.Score(ownerA, AudioDeviceBucket.BuiltInMic, 1_000);
            SpeakerMatchResult shortNonOwner = store.Score(nonOwner, AudioDeviceBucket.BuiltInMic, 999);
            SpeakerMatchResult omittedCov2000 = store.Score(ownerA, AudioDeviceBucket.BuiltInMic, 2_000, hasCompleteWindowCoverage: null);
            SpeakerMatchResult reliableNonOwner1 = store.Score(nonOwner, AudioDeviceBucket.BuiltInMic, 1_200);
            SpeakerMatchResult reliableNonOwner2 = store.Score(nonOwner2, AudioDeviceBucket.BuiltInMic, 1_200);
            check(
                shortOwner.Confidence == SpeakerMatchConfidence.Low &&
                reliableOwner is { SpeakerLabel.Kind: SpeakerLabelKind.Owner, Confidence: SpeakerMatchConfidence.High } &&
                shortNonOwner is { SpeakerLabel.Kind: SpeakerLabelKind.Unknown, Confidence: SpeakerMatchConfidence.Low } &&
                omittedCov2000.Confidence == SpeakerMatchConfidence.Low &&
                reliableNonOwner1 is { SpeakerLabel.DisplayTag: "other_1", Confidence: SpeakerMatchConfidence.High } &&
                reliableNonOwner2 is { SpeakerLabel.DisplayTag: "other_2", Confidence: SpeakerMatchConfidence.High } &&
                store.GetSessionOtherClusterCount(AudioDeviceBucket.BuiltInMic) == 2,
                "v1.61 #136: Score enforces 999/1000ms floor, fail-closed 2000ms coverage, and RAM-only other_N clustering");

            // 5. Persisted JSON contains schemaVersion + embeddingSpaceId + vectors ONLY (never other_N, audio, or transcript)
            string json = File.ReadAllText(storagePath, Encoding.UTF8);
            bool privacyClean =
                json.Contains("\"schemaVersion\": 1", StringComparison.Ordinal) &&
                json.Contains($"\"embeddingSpaceId\": \"{SpeakerEmbeddingMath.EmbeddingSpaceId}\"", StringComparison.Ordinal) &&
                !json.Contains("other_1", StringComparison.Ordinal) &&
                !json.Contains("transcript", StringComparison.OrdinalIgnoreCase) &&
                !json.Contains("pcm", StringComparison.OrdinalIgnoreCase);

            // Reload from disk preserves Owner prototypes, starts with 0 RAM clusters, and rejects mismatched embeddingSpaceId / corrupt JSON
            var reloaded = new SpeakerProfileStore(storagePath, loadFromDisk: true);
            var mismatchedSpace = new SpeakerProfileStore(
                storagePath,
                new SpeakerProfileStore.Configuration(embeddingSpaceId: "future_model_256d"),
                loadFromDisk: true);
            string corruptPath = Path.Combine(tempDir, "corrupt.json");
            File.WriteAllText(corruptPath, "{ not valid json");
            var corruptStore = new SpeakerProfileStore(corruptPath, loadFromDisk: true);
            check(
                privacyClean &&
                reloaded.IsCalibrated(AudioDeviceBucket.BuiltInMic) &&
                reloaded.GetSessionOtherClusterCount(AudioDeviceBucket.BuiltInMic) == 0 &&
                !mismatchedSpace.IsCalibrated(AudioDeviceBucket.BuiltInMic) &&
                !corruptStore.IsCalibrated(AudioDeviceBucket.BuiltInMic),
                "v1.61 #136: Persistence round-trips Owner vectors only, rejects embeddingSpaceId mismatch & corrupt JSON");

            // 6. Extreme Configuration clamping: ownerMediumThreshold <= 0.95, consistency > ownerMedium, nonOwnerUpper < ownerMedium, non-weakening hard floors
            var extremeCfg = new SpeakerProfileStore.Configuration(
                ownerHighThreshold: 0.99f,
                ownerMediumThreshold: 0.99f,
                nonOwnerHighConfidenceUpperBound: 0.99f,
                minReliableVoicedMs: 100,
                autoEnrollMinVoicedMs: 200,
                autoEnrollMinSnrDb: 1.0,
                autoEnrollConsistencyThreshold: 0.10f);
            check(
                extremeCfg.OwnerMediumThreshold <= 0.95f &&
                extremeCfg.AutoEnrollConsistencyThreshold > extremeCfg.OwnerMediumThreshold &&
                extremeCfg.NonOwnerHighConfidenceUpperBound < extremeCfg.OwnerMediumThreshold &&
                extremeCfg.MinReliableVoicedMs == 1_000 &&
                extremeCfg.AutoEnrollMinVoicedMs == 1_500 &&
                extremeCfg.AutoEnrollMinSnrDb == 15.0,
                "v1.61 #136: Configuration clamps extreme thresholds and preserves non-weakening hard safety floors");

            // 7. Concurrent Score() NEVER blocks during slow disk write (verified strictly while gate is held!),
            //    disk failure preserves memory, and Clear* generation fences late candidates!
            var fakeStorage = new ControlledTestStorage
            {
                WriteEntered = new ManualResetEventSlim(false),
                AllowWriteFinish = new ManualResetEventSlim(false)
            };
            string fakePath = Path.Combine(tempDir, "controlled.json");
            var controlled = new SpeakerProfileStore(fakePath, loadFromDisk: false, storage: fakeStorage);
            fakeStorage.AllowWriteFinish.Set();
            check(controlled.EnrollOwnerPrototype(ownerA, AudioDeviceBucket.BuiltInMic),
                "v1.61 #136: Controlled store initial enrollment succeeds");

            // Pause next write and strictly assert Score() finishes while slowEnroll is STILL blocked on disk I/O!
            fakeStorage.WriteEntered.Reset();
            fakeStorage.AllowWriteFinish.Reset();
            Task<bool> slowEnroll = Task.Run(() => controlled.EnrollOwnerPrototype(ownerA, AudioDeviceBucket.BluetoothHfp));
            bool enteredWrite = fakeStorage.WriteEntered.Wait(TimeSpan.FromSeconds(3));
            SpeakerMatchResult? scoreDuringWrite = null;
            bool scoreCompletedWhileWriteHeld = false;
            bool writeStillBlockedBeforeRelease = false;
            try
            {
                Task<SpeakerMatchResult> scoreTask = Task.Run(() => controlled.Score(ownerA, AudioDeviceBucket.BuiltInMic, 1_500));
                scoreCompletedWhileWriteHeld = scoreTask.Wait(TimeSpan.FromMilliseconds(500));
                if (scoreCompletedWhileWriteHeld)
                    scoreDuringWrite = scoreTask.Result;
                writeStillBlockedBeforeRelease = !slowEnroll.IsCompleted;
            }
            finally
            {
                fakeStorage.AllowWriteFinish.Set();
            }
            bool slowEnrollOk = await slowEnroll;
            check(
                enteredWrite && scoreCompletedWhileWriteHeld && writeStillBlockedBeforeRelease &&
                scoreDuringWrite is { SpeakerLabel.Kind: SpeakerLabelKind.Owner, Confidence: SpeakerMatchConfidence.High } &&
                slowEnrollOk,
                "v1.61 #136: Score() completes strictly lock-free of disk I/O while a write remains blocked");

            // 8. Codex R1 P2: Mutating GetOwnerPrototypes()[0].Embedding NEVER mutates store scoring or saved JSON!
            float[] returnedVec = controlled.GetOwnerPrototypes(AudioDeviceBucket.BuiltInMic)[0].Embedding;
            returnedVec[0] = -999.0f;
            SpeakerMatchResult afterCallerMutation = controlled.Score(ownerA, AudioDeviceBucket.BuiltInMic, 1_500);
            check(
                afterCallerMutation is { SpeakerLabel.Kind: SpeakerLabelKind.Owner, Confidence: SpeakerMatchConfidence.High } &&
                controlled.GetOwnerPrototypes(AudioDeviceBucket.BuiltInMic)[0].Embedding[0] > 0.99f,
                "v1.61 #136: Mutating returned prototype Embedding arrays cannot alter internal store state");

            // 9. Codex R1 P1 #1: Same-path instances A and B share authoritative state/generation (A.ClearAll blocks B.Save resurrection & A/B enrolls never clobber!)
            string sharedPath = Path.Combine(tempDir, "shared-instances.json");
            var instA = new SpeakerProfileStore(sharedPath, loadFromDisk: false);
            check(instA.EnrollOwnerPrototype(ownerA, AudioDeviceBucket.BuiltInMic),
                "v1.61 #136: Shared-path instance A initial enroll succeeds");
            var instB = new SpeakerProfileStore(sharedPath, loadFromDisk: true);
            bool bEnrollPreservesA = instB.EnrollOwnerPrototype(ownerA, AudioDeviceBucket.BluetoothHfp) &&
                                     instA.IsCalibrated(AudioDeviceBucket.BuiltInMic) &&
                                     instA.IsCalibrated(AudioDeviceBucket.BluetoothHfp);
            bool aCleared = instA.ClearAllProfiles();
            bool bSeesClear = !instB.IsCalibrated(AudioDeviceBucket.BuiltInMic) &&
                              !instB.IsCalibrated(AudioDeviceBucket.BluetoothHfp) &&
                              instB.CurrentProfileGeneration == instA.CurrentProfileGeneration;
            bool bStaleSaveRejected = false;
            try { instB.Save(); }
            catch (InvalidOperationException) { bStaleSaveRejected = true; }
            check(
                bEnrollPreservesA && aCleared && bSeesClear && bStaleSaveRejected && !File.Exists(sharedPath),
                "v1.61 #136: Same-path instances preserve concurrent buckets and reject stale Save() resurrection after ClearAllProfiles");

            // 10. Codex R1 P1 #2: Initial load failure (locked file) refuses destructive overwrite/delete until unlock reload succeeds!
            var lockedStorage = new ControlledTestStorage();
            string lockedPath = Path.Combine(tempDir, "locked-load.json");
            var seedStore = new SpeakerProfileStore(lockedPath, loadFromDisk: false, storage: lockedStorage);
            seedStore.EnrollOwnerPrototype(ownerA, AudioDeviceBucket.BuiltInMic);
            // Simulate another process locking the file while a fresh store starts up
            var lockedStorage2 = new ControlledTestStorage { Bytes = (byte[])lockedStorage.Bytes!.Clone(), FailRead = true };
            var failedStartStore = new SpeakerProfileStore(lockedPath, loadFromDisk: true, storage: lockedStorage2);
            bool blockedWhileLocked =
                failedStartStore.HasLoadFailure &&
                !failedStartStore.IsCalibrated(AudioDeviceBucket.BuiltInMic) &&
                !failedStartStore.EnrollOwnerPrototype(ownerA, AudioDeviceBucket.BluetoothHfp) &&
                !failedStartStore.ClearProfiles(AudioDeviceBucket.BluetoothHfp) &&
                lockedStorage2.Bytes is not null;
            // Once lock clears, partial ClearProfiles(nonexistent) or Enroll reloads BuiltInMic safely instead of wiping it!
            lockedStorage2.FailRead = false;
            bool clearedNonexistentAfterUnlock = failedStartStore.ClearProfiles(AudioDeviceBucket.ExternalUsb("other"));
            bool preservedBuiltInAfterUnlock =
                !failedStartStore.HasLoadFailure &&
                failedStartStore.IsCalibrated(AudioDeviceBucket.BuiltInMic) &&
                lockedStorage2.Bytes is not null;
            check(blockedWhileLocked && clearedNonexistentAfterUnlock && preservedBuiltInAfterUnlock,
                "v1.61 #136: Startup load failure blocks destructive overwrite/delete and reloads authoritative disk profiles once readable");

            // 11. Codex R2 P1 #1/#2 & P2 #1: Distinct storage instances on same path invalidate on clear,
            //     small-capacity instance NEVER truncates 5 shared prototypes, and failed startup on B NEVER wipes healthy A!
            string r2Path = Path.Combine(tempDir, "r2-authority.json");
            var storageInst1 = new DefaultAtomicSpeakerProfileFileStorage();
            var storageInst2 = new DefaultAtomicSpeakerProfileFileStorage();
            var bigA = new SpeakerProfileStore(r2Path, loadFromDisk: false, storage: storageInst1);
            for (int k = 0; k < 5; k++)
                bigA.EnrollOwnerPrototype(MakeUnitEmbedding(50 + k), AudioDeviceBucket.BuiltInMic, qualityScore: 0.7f + 0.05f * k);
            // Distinct storage instance B loads same path
            var distinctB = new SpeakerProfileStore(r2Path, loadFromDisk: true, storage: storageInst2);
            bool distinctBStartsOwner = distinctB.Score(MakeUnitEmbedding(50), AudioDeviceBucket.BuiltInMic, 1_500) is
                { SpeakerLabel.Kind: SpeakerLabelKind.Owner, Confidence: SpeakerMatchConfidence.High };
            // Small-cap instance C (maxPrototypesPerDevice: 1) loads same path -> MUST NOT truncate A's 5 prototypes!
            var smallC = new SpeakerProfileStore(r2Path, new SpeakerProfileStore.Configuration(maxPrototypesPerDevice: 1), loadFromDisk: true, storage: storageInst1);
            bigA.Save();
            bool fivePreserved = bigA.GetOwnerPrototypes(AudioDeviceBucket.BuiltInMic).Count == 5 &&
                                 smallC.GetOwnerPrototypes(AudioDeviceBucket.BuiltInMic).Count == 5;
            // Transient locked-file startup on D (same storage singleton!) MUST NOT wipe healthy running A!
            var sharedFailStorage = new ControlledTestStorage();
            string r2FailPath = Path.Combine(tempDir, "r2-fail-isolation.json");
            var healthyA = new SpeakerProfileStore(r2FailPath, loadFromDisk: false, storage: sharedFailStorage);
            healthyA.EnrollOwnerPrototype(ownerA, AudioDeviceBucket.BuiltInMic);
            sharedFailStorage.FailRead = true;
            var transientFailB = new SpeakerProfileStore(r2FailPath, loadFromDisk: true, storage: sharedFailStorage);
            bool healthyUnaffectedByBFail =
                transientFailB.HasLoadFailure &&
                !transientFailB.IsCalibrated(AudioDeviceBucket.BuiltInMic) &&
                !healthyA.HasLoadFailure &&
                healthyA.IsCalibrated(AudioDeviceBucket.BuiltInMic) &&
                healthyA.Score(ownerA, AudioDeviceBucket.BuiltInMic, 1_500).SpeakerLabel == SpeakerLabel.Owner;
            // Clear on bigA (storageInst1) MUST IMMEDIATELY invalidate distinctB (storageInst2)!
            bool clearedBigA = bigA.ClearAllProfiles();
            SpeakerMatchResult distinctBAfterClear = distinctB.Score(MakeUnitEmbedding(50), AudioDeviceBucket.BuiltInMic, 1_500);
            check(
                distinctBStartsOwner && fivePreserved && healthyUnaffectedByBFail && clearedBigA &&
                !distinctB.IsCalibrated(AudioDeviceBucket.BuiltInMic) &&
                distinctBAfterClear is { SpeakerLabel.Kind: SpeakerLabelKind.Unknown, Confidence: SpeakerMatchConfidence.Low },
                "v1.61 #136: Same-path clear invalidates distinct storage instances, small-cap load never truncates shared K=5, and B read failure preserves healthy A");

            // 12. Codex R3 P1: Unified read/write HardMaxPrototypesPerDevice (64) — config >64 clamps cleanly and
            //     an external file containing 65 valid prototypes fails closed instead of silently truncating on Save()!
            var capCfg = new SpeakerProfileStore.Configuration(maxPrototypesPerDevice: 65);
            string cap64Path = Path.Combine(tempDir, "cap64.json");
            var cap64Store = new SpeakerProfileStore(cap64Path, capCfg, loadFromDisk: false);
            for (int k = 0; k < 65; k++)
                cap64Store.EnrollOwnerPrototype(MakeUnitEmbedding(k), AudioDeviceBucket.BuiltInMic, qualityScore: 0.9f);
            var cap64Reloaded = new SpeakerProfileStore(cap64Path, capCfg, loadFromDisk: true);
            bool cap64RoundTrip =
                capCfg.MaxPrototypesPerDevice == SpeakerProfileStore.Configuration.HardMaxPrototypesPerDevice &&
                cap64Store.GetOwnerPrototypes(AudioDeviceBucket.BuiltInMic).Count == 64 &&
                cap64Reloaded.GetOwnerPrototypes(AudioDeviceBucket.BuiltInMic).Count == 64 &&
                !cap64Reloaded.HasLoadFailure;

            // External JSON constructed with BOM-free UTF-8: 64-prototype positive control loads cleanly,
            // while 65-prototype file fails closed on BOTH loadFromDisk:true AND a second loadFromDisk:false instance!
            static string BuildPrototypePayloadJson(int count)
            {
                var sb = new StringBuilder();
                sb.Append("{\"schemaVersion\":1,\"embeddingSpaceId\":\"").Append(SpeakerEmbeddingMath.EmbeddingSpaceId)
                  .Append("\",\"updatedAt\":1,\"deviceBuckets\":{\"built_in_mic\":{\"bucketKey\":\"built_in_mic\",\"prototypes\":[");
                for (int k = 0; k < count; k++)
                {
                    if (k > 0) sb.Append(',');
                    float[] v = MakeUnitEmbedding(k);
                    sb.Append("{\"embedding\":").Append(JsonSerializer.Serialize(v)).Append(",\"sampleCount\":1,\"qualityScore\":1,\"updatedAt\":1}");
                }
                sb.Append("]}}}");
                return sb.ToString();
            }

            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            string ok64JsonPath = Path.Combine(tempDir, "ok64-raw.json");
            File.WriteAllText(ok64JsonPath, BuildPrototypePayloadJson(64), utf8NoBom);
            var ok64RawStore = new SpeakerProfileStore(ok64JsonPath, loadFromDisk: true);
            bool raw64PositiveControlOk =
                !ok64RawStore.HasLoadFailure &&
                ok64RawStore.GetOwnerPrototypes(AudioDeviceBucket.BuiltInMic).Count == 64;

            string over65Path = Path.Combine(tempDir, "over65.json");
            File.WriteAllText(over65Path, BuildPrototypePayloadJson(65), utf8NoBom);
            var over65Store = new SpeakerProfileStore(over65Path, loadFromDisk: true);
            bool over65SaveBlocked = false;
            try { over65Store.Save(); }
            catch (InvalidOperationException) { over65SaveBlocked = true; }

            // Codex R4 P1: A second loadFromDisk:false instance on the same path MUST verify disk first and refuse to overwrite over65Path!
            var over65LazyStore = new SpeakerProfileStore(over65Path, loadFromDisk: false);
            bool over65LazySaveBlocked = false;
            try { over65LazyStore.Save(); }
            catch (InvalidOperationException) { over65LazySaveBlocked = true; }
            bool over65LazyEnrollBlocked = !over65LazyStore.EnrollOwnerPrototype(ownerA, AudioDeviceBucket.BluetoothHfp);

            // Codex R5 P1: Even if A previously observed Missing, then an external 65-prototype file appeared and B failed load,
            // both A and a fresh loadFromDisk:false instance C MUST revalidate disk before writing and refuse overwrite!
            string cachedMissingPath = Path.Combine(tempDir, "cached-missing-over65.json");
            var missingA = new SpeakerProfileStore(cachedMissingPath, loadFromDisk: true);
            File.WriteAllText(cachedMissingPath, BuildPrototypePayloadJson(65), utf8NoBom);
            var failedB = new SpeakerProfileStore(cachedMissingPath, loadFromDisk: true);
            var lazyC = new SpeakerProfileStore(cachedMissingPath, loadFromDisk: false);
            bool cachedMissingCSaveBlocked = false;
            try { lazyC.Save(); }
            catch (InvalidOperationException) { cachedMissingCSaveBlocked = true; }
            bool cachedMissingAEnrollBlocked = !missingA.EnrollOwnerPrototype(ownerA, AudioDeviceBucket.BuiltInMic);

            // Codex R6 + R7 P1: Successful load in space Y MUST NOT clear space X's pending disk revalidation flag,
            // AND even WITHOUT any prior failed load in space X, space Y loading a file MUST invalidate space X's write snapshot!
            string crossSpacePath = Path.Combine(tempDir, "cross-space-reval.json");
            var spaceXA = new SpeakerProfileStore(crossSpacePath, new SpeakerProfileStore.Configuration(embeddingSpaceId: "space_x"), loadFromDisk: true);
            string spaceYJson = BuildPrototypePayloadJson(1).Replace(SpeakerEmbeddingMath.EmbeddingSpaceId, "space_y", StringComparison.Ordinal);
            File.WriteAllText(crossSpacePath, spaceYJson, utf8NoBom);
            var spaceXB = new SpeakerProfileStore(crossSpacePath, new SpeakerProfileStore.Configuration(embeddingSpaceId: "space_x"), loadFromDisk: true);
            var spaceYC = new SpeakerProfileStore(crossSpacePath, new SpeakerProfileStore.Configuration(embeddingSpaceId: "space_y"), loadFromDisk: true);
            bool spaceXASaveBlockedAfterYLoad = false;
            try { spaceXA.Save(); }
            catch (InvalidOperationException) { spaceXASaveBlockedAfterYLoad = true; }
            bool spaceYFilePreserved = File.ReadAllText(crossSpacePath, utf8NoBom).Contains("space_y", StringComparison.Ordinal);

            string crossSpaceNoFailPath = Path.Combine(tempDir, "cross-space-no-fail.json");
            var directXA = new SpeakerProfileStore(crossSpaceNoFailPath, new SpeakerProfileStore.Configuration(embeddingSpaceId: "space_x"), loadFromDisk: true);
            File.WriteAllText(crossSpaceNoFailPath, spaceYJson, utf8NoBom);
            var directYC = new SpeakerProfileStore(crossSpaceNoFailPath, new SpeakerProfileStore.Configuration(embeddingSpaceId: "space_y"), loadFromDisk: true);
            bool directXASaveBlocked = false;
            try { directXA.Save(); }
            catch (InvalidOperationException) { directXASaveBlocked = true; }
            bool directYPreserved = File.ReadAllText(crossSpaceNoFailPath, utf8NoBom).Contains("space_y", StringComparison.Ordinal);

            check(
                cap64RoundTrip && raw64PositiveControlOk &&
                over65Store.HasLoadFailure && !over65Store.IsCalibrated(AudioDeviceBucket.BuiltInMic) &&
                !over65Store.EnrollOwnerPrototype(ownerA, AudioDeviceBucket.BluetoothHfp) && over65SaveBlocked &&
                over65LazySaveBlocked && over65LazyEnrollBlocked && over65LazyStore.HasLoadFailure &&
                failedB.HasLoadFailure && cachedMissingCSaveBlocked && cachedMissingAEnrollBlocked &&
                spaceXB.HasLoadFailure && !spaceYC.HasLoadFailure && spaceYC.IsCalibrated(AudioDeviceBucket.BuiltInMic) &&
                spaceXASaveBlockedAfterYLoad && spaceYFilePreserved &&
                !directYC.HasLoadFailure && directXASaveBlocked && directYPreserved,
                "v1.61 #136: Per-space disk revalidation blocks cross-space Save() overwrite with or without prior load failure and 65-prototype external files fail closed");

            // Simulated disk write failure & delete failure preserve disk/memory parity honestly
            fakeStorage.FailWrite = true;
            bool failedWrite = !controlled.EnrollOwnerPrototype(ownerA, AudioDeviceBucket.ExternalUsb("usb1"));
            bool memUnchangedAfterWriteFail = !controlled.IsCalibrated(AudioDeviceBucket.ExternalUsb("usb1"));
            fakeStorage.FailWrite = false;

            ulong genBeforeFailedClear = controlled.CurrentProfileGeneration;
            fakeStorage.FailDelete = true;
            bool failedClear = !controlled.ClearAllProfiles();
            bool memUnchangedAfterDeleteFail = controlled.IsCalibrated(AudioDeviceBucket.BuiltInMic) &&
                                               controlled.CurrentProfileGeneration == genBeforeFailedClear + 1;
            fakeStorage.FailDelete = false;

            // Single-bucket clear also bumps generation and fences stale expectedGeneration candidates
            ulong genBeforeBucketClear = controlled.CurrentProfileGeneration;
            bool clearedBt = controlled.ClearProfiles(AudioDeviceBucket.BluetoothHfp);
            bool btClearedAndBuiltInKept = clearedBt &&
                                           !controlled.IsCalibrated(AudioDeviceBucket.BluetoothHfp) &&
                                           controlled.IsCalibrated(AudioDeviceBucket.BuiltInMic);
            bool staleAfterBucketClearRejected = !controlled.RecordAutoEnrollmentCandidate(
                ownerA, AudioDeviceBucket.BluetoothHfp, 2_000, 20.0, isWakeConfirmed: true, hasCompleteWindowCoverage: true,
                expectedGeneration: genBeforeBucketClear);

            // Async full clear fences stale candidates and wipes disk + memory
            ulong genBeforeFullClear = controlled.CurrentProfileGeneration;
            bool fullClearOk = await controlled.ClearAllProfilesAsync();
            bool staleAfterFullClearRejected = !controlled.RecordAutoEnrollmentCandidate(
                ownerA, AudioDeviceBucket.BuiltInMic, 2_000, 20.0, isWakeConfirmed: true, hasCompleteWindowCoverage: true,
                expectedGeneration: genBeforeFullClear);
            check(
                failedWrite && memUnchangedAfterWriteFail &&
                failedClear && memUnchangedAfterDeleteFail &&
                btClearedAndBuiltInKept &&
                staleAfterBucketClearRejected &&
                fullClearOk && !controlled.IsCalibrated(AudioDeviceBucket.BuiltInMic) && fakeStorage.Bytes is null &&
                staleAfterFullClearRejected,
                "v1.61 #136: Disk failures preserve memory parity and ClearAll/ClearBucket bump profileGeneration to block resurrection");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
