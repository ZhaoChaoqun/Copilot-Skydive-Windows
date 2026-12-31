using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Skydive.Core;

/// <summary>
/// Pure .NET mathematical and DSP primitives for CAM++ v2 speaker embedding extraction,
/// Kaldi int16 preprocessor scaling (macOS PR #143), and comparison (macOS PR #136).
/// </summary>
public static class SpeakerEmbeddingMath
{
    public const int SampleRate16k = 16_000;
    public const int SampleRate24k = VoiceLive.SampleRate; // 24,000 Hz
    public const int MinWaveformSamples = 400;
    public const int MaxWaveformSamples = 960_000; // 60 s @ 16 kHz
    public const int MelBinCount = 80;
    public const int MinFeatureFrames = 32;
    public const int MaxFeatureFrames = 5_998;
    public const int EmbeddingDimension = 192;

    /// <summary>Canonical versioned embedding vector space identifier persisted in speaker profiles.</summary>
    public const string EmbeddingSpaceId = "campplus_v2_192d";

    /// <summary>
    /// Canonical single-file ONNX CAM++ v2 model (FunASR / 3D-Speaker <c>speech_campplus_sv_zh-cn_16k-common</c>,
    /// distributed via official <c>k2-fsa/sherpa-onnx</c> <c>speaker-recongition-models</c> release) and its pinned SHA-256.
    /// </summary>
    public const string CanonicalOnnxModelFileName = "3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx";
    public const string CanonicalOnnxModelSha256 = "e6af4d4c444f3dab01d991bb9b7d5af98eb979e329f6c8880a19d5553561ed25";
    public const long CanonicalOnnxModelSizeBytes = 28_281_139L;

    /// <summary>IEEE-754 single-precision machine epsilon (<c>FLT_EPSILON</c>) used as Kaldi Fbank log energy floor (NEVER C# <c>float.Epsilon</c>).</summary>
    public const float KaldiFbankLogEpsilon = 1.1920929e-7f;
    public const int KaldiFrameLengthSamples = 400; // 25 ms @ 16 kHz
    public const int KaldiFrameShiftSamples = 160;  // 10 ms @ 16 kHz
    public const int KaldiFftSize = 512;
    public const double KaldiPreemphasisCoefficient = 0.97;
    public const double KaldiLowFreqHz = 20.0;
    public const double KaldiHighFreqHz = 8_000.0;

    /// <summary>Frozen CAM++ v2 model tensor contract names for Windows ONNX Runtime integration.</summary>
    public const string PreprocessorInputName = "waveform";
    public const string PreprocessorOutputName = "features";
    public const string EmbedderInputName = "feats";
    public const string EmbedderOutputName = "embedding";

    /// <summary>
    /// Kaldi int16 waveform amplitude scale required by CAM++ v2 preprocessors whose STFT weights embed
    /// <c>1 / 32768</c> (macOS PR #143). Strictly isolated to CAM++ preprocessor input construction;
    /// NEVER applied to public normalized <c>[-1.0, 1.0]</c> APIs, ASR uplink, or <see cref="AcousticProximityEstimator"/>.
    /// </summary>
    public const float PreprocessorWaveformScale = 32_768.0f;

    private const float Pcm16ToFloatScale = 1.0f / 32_768.0f;

