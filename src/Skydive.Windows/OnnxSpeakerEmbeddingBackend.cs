using System.IO;
using System.Runtime.InteropServices;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Windows-native on-device CAM++ v2 192-d speaker embedding backend powered by Windows 11 inbox
/// <c>%SystemRoot%\System32\onnxruntime.dll</c> (CPU-only, zero NuGet bloat) and pure-C# double-precision
/// Kaldi 80-dim Fbank (<see cref="SpeakerEmbeddingMath.ExtractMeanNormalizedKaldiFbank80"/>).
/// <para>
/// Lifecycle guarantees (Playbook A 3/5 consensus):
/// <list type="bullet">
/// <item><see cref="IsAvailable"/> is lock-free atomic read — never blocks on initialization or inference.</item>
/// <item>Single-integer atomic ref-count + disposed/ready state machine guarantees <see cref="Dispose"/>
/// NEVER frees <c>OrtSession</c>/<c>OrtEnv</c>/<c>onnxruntime.dll</c> while <c>OrtApi.Run</c> or background
/// initialization is in flight (zero UAF, zero double-free, zero native handle leaks).</item>
/// <item>Leaves inference serialization, 192-d validation, and L2 normalization to <see cref="SpeakerEmbeddingEngine"/>.</item>
/// </list>
/// </para>
/// </summary>
public sealed class OnnxSpeakerEmbeddingBackend : ISpeakerEmbeddingBackend, IDisposable
{
    private const int DisposedBit = 1 << 30;
    private const int ReadyBit = 1 << 29;
    private const int RefCountMask = (1 << 28) - 1;

    private readonly Func<string?> _modelPathResolver;
    private readonly byte[]? _inMemoryModelBytesForTesting;
    private readonly string? _expectedSha256;

    // Bit 30 = Disposed, Bit 29 = Ready, Bits 0..27 = active ref-count (starts at 1 for owner).
    private int _refAndFlags = 1;
    private int _initStarted;
    private int _nativeReleased;

    private OnnxRuntimeNativeApi? _api;
    private nint _env;
    private nint _session;
    private nint _memoryInfo;
    private nint _inputNameUtf8;
    private nint _outputNameUtf8;

    private OnnxSpeakerEmbeddingBackend(
        Func<string?> modelPathResolver,
        string? expectedSha256,
        byte[]? inMemoryModelBytesForTesting = null)
    {
        _modelPathResolver = modelPathResolver;
        _expectedSha256 = expectedSha256;
        _inMemoryModelBytesForTesting = inMemoryModelBytesForTesting;
    }

    /// <summary>
    /// Creates a lightweight backend configured from environment candidate model directories.
    /// Does NOT block on disk I/O or ONNX session compilation; call <see cref="StartBackgroundInitialize"/>
    /// off-lock to warm the session asynchronously.
    /// </summary>
    public static OnnxSpeakerEmbeddingBackend CreateFromEnv(Func<string, string?>? envReader = null) =>
        new(
            modelPathResolver: () => SpeakerModelPaths.ResolveInstalledCanonicalOnnxModelPath(envReader),
            expectedSha256: SpeakerEmbeddingMath.CanonicalOnnxModelSha256);

    /// <summary>
    /// Synchronously initializes a backend from in-memory ONNX protobuf bytes for deterministic offline
    /// tests against real <c>%SystemRoot%\System32\onnxruntime.dll</c> (skips SHA-256 check).
    /// </summary>
    internal static OnnxSpeakerEmbeddingBackend CreateFromModelBytesForTesting(byte[] onnxModelBytes)
    {
        ArgumentNullException.ThrowIfNull(onnxModelBytes);
        var backend = new OnnxSpeakerEmbeddingBackend(
            modelPathResolver: static () => null,
            expectedSha256: null,
            inMemoryModelBytesForTesting: onnxModelBytes);
        backend.InitializeCore();
        return backend;
    }

    /// <summary>
    /// Synchronously initializes a backend from an explicit absolute ONNX file path with optional SHA-256 check (for tests).
    /// </summary>
    internal static OnnxSpeakerEmbeddingBackend CreateFromFileForTesting(string modelPath, string? expectedSha256 = null)
    {
        var backend = new OnnxSpeakerEmbeddingBackend(
            modelPathResolver: () => modelPath,
            expectedSha256: expectedSha256);
        backend.InitializeCore();
        return backend;
    }

    /// <summary>
    /// Lock-free atomic availability probe — never blocks on initialization or active inference.
    /// </summary>
    public bool IsAvailable =>
        (Volatile.Read(ref _refAndFlags) & (ReadyBit | DisposedBit)) == ReadyBit;

