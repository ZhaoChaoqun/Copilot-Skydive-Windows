using System.Buffers.Binary;

namespace Skydive.Core;

/// <summary>Tactile audio cues for voice interaction lifecycle boundaries (aligned 1:1 with macOS PR #57 + #59).</summary>
public enum VoiceCueKind
{
    /// <summary>~80ms ultra-short rising crystalline two-tone chime signaling voice listening start.</summary>
    StartListening,
    /// <summary>~150ms soft descending two-tone chime signaling normal voice listening stop.</summary>
    StopListening,
    /// <summary>~110ms crisp muted double-pulse tap signaling an active interrupt / barge-in.</summary>
    Interrupt
}

public static class VoiceCueKindExtensions
{
    public static int DurationMs(this VoiceCueKind cue) => cue switch
    {
        VoiceCueKind.StartListening => 80,
        VoiceCueKind.StopListening => 150,
        VoiceCueKind.Interrupt => 110,
        _ => 100
    };

    public static double DurationSeconds(this VoiceCueKind cue) => cue.DurationMs() / 1000.0;

    /// <summary>
    /// Brief visual audio-meter suppression window keeping the Blossom meter calm during the cue chime
    /// without ever muting or dropping raw PCM16 uplink audio frames (PR #59).
    /// </summary>
    public static double VisualMeterGuardSeconds(this VoiceCueKind cue) => cue switch
    {
        VoiceCueKind.StartListening => 0.090,
        VoiceCueKind.Interrupt => 0.120,
        VoiceCueKind.StopListening => 0.160,
        _ => 0.100
    };

    public static double DefaultEchoGuardTailSeconds(this VoiceCueKind cue) => cue switch
    {
        VoiceCueKind.StartListening or VoiceCueKind.StopListening => 0.120,
        VoiceCueKind.Interrupt => 0.090,
        _ => 0.100
    };

    public static double EchoGuardWindowSeconds(this VoiceCueKind cue, double? extraPaddingSeconds = null) =>
        cue.DurationSeconds() + Math.Max(0.0, extraPaddingSeconds ?? cue.DefaultEchoGuardTailSeconds());
}

/// <summary>
/// Pure, zero-dependency, in-memory waveform synthesizer producing crisp tactile voice cues as canonical
/// 44.1 kHz 16-bit mono PCM RIFF/WAVE buffers (aligned 1:1 with macOS PR #57 <c>VoiceCueSynthesizer</c>).
/// </summary>
public static class VoiceCueSynthesizer
{
    public const int DefaultSampleRate = 44_100;
    public const int WavHeaderSize = 44;