    /// <summary>
    /// Decodes little-endian mono PCM16 bytes into <see cref="short"/> samples, safely handling
    /// arbitrary non-zero byte-slice offsets and truncating any trailing odd byte.
    /// </summary>
    public static short[] DecodeLittleEndianPcm16(ReadOnlySpan<byte> pcm16Bytes)
    {
        int sampleCount = pcm16Bytes.Length / 2;
        if (sampleCount <= 0)
            return [];

        var samples = new short[sampleCount];
        for (int i = 0; i < sampleCount; i++)
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm16Bytes.Slice(i * 2, 2));
        return samples;
    }

    /// <summary>
    /// Resamples 24 kHz mono signed PCM16 samples to 16 kHz normalized <see cref="float"/> in <c>[-1.0, 1.0]</c>
    /// via exact 3:2 linear interpolation matching macOS <c>SmartTurnAudioResampler</c>:
    /// output length <c>floor(2 * N / 3)</c>, <c>y[2k] = x[3k] / 32768</c>,
    /// <c>y[2k+1] = ((int)x[3k+1] + (int)x[3k+2]) * (0.5 / 32768)</c>.
    /// </summary>
    public static float[] Resample24kPcm16To16kFloat(ReadOnlySpan<short> pcm24kMono)
    {
        int outCount = (int)(((long)pcm24kMono.Length * 2L) / 3L);
        if (outCount <= 0)
            return [];

        var output = new float[outCount];
        const float scale = Pcm16ToFloatScale;
        const float halfScale = scale * 0.5f;
        int pairCount = outCount / 2;

        int srcIdx = 0;
        int dstIdx = 0;
        for (int p = 0; p < pairCount; p++)
        {
            output[dstIdx] = pcm24kMono[srcIdx] * scale;
            output[dstIdx + 1] = ((int)pcm24kMono[srcIdx + 1] + (int)pcm24kMono[srcIdx + 2]) * halfScale;
            srcIdx += 3;
            dstIdx += 2;
        }

        if ((outCount & 1) == 1 && srcIdx < pcm24kMono.Length)
            output[dstIdx] = pcm24kMono[srcIdx] * scale;

        return output;
    }

    /// <summary>
    /// Decodes little-endian 24 kHz mono PCM16 bytes (including arbitrary non-zero offset slices)
    /// and resamples to 16 kHz normalized <see cref="float"/> in <c>[-1.0, 1.0]</c>.
    /// </summary>
    public static float[] Resample24kPcm16To16kFloat(ReadOnlySpan<byte> pcm24kMonoBytes)
    {
        int inputSamples = pcm24kMonoBytes.Length / 2;
        int outCount = (int)(((long)inputSamples * 2L) / 3L);
        if (outCount <= 0)
            return [];

        var output = new float[outCount];
        const float scale = Pcm16ToFloatScale;
        const float halfScale = scale * 0.5f;
        int pairCount = outCount / 2;

        int srcIdx = 0;
        int dstIdx = 0;
        for (int p = 0; p < pairCount; p++)
        {
            short s0 = BinaryPrimitives.ReadInt16LittleEndian(pcm24kMonoBytes.Slice(srcIdx * 2, 2));
            short s1 = BinaryPrimitives.ReadInt16LittleEndian(pcm24kMonoBytes.Slice((srcIdx + 1) * 2, 2));
            short s2 = BinaryPrimitives.ReadInt16LittleEndian(pcm24kMonoBytes.Slice((srcIdx + 2) * 2, 2));
            output[dstIdx] = s0 * scale;
            output[dstIdx + 1] = ((int)s1 + (int)s2) * halfScale;
            srcIdx += 3;
            dstIdx += 2;
        }

        if ((outCount & 1) == 1 && srcIdx < inputSamples)
        {
            short tail = BinaryPrimitives.ReadInt16LittleEndian(pcm24kMonoBytes.Slice(srcIdx * 2, 2));
            output[dstIdx] = tail * scale;
        }

        return output;
    }

    /// <summary>
    /// Clamps a normalized <c>[-1.0, 1.0]</c> sample (mapping <see cref="float.NaN"/> and infinities to <c>0.0</c>)
    /// and scales it to Kaldi int16 range (<c>[-32768.0, 32768.0]</c>) for CAM++ v2 preprocessor input (macOS PR #143).
    /// </summary>
    public static float ScalePreprocessorSample(float sample)
    {
        float clamped = float.IsFinite(sample) ? Math.Clamp(sample, -1.0f, 1.0f) : 0.0f;
        return clamped * PreprocessorWaveformScale;
    }

    /// <summary>
    /// Builds a fresh CAM++ v2 preprocessor <c>Float32 [clampedCount]</c> buffer from normalized 16 kHz audio,
    /// rejecting inputs shorter than <see cref="MinWaveformSamples"/> (400), retaining the trailing
    /// <see cref="MaxWaveformSamples"/> (60 s) when longer, and scaling samples by <see cref="PreprocessorWaveformScale"/>
    /// without mutating the caller's source buffer (macOS PR #143).
    /// </summary>
    public static float[]? BuildPreprocessorWaveform16k(ReadOnlySpan<float> waveform16k)
    {
        if (waveform16k.Length < MinWaveformSamples)
            return null;

        int clampedCount = Math.Min(waveform16k.Length, MaxWaveformSamples);
        int startOffset = waveform16k.Length - clampedCount;
        var scaled = new float[clampedCount];
        for (int i = 0; i < clampedCount; i++)
            scaled[i] = ScalePreprocessorSample(waveform16k[startOffset + i]);
        return scaled;
    }

    private static readonly double[] PoveyWindow400 = BuildPoveyWindow(KaldiFrameLengthSamples);
    private static readonly (int StartBin, int EndBin, double[] Weights)[] KaldiMelFilterbank80 = BuildKaldiMelFilterbank();
    private static readonly int[] FftBitReverse512 = BuildBitReverseTable(KaldiFftSize);

    private static double[] BuildPoveyWindow(int length)
    {
        var win = new double[length];
        double denom = length - 1;
        for (int i = 0; i < length; i++)
            win[i] = Math.Pow(0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / denom), 0.85);
        return win;
    }

    private static double HzToHtkMel(double freqHz) =>
        1127.0 * Math.Log(1.0 + freqHz / 700.0);

    private static (int StartBin, int EndBin, double[] Weights)[] BuildKaldiMelFilterbank()
    {
        const int numSpectrumBins = KaldiFftSize / 2 + 1; // 257
        double melLow = HzToHtkMel(KaldiLowFreqHz);
        double melHigh = HzToHtkMel(KaldiHighFreqHz);
        double melDelta = (melHigh - melLow) / (MelBinCount + 1);
        double fftBinWidth = (double)SampleRate16k / KaldiFftSize;

        var bank = new (int StartBin, int EndBin, double[] Weights)[MelBinCount];
        for (int b = 0; b < MelBinCount; b++)
        {
            double leftMel = melLow + b * melDelta;
            double centerMel = melLow + (b + 1) * melDelta;
            double rightMel = melLow + (b + 2) * melDelta;
            double upDenom = centerMel - leftMel;
            double downDenom = rightMel - centerMel;

            int first = -1;
            int last = -1;
            var full = new double[numSpectrumBins];
            for (int k = 0; k < numSpectrumBins; k++)
            {
                double mel = HzToHtkMel(fftBinWidth * k);
                double up = (mel - leftMel) / upDenom;
                double down = (rightMel - mel) / downDenom;
                double w = Math.Max(0.0, Math.Min(up, down));
                if (w > 0.0)
                {
                    full[k] = w;
                    if (first < 0) first = k;
                    last = k;
                }
            }

            if (first < 0)
            {
                bank[b] = (0, -1, []);
            }
            else
            {
                int count = last - first + 1;
                var compact = new double[count];
                Array.Copy(full, first, compact, 0, count);
                bank[b] = (first, last, compact);
            }
        }
        return bank;
    }

    private static int[] BuildBitReverseTable(int n)
    {
        var table = new int[n];
        int j = 0;
        for (int i = 1; i < n; i++)
        {
            int bit = n >> 1;
            while ((j & bit) != 0)
            {
                j ^= bit;
                bit >>= 1;
            }
            j ^= bit;
            table[i] = j;
        }
        return table;
    }

    private static void ComputePowerSpectrum512(double[] re, double[] im, double[] powerOut)
    {
        const int n = KaldiFftSize;
        for (int i = 0; i < n; i++)
        {
            int rev = FftBitReverse512[i];
            if (i < rev)
                (re[i], re[rev]) = (re[rev], re[i]);
            im[i] = 0.0;
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wlenRe = Math.Cos(ang);
            double wlenIm = Math.Sin(ang);
            int half = len >> 1;
            for (int i = 0; i < n; i += len)
            {
                double wRe = 1.0;
                double wIm = 0.0;
                for (int k = 0; k < half; k++)
                {
                    int idxA = i + k;
                    int idxB = idxA + half;
                    double uRe = re[idxA];
                    double uIm = im[idxA];
                    double vRe = re[idxB] * wRe - im[idxB] * wIm;
                    double vIm = re[idxB] * wIm + im[idxB] * wRe;
                    re[idxA] = uRe + vRe;
                    im[idxA] = uIm + vIm;
                    re[idxB] = uRe - vRe;
                    im[idxB] = uIm - vIm;
                    double nextRe = wRe * wlenRe - wIm * wlenIm;
                    wIm = wRe * wlenIm + wIm * wlenRe;
                    wRe = nextRe;
                }
            }
        }

        const int spectrumBins = n / 2 + 1;
        for (int k = 0; k < spectrumBins; k++)
            powerOut[k] = re[k] * re[k] + im[k] * im[k];
    }

    /// <summary>
    /// Extracts raw Kaldi-compatible 80-bin log-Mel filterbank features (<c>[T, 80]</c> row-major) from
    /// 16 kHz normalized mono audio in <c>[-1.0, 1.0]</c>, matching FunASR / 3D-Speaker CAM++ v2
    /// (<c>snip_edges=true</c>, 400-sample frame / 160-sample shift, int16 <c>*32768</c> scale, per-frame DC
    /// removal, preemphasis <c>0.97</c>, Povey window <c>0.85</c>, 512-point double-precision FFT power spectrum,
    /// 80 HTK Mel bins 20–8000 Hz, <c>FLT_EPSILON</c> log floor). Rejects clips with <c>&lt; 32</c> frames
    /// without zero-padding.
    /// </summary>
    public static float[]? ExtractKaldiFbank80(ReadOnlySpan<float> waveform16k, out int frameCount)
    {
        frameCount = 0;
        if (waveform16k.Length < KaldiFrameLengthSamples)
            return null;

        int checkLen = Math.Min(waveform16k.Length, MaxWaveformSamples);
        int checkStart = waveform16k.Length - checkLen;
        for (int i = 0; i < checkLen; i++)
        {
            if (!float.IsFinite(waveform16k[checkStart + i]))
                return null;
        }

        float[]? scaled = BuildPreprocessorWaveform16k(waveform16k);
        if (scaled is null || scaled.Length < KaldiFrameLengthSamples)
            return null;

        int rawFrames = 1 + (scaled.Length - KaldiFrameLengthSamples) / KaldiFrameShiftSamples;
        if (rawFrames < MinFeatureFrames)
            return null;

        int activeFrames = Math.Min(rawFrames, MaxFeatureFrames);
        var features = new float[activeFrames * MelBinCount];
        var fftRe = new double[KaldiFftSize];
        var fftIm = new double[KaldiFftSize];
        var power = new double[KaldiFftSize / 2 + 1];
        const double preemph = KaldiPreemphasisCoefficient;
        const double oneMinusPreemph = 1.0 - preemph;
        const double logFloor = KaldiFbankLogEpsilon;

        for (int f = 0; f < activeFrames; f++)
        {
            int offset = f * KaldiFrameShiftSamples;
            double sum = 0.0;
            for (int i = 0; i < KaldiFrameLengthSamples; i++)
                sum += scaled[offset + i];
            double mean = sum / KaldiFrameLengthSamples;

            double prev = scaled[offset] - mean;
            fftRe[0] = prev * oneMinusPreemph * PoveyWindow400[0];
            for (int i = 1; i < KaldiFrameLengthSamples; i++)
            {
                double cur = scaled[offset + i] - mean;
                fftRe[i] = (cur - preemph * prev) * PoveyWindow400[i];
                prev = cur;
            }
            Array.Clear(fftRe, KaldiFrameLengthSamples, KaldiFftSize - KaldiFrameLengthSamples);

            ComputePowerSpectrum512(fftRe, fftIm, power);

            int rowOffset = f * MelBinCount;
            for (int b = 0; b < MelBinCount; b++)
            {
                var (startBin, endBin, weights) = KaldiMelFilterbank80[b];
                double energy = 0.0;
                for (int k = startBin; k <= endBin; k++)
                    energy += weights[k - startBin] * power[k];
                features[rowOffset + b] = (float)Math.Log(energy > logFloor ? energy : logFloor);
            }
        }

        frameCount = activeFrames;
        return features;
    }

    /// <summary>
    /// Extracts per-utterance mean-normalized Kaldi 80-bin Fbank features (<c>[T, 80]</c>) ready for CAM++ v2 ONNX input.
    /// </summary>
    public static float[]? ExtractMeanNormalizedKaldiFbank80(ReadOnlySpan<float> waveform16k, out int frameCount)
    {
        float[]? raw = ExtractKaldiFbank80(waveform16k, out frameCount);
        if (raw is null || frameCount < MinFeatureFrames)
        {
            frameCount = 0;
            return null;
        }
        float[]? norm = MeanNormalizeFbank(raw, frameCount, MelBinCount);
        if (norm is null)
            frameCount = 0;
        return norm;
    }

    /// <summary>
    /// Applies host-side per-utterance fbank mean normalization across <c>0..activeFrames</c> for each mel bin,
    /// clamping <paramref name="frameCount"/> to <c>[32, 5998]</c> and returning <c>null</c> when too short,
    /// undersized, or containing any non-finite value.
    /// </summary>
    public static float[]? MeanNormalizeFbank(
        ReadOnlySpan<float> features,
        int frameCount,
        int melBins = MelBinCount)
    {
        if (frameCount < MinFeatureFrames || melBins <= 0)
            return null;

        int activeFrames = Math.Min(frameCount, MaxFeatureFrames);
        long requiredLong = (long)activeFrames * melBins;
        if (requiredLong > int.MaxValue || features.Length < requiredLong)
            return null;

        int requiredCount = (int)requiredLong;
        var sums = new double[melBins];
        for (int t = 0; t < activeFrames; t++)
        {
            int rowOffset = t * melBins;
            for (int b = 0; b < melBins; b++)
            {
                float value = features[rowOffset + b];
                if (!float.IsFinite(value))
                    return null;
                sums[b] += value;
            }
        }

        double invFrames = 1.0 / activeFrames;
        var means = new float[melBins];
        for (int b = 0; b < melBins; b++)
            means[b] = (float)(sums[b] * invFrames);

        var normalized = new float[requiredCount];
        for (int t = 0; t < activeFrames; t++)
        {
            int rowOffset = t * melBins;
            for (int b = 0; b < melBins; b++)
                normalized[rowOffset + b] = features[rowOffset + b] - means[b];
        }
        return normalized;
    }

    /// <summary>
    /// L2-normalizes a vector using <see cref="double"/> norm accumulation.
    /// Returns <c>null</c> when empty, containing non-finite values, or having norm <c>&lt;= 1e-12</c>.
    /// </summary>
    public static float[]? L2Normalize(ReadOnlySpan<float> vector)
    {
        if (vector.IsEmpty)
            return null;

        double sumSquares = 0.0;
        for (int i = 0; i < vector.Length; i++)
        {
            float value = vector[i];
            if (!float.IsFinite(value))
                return null;
            double d = value;
            sumSquares += d * d;
        }

        double norm = Math.Sqrt(sumSquares);
        if (!double.IsFinite(norm) || norm <= 1e-12)
            return null;

        float invNorm = (float)(1.0 / norm);
        var result = new float[vector.Length];
        for (int i = 0; i < vector.Length; i++)
            result[i] = vector[i] * invNorm;
        return result;
    }

    /// <summary>
    /// Computes cosine similarity in <c>[-1, 1]</c> between two equal-length vectors using <see cref="double"/>
    /// accumulation and checking individual vector norms separately (<c>&gt; 1e-12</c>).
    /// Returns <c>0</c> on dimension mismatch, non-finite elements, or near-zero norm.
    /// </summary>
    public static float CosineSimilarity(ReadOnlySpan<float> lhs, ReadOnlySpan<float> rhs)
    {
        if (lhs.IsEmpty || lhs.Length != rhs.Length)
            return 0.0f;

        double dot = 0.0;
        double normSqA = 0.0;
        double normSqB = 0.0;
        for (int i = 0; i < lhs.Length; i++)
        {
            double a = lhs[i];
            double b = rhs[i];
            if (!double.IsFinite(a) || !double.IsFinite(b))
                return 0.0f;
            dot += a * b;
            normSqA += a * a;
            normSqB += b * b;
        }

        double magA = Math.Sqrt(normSqA);
        double magB = Math.Sqrt(normSqB);
        if (!double.IsFinite(magA) || !double.IsFinite(magB) || magA <= 1e-12 || magB <= 1e-12)
            return 0.0f;

        double raw = (dot / magA) / magB;
        if (!double.IsFinite(raw))
            return 0.0f;

        return (float)Math.Clamp(raw, -1.0, 1.0);
    }

    /// <summary>
    /// Computes the L2-normalized element-wise mean of one or more equal-dimension finite embeddings.
    /// </summary>
    public static float[]? AverageEmbeddings(IReadOnlyList<float[]> embeddings)
    {
        if (embeddings is null || embeddings.Count == 0)
            return null;

        float[]? firstValid = null;
        int dim = 0;
        double[]? accum = null;
        int validCount = 0;

        for (int e = 0; e < embeddings.Count; e++)
        {
            float[]? emb = embeddings[e];
            if (emb is null || emb.Length == 0)
                continue;
            if (accum is null)
            {
                dim = emb.Length;
                accum = new double[dim];
            }
            else if (emb.Length != dim)
            {
                continue;
            }

            bool allFinite = true;
            for (int i = 0; i < dim; i++)
            {
                if (!float.IsFinite(emb[i]))
                {
                    allFinite = false;
                    break;
                }
            }
            if (!allFinite)
                continue;

            firstValid ??= emb;
            for (int i = 0; i < dim; i++)
                accum[i] += emb[i];
            validCount++;
        }

        if (validCount == 0 || accum is null || firstValid is null)
            return null;

        double inv = 1.0 / validCount;
        var mean = new float[dim];
        for (int i = 0; i < dim; i++)
            mean[i] = (float)(accum[i] * inv);

        return L2Normalize(mean) ?? L2Normalize(firstValid);
    }
}