    internal string? LoadedRuntimeVersion => IsAvailable ? _api?.RuntimeVersion : null;
    internal string? LastInitErrorForTesting { get; private set; }

    /// <summary>
    /// Starts one-shot background initialization off the caller's lock, holding a ref-count until init
    /// settles so concurrent <see cref="Dispose"/> can never race with native session creation.
    /// </summary>
    public void StartBackgroundInitialize()
    {
        if (Interlocked.Exchange(ref _initStarted, 1) != 0)
            return;
        if (!TryAddNonReadyRef())
            return;

        _ = Task.Run(() =>
        {
            try
            {
                InitializeCore();
            }
            finally
            {
                ReleaseRef();
            }
        });
    }

    public float[]? ExtractEmbedding(ReadOnlySpan<float> waveform16k)
    {
        if (!TryAcquireInferenceRef())
            return null;

        try
        {
            float[]? normalizedFbank = SpeakerEmbeddingMath.ExtractMeanNormalizedKaldiFbank80(waveform16k, out int frameCount);
            if (normalizedFbank is null || frameCount < SpeakerEmbeddingMath.MinFeatureFrames)
                return null;

            return RunInferenceHoldingRef(normalizedFbank, frameCount);
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseRef();
        }
    }

    public void Dispose()
    {
        // Atomically set DisposedBit once; drop owner's initial ref-count so native handles release
        // immediately when idle OR on the last exiting inference / background-init thread.
        while (true)
        {
            int cur = Volatile.Read(ref _refAndFlags);
            if ((cur & DisposedBit) != 0)
                return;
            int next = cur | DisposedBit;
            if (Interlocked.CompareExchange(ref _refAndFlags, next, cur) == cur)
            {
                ReleaseRef();
                return;
            }
        }
    }

