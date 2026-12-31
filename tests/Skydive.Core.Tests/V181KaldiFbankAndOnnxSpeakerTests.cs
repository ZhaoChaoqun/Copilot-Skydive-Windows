using System.Security.Cryptography;

namespace Skydive.Core.Tests;

internal static class V181KaldiFbankAndOnnxSpeakerTests
{
    public static void Run(Action<bool, string> check)
    {
        TestKaldiFbankGoldenVectorAndCmvnParity(check);
        TestKaldiFbankStrictBoundsAndSilenceFloor(check);
        TestCanonicalOnnxModelPathAndSha256Verification(check);
    }

    private static void TestKaldiFbankGoldenVectorAndCmvnParity(Action<bool, string> check)
    {
        // Exact 0.6 s 16 kHz dual-tone wave matching our Python Kaldi double-precision reference:
        // frames = 1 + (9600 - 400) / 160 = 58
        const int sr = SpeakerEmbeddingMath.SampleRate16k;
        const int n = 9600;
        var wave = new float[n];
        for (int i = 0; i < n; i++)
            wave[i] = (float)(0.4 * Math.Sin(2.0 * Math.PI * 440.0 * i / sr) + 0.25 * Math.Sin(2.0 * Math.PI * 1320.0 * i / sr));

        var snapshotBefore = (float[])wave.Clone();
        float[]? raw = SpeakerEmbeddingMath.ExtractKaldiFbank80(wave, out int frames);
        bool inputUnmutated = wave.AsSpan().SequenceEqual(snapshotBefore);

        // Verified Kaldi golden values for frame 0 bins (0, 10, 20, 40, 79):
        float[] expectedBins = [8.91397f, 15.78439f, 12.89987f, 10.14461f, -1.28345f];
        int[] indices = [0, 10, 20, 40, 79];
        bool goldenMatched = raw is not null && frames == 58 && raw.Length == 58 * 80;
        double maxErr = 0.0;
        if (goldenMatched)
        {
            for (int k = 0; k < indices.Length; k++)
            {
                double err = Math.Abs(raw![indices[k]] - expectedBins[k]);
                if (err > maxErr) maxErr = err;
            }
            goldenMatched = maxErr < 1e-3;
        }

        // Verify spectral peak bins on frame 25 land on 1320 Hz (bins 32/33) and 440 Hz (bins 13/14)
        bool peakBinsAccurate = false;
        if (raw is not null && frames == 58)
        {
            int row25 = 25 * 80;
            int[] top5 = Enumerable.Range(0, 80)
                .OrderByDescending(b => raw[row25 + b])
                .Take(5)
                .ToArray();
            peakBinsAccurate = top5[0] is 32 or 33 && top5.Contains(14);
        }

        // Mean-normalized output must have per-bin mean ~ 0.0 across all 58 frames
        float[]? norm = SpeakerEmbeddingMath.ExtractMeanNormalizedKaldiFbank80(wave, out int normFrames);
        bool cmvnZeroMean = norm is not null && normFrames == 58 && norm.Length == 58 * 80;
        if (cmvnZeroMean)
        {
            for (int b = 0; b < 80; b++)
            {
                double sum = 0.0;
                for (int t = 0; t < normFrames; t++)
                    sum += norm![t * 80 + b];
                if (Math.Abs(sum / normFrames) > 1e-4)
                {
                    cmvnZeroMean = false;
                    break;
                }
            }
        }

        check(inputUnmutated && goldenMatched && peakBinsAccurate && cmvnZeroMean,
            $"v1.81 #136/#143: Kaldi 80-dim Fbank golden parity (frames={frames}, maxErr={maxErr:E2}, peaks={peakBinsAccurate}, cmvn={cmvnZeroMean}, unmutated={inputUnmutated})");
    }