/// <summary>
/// Injectable backend abstraction for on-device CAM++ speaker embedding inference.
/// Public input contract is strictly 16 kHz mono normalized <see cref="float"/> audio in <c>[-1.0, 1.0]</c>;
/// any backend requiring Kaldi int16 scale MUST apply <see cref="SpeakerEmbeddingMath.BuildPreprocessorWaveform16k"/>
/// internally without mutating caller buffers.
/// </summary>
public interface ISpeakerEmbeddingBackend
{
    /// <summary>
    /// Fast, non-blocking availability probe; MUST NOT block on model compilation or active inference.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Extracts a 192-d speaker embedding from 16 kHz mono normalized <see cref="float"/> audio in <c>[-1.0, 1.0]</c>,
    /// returning <c>null</c> when unavailable, too short, or inference fails.
    /// </summary>
    float[]? ExtractEmbedding(ReadOnlySpan<float> waveform16k);
}

/// <summary>
/// Safe-degradation default backend used when on-device CAM++ model weights/runtime are absent or disabled.
/// </summary>
public sealed class UnavailableSpeakerEmbeddingBackend : ISpeakerEmbeddingBackend
{
    public static UnavailableSpeakerEmbeddingBackend Instance { get; } = new();

    public bool IsAvailable => false;

    public float[]? ExtractEmbedding(ReadOnlySpan<float> waveform16k) => null;
}

/// <summary>
/// Deterministic closure-backed <see cref="ISpeakerEmbeddingBackend"/> for unit tests and custom providers.
/// </summary>
public sealed class ClosureSpeakerEmbeddingBackend : ISpeakerEmbeddingBackend
{
    private readonly Func<float[], float[]?> _extractor;

    public ClosureSpeakerEmbeddingBackend(
        Func<float[], float[]?> extractor,
        bool isAvailable = true)
    {
        _extractor = extractor ?? throw new ArgumentNullException(nameof(extractor));
        IsAvailable = isAvailable;
    }

    public bool IsAvailable { get; }

    public float[]? ExtractEmbedding(ReadOnlySpan<float> waveform16k)
    {
        if (!IsAvailable)
            return null;
        return _extractor(waveform16k.ToArray());
    }
}

/// <summary>
/// Pure directory resolution helper for future Windows on-device CAM++ model assets.
/// Never downloads weights or launches external processes.
/// </summary>
public static class SpeakerModelPaths
{
    public static IReadOnlyList<string> ResolveCandidateModelDirectories(
        Func<string, string?>? envReader = null,
        string? localAppDataDir = null,
        string? userProfileDir = null)
    {
        var dirs = new List<string>(3);

        string? explicitDir = SkydiveEnvConfig.ResolveSpeakerEmbeddingModelsDir(envReader);
        if (!string.IsNullOrWhiteSpace(explicitDir))
            AddUnique(dirs, explicitDir);

        string localAppData = string.IsNullOrWhiteSpace(localAppDataDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataDir;
        if (!string.IsNullOrWhiteSpace(localAppData))
            AddUnique(dirs, Path.Combine(localAppData, "CopilotSkydive", "models"));

        string profile = string.IsNullOrWhiteSpace(userProfileDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userProfileDir;
        if (!string.IsNullOrWhiteSpace(profile))
            AddUnique(dirs, Path.Combine(profile, ".copilot-skydive", "models"));

        return dirs;
    }

    /// <summary>
    /// Resolves the first existing canonical single-file CAM++ ONNX model across candidate model directories,
    /// rejecting relative explicit directory overrides and path traversal. Never downloads files.
    /// </summary>
    public static string? ResolveInstalledCanonicalOnnxModelPath(
        Func<string, string?>? envReader = null,
        string? localAppDataDir = null,
        string? userProfileDir = null)
    {
        var dirs = new List<string>(3);

        string? explicitDir = SkydiveEnvConfig.ResolveSpeakerEmbeddingModelsDir(envReader);
        if (!string.IsNullOrWhiteSpace(explicitDir) && Path.IsPathFullyQualified(explicitDir))
            AddUnique(dirs, explicitDir);

        string localAppData = string.IsNullOrWhiteSpace(localAppDataDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataDir;
        if (!string.IsNullOrWhiteSpace(localAppData) && Path.IsPathFullyQualified(localAppData))
            AddUnique(dirs, Path.Combine(localAppData, "CopilotSkydive", "models"));

        string profile = string.IsNullOrWhiteSpace(userProfileDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userProfileDir;
        if (!string.IsNullOrWhiteSpace(profile) && Path.IsPathFullyQualified(profile))
            AddUnique(dirs, Path.Combine(profile, ".copilot-skydive", "models"));

        for (int i = 0; i < dirs.Count; i++)
        {
            string candidate = Path.Combine(dirs[i], SpeakerEmbeddingMath.CanonicalOnnxModelFileName);
            try
            {
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
                // Ignore inaccessible paths.
            }
        }
        return null;
    }

    /// <summary>
    /// Computes SHA-256 of <paramref name="filePath"/> and compares it in constant time against
    /// <paramref name="expectedHexSha256"/>. Returns <c>false</c> on I/O errors or digest mismatch.
    /// </summary>
    public static bool VerifyFileSha256(string filePath, string expectedHexSha256) =>
        !string.IsNullOrWhiteSpace(expectedHexSha256) &&
        TryReadVerifiedBytes(filePath, expectedHexSha256) is not null;

    /// <summary>
    /// P1 #1: Reads <paramref name="filePath"/> ONCE (bounded to <paramref name="maxBytes"/>), verifies SHA-256
    /// against that exact in-memory buffer when <paramref name="expectedHexSha256"/> is specified, and returns
    /// the verified <c>byte[]</c> for direct in-memory <c>CreateSessionFromArray</c> loading (zero file-swap TOCTOU!).
    /// </summary>
    public static byte[]? TryReadVerifiedBytes(
        string filePath,
        string? expectedHexSha256,
        long maxBytes = 64L * 1024 * 1024)
    {
        if (string.IsNullOrWhiteSpace(filePath) || maxBytes <= 0)
            return null;
        try
        {
            if (!File.Exists(filePath))
                return null;
            using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!fs.CanSeek || fs.Length <= 0 || fs.Length > maxBytes)
                return null;

            int length = checked((int)fs.Length);
            var buffer = new byte[length];
            int totalRead = 0;
            while (totalRead < length)
            {
                int n = fs.Read(buffer, totalRead, length - totalRead);
                if (n <= 0)
                    return null;
                totalRead += n;
            }
            // Reject if file grew concurrently beyond the expected length.
            if (fs.ReadByte() != -1)
                return null;

            if (!string.IsNullOrWhiteSpace(expectedHexSha256))
            {
                byte[] expected = Convert.FromHexString(expectedHexSha256.Trim());
                byte[] actual = SHA256.HashData(buffer);
                if (actual.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(actual, expected))
                    return null;
            }

            return buffer;
        }
        catch
        {
            return null;
        }
    }

    private static void AddUnique(List<string> list, string candidate)
    {
        try
        {
            string full = Path.GetFullPath(candidate);
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i], full, StringComparison.OrdinalIgnoreCase))
                    return;
            }
            list.Add(full);
        }
        catch
        {
            // Ignore malformed paths.
        }
    }
}

/// <summary>
/// Acoustic proximity classification derived dynamically from voiced SNR and direct-to-reverberant proxy.
/// </summary>
public enum AcousticProximityBand
{
    Unknown = 0,
    Near = 1,
    Mid = 2,
    Far = 3
}

public static class AcousticProximityBandExtensions
{
    public static string ToWireValue(this AcousticProximityBand band) => band switch
    {
        AcousticProximityBand.Near => "near",
        AcousticProximityBand.Mid => "mid",
        AcousticProximityBand.Far => "far",
        _ => "unknown"
    };
}

/// <summary>
/// Dynamic near-field proximity metrics computed relative to the rolling ambient noise floor.
/// </summary>
public readonly record struct AcousticProximityMetrics(
    double SnrDb,
    double SpeechRms,
    double NoiseFloorRms,
    double DrrProxyDb,
    AcousticProximityBand Proximity)
{
    public static AcousticProximityMetrics Unknown { get; } = new(0.0, 0.0, 0.0, 0.0, AcousticProximityBand.Unknown);
}

/// <summary>
/// Thread-safe rolling ambient noise-floor tracker and dynamic near-field proximity estimator (macOS PR #136).
/// Scales naturally across quiet rooms, typical desks, and noisy offices without hardcoded flat speech RMS thresholds.
/// </summary>
public sealed class AcousticProximityEstimator
{
    public sealed record Configuration
    {
        public const double DefaultInitialNoiseFloorRms = 0.002;
        public const double DefaultMidMinSnrDb = 8.0;

        public double NoiseFloorDownAlpha { get; init; }
        public double NoiseFloorUpAlpha { get; init; }
        public double InitialNoiseFloorRms { get; init; }
        public double MinNumericFloorRms { get; init; }
        public double NearMinSnrDb { get; init; }
        public double NearStrongSnrDb { get; init; }
        public double NearMinDrrProxyDb { get; init; }
        public double MidMinSnrDb { get; init; }
        public double MidMinDrrProxyDb { get; init; }