    private void InitializeCore()
    {
        if ((Volatile.Read(ref _refAndFlags) & DisposedBit) != 0)
            return;

        string? modelPath = null;
        if (_inMemoryModelBytesForTesting is null)
        {
            modelPath = _modelPathResolver();
            if (string.IsNullOrWhiteSpace(modelPath) || !Path.IsPathFullyQualified(modelPath) || !File.Exists(modelPath))
                return;
            if (!string.IsNullOrWhiteSpace(_expectedSha256) &&
                !SpeakerModelPaths.VerifyFileSha256(modelPath, _expectedSha256))
            {
                return;
            }
        }

        OnnxRuntimeNativeApi? api = OnnxRuntimeNativeApi.TryLoadSystemInbox();
        if (api is null)
        {
            LastInitErrorForTesting = "TryLoadSystemInbox returned null";
            return;
        }

        nint env = nint.Zero;
        nint opts = nint.Zero;
        nint session = nint.Zero;
        nint memInfo = nint.Zero;
        nint inNameUtf8 = nint.Zero;
        nint outNameUtf8 = nint.Zero;

        bool CheckOrt(nint status, string step)
        {
            if (status == nint.Zero)
                return true;
            try
            {
                nint msgPtr = api.GetErrorMessage(status);
                LastInitErrorForTesting = $"{step}: {Marshal.PtrToStringUTF8(msgPtr) ?? "unknown ORT error"}";
            }
            catch { LastInitErrorForTesting = $"{step}: ORT error"; }
            api.ReleaseStatus(status);
            return false;
        }

        try
        {
            if (!CheckOrt(api.CreateEnv(OnnxRuntimeNativeApi.OrtLoggingLevelError, "SkydiveSpeakerCampp", out env), "CreateEnv") ||
                env == nint.Zero)
            {
                return;
            }

            _ = api.CheckAndReleaseStatus(api.DisableTelemetryEvents(env));

            if (!CheckOrt(api.CreateSessionOptions(out opts), "CreateSessionOptions") || opts == nint.Zero)
                return;

            // Strictly CPU-only, bounded threads, no excessive memory-pattern arena hoarding.
            _ = api.CheckAndReleaseStatus(api.SetIntraOpNumThreads(opts, 2));
            _ = api.CheckAndReleaseStatus(api.SetInterOpNumThreads(opts, 1));
            _ = api.CheckAndReleaseStatus(api.DisableMemPattern(opts));
            _ = api.CheckAndReleaseStatus(api.SetSessionGraphOptimizationLevel(opts, OnnxRuntimeNativeApi.OrtGraphOptAll));

            if (_inMemoryModelBytesForTesting is { Length: > 0 } rawModel)
            {
                GCHandle pinnedModel = GCHandle.Alloc(rawModel, GCHandleType.Pinned);
                try
                {
                    if (!CheckOrt(api.CreateSessionFromArray(
                            env,
                            pinnedModel.AddrOfPinnedObject(),
                            (nuint)rawModel.Length,
                            opts,
                            out session), "CreateSessionFromArray") ||
                        session == nint.Zero)
                    {
                        return;
                    }
                }
                finally
                {
                    pinnedModel.Free();
                }
            }
            else
            {
                if (!CheckOrt(api.CreateSession(env, modelPath!, opts, out session), "CreateSession") ||
                    session == nint.Zero)
                {
                    return;
                }
            }

            // SessionOptions is no longer needed once CreateSession returns — release immediately before publishing!
            api.ReleaseSessionOptions(opts);
            opts = nint.Zero;

            // Strictly validate FP32 tensor contract: 1 input [1/-1, T, 80] -> 1 output [1/-1, 192]
            if (!ValidateSessionContractAndReadNames(api, session, out string? inputName, out string? outputName) ||
                string.IsNullOrEmpty(inputName) ||
                string.IsNullOrEmpty(outputName))
            {
                LastInitErrorForTesting ??= "ValidateSessionContractAndReadNames returned false";
                return;
            }

            if (!api.CheckAndReleaseStatus(api.CreateCpuMemoryInfo(
                    OnnxRuntimeNativeApi.OrtArenaAllocator,
                    OnnxRuntimeNativeApi.OrtMemTypeDefault,
                    out memInfo)) ||
                memInfo == nint.Zero)
            {
                return;
            }

            inNameUtf8 = OnnxRuntimeNativeApi.AllocUtf8NullTerminated(inputName);
            outNameUtf8 = OnnxRuntimeNativeApi.AllocUtf8NullTerminated(outputName);

            // Publish handles BEFORE setting ReadyBit; if Dispose() raced with init, abort cleanly without publishing!
            _api = api;
            _env = env;
            _session = session;
            _memoryInfo = memInfo;
            _inputNameUtf8 = inNameUtf8;
            _outputNameUtf8 = outNameUtf8;

            bool published = false;
            while (true)
            {
                int cur = Volatile.Read(ref _refAndFlags);
                if ((cur & DisposedBit) != 0)
                    break;
                if (Interlocked.CompareExchange(ref _refAndFlags, cur | ReadyBit, cur) == cur)
                {
                    published = true;
                    break;
                }
            }

            if (published)
            {
                // Ownership transferred to backend lifetime; prevent local finally cleanup.
                api = null;
                env = nint.Zero;
                session = nint.Zero;
                memInfo = nint.Zero;
                inNameUtf8 = nint.Zero;
                outNameUtf8 = nint.Zero;
            }
            else
            {
                // Disposed during init: detach fields before local cleanup so ReleaseNativeResourcesOnce won't double-free.
                _api = null;
                _env = nint.Zero;
                _session = nint.Zero;
                _memoryInfo = nint.Zero;
                _inputNameUtf8 = nint.Zero;
                _outputNameUtf8 = nint.Zero;
            }
        }
        catch
        {
            // Safe degradation: stay unavailable on any native/model error.
        }
        finally
        {
            if (opts != nint.Zero && api is not null)
                api.ReleaseSessionOptions(opts);
            if (inNameUtf8 != nint.Zero) Marshal.FreeCoTaskMem(inNameUtf8);
            if (outNameUtf8 != nint.Zero) Marshal.FreeCoTaskMem(outNameUtf8);
            if (memInfo != nint.Zero && api is not null) api.ReleaseMemoryInfo(memInfo);
            if (session != nint.Zero && api is not null) api.ReleaseSession(session);
            if (env != nint.Zero && api is not null) api.ReleaseEnv(env);
            api?.Dispose();
        }
    }