    public static short[] SynthesizeSamples(VoiceCueKind cue, int rawSampleRate = DefaultSampleRate)
    {
        int sampleRate = Math.Max(8_000, rawSampleRate);
        int totalSamples = Math.Max(1, (int)Math.Round(cue.DurationSeconds() * sampleRate));
        var buffer = new double[totalSamples];

        switch (cue)
        {
            case VoiceCueKind.StartListening:
                // Warm, rounded rising two-tone chime (D5 587.33 Hz -> A5 880.0 Hz) with softer upper harmonic
                AddChimeTone(buffer, sampleRate, 0.000, 0.048, 587.33, [(1.0, 1.0), (2.0, 0.16), (3.0, 0.02)], 0.007, 34.0, 0.15);
                AddChimeTone(buffer, sampleRate, 0.028, 0.052, 880.00, [(1.0, 1.0), (2.0, 0.14), (3.0, 0.02)], 0.008, 30.0, 0.16);
                break;

            case VoiceCueKind.StopListening:
                // Soft warm descending two-tone chime (G5 783.99 Hz -> C5 523.25 Hz)
                AddChimeTone(buffer, sampleRate, 0.000, 0.088, 783.99, [(1.0, 1.0), (2.0, 0.14), (3.0, 0.015)], 0.010, 20.0, 0.19);
                AddChimeTone(buffer, sampleRate, 0.052, 0.098, 523.25, [(1.0, 1.0), (2.0, 0.12), (3.0, 0.01)], 0.010, 18.0, 0.18);
                break;

            case VoiceCueKind.Interrupt:
                // Soft muted woody double-pulse tap
                AddMutedTapPulse(buffer, sampleRate, 0.000, 0.036, 320.0, 205.0, 0.004, 92.0, 0.22);
                AddMutedTapPulse(buffer, sampleRate, 0.048, 0.060, 265.0, 175.0, 0.004, 72.0, 0.19);
                break;
        }

        // Gentle 1-pole low-pass warmth (~3.4kHz) + subtle air-room echo tap (+14ms @ 16%)
        // so Windows near-field speakers sound smooth and rounded rather than dry/beepy.
        ApplyWarmRoomFinish(buffer, sampleRate);
        ApplyEdgeFade(buffer, sampleRate, 0.0035);

        var pcm = new short[totalSamples];
        for (int i = 0; i < totalSamples; i++)
        {
            double clamped = Math.Clamp(buffer[i], -0.98, 0.98);
            int scaled = (int)Math.Round(clamped * 32_767.0);
            pcm[i] = (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
        }
        return pcm;
    }

    public static byte[] EncodePcm16Wav(short[] samples, int rawSampleRate = DefaultSampleRate, int rawChannels = 1)
    {
        ArgumentNullException.ThrowIfNull(samples);
        uint sampleRate = (uint)Math.Max(8_000, rawSampleRate);
        ushort channels = (ushort)Math.Clamp(rawChannels, 1, 8);
        const ushort bitsPerSample = 16;
        ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
        uint byteRate = sampleRate * blockAlign;
        uint dataBytes = (uint)(samples.Length * sizeof(short));
        uint riffChunkSize = 36u + dataBytes;

        var wav = new byte[WavHeaderSize + dataBytes];
        Span<byte> s = wav;

        s[0] = (byte)'R'; s[1] = (byte)'I'; s[2] = (byte)'F'; s[3] = (byte)'F';
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..8], riffChunkSize);
        s[8] = (byte)'W'; s[9] = (byte)'A'; s[10] = (byte)'V'; s[11] = (byte)'E';