        public static Configuration Default { get; } = new();

        public Configuration(
            double noiseFloorDownAlpha = 0.20,
            double noiseFloorUpAlpha = 0.04,
            double initialNoiseFloorRms = DefaultInitialNoiseFloorRms,
            double minNumericFloorRms = 1e-5,
            double nearMinSnrDb = 15.0,
            double nearStrongSnrDb = 22.0,
            double nearMinDrrProxyDb = 4.0,
            double midMinSnrDb = DefaultMidMinSnrDb,
            double midMinDrrProxyDb = 2.0)
        {
            double safeMinFloor = double.IsFinite(minNumericFloorRms) ? Math.Clamp(minNumericFloorRms, 1e-7, 1.0) : 1e-5;
            MinNumericFloorRms = safeMinFloor;
            NoiseFloorDownAlpha = double.IsFinite(noiseFloorDownAlpha) ? Math.Clamp(noiseFloorDownAlpha, 0.01, 1.0) : 0.20;
            NoiseFloorUpAlpha = double.IsFinite(noiseFloorUpAlpha) ? Math.Clamp(noiseFloorUpAlpha, 0.005, 1.0) : 0.04;
            InitialNoiseFloorRms = double.IsFinite(initialNoiseFloorRms) ? Math.Clamp(initialNoiseFloorRms, safeMinFloor, 1.0) : Math.Clamp(0.002, safeMinFloor, 1.0);
            NearMinSnrDb = double.IsFinite(nearMinSnrDb) ? nearMinSnrDb : 15.0;
            NearStrongSnrDb = double.IsFinite(nearStrongSnrDb) ? nearStrongSnrDb : 22.0;
            NearMinDrrProxyDb = double.IsFinite(nearMinDrrProxyDb) ? nearMinDrrProxyDb : 4.0;
            MidMinSnrDb = double.IsFinite(midMinSnrDb) ? midMinSnrDb : 8.0;
            MidMinDrrProxyDb = double.IsFinite(midMinDrrProxyDb) ? midMinDrrProxyDb : 2.0;
        }
    }

    private readonly object _gate = new();
    private double _rollingNoiseFloorRms;
    private bool _hasObservedAmbient;

    public AcousticProximityEstimator(Configuration? configuration = null)
    {
        Config = configuration ?? Configuration.Default;
        _rollingNoiseFloorRms = Config.InitialNoiseFloorRms;
    }

    public Configuration Config { get; }

    public double CurrentNoiseFloorRms
    {
        get
        {
            lock (_gate)
                return _rollingNoiseFloorRms;
        }
    }

    public void ObserveAmbientFrame(double rms)
    {
        if (!double.IsFinite(rms) || rms < 0.0)
            return;

        double safeMinFloor = double.IsFinite(Config.MinNumericFloorRms)
            ? Math.Clamp(Config.MinNumericFloorRms, 1e-7, 1.0)
            : 1e-5;
        double clamped = Math.Clamp(rms, safeMinFloor, 1.0);
        lock (_gate)
        {
            if (!_hasObservedAmbient)
            {
                _rollingNoiseFloorRms = clamped;
                _hasObservedAmbient = true;
                return;
            }

            double alpha = clamped < _rollingNoiseFloorRms
                ? Config.NoiseFloorDownAlpha
                : Config.NoiseFloorUpAlpha;
            _rollingNoiseFloorRms = (1.0 - alpha) * _rollingNoiseFloorRms + alpha * clamped;
        }
    }

    public void ObserveAmbientWaveform16k(ReadOnlySpan<float> samples)
    {
        double? rms = ComputeRms(samples);
        if (rms.HasValue)
            ObserveAmbientFrame(rms.Value);
    }

    public void ObserveAmbientPcm24k(ReadOnlySpan<short> pcm24kMono)
    {
        if (pcm24kMono.IsEmpty)
            return;

        double sumSq = 0.0;
        const double scale = 1.0 / 32_768.0;
        for (int i = 0; i < pcm24kMono.Length; i++)
        {
            double v = pcm24kMono[i] * scale;
            sumSq += v * v;
        }
        ObserveAmbientFrame(Math.Sqrt(sumSq / pcm24kMono.Length));
    }

    public void ObserveAmbientPcm24k(ReadOnlySpan<byte> pcm24kMonoBytes)
    {
        int sampleCount = pcm24kMonoBytes.Length / 2;
        if (sampleCount <= 0)
            return;

        double sumSq = 0.0;
        const double scale = 1.0 / 32_768.0;
        for (int i = 0; i < sampleCount; i++)
        {
            double v = BinaryPrimitives.ReadInt16LittleEndian(pcm24kMonoBytes.Slice(i * 2, 2)) * scale;
            sumSq += v * v;
        }
        ObserveAmbientFrame(Math.Sqrt(sumSq / sampleCount));
    }

    /// <summary>Resets the rolling noise floor tracker back to its uncalibrated state (e.g. on device switch).</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _rollingNoiseFloorRms = Config.InitialNoiseFloorRms;
            _hasObservedAmbient = false;
        }
    }

    public AcousticProximityMetrics Estimate(
        ReadOnlySpan<float> voicedWaveform16k,
        double? noiseFloorRmsOverride = null)
    {
        double floor = noiseFloorRmsOverride ?? CurrentNoiseFloorRms;
        return ComputeMetrics(voicedWaveform16k, floor, Config);
    }

    public AcousticProximityMetrics EstimatePcm24k(
        ReadOnlySpan<short> voicedPcm24k,
        double? noiseFloorRmsOverride = null)
    {
        float[] waveform16k = SpeakerEmbeddingMath.Resample24kPcm16To16kFloat(voicedPcm24k);
        return Estimate(waveform16k, noiseFloorRmsOverride);
    }

    public AcousticProximityMetrics EstimatePcm24k(
        ReadOnlySpan<byte> voicedPcm24kBytes,
        double? noiseFloorRmsOverride = null)
    {
        float[] waveform16k = SpeakerEmbeddingMath.Resample24kPcm16To16kFloat(voicedPcm24kBytes);
        return Estimate(waveform16k, noiseFloorRmsOverride);
    }

    /// <summary>
    /// Stateless dynamic SNR, direct-to-reverberant ratio proxy (<c>DrrProxyDb</c>), and proximity band
    /// computation on normalized 16 kHz <see cref="float"/> audio in <c>[-1.0, 1.0]</c> (20 ms = 320-sample frames).
    /// </summary>
    public static AcousticProximityMetrics ComputeMetrics(
        ReadOnlySpan<float> voicedWaveform16k,
        double noiseFloorRms,
        Configuration? configuration = null)
    {
        Configuration cfg = configuration ?? Configuration.Default;
        const int frameSamples = 320; // 20 ms @ 16 kHz
        if (voicedWaveform16k.Length < frameSamples || !double.IsFinite(noiseFloorRms) || noiseFloorRms < 0.0)
            return AcousticProximityMetrics.Unknown;

        double safeMinFloor = double.IsFinite(cfg.MinNumericFloorRms)
            ? Math.Clamp(cfg.MinNumericFloorRms, 1e-7, 1.0)
            : 1e-5;
        double effectiveFloor = Math.Max(safeMinFloor, noiseFloorRms);
        double floorEnergy = effectiveFloor * effectiveFloor;

        int frameCount = voicedWaveform16k.Length / frameSamples;
        var frameEnergies = new double[frameCount];
        double totalEnergy = 0.0;
        double totalHighEnergy = 0.0;
        double totalLowEnergy = 0.0;
        double prevSample = 0.0;

        for (int f = 0; f < frameCount; f++)
        {
            int start = f * frameSamples;
            double e = 0.0;
            for (int i = start; i < start + frameSamples; i++)
            {
                double raw = voicedWaveform16k[i];
                double x = double.IsFinite(raw) ? raw : 0.0;
                e += x * x;

                double hp = x - prevSample;
                double lp = 0.5 * (x + prevSample);
                totalHighEnergy += hp * hp;
                totalLowEnergy += lp * lp;
                prevSample = x;
            }

            double meanE = e / frameSamples;
            frameEnergies[f] = meanE;
            totalEnergy += meanE;
        }

        double overallMeanEnergy = totalEnergy / frameCount;
        double speechRms = Math.Sqrt(overallMeanEnergy);
        if (!double.IsFinite(speechRms) || speechRms <= 1e-6)
            return AcousticProximityMetrics.Unknown;

        Array.Sort(frameEnergies);
        int upperHalfStart = frameCount / 2;
        int upperCount = Math.Max(1, frameCount - upperHalfStart);
        double upperSum = 0.0;
        for (int i = upperHalfStart; i < frameCount; i++)
            upperSum += frameEnergies[i];

        double activeSpeechRms = Math.Sqrt(upperSum / upperCount);
        double snrDb = 20.0 * Math.Log10(Math.Max(activeSpeechRms, 1e-9) / effectiveFloor);

        int p90Idx = Math.Clamp((int)((frameCount - 1) * 0.90), 0, frameCount - 1);
        int p15Idx = Math.Clamp((int)((frameCount - 1) * 0.15), 0, frameCount - 1);
        double p90Energy = Math.Max(frameEnergies[p90Idx], 1e-12);
        double p15Energy = Math.Max(frameEnergies[p15Idx], 1e-12);

        double diffuseEnergy = Math.Max(floorEnergy, 0.25 * p15Energy + 0.75 * floorEnergy);
        double envelopeDirectDb = 10.0 * Math.Log10(p90Energy / diffuseEnergy);

        double spectralRatioDb = 10.0 * Math.Log10(Math.Max(totalHighEnergy, 1e-12) / Math.Max(totalLowEnergy, 1e-12));
        double spectralClarityAdjDb = Math.Clamp((spectralRatioDb + 6.0) * 0.25, -3.0, 3.0);
        double drrProxyDb = envelopeDirectDb + spectralClarityAdjDb;

        AcousticProximityBand proximity;
        if ((snrDb >= cfg.NearMinSnrDb && drrProxyDb >= cfg.NearMinDrrProxyDb) || snrDb >= cfg.NearStrongSnrDb)
            proximity = AcousticProximityBand.Near;
        else if (snrDb >= cfg.MidMinSnrDb && drrProxyDb >= cfg.MidMinDrrProxyDb)
            proximity = AcousticProximityBand.Mid;
        else
            proximity = AcousticProximityBand.Far;

        return new AcousticProximityMetrics(
            SnrDb: snrDb,
            SpeechRms: activeSpeechRms,
            NoiseFloorRms: effectiveFloor,
            DrrProxyDb: drrProxyDb,
            Proximity: proximity);
    }

    private static double? ComputeRms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
            return null;

        double sumSq = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            float s = samples[i];
            if (!float.IsFinite(s))
                return null;
            double d = s;
            sumSq += d * d;
        }
        return Math.Sqrt(sumSq / samples.Length);
    }
}