    private static bool ValidateSessionContractAndReadNames(
        OnnxRuntimeNativeApi api,
        nint session,
        out string? inputName,
        out string? outputName)
    {
        inputName = null;
        outputName = null;

        if (!api.CheckAndReleaseStatus(api.SessionGetInputCount(session, out nuint inCount)) || inCount != 1)
            return false;
        if (!api.CheckAndReleaseStatus(api.SessionGetOutputCount(session, out nuint outCount)) || outCount != 1)
            return false;

        // Validate input tensor: FP32, rank 3, [1|-1, T(-1|>=32), 80]
        if (!TryValidateTensorTypeInfo(api, session, isInput: true, expectedRank: 3, out long[]? inDims) ||
            inDims is null ||
            (inDims[0] != 1 && inDims[0] != -1) ||
            (inDims[1] != -1 && inDims[1] < SpeakerEmbeddingMath.MinFeatureFrames) ||
            inDims[2] != SpeakerEmbeddingMath.MelBinCount)
        {
            return false;
        }

        // Validate output tensor: FP32, rank 2, [1|-1, 192]
        if (!TryValidateTensorTypeInfo(api, session, isInput: false, expectedRank: 2, out long[]? outDims) ||
            outDims is null ||
            (outDims[0] != 1 && outDims[0] != -1) ||
            outDims[1] != SpeakerEmbeddingMath.EmbeddingDimension)
        {
            return false;
        }

        if (!api.CheckAndReleaseStatus(api.GetAllocatorWithDefaultOptions(out nint allocator)) || allocator == nint.Zero)
            return false;

        nint inPtr = nint.Zero;
        nint outPtr = nint.Zero;
        try
        {
            if (!api.CheckAndReleaseStatus(api.SessionGetInputName(session, 0, allocator, out inPtr)) || inPtr == nint.Zero)
                return false;
            if (!api.CheckAndReleaseStatus(api.SessionGetOutputName(session, 0, allocator, out outPtr)) || outPtr == nint.Zero)
                return false;

            inputName = Marshal.PtrToStringUTF8(inPtr);
            outputName = Marshal.PtrToStringUTF8(outPtr);
            return !string.IsNullOrEmpty(inputName) && !string.IsNullOrEmpty(outputName);
        }
        finally
        {
            if (inPtr != nint.Zero) _ = api.CheckAndReleaseStatus(api.AllocatorFree(allocator, inPtr));
            if (outPtr != nint.Zero) _ = api.CheckAndReleaseStatus(api.AllocatorFree(allocator, outPtr));
        }
    }

    private static bool TryValidateTensorTypeInfo(
        OnnxRuntimeNativeApi api,
        nint session,
        bool isInput,
        int expectedRank,
        out long[]? dims)
    {
        dims = null;
        nint typeInfo = nint.Zero;
        try
        {
            nint status = isInput
                ? api.SessionGetInputTypeInfo(session, 0, out typeInfo)
                : api.SessionGetOutputTypeInfo(session, 0, out typeInfo);
            if (!api.CheckAndReleaseStatus(status) || typeInfo == nint.Zero)
                return false;

            // CastTypeInfoToTensorInfo returns a BORROWED pointer owned by typeInfo (do NOT release separately!).
            if (!api.CheckAndReleaseStatus(api.CastTypeInfoToTensorInfo(typeInfo, out nint tensorInfo)) ||
                tensorInfo == nint.Zero)
            {
                return false;
            }

            if (!api.CheckAndReleaseStatus(api.GetTensorElementType(tensorInfo, out int elemType)) ||
                elemType != OnnxRuntimeNativeApi.OnnxTensorElementDataTypeFloat)
            {
                return false;
            }

            if (!api.CheckAndReleaseStatus(api.GetDimensionsCount(tensorInfo, out nuint rank)) ||
                rank != (nuint)expectedRank)
            {
                return false;
            }

            var buf = new long[expectedRank];
            if (!api.CheckAndReleaseStatus(api.GetDimensions(tensorInfo, buf, rank)))
                return false;

            dims = buf;
            return true;
        }
        finally
        {
            if (typeInfo != nint.Zero)
                api.ReleaseTypeInfo(typeInfo);
        }
    }