        s[12] = (byte)'f'; s[13] = (byte)'m'; s[14] = (byte)'t'; s[15] = (byte)' ';
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..20], 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(s[20..22], 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(s[22..24], channels);
        BinaryPrimitives.WriteUInt32LittleEndian(s[24..28], sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(s[28..32], byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(s[32..34], blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(s[34..36], bitsPerSample);

        s[36] = (byte)'d'; s[37] = (byte)'a'; s[38] = (byte)'t'; s[39] = (byte)'a';
        BinaryPrimitives.WriteUInt32LittleEndian(s[40..44], dataBytes);

        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(s.Slice(WavHeaderSize + i * 2, 2), samples[i]);

        return wav;
    }

    public static byte[] SynthesizeWav(VoiceCueKind cue, int sampleRate = DefaultSampleRate) =>
        EncodePcm16Wav(SynthesizeSamples(cue, sampleRate), sampleRate, rawChannels: 1);

    private static void AddChimeTone(
        double[] buffer,
        int sampleRate,
        double startTime,
        double duration,
        double fundamentalHz,
        (double Ratio, double Weight)[] harmonics,
        double attackSeconds,
        double decayRate,
        double gain)
    {
        double sr = sampleRate;
        int startIndex = Math.Max(0, (int)Math.Round(startTime * sr));
        int endIndex = Math.Min(buffer.Length, (int)Math.Round((startTime + duration) * sr));
        if (startIndex >= endIndex)
            return;

        double totalNorm = 0.0;
        foreach (var (_, w) in harmonics)
            totalNorm += Math.Abs(w);
        totalNorm = Math.Max(1e-6, totalNorm);

        double safeAttack = Math.Max(0.001, attackSeconds);
        double releaseSeconds = Math.Max(0.008, duration * 0.22);

        for (int idx = startIndex; idx < endIndex; idx++)
        {
            double localTime = (idx - startIndex) / sr;
            double remaining = Math.Max(0.0, duration - localTime);

            double attackEnv = localTime < safeAttack
                ? 0.5 * (1.0 - Math.Cos(Math.PI * (localTime / safeAttack)))
                : 1.0;
            double releaseEnv = remaining < releaseSeconds
                ? 0.5 * (1.0 - Math.Cos(Math.PI * (remaining / releaseSeconds)))
                : 1.0;
            double env = attackEnv * releaseEnv * Math.Exp(-decayRate * localTime);

            double sample = 0.0;
            foreach (var (ratio, weight) in harmonics)
            {
                double harmonicDecay = ratio > 1.0 ? Math.Exp(-decayRate * 0.45 * (ratio - 1.0) * localTime) : 1.0;
                sample += weight * harmonicDecay * Math.Sin(2.0 * Math.PI * fundamentalHz * ratio * localTime);
            }
            buffer[idx] += gain * env * (sample / totalNorm);
        }
    }

    private static void AddMutedTapPulse(
        double[] buffer,
        int sampleRate,
        double startTime,
        double duration,
        double startHz,
        double endHz,
        double attackSeconds,
        double decayRate,
        double gain)
    {
        double sr = sampleRate;
        int startIndex = Math.Max(0, (int)Math.Round(startTime * sr));
        int endIndex = Math.Min(buffer.Length, (int)Math.Round((startTime + duration) * sr));
        if (startIndex >= endIndex)
            return;

        double safeAttack = Math.Max(0.001, attackSeconds);
        double releaseSeconds = Math.Max(0.004, duration * 0.25);
        double phase = 0.0;

        for (int idx = startIndex; idx < endIndex; idx++)
        {
            double localTime = (idx - startIndex) / sr;
            double remaining = Math.Max(0.0, duration - localTime);
            double progress = Math.Min(1.0, localTime / Math.Max(1e-6, duration));

            double instantHz = startHz + (endHz - startHz) * (1.0 - Math.Exp(-5.0 * progress));
            phase += (2.0 * Math.PI * instantHz) / sr;

            double attackEnv = localTime < safeAttack
                ? 0.5 * (1.0 - Math.Cos(Math.PI * (localTime / safeAttack)))
                : 1.0;
            double releaseEnv = remaining < releaseSeconds
                ? 0.5 * (1.0 - Math.Cos(Math.PI * (remaining / releaseSeconds)))
                : 1.0;
            double env = attackEnv * releaseEnv * Math.Exp(-decayRate * localTime);

            double body = Math.Sin(phase) + 0.22 * Math.Sin(phase * 2.0);
            buffer[idx] += gain * env * (body / 1.22);
        }
    }

    private static void ApplyWarmRoomFinish(double[] buffer, int sampleRate)
    {
        if (buffer.Length == 0)
            return;

        // Subtle short room-reflection blend (+13ms @ 16%, +24ms @ 8%) before soft low-pass smoothing.
        int tap1 = Math.Max(1, (int)Math.Round(0.013 * sampleRate));
        int tap2 = Math.Max(1, (int)Math.Round(0.024 * sampleRate));
        var wet = new double[buffer.Length];
        for (int i = 0; i < buffer.Length; i++)
        {
            double v = buffer[i];
            if (i >= tap1) v += 0.16 * buffer[i - tap1];
            if (i >= tap2) v += 0.08 * buffer[i - tap2];
            wet[i] = v;
        }

        // First-order gentle low-pass filter (~3.4 kHz cutoff) to tame harsh treble on laptop speakers.
        double rc = 1.0 / (2.0 * Math.PI * 3400.0);
        double dt = 1.0 / Math.Max(8_000, sampleRate);
        double alpha = dt / (rc + dt);
        double prev = 0.0;
        for (int i = 0; i < buffer.Length; i++)
        {
            prev += alpha * (wet[i] - prev);
            buffer[i] = prev;
        }
    }

    private static void ApplyEdgeFade(double[] buffer, int sampleRate, double fadeSeconds)
    {
        if (buffer.Length == 0)
            return;
        int fadeSamples = Math.Min(buffer.Length / 2, Math.Max(1, (int)Math.Round(fadeSeconds * sampleRate)));
        for (int i = 0; i < fadeSamples; i++)
        {
            double factor = 0.5 * (1.0 - Math.Cos(Math.PI * i / fadeSamples));
            buffer[i] *= factor;
            buffer[buffer.Length - 1 - i] *= factor;
        }
        buffer[0] = 0.0;
        buffer[^1] = 0.0;
    }
}