/// <summary>
/// Result of utterance speaker embedding extraction and sliding-window speaker-change / overlap detection.
/// </summary>
public sealed class SpeakerWindowAnalysis
{
    private readonly float[] _primaryEmbedding;

    public SpeakerWindowAnalysis(
        float[] primaryEmbedding,
        int windowCount,
        int? expectedWindowCount = null,
        bool hasCompleteWindowCoverage = true,
        float? minAdjacentCosine = null,
        bool isMixedSpeaker = false,
        int voicedDurationMs = 0,
        bool hasVerifiedVoicedDuration = true,
        int? audioDurationMs = null,
        double inferenceMs = 0.0)
    {
        ArgumentNullException.ThrowIfNull(primaryEmbedding);
        _primaryEmbedding = (float[])primaryEmbedding.Clone();
        WindowCount = Math.Max(0, windowCount);
        ExpectedWindowCount = expectedWindowCount.HasValue
            ? Math.Max(0, expectedWindowCount.Value)
            : WindowCount;
        int rawVoiced = Math.Max(0, voicedDurationMs);
        AudioDurationMs = Math.Max(0, audioDurationMs ?? rawVoiced);
        // Verified VAD speech duration can never exceed actual analyzed audio duration.
        VoicedDurationMs = Math.Min(rawVoiced, AudioDurationMs);
        HasVerifiedVoicedDuration = hasVerifiedVoicedDuration && rawVoiced <= AudioDurationMs;
        // Coverage is complete ONLY when explicitly true AND positive actual == expected window counts.
        HasCompleteWindowCoverage = hasCompleteWindowCoverage &&
                                    WindowCount > 0 &&
                                    ExpectedWindowCount > 0 &&
                                    WindowCount == ExpectedWindowCount;
        MinAdjacentCosine = minAdjacentCosine;
        IsMixedSpeaker = isMixedSpeaker;
        InferenceMs = double.IsFinite(inferenceMs) ? Math.Max(0.0, inferenceMs) : 0.0;
    }

    public float[] PrimaryEmbedding => (float[])_primaryEmbedding.Clone();
    internal ReadOnlySpan<float> PrimaryEmbeddingSpan => _primaryEmbedding;
    public int WindowCount { get; }
    public int ExpectedWindowCount { get; }
    public bool HasCompleteWindowCoverage { get; }
    public float? MinAdjacentCosine { get; }
    public bool IsMixedSpeaker { get; }
    public bool OverlapDetected => IsMixedSpeaker;
    public int VoicedDurationMs { get; }
    public bool HasVerifiedVoicedDuration { get; }
    public int AudioDurationMs { get; }
    public double InferenceMs { get; }
}

/// <summary>
/// Thread-safe on-device speaker embedding engine with injectable backend, graceful unavailable degradation,
/// non-blocking <see cref="IsAvailable"/>, sliding-window overlap detection (<c>&gt;= 2000 ms</c>, 1.5 s / 0.75 s / 0.35 s tail),
/// and dedicated serialized background async execution so audio capture never stalls (macOS PR #136 + PR #143).
/// </summary>
public sealed class SpeakerEmbeddingEngine
{
    public sealed record Configuration
    {
        public const double DefaultWindowDurationSeconds = 1.5;
        public const double DefaultWindowStrideSeconds = 0.75;
        public const double DefaultMinTailCoverageSeconds = 0.35;
        public const double MaxWindowSeconds = 60.0;

        public int SlidingWindowActivationMs { get; init; }
        public double WindowDurationSeconds { get; init; }
        public double WindowStrideSeconds { get; init; }
        public double MinTailCoverageSeconds { get; init; }
        public float OverlapCosineThreshold { get; init; }

        public static Configuration Default { get; } = new();

        public Configuration(
            int slidingWindowActivationMs = 2_000,
            double windowDurationSeconds = DefaultWindowDurationSeconds,
            double windowStrideSeconds = DefaultWindowStrideSeconds,
            double minTailCoverageSeconds = DefaultMinTailCoverageSeconds,
            float overlapCosineThreshold = SkydiveEnvConfig.DefaultSpeakerOverlapCosineThreshold)
        {
            SlidingWindowActivationMs = Math.Max(500, slidingWindowActivationMs);
            double clampedWindow = ClampDurationSeconds(windowDurationSeconds, 0.5, MaxWindowSeconds, DefaultWindowDurationSeconds);
            WindowDurationSeconds = clampedWindow;
            // Enforce stride <= windowDuration so sliding windows never leave uncovered middle holes.
            WindowStrideSeconds = Math.Min(
                clampedWindow,
                ClampDurationSeconds(windowStrideSeconds, 0.1, MaxWindowSeconds, DefaultWindowStrideSeconds));
            MinTailCoverageSeconds = ClampDurationSeconds(minTailCoverageSeconds, 0.1, MaxWindowSeconds, DefaultMinTailCoverageSeconds);
            OverlapCosineThreshold = float.IsFinite(overlapCosineThreshold)
                ? Math.Clamp(overlapCosineThreshold, -1.0f, 1.0f)
                : SkydiveEnvConfig.DefaultSpeakerOverlapCosineThreshold;
        }

        public static Configuration FromEnv(Func<string, string?>? envReader = null) =>
            new(overlapCosineThreshold: SkydiveEnvConfig.ResolveSpeakerOverlapCosineThreshold(envReader));

        internal static double ClampDurationSeconds(double value, double min, double max, double fallback) =>
            double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
    }

    private readonly ISpeakerEmbeddingBackend _backend;
    private readonly object _inferenceLock = new();
    private readonly SerialWorkQueue _asyncQueue = new();

    public SpeakerEmbeddingEngine(
        ISpeakerEmbeddingBackend? backend = null,
        Configuration? configuration = null)
    {
        _backend = backend ?? UnavailableSpeakerEmbeddingBackend.Instance;
        Config = configuration ?? Configuration.Default;
    }

    public static SpeakerEmbeddingEngine FromEnv(
        Func<string, string?>? envReader = null,
        ISpeakerEmbeddingBackend? availableBackend = null)
    {
        Configuration cfg = Configuration.FromEnv(envReader);
        if (!SkydiveEnvConfig.ResolveSpeakerEmbeddingEnabled(envReader))
            return new SpeakerEmbeddingEngine(UnavailableSpeakerEmbeddingBackend.Instance, cfg);
        return new SpeakerEmbeddingEngine(availableBackend ?? UnavailableSpeakerEmbeddingBackend.Instance, cfg);
    }

    public Configuration Config { get; }

    /// <summary>
    /// Fast availability probe that NEVER acquires <c>_inferenceLock</c>, so UI or audio capture probes
    /// cannot stall on active embedding inference.
    /// </summary>
    public bool IsAvailable => _backend.IsAvailable;

    // Convenience math forwarders aligned with macOS PR #136 + PR #143.
    public static float PreprocessorWaveformScale => SpeakerEmbeddingMath.PreprocessorWaveformScale;
    public static float ScalePreprocessorSample(float sample) => SpeakerEmbeddingMath.ScalePreprocessorSample(sample);
    public static float CosineSimilarity(ReadOnlySpan<float> lhs, ReadOnlySpan<float> rhs) => SpeakerEmbeddingMath.CosineSimilarity(lhs, rhs);
    public static float[]? L2Normalize(ReadOnlySpan<float> vector) => SpeakerEmbeddingMath.L2Normalize(vector);
    public static float[]? MeanNormalizeFbank(ReadOnlySpan<float> features, int frameCount, int melBins = SpeakerEmbeddingMath.MelBinCount) =>
        SpeakerEmbeddingMath.MeanNormalizeFbank(features, frameCount, melBins);

    public float[]? ExtractEmbedding(ReadOnlySpan<float> waveform16k) =>
        ExtractEmbeddingCore(waveform16k, CancellationToken.None);

    private float[]? ExtractEmbeddingCore(ReadOnlySpan<float> waveform16k, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_backend.IsAvailable || waveform16k.Length < SpeakerEmbeddingMath.MinWaveformSamples)
            return null;