    private float[]? RunInferenceHoldingRef(float[] normalizedFbank, int frameCount)
    {
        OnnxRuntimeNativeApi? api = _api;
        if (api is null || _session == nint.Zero || _memoryInfo == nint.Zero)
            return null;

        long[] inputShape = [1L, frameCount, SpeakerEmbeddingMath.MelBinCount];
        nuint byteLen = checked((nuint)normalizedFbank.Length * sizeof(float));

        GCHandle pinnedInput = GCHandle.Alloc(normalizedFbank, GCHandleType.Pinned);
        nint inputTensor = nint.Zero;
        nint outputTensor = nint.Zero;
        nint outShapeInfo = nint.Zero;
        try
        {
            if (!api.CheckAndReleaseStatus(api.CreateTensorWithDataAsOrtValue(
                    _memoryInfo,
                    pinnedInput.AddrOfPinnedObject(),
                    byteLen,
                    inputShape,
                    (nuint)inputShape.Length,
                    OnnxRuntimeNativeApi.OnnxTensorElementDataTypeFloat,
                    out inputTensor)) ||
                inputTensor == nint.Zero)
            {
                return null;
            }

            nint[] inputNames = [_inputNameUtf8];
            nint[] inputs = [inputTensor];
            nint[] outputNames = [_outputNameUtf8];
            nint[] outputs = [nint.Zero];

            if (!api.CheckAndReleaseStatus(api.Run(
                    _session,
                    nint.Zero,
                    inputNames,
                    inputs,
                    1,
                    outputNames,
                    1,
                    outputs)))
            {
                return null;
            }

            outputTensor = outputs[0];
            if (outputTensor == nint.Zero)
                return null;

            if (!api.CheckAndReleaseStatus(api.IsTensor(outputTensor, out int isTensor)) || isTensor == 0)
                return null;

            if (!api.CheckAndReleaseStatus(api.GetTensorTypeAndShape(outputTensor, out outShapeInfo)) ||
                outShapeInfo == nint.Zero)
            {
                return null;
            }

            if (!api.CheckAndReleaseStatus(api.GetTensorElementType(outShapeInfo, out int outElemType)) ||
                outElemType != OnnxRuntimeNativeApi.OnnxTensorElementDataTypeFloat)
            {
                return null;
            }

            if (!api.CheckAndReleaseStatus(api.GetTensorShapeElementCount(outShapeInfo, out nuint elemCount)) ||
                elemCount != SpeakerEmbeddingMath.EmbeddingDimension)
            {
                return null;
            }

            if (!api.CheckAndReleaseStatus(api.GetTensorMutableData(outputTensor, out nint outDataPtr)) ||
                outDataPtr == nint.Zero)
            {
                return null;
            }

            var embedding = new float[SpeakerEmbeddingMath.EmbeddingDimension];
            Marshal.Copy(outDataPtr, embedding, 0, embedding.Length);
            for (int i = 0; i < embedding.Length; i++)
            {
                if (!float.IsFinite(embedding[i]))
                    return null;
            }
            return embedding;
        }
        finally
        {
            if (outShapeInfo != nint.Zero) api.ReleaseTensorTypeAndShapeInfo(outShapeInfo);
            if (outputTensor != nint.Zero) api.ReleaseValue(outputTensor);
            if (inputTensor != nint.Zero) api.ReleaseValue(inputTensor);
            pinnedInput.Free();
        }
    }

    private bool TryAddNonReadyRef()
    {
        while (true)
        {
            int cur = Volatile.Read(ref _refAndFlags);
            if ((cur & DisposedBit) != 0)
                return false;
            int refs = cur & RefCountMask;
            if (refs >= RefCountMask - 1)
                return false;
            if (Interlocked.CompareExchange(ref _refAndFlags, cur + 1, cur) == cur)
                return true;
        }
    }

    private bool TryAcquireInferenceRef()
    {
        while (true)
        {
            int cur = Volatile.Read(ref _refAndFlags);
            if ((cur & (ReadyBit | DisposedBit)) != ReadyBit)
                return false;
            int refs = cur & RefCountMask;
            if (refs >= RefCountMask - 1)
                return false;
            if (Interlocked.CompareExchange(ref _refAndFlags, cur + 1, cur) == cur)
                return true;
        }
    }

    private void ReleaseRef()
    {
        int after = Interlocked.Decrement(ref _refAndFlags);
        if ((after & RefCountMask) == 0)
            ReleaseNativeResourcesOnce();
    }

    private void ReleaseNativeResourcesOnce()
    {
        if (Interlocked.Exchange(ref _nativeReleased, 1) != 0)
            return;

        OnnxRuntimeNativeApi? api = Interlocked.Exchange(ref _api, null);
        nint inName = Interlocked.Exchange(ref _inputNameUtf8, nint.Zero);
        nint outName = Interlocked.Exchange(ref _outputNameUtf8, nint.Zero);
        nint memInfo = Interlocked.Exchange(ref _memoryInfo, nint.Zero);
        nint session = Interlocked.Exchange(ref _session, nint.Zero);
        nint env = Interlocked.Exchange(ref _env, nint.Zero);

        if (inName != nint.Zero) Marshal.FreeCoTaskMem(inName);
        if (outName != nint.Zero) Marshal.FreeCoTaskMem(outName);
        if (api is not null)
        {
            if (memInfo != nint.Zero) api.ReleaseMemoryInfo(memInfo);
            if (session != nint.Zero) api.ReleaseSession(session);
            if (env != nint.Zero) api.ReleaseEnv(env);
            api.Dispose();
        }
    }
}