    private static void TestKaldiFbankStrictBoundsAndSilenceFloor(Action<bool, string> check)
    {
        // 1. Short clip yielding 29 frames (< 32 MinFeatureFrames) MUST return null (never zero-pad!)
        var shortClip = new float[5000];
        bool shortRejected = SpeakerEmbeddingMath.ExtractKaldiFbank80(shortClip, out int shortFrames) is null && shortFrames == 0;

        // 2. Non-finite sample MUST return null
        var nanClip = new float[9600];
        nanClip[1234] = float.NaN;
        bool nanRejected = SpeakerEmbeddingMath.ExtractKaldiFbank80(nanClip, out _) is null;

        // 3. Pure silence MUST hit IEEE-754 FLT_EPSILON log floor (~ -15.9424), NEVER C# float.Epsilon (~ -103.28)!
        var silence = new float[9600];
        float[]? silRaw = SpeakerEmbeddingMath.ExtractKaldiFbank80(silence, out int silFrames);
        float expectedFloor = MathF.Log(SpeakerEmbeddingMath.KaldiFbankLogEpsilon);
        bool silenceFloorExact = silRaw is not null &&
                                 silFrames == 58 &&
                                 MathF.Abs(silRaw[0] - expectedFloor) < 1e-4f &&
                                 silRaw[0] > -16.5f;

        check(shortRejected && nanRejected && silenceFloorExact,
            $"v1.81 #136/#143: Kaldi Fbank rejects <32 frames ({shortRejected}) & NaN ({nanRejected}) and enforces IEEE FLT_EPSILON silence floor ({silenceFloorExact})");
    }

    private static void TestCanonicalOnnxModelPathAndSha256Verification(Action<bool, string> check)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"skydive-v181-models-{Guid.NewGuid():N}");
        try
        {
            string explicitDir = Path.Combine(tempRoot, "explicit");
            Directory.CreateDirectory(explicitDir);
            string modelFile = Path.Combine(explicitDir, SpeakerEmbeddingMath.CanonicalOnnxModelFileName);
            byte[] payload = "synthetic-campp-onnx-payload"u8.ToArray();
            File.WriteAllBytes(modelFile, payload);
            string realDigest = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

            // Relative SKYDIVE_SPEAKER_EMBEDDING_MODELS_DIR MUST be rejected!
            string? relIgnored = SpeakerModelPaths.ResolveInstalledCanonicalOnnxModelPath(
                envReader: k => k == SkydiveEnvConfig.SpeakerEmbeddingModelsDirEnvVar ? "relative\\models" : null,
                localAppDataDir: Path.Combine(tempRoot, "empty-local"),
                userProfileDir: Path.Combine(tempRoot, "empty-profile"));

            // Absolute SKYDIVE_SPEAKER_EMBEDDING_MODELS_DIR resolves canonical filename cleanly
            string? absResolved = SpeakerModelPaths.ResolveInstalledCanonicalOnnxModelPath(
                envReader: k => k == SkydiveEnvConfig.SpeakerEmbeddingModelsDirEnvVar ? explicitDir : null,
                localAppDataDir: Path.Combine(tempRoot, "empty-local"),
                userProfileDir: Path.Combine(tempRoot, "empty-profile"));

            bool shaValid = SpeakerModelPaths.VerifyFileSha256(modelFile, realDigest);
            bool shaRejectWrong = !SpeakerModelPaths.VerifyFileSha256(modelFile, new string('0', 64));
            bool shaRejectBlank = !SpeakerModelPaths.VerifyFileSha256(modelFile, "   ");
            bool shaRejectMissing = !SpeakerModelPaths.VerifyFileSha256(Path.Combine(tempRoot, "missing.onnx"), realDigest);
            byte[]? verifiedBytes = SpeakerModelPaths.TryReadVerifiedBytes(modelFile, realDigest);
            bool boundedRejectOversize = SpeakerModelPaths.TryReadVerifiedBytes(modelFile, realDigest, maxBytes: 4) is null;

            check(relIgnored is null &&
                  string.Equals(absResolved, modelFile, StringComparison.OrdinalIgnoreCase) &&
                  shaValid &&
                  shaRejectWrong &&
                  shaRejectBlank &&
                  shaRejectMissing &&
                  verifiedBytes is not null && verifiedBytes.AsSpan().SequenceEqual(payload) &&
                  boundedRejectOversize,
                $"v1.81 #136: canonical model path rejects relative override ({relIgnored is null}), resolves absolute ({absResolved is not null}), and enforces single-read bounded SHA-256 ({shaValid}/{shaRejectWrong}/{shaRejectBlank}/{shaRejectMissing}/{boundedRejectOversize})");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