        lock (_inferenceLock)
        {
            // Re-check cancellation AFTER acquiring _inferenceLock so a request canceled while waiting
            // for an earlier synchronous inference never invokes the backend or stalls queued work.
            ct.ThrowIfCancellationRequested();
            float[]? raw = _backend.ExtractEmbedding(waveform16k);
            ct.ThrowIfCancellationRequested();
            if (raw is null || raw.Length != SpeakerEmbeddingMath.EmbeddingDimension)
                return null;
            return SpeakerEmbeddingMath.L2Normalize(raw);
        }
    }

    public float[]? ExtractEmbedding(ReadOnlySpan<short> pcm24kMono)
    {
        float[] waveform16k = SpeakerEmbeddingMath.Resample24kPcm16To16kFloat(pcm24kMono);
        return ExtractEmbedding(waveform16k);
    }

    public float[]? ExtractEmbedding(ReadOnlySpan<byte> pcm24kMonoBytes)
    {
        float[] waveform16k = SpeakerEmbeddingMath.Resample24kPcm16To16kFloat(pcm24kMonoBytes);
        return ExtractEmbedding(waveform16k);
    }

    /// <summary>
    /// Extracts utterance speaker embedding and, when active speech (or fallback defensive waveform length
    /// when <paramref name="voicedDurationMs"/> is omitted) reaches <c>SlidingWindowActivationMs</c> (2000 ms),
    /// runs overlapping 1.5 s windows (0.75 s stride + tail alignment) to detect multi-speaker overlap.
    /// When <paramref name="voicedDurationMs"/> is <c>null</c>, reports <c>VoicedDurationMs = 0</c> and
    /// <c>HasVerifiedVoicedDuration = false</c> so silence-padded buffers can never pass enrollment gates.
    /// </summary>
    public SpeakerWindowAnalysis? AnalyzeUtterance(
        ReadOnlySpan<float> waveform16k,
        int? voicedDurationMs = null) =>
        AnalyzeUtteranceCore(waveform16k, voicedDurationMs, CancellationToken.None);

    private SpeakerWindowAnalysis? AnalyzeUtteranceCore(
        ReadOnlySpan<float> waveform16k,
        int? voicedDurationMs,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_backend.IsAvailable || waveform16k.Length < SpeakerEmbeddingMath.MinWaveformSamples)
            return null;

        long startTimestamp = Stopwatch.GetTimestamp();
        int audioDurationMs = (int)Math.Round(waveform16k.Length * 1000.0 / SpeakerEmbeddingMath.SampleRate16k);
        // Active voiced duration can never legitimately exceed total waveform duration; reject inflated/negative claims.
        bool hasVerifiedVoicedDuration = voicedDurationMs.HasValue && voicedDurationMs.Value >= 0 && voicedDurationMs.Value <= audioDurationMs;
        int effectiveVoicedMs = hasVerifiedVoicedDuration
            ? voicedDurationMs!.Value
            : (voicedDurationMs.HasValue ? Math.Clamp(voicedDurationMs.Value, 0, audioDurationMs) : 0);
        int overlapCheckDurationMs = hasVerifiedVoicedDuration ? effectiveVoicedMs : audioDurationMs;

        double safeWindowSeconds = Configuration.ClampDurationSeconds(
            Config.WindowDurationSeconds, 0.5, Configuration.MaxWindowSeconds, Configuration.DefaultWindowDurationSeconds);
        double safeStrideSeconds = Math.Min(
            safeWindowSeconds,
            Configuration.ClampDurationSeconds(
                Config.WindowStrideSeconds, 0.1, Configuration.MaxWindowSeconds, Configuration.DefaultWindowStrideSeconds));
        double safeTailSeconds = Configuration.ClampDurationSeconds(
            Config.MinTailCoverageSeconds, 0.1, Configuration.MaxWindowSeconds, Configuration.DefaultMinTailCoverageSeconds);

        int windowSamples = Math.Max(
            SpeakerEmbeddingMath.MinWaveformSamples,
            (int)Math.Round(safeWindowSeconds * SpeakerEmbeddingMath.SampleRate16k));
        int strideSamples = Math.Clamp(
            (int)Math.Round(safeStrideSeconds * SpeakerEmbeddingMath.SampleRate16k),
            1,
            windowSamples);
        int minTailSamples = Math.Max(
            1,
            (int)Math.Round(safeTailSeconds * SpeakerEmbeddingMath.SampleRate16k));

        if (overlapCheckDurationMs < Config.SlidingWindowActivationMs || waveform16k.Length <= windowSamples)
        {
            ct.ThrowIfCancellationRequested();
            float[]? single = ExtractEmbeddingCore(waveform16k, ct);
            ct.ThrowIfCancellationRequested();
            if (single is null)
                return null;

            double elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            return new SpeakerWindowAnalysis(
                primaryEmbedding: single,
                windowCount: 1,
                expectedWindowCount: 1,
                hasCompleteWindowCoverage: true,
                minAdjacentCosine: null,
                isMixedSpeaker: false,
                voicedDurationMs: effectiveVoicedMs,
                hasVerifiedVoicedDuration: hasVerifiedVoicedDuration,
                audioDurationMs: audioDurationMs,
                inferenceMs: elapsedMs);
        }

        List<(int Start, int Length)> ranges = ComputeSlidingWindowRanges(
            waveform16k.Length,
            windowSamples,
            strideSamples,
            minTailSamples);

        var slottedEmbeddings = new float[]?[ranges.Count];
        var validEmbeddings = new List<float[]>(ranges.Count);

        lock (_inferenceLock)
        {
            for (int i = 0; i < ranges.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                (int start, int length) = ranges[i];
                ReadOnlySpan<float> slice = waveform16k.Slice(start, length);
                float[]? raw = _backend.ExtractEmbedding(slice);
                ct.ThrowIfCancellationRequested();
                if (raw is not null &&
                    raw.Length == SpeakerEmbeddingMath.EmbeddingDimension &&
                    SpeakerEmbeddingMath.L2Normalize(raw) is { } normalized)
                {
                    slottedEmbeddings[i] = normalized;
                    validEmbeddings.Add(normalized);
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        if (validEmbeddings.Count == 0)
            return null;

        bool hasCompleteCoverage = validEmbeddings.Count == ranges.Count;

        // Strictly compare adjacent slots (i, i + 1) — never bridge across a failed window.
        float? minAdjacent = null;
        for (int i = 0; i < slottedEmbeddings.Length - 1; i++)
        {
            float[]? left = slottedEmbeddings[i];
            float[]? right = slottedEmbeddings[i + 1];
            if (left is null || right is null)
                continue;

            float sim = SpeakerEmbeddingMath.CosineSimilarity(left, right);
            if (!minAdjacent.HasValue || sim < minAdjacent.Value)
                minAdjacent = sim;
        }

        float safeOverlapThreshold = float.IsFinite(Config.OverlapCosineThreshold)
            ? Math.Clamp(Config.OverlapCosineThreshold, -1.0f, 1.0f)
            : SkydiveEnvConfig.DefaultSpeakerOverlapCosineThreshold;
        bool isMixed = minAdjacent.HasValue && minAdjacent.Value < safeOverlapThreshold;

        float[]? primary = SpeakerEmbeddingMath.AverageEmbeddings(validEmbeddings);
        if (primary is null)
            return null;

        double totalMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
        return new SpeakerWindowAnalysis(
            primaryEmbedding: primary,
            windowCount: validEmbeddings.Count,
            expectedWindowCount: ranges.Count,
            hasCompleteWindowCoverage: hasCompleteCoverage,
            minAdjacentCosine: minAdjacent,
            isMixedSpeaker: isMixed,
            voicedDurationMs: effectiveVoicedMs,
            hasVerifiedVoicedDuration: hasVerifiedVoicedDuration,
            audioDurationMs: audioDurationMs,
            inferenceMs: totalMs);
    }

    public SpeakerWindowAnalysis? AnalyzeUtterance(ReadOnlySpan<short> pcm24kMono, int? voicedDurationMs = null)
    {
        float[] waveform16k = SpeakerEmbeddingMath.Resample24kPcm16To16kFloat(pcm24kMono);
        return AnalyzeUtterance(waveform16k, voicedDurationMs);
    }

    public SpeakerWindowAnalysis? AnalyzeUtterance(ReadOnlySpan<byte> pcm24kMonoBytes, int? voicedDurationMs = null)
    {
        float[] waveform16k = SpeakerEmbeddingMath.Resample24kPcm16To16kFloat(pcm24kMonoBytes);
        return AnalyzeUtterance(waveform16k, voicedDurationMs);
    }

    /// <summary>
    /// Copies <paramref name="waveform16k"/> immediately to transfer ownership before queuing onto
    /// the dedicated serial background worker. Canceled queued requests complete promptly and drop their PCM copy.
    /// </summary>
    public Task<SpeakerWindowAnalysis?> AnalyzeUtteranceAsync(
        ReadOnlySpan<float> waveform16k,
        int? voicedDurationMs = null,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<SpeakerWindowAnalysis?>(ct);
        if (!_backend.IsAvailable || waveform16k.Length < SpeakerEmbeddingMath.MinWaveformSamples)
            return Task.FromResult<SpeakerWindowAnalysis?>(null);

        float[] ownedCopy = waveform16k.ToArray();
        return _asyncQueue.EnqueueAsync(token => AnalyzeUtteranceCore(ownedCopy, voicedDurationMs, token), ct);
    }

    public Task<SpeakerWindowAnalysis?> AnalyzeUtteranceAsync(
        ReadOnlySpan<short> pcm24kMono,
        int? voicedDurationMs = null,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<SpeakerWindowAnalysis?>(ct);
        if (!_backend.IsAvailable || pcm24kMono.IsEmpty)
            return Task.FromResult<SpeakerWindowAnalysis?>(null);

        short[] ownedCopy = pcm24kMono.ToArray();
        return _asyncQueue.EnqueueAsync(token =>
        {
            token.ThrowIfCancellationRequested();
            float[] waveform16k = SpeakerEmbeddingMath.Resample24kPcm16To16kFloat(ownedCopy);
            return AnalyzeUtteranceCore(waveform16k, voicedDurationMs, token);
        }, ct);
    }

    public Task<SpeakerWindowAnalysis?> AnalyzeUtteranceAsync(
        ReadOnlySpan<byte> pcm24kMonoBytes,
        int? voicedDurationMs = null,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<SpeakerWindowAnalysis?>(ct);
        if (!_backend.IsAvailable || pcm24kMonoBytes.Length < 2)
            return Task.FromResult<SpeakerWindowAnalysis?>(null);

        byte[] ownedCopy = pcm24kMonoBytes.ToArray();
        return _asyncQueue.EnqueueAsync(token =>
        {
            token.ThrowIfCancellationRequested();
            float[] waveform16k = SpeakerEmbeddingMath.Resample24kPcm16To16kFloat(ownedCopy);
            return AnalyzeUtteranceCore(waveform16k, voicedDurationMs, token);
        }, ct);
    }

    internal static List<(int Start, int Length)> ComputeSlidingWindowRanges(
        int totalSamples,
        int windowSamples,
        int strideSamples,
        int minTailSamples)
    {
        var ranges = new List<(int Start, int Length)>();
        if (totalSamples < windowSamples || windowSamples <= 0 || strideSamples <= 0)
            return ranges;

        int safeStride = Math.Min(strideSamples, windowSamples);
        int start = 0;
        while (start + windowSamples <= totalSamples)
        {
            ranges.Add((start, windowSamples));
            start += safeStride;
        }

        if (ranges.Count > 0)
        {
            (int lastStart, int lastLen) = ranges[^1];
            int lastEnd = lastStart + lastLen;
            if (lastEnd < totalSamples)
            {
                int uncoveredTail = totalSamples - lastEnd;
                if (ranges.Count == 1 || uncoveredTail >= minTailSamples)
                {
                    int tailStart = totalSamples - windowSamples;
                    if (tailStart > lastStart)
                        ranges.Add((tailStart, windowSamples));
                }
            }
        }
        return ranges;
    }

    // ── Streaming Sliding-Window Live Speaker Hint (PR #187) ──

    /// <summary>
    /// Lightweight immutable snapshot of enrolled Owner voiceprints and acoustic thresholds
    /// consumed by <see cref="EvaluateLiveWindow(ReadOnlySpan{byte}, LiveOwnerSpeakerProfile, double, double)"/>
    /// without locking <see cref="SpeakerProfileStore"/> during inference.
    /// </summary>
    public sealed record LiveOwnerSpeakerProfile
    {
        public IReadOnlyList<float[]> Prototypes { get; }
        public float OwnerMediumThreshold { get; }
        public float NonOwnerHighConfidenceUpperBound { get; }
        public float? OverlapCosineThreshold { get; }
        public double NoiseFloorRms { get; }
        public double MinValidSnrDb { get; }

        public LiveOwnerSpeakerProfile(
            IReadOnlyList<float[]> prototypes,
            float ownerMediumThreshold = SkydiveEnvConfig.DefaultSpeakerOwnerMediumThreshold,
            float nonOwnerHighConfidenceUpperBound = 0.35f,
            float? overlapCosineThreshold = null,
            double noiseFloorRms = AcousticProximityEstimator.Configuration.DefaultInitialNoiseFloorRms,
            double minValidSnrDb = AcousticProximityEstimator.Configuration.DefaultMidMinSnrDb)
        {
            Prototypes = prototypes is null
                ? []
                : prototypes.Select(static p => p is null ? [] : p.ToArray()).ToArray();
            OwnerMediumThreshold = ownerMediumThreshold;
            NonOwnerHighConfidenceUpperBound = nonOwnerHighConfidenceUpperBound;
            OverlapCosineThreshold = overlapCosineThreshold;
            NoiseFloorRms = noiseFloorRms;
            MinValidSnrDb = minValidSnrDb;
        }

        public static LiveOwnerSpeakerProfile FromPrototypes(
            IReadOnlyList<OwnerVoicePrototype> ownerPrototypes,
            float ownerMediumThreshold = SkydiveEnvConfig.DefaultSpeakerOwnerMediumThreshold,
            float nonOwnerHighConfidenceUpperBound = 0.35f,
            float? overlapCosineThreshold = null,
            double noiseFloorRms = AcousticProximityEstimator.Configuration.DefaultInitialNoiseFloorRms,
            double minValidSnrDb = AcousticProximityEstimator.Configuration.DefaultMidMinSnrDb)
        {
            float[][] vectors = ownerPrototypes is null
                ? []
                : ownerPrototypes.Select(static p => p.Embedding).ToArray();
            return new LiveOwnerSpeakerProfile(
                vectors,
                ownerMediumThreshold,
                nonOwnerHighConfidenceUpperBound,
                overlapCosineThreshold,
                noiseFloorRms,
                minValidSnrDb);
        }

        public static LiveOwnerSpeakerProfile From(
            SpeakerProfileStore store,
            AudioDeviceBucket deviceBucket,
            float? overlapCosineThreshold = null,
            double noiseFloorRms = AcousticProximityEstimator.Configuration.DefaultInitialNoiseFloorRms,
            double minValidSnrDb = AcousticProximityEstimator.Configuration.DefaultMidMinSnrDb)
        {
            ArgumentNullException.ThrowIfNull(store);
            return FromPrototypes(
                store.GetOwnerPrototypes(deviceBucket),
                store.Config.OwnerMediumThreshold,
                store.Config.NonOwnerHighConfidenceUpperBound,
                overlapCosineThreshold,
                noiseFloorRms,
                minValidSnrDb);
        }
    }

    /// <summary>
    /// Lightweight, thread-safe streaming speaker evaluator operating on accumulated 24 kHz mono PCM16
    /// (aligned 1:1 with macOS PR #187 <c>SpeakerEmbeddingEngine.evaluateLiveWindow</c>):
    /// <list type="bullet">
    /// <item>Uncalibrated (no valid 192-d owner prototypes), <c>&lt; minDurationMs</c>, or trailing SNR <c>&lt; MinValidSnrDb</c> -&gt; <see cref="LiveSpeakerHint.Unknown"/> (0 backend calls)</item>
    /// <item>Multi-window cosine drop (<c>minAdjacent &lt; overlapCosineThreshold</c>) when <c>&gt;= SlidingWindowActivationMs</c> -&gt; <see cref="LiveSpeakerHint.Overlap"/></item>
    /// <item>Trailing window extraction failure -&gt; <see cref="LiveSpeakerHint.Unknown"/> (never falls back to stale earlier windows)</item>
    /// <item>Max cosine similarity against enrolled owner prototypes <c>&gt;= OwnerMediumThreshold</c> -&gt; <see cref="LiveSpeakerHint.Owner"/></item>
    /// <item>High-confidence non-owner (<c>&gt;= 1000 ms</c>, complete multi-window coverage, <c>similarity &lt; NonOwnerHighConfidenceUpperBound</c>, valid SNR) -&gt; <see cref="LiveSpeakerHint.Other"/></item>
    /// <item>Otherwise -&gt; <see cref="LiveSpeakerHint.Unknown"/></item>
    /// </list>
    /// </summary>
    public LiveSpeakerHint EvaluateLiveWindow(
        ReadOnlySpan<byte> pcm24kMono,
        LiveOwnerSpeakerProfile ownerProfile,
        double minDurationMs = 600.0,
        double windowSeconds = 1.5)
    {
        ArgumentNullException.ThrowIfNull(ownerProfile);
        return EvaluateLiveWindowCore(pcm24kMono, ownerProfile, minDurationMs, windowSeconds, CancellationToken.None);
    }

    /// <summary>
    /// Convenience overload reading enrolled prototypes and thresholds from <see cref="SpeakerProfileStore"/>.
    /// </summary>
    public LiveSpeakerHint EvaluateLiveWindow(
        ReadOnlySpan<byte> pcm24kMono,
        SpeakerProfileStore store,
        AudioDeviceBucket deviceBucket,
        double minDurationMs = 600.0,
        double windowSeconds = 1.5,
        double noiseFloorRms = AcousticProximityEstimator.Configuration.DefaultInitialNoiseFloorRms)
    {
        LiveOwnerSpeakerProfile snapshot = LiveOwnerSpeakerProfile.From(
            store,
            deviceBucket,
            noiseFloorRms: noiseFloorRms);
        return EvaluateLiveWindow(pcm24kMono, snapshot, minDurationMs, windowSeconds);
    }

    /// <summary>
    /// Non-blocking serial background-queue variant of <see cref="EvaluateLiveWindow(ReadOnlySpan{byte}, LiveOwnerSpeakerProfile, double, double)"/>.
    /// </summary>
    public Task<LiveSpeakerHint> EvaluateLiveWindowAsync(
        ReadOnlyMemory<byte> pcm24kMono,
        LiveOwnerSpeakerProfile ownerProfile,
        double minDurationMs = 600.0,
        double windowSeconds = 1.5,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ownerProfile);
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<LiveSpeakerHint>(ct);
        if (!_backend.IsAvailable || pcm24kMono.Length < 2)
            return Task.FromResult(LiveSpeakerHint.Unknown);

        byte[] ownedCopy = pcm24kMono.ToArray();
        return _asyncQueue.EnqueueAsync(
            token => EvaluateLiveWindowCore(ownedCopy, ownerProfile, minDurationMs, windowSeconds, token),
            ct);
    }

    private LiveSpeakerHint EvaluateLiveWindowCore(
        ReadOnlySpan<byte> pcm24kMono,
        LiveOwnerSpeakerProfile ownerProfile,
        double minDurationMs,
        double windowSeconds,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_backend.IsAvailable)
            return LiveSpeakerHint.Unknown;

        // Pre-check enrolled Owner prototypes FIRST before any resampling or backend inference.
        var normalizedPrototypes = new List<float[]>(ownerProfile.Prototypes.Count);
        for (int i = 0; i < ownerProfile.Prototypes.Count; i++)
        {
            float[] vec = ownerProfile.Prototypes[i];
            if (vec.Length != SpeakerEmbeddingMath.EmbeddingDimension)
                continue;
            float[]? normalized = SpeakerEmbeddingMath.L2Normalize(vec);
            if (normalized is not null)
                normalizedPrototypes.Add(normalized);
        }
        if (normalizedPrototypes.Count == 0)
            return LiveSpeakerHint.Unknown;

        int totalSamples24k = pcm24kMono.Length / 2;
        if (totalSamples24k <= 0)
            return LiveSpeakerHint.Unknown;

        double totalDurationMs = (totalSamples24k * 1000.0) / SpeakerEmbeddingMath.SampleRate24k;
        double effectiveMinMs = double.IsFinite(minDurationMs) ? Math.Max(0.0, minDurationMs) : 600.0;
        if (totalDurationMs < effectiveMinMs)
            return LiveSpeakerHint.Unknown;

        double safeWindowSec = Configuration.ClampDurationSeconds(
            windowSeconds,
            min: 0.5,
            max: Configuration.MaxWindowSeconds,
            fallback: Configuration.DefaultWindowDurationSeconds);

        float safeOwnerMedium = float.IsFinite(ownerProfile.OwnerMediumThreshold)
            ? Math.Clamp(ownerProfile.OwnerMediumThreshold, 0.0f, SpeakerProfileStore.Configuration.MaxOwnerMediumThreshold)
            : SkydiveEnvConfig.DefaultSpeakerOwnerMediumThreshold;

        float rawOverlap = ownerProfile.OverlapCosineThreshold ?? Config.OverlapCosineThreshold;
        float safeOverlapThreshold = float.IsFinite(rawOverlap)
            ? Math.Clamp(rawOverlap, -1.0f, 1.0f)
            : SkydiveEnvConfig.DefaultSpeakerOverlapCosineThreshold;

        float rawNonOwner = float.IsFinite(ownerProfile.NonOwnerHighConfidenceUpperBound)
            ? ownerProfile.NonOwnerHighConfidenceUpperBound
            : SpeakerProfileStore.Configuration.Default.NonOwnerHighConfidenceUpperBound;
        float nonOwnerUpperBound = SpeakerProfileStore.Configuration.ClampNonOwnerUpperBound(rawNonOwner, safeOwnerMedium);

        double safeNoiseFloor = double.IsFinite(ownerProfile.NoiseFloorRms) && ownerProfile.NoiseFloorRms >= 0.0
            ? ownerProfile.NoiseFloorRms
            : AcousticProximityEstimator.Configuration.DefaultInitialNoiseFloorRms;

        double safeMinValidSnrDb = double.IsFinite(ownerProfile.MinValidSnrDb)
            ? ownerProfile.MinValidSnrDb
            : AcousticProximityEstimator.Configuration.DefaultMidMinSnrDb;

        int alignedEndBytes = totalSamples24k * 2;
        int trailingSamples24k = Math.Min(
            totalSamples24k,
            Math.Max(1, (int)Math.Round(safeWindowSec * SpeakerEmbeddingMath.SampleRate24k)));
        int trailingStartBytes = alignedEndBytes - (trailingSamples24k * 2);
        ReadOnlySpan<byte> trailingSlice = pcm24kMono.Slice(trailingStartBytes, trailingSamples24k * 2);
        float[] trailing16k = SpeakerEmbeddingMath.Resample24kPcm16To16kFloat(trailingSlice);

        // Pre-check trailing dynamic SNR BEFORE multi-window overlap detection so room noise
        // never triggers false Overlap or wastes backend inference calls.
        AcousticProximityMetrics trailingProximity = AcousticProximityEstimator.ComputeMetrics(
            trailing16k,
            safeNoiseFloor);
        if (trailingProximity.Proximity == AcousticProximityBand.Unknown ||
            !double.IsFinite(trailingProximity.SnrDb) ||
            trailingProximity.SnrDb < safeMinValidSnrDb)
        {
            return LiveSpeakerHint.Unknown;
        }

        // Preserve SpeakerProfileStore's 1000 ms floor based on the actual analyzed trailing duration
        // (so a short custom windowSeconds < 1.0 s cannot classify high-confidence Other from < 1000 ms of speech).
        double analyzedTrailingMs = (trailingSamples24k * 1000.0) / SpeakerEmbeddingMath.SampleRate24k;
        bool allowOtherByDuration = analyzedTrailingMs >= SpeakerProfileStore.Configuration.HardFloorMinReliableVoicedMs;

        // Multi-window overlap check when accumulated audio reaches SlidingWindowActivationMs (>= 2.0 s).
        if (totalDurationMs >= Config.SlidingWindowActivationMs)
        {
            double maxSpanSeconds = Math.Max(
                safeWindowSec * 2.0,
                Config.SlidingWindowActivationMs / 1000.0);
            int spanSamples24k = Math.Min(
                totalSamples24k,
                Math.Max(trailingSamples24k, (int)Math.Round(maxSpanSeconds * SpeakerEmbeddingMath.SampleRate24k)));
            int spanStartBytes = alignedEndBytes - (spanSamples24k * 2);
            ReadOnlySpan<byte> spanSlice = pcm24kMono.Slice(spanStartBytes, spanSamples24k * 2);
            float[] span16k = SpeakerEmbeddingMath.Resample24kPcm16To16kFloat(spanSlice);

            int windowSamples16k = Math.Max(
                SpeakerEmbeddingMath.MinWaveformSamples,
                (int)Math.Round(safeWindowSec * SpeakerEmbeddingMath.SampleRate16k));
            int strideSamples16k = Math.Max(1, windowSamples16k / 2);
            double safeTailSec = Configuration.ClampDurationSeconds(
                Config.MinTailCoverageSeconds,
                min: 0.1,
                max: Configuration.MaxWindowSeconds,
                fallback: Configuration.DefaultMinTailCoverageSeconds);
            int minTailSamples16k = Math.Max(
                1,
                (int)Math.Round(safeTailSec * SpeakerEmbeddingMath.SampleRate16k));

            if (span16k.Length > windowSamples16k)
            {
                List<(int Start, int Length)> ranges = ComputeSlidingWindowRanges(
                    span16k.Length,
                    windowSamples16k,
                    strideSamples16k,
                    minTailSamples16k);

                // Always align the final window strictly to the trailing `windowSeconds` (1.5 s).
                (int Start, int Length) strictTailRange = (span16k.Length - windowSamples16k, windowSamples16k);
                if (ranges.Count == 0 || ranges[^1] != strictTailRange)
                    ranges.Add(strictTailRange);

                if (ranges.Count >= 2)
                {
                    var slotted = new float[]?[ranges.Count];
                    int validCount = 0;

                    lock (_inferenceLock)
                    {
                        for (int i = 0; i < ranges.Count; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            (int start, int length) = ranges[i];
                            float[]? raw = _backend.ExtractEmbedding(span16k.AsSpan(start, length));
                            ct.ThrowIfCancellationRequested();
                            if (raw is not null && raw.Length == SpeakerEmbeddingMath.EmbeddingDimension)
                            {
                                float[]? normalized = SpeakerEmbeddingMath.L2Normalize(raw);
                                if (normalized is not null)
                                {
                                    slotted[i] = normalized;
                                    validCount++;
                                }
                            }
                        }
                    }

                    // Fail closed to Unknown FIRST if the trailing window itself failed extraction
                    // (never fall back to an earlier window's embedding or report Overlap when the tail failed).
                    float[]? trailingEmbedding = slotted[^1];
                    if (trailingEmbedding is null)
                        return LiveSpeakerHint.Unknown;

                    float? minAdjacent = null;
                    for (int i = 0; i < slotted.Length - 1; i++)
                    {
                        float[]? left = slotted[i];
                        float[]? right = slotted[i + 1];
                        if (left is null || right is null)
                            continue;
                        float sim = SpeakerEmbeddingMath.CosineSimilarity(left, right);
                        if (!minAdjacent.HasValue || sim < minAdjacent.Value)
                            minAdjacent = sim;
                    }

                    if (minAdjacent.HasValue && minAdjacent.Value < safeOverlapThreshold)
                        return LiveSpeakerHint.Overlap;

                    bool hasCompleteCoverage = validCount == ranges.Count;
                    return ClassifyLiveSpeakerHint(
                        trailingEmbedding,
                        normalizedPrototypes,
                        safeOwnerMedium,
                        nonOwnerUpperBound,
                        allowNonOwnerClassification: allowOtherByDuration && hasCompleteCoverage);
                }
            }
        }

        // Single trailing-window path (minDurationMs ..< SlidingWindowActivationMs, or < 2 windows).
        float[]? embedding = ExtractEmbeddingCore(trailing16k, ct);
        if (embedding is null)
            return LiveSpeakerHint.Unknown;

        return ClassifyLiveSpeakerHint(
            embedding,
            normalizedPrototypes,
            safeOwnerMedium,
            nonOwnerUpperBound,
            allowNonOwnerClassification: allowOtherByDuration);
    }

    private static LiveSpeakerHint ClassifyLiveSpeakerHint(
        ReadOnlySpan<float> embedding,
        List<float[]> normalizedPrototypes,
        float ownerMediumThreshold,
        float nonOwnerUpperBound,
        bool allowNonOwnerClassification)
    {
        float bestSimilarity = -1.0f;
        for (int i = 0; i < normalizedPrototypes.Count; i++)
        {
            float sim = SpeakerEmbeddingMath.CosineSimilarity(embedding, normalizedPrototypes[i]);
            if (sim > bestSimilarity)
                bestSimilarity = sim;
        }

        if (bestSimilarity >= ownerMediumThreshold)
            return LiveSpeakerHint.Owner;

        if (!allowNonOwnerClassification || bestSimilarity >= nonOwnerUpperBound)
            return LiveSpeakerHint.Unknown;

        return LiveSpeakerHint.Other;
    }
}

/// <summary>
/// Lightweight FIFO single-writer serial background queue with prompt cancellation of queued items
/// (releasing captured audio delegates immediately), proper <see cref="OperationCanceledException"/>
/// mapping to canceled tasks, and exception isolation so a failed item never stalls subsequent work.
/// </summary>
internal sealed class SerialWorkQueue
{
    private abstract class QueuedItem
    {
        public abstract void Run();
    }

    private sealed class QueuedItem<T> : QueuedItem
    {
        private readonly TaskCompletionSource<T> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationToken _ct;
        private Func<CancellationToken, T>? _work;
        private CancellationTokenRegistration _registration;
        private int _claimed; // 0 = queued, 1 = running or canceled

        public QueuedItem(Func<CancellationToken, T> work, CancellationToken ct)
        {
            _work = work;
            _ct = ct;
            if (ct.CanBeCanceled)
            {
                _registration = ct.Register(static state => ((QueuedItem<T>)state!).TryCancelQueued(), this);
            }
        }

        public Task<T> Task => _tcs.Task;

        private void TryCancelQueued()
        {
            if (Interlocked.CompareExchange(ref _claimed, 1, 0) == 0)
            {
                _work = null; // Release captured PCM/state promptly while still queued behind slow work.
                _registration.Dispose();
                _tcs.TrySetCanceled(_ct);
            }
        }

        public override void Run()
        {
            if (Interlocked.CompareExchange(ref _claimed, 1, 0) != 0)
                return;

            Func<CancellationToken, T>? work = _work;
            _work = null;
            try
            {
                if (_ct.IsCancellationRequested || work is null)
                {
                    _tcs.TrySetCanceled(_ct);
                    return;
                }

                T result = work(_ct);
                if (_ct.IsCancellationRequested)
                    _tcs.TrySetCanceled(_ct);
                else
                    _tcs.TrySetResult(result);
            }
            catch (OperationCanceledException oce)
            {
                _tcs.TrySetCanceled(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : _ct);
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
            finally
            {
                _registration.Dispose();
            }
        }
    }

    private readonly object _gate = new();
    private readonly Queue<QueuedItem> _queue = new();
    private bool _draining;

    public T RunSync<T>(Func<T> work) =>
        EnqueueAsync(_ => work(), CancellationToken.None).GetAwaiter().GetResult();

    public Task<T> EnqueueAsync<T>(Func<T> work, CancellationToken ct = default) =>
        EnqueueAsync(_ => work(), ct);

    public Task<T> EnqueueAsync<T>(Func<CancellationToken, T> work, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<T>(ct);

        var item = new QueuedItem<T>(work, ct);
        bool startDrain = false;
        lock (_gate)
        {
            _queue.Enqueue(item);
            if (!_draining)
            {
                _draining = true;
                startDrain = true;
            }
        }

        if (startDrain)
            _ = Task.Run(Drain);

        return item.Task;
    }

    private void Drain()
    {
        while (true)
        {
            QueuedItem next;
            lock (_gate)
            {
                if (_queue.Count == 0)
                {
                    _draining = false;
                    return;
                }
                next = _queue.Dequeue();
            }

            next.Run();
        }
    }
}
