using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Skydive.Windows;

/// <summary>
/// Minimal, strictly derived ORT C API v14 binding for Windows 11 inbox <c>%SystemRoot%\System32\onnxruntime.dll</c>
/// (0-based <c>OrtApi</c> function pointer indices mechanically extracted from official
/// <c>microsoft/onnxruntime@v1.17.1</c> <c>include/onnxruntime/core/session/onnxruntime_c_api.h</c>,
/// all within the frozen ORT v1 core block <c>0..100</c>).
/// Never searches cwd or PATH; uses <c>LoadLibraryExW(..., LOAD_LIBRARY_SEARCH_SYSTEM32)</c>.
/// </summary>
internal sealed class OnnxRuntimeNativeApi : IDisposable
{
    internal const uint RequiredApiVersion = 14;
    internal const int OrtLoggingLevelError = 3;
    internal const int OrtArenaAllocator = 1;
    internal const int OrtMemTypeDefault = 0;
    internal const int OrtGraphOptAll = 99;
    internal const int OnnxTensorElementDataTypeFloat = 1;

    private const uint LoadLibrarySearchSystem32 = 0x00000800;

    // Exact 0-based OrtApi vtable slot indices from microsoft/onnxruntime@v1.17.1 onnxruntime_c_api.h:
    private const int SlotGetErrorMessage = 2;
    private const int SlotCreateEnv = 3;
    private const int SlotDisableTelemetryEvents = 6;
    private const int SlotCreateSession = 7;
    private const int SlotCreateSessionFromArray = 8;
    private const int SlotRun = 9;
    private const int SlotCreateSessionOptions = 10;
    private const int SlotDisableMemPattern = 17;
    private const int SlotSetSessionGraphOptimizationLevel = 23;
    private const int SlotSetIntraOpNumThreads = 24;
    private const int SlotSetInterOpNumThreads = 25;
    private const int SlotSessionGetInputCount = 30;
    private const int SlotSessionGetOutputCount = 31;
    private const int SlotSessionGetInputTypeInfo = 33;
    private const int SlotSessionGetOutputTypeInfo = 34;
    private const int SlotSessionGetInputName = 36;
    private const int SlotSessionGetOutputName = 37;
    private const int SlotCreateTensorWithDataAsOrtValue = 49;
    private const int SlotIsTensor = 50;
    private const int SlotGetTensorMutableData = 51;
    private const int SlotCastTypeInfoToTensorInfo = 55;
    private const int SlotGetTensorElementType = 60;
    private const int SlotGetDimensionsCount = 61;
    private const int SlotGetDimensions = 62;
    private const int SlotGetTensorShapeElementCount = 64;
    private const int SlotGetTensorTypeAndShape = 65;
    private const int SlotCreateCpuMemoryInfo = 69;
    private const int SlotAllocatorFree = 76;
    private const int SlotGetAllocatorWithDefaultOptions = 78;
    private const int SlotReleaseEnv = 92;
    private const int SlotReleaseStatus = 93;
    private const int SlotReleaseMemoryInfo = 94;
    private const int SlotReleaseSession = 95;
    private const int SlotReleaseValue = 96;
    private const int SlotReleaseTypeInfo = 98;
    private const int SlotReleaseTensorTypeAndShapeInfo = 99;
    private const int SlotReleaseSessionOptions = 100;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadLibraryExW(string lpLibFileName, nint hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(nint hModule);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
    private static extern nint GetProcAddress(nint hModule, string lpProcName);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint OrtGetApiBaseDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint OrtGetApiDelegate(uint version);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint OrtGetVersionStringDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint GetErrorMessageDelegate(nint status);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint CreateEnvDelegate(int logLevel, [MarshalAs(UnmanagedType.LPUTF8Str)] string logId, out nint env);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint DisableTelemetryEventsDelegate(nint env);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint CreateSessionDelegate(nint env, [MarshalAs(UnmanagedType.LPWStr)] string modelPath, nint options, out nint session);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint CreateSessionFromArrayDelegate(nint env, nint modelData, nuint modelDataLength, nint options, out nint session);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint RunDelegate(
        nint session,
        nint runOptions,
        [In] nint[] inputNames,
        [In] nint[] inputs,
        nuint inputLen,
        [In] nint[] outputNames,
        nuint outputNamesLen,
        [In, Out] nint[] outputs);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint CreateSessionOptionsDelegate(out nint options);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint DisableMemPatternDelegate(nint options);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint SetSessionGraphOptimizationLevelDelegate(nint options, int level);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint SetNumThreadsDelegate(nint options, int numThreads);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint SessionGetCountDelegate(nint session, out nuint count);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint SessionGetTypeInfoDelegate(nint session, nuint index, out nint typeInfo);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint SessionGetNameDelegate(nint session, nuint index, nint allocator, out nint namePtr);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint CreateTensorWithDataAsOrtValueDelegate(
        nint memInfo,
        nint dataPtr,
        nuint dataByteLength,
        [In] long[] shape,
        nuint shapeLen,
        int elementType,
        out nint ortValue);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint IsTensorDelegate(nint ortValue, out int isTensor);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint GetTensorMutableDataDelegate(nint ortValue, out nint dataPtr);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint CastTypeInfoToTensorInfoDelegate(nint typeInfo, out nint tensorInfo);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint GetTensorElementTypeDelegate(nint tensorInfo, out int elementType);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint GetDimensionsCountDelegate(nint tensorInfo, out nuint count);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint GetDimensionsDelegate(nint tensorInfo, [Out] long[] dims, nuint dimsLen);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint GetTensorShapeElementCountDelegate(nint tensorInfo, out nuint count);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint GetTensorTypeAndShapeDelegate(nint ortValue, out nint tensorInfo);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint CreateCpuMemoryInfoDelegate(int allocatorType, int memType, out nint memInfo);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint AllocatorFreeDelegate(nint allocator, nint ptr);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint GetAllocatorWithDefaultOptionsDelegate(out nint allocator);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate void ReleaseHandleDelegate(nint handle);

    private nint _hModule;

    public string RuntimeVersion { get; }
    public string LoadedLibraryPath { get; }

    internal GetErrorMessageDelegate GetErrorMessage { get; }
    internal CreateEnvDelegate CreateEnv { get; }
    internal DisableTelemetryEventsDelegate DisableTelemetryEvents { get; }
    internal CreateSessionDelegate CreateSession { get; }
    internal CreateSessionFromArrayDelegate CreateSessionFromArray { get; }
    internal RunDelegate Run { get; }
    internal CreateSessionOptionsDelegate CreateSessionOptions { get; }
    internal DisableMemPatternDelegate DisableMemPattern { get; }
    internal SetSessionGraphOptimizationLevelDelegate SetSessionGraphOptimizationLevel { get; }
    internal SetNumThreadsDelegate SetIntraOpNumThreads { get; }
    internal SetNumThreadsDelegate SetInterOpNumThreads { get; }
    internal SessionGetCountDelegate SessionGetInputCount { get; }
    internal SessionGetCountDelegate SessionGetOutputCount { get; }
    internal SessionGetTypeInfoDelegate SessionGetInputTypeInfo { get; }
    internal SessionGetTypeInfoDelegate SessionGetOutputTypeInfo { get; }
    internal SessionGetNameDelegate SessionGetInputName { get; }
    internal SessionGetNameDelegate SessionGetOutputName { get; }
    internal CreateTensorWithDataAsOrtValueDelegate CreateTensorWithDataAsOrtValue { get; }
    internal IsTensorDelegate IsTensor { get; }
    internal GetTensorMutableDataDelegate GetTensorMutableData { get; }
    internal CastTypeInfoToTensorInfoDelegate CastTypeInfoToTensorInfo { get; }
    internal GetTensorElementTypeDelegate GetTensorElementType { get; }
    internal GetDimensionsCountDelegate GetDimensionsCount { get; }
    internal GetDimensionsDelegate GetDimensions { get; }
    internal GetTensorShapeElementCountDelegate GetTensorShapeElementCount { get; }
    internal GetTensorTypeAndShapeDelegate GetTensorTypeAndShape { get; }
    internal CreateCpuMemoryInfoDelegate CreateCpuMemoryInfo { get; }
    internal AllocatorFreeDelegate AllocatorFree { get; }
    internal GetAllocatorWithDefaultOptionsDelegate GetAllocatorWithDefaultOptions { get; }
    internal ReleaseHandleDelegate ReleaseEnv { get; }
    internal ReleaseHandleDelegate ReleaseStatus { get; }
    internal ReleaseHandleDelegate ReleaseMemoryInfo { get; }
    internal ReleaseHandleDelegate ReleaseSession { get; }
    internal ReleaseHandleDelegate ReleaseValue { get; }
    internal ReleaseHandleDelegate ReleaseTypeInfo { get; }
    internal ReleaseHandleDelegate ReleaseTensorTypeAndShapeInfo { get; }
    internal ReleaseHandleDelegate ReleaseSessionOptions { get; }

    private OnnxRuntimeNativeApi(nint hModule, string loadedPath, string version, nint apiPtr)
    {
        _hModule = hModule;
        LoadedLibraryPath = loadedPath;
        RuntimeVersion = version;

        GetErrorMessage = Bind<GetErrorMessageDelegate>(apiPtr, SlotGetErrorMessage);
        CreateEnv = Bind<CreateEnvDelegate>(apiPtr, SlotCreateEnv);
        DisableTelemetryEvents = Bind<DisableTelemetryEventsDelegate>(apiPtr, SlotDisableTelemetryEvents);
        CreateSession = Bind<CreateSessionDelegate>(apiPtr, SlotCreateSession);
        CreateSessionFromArray = Bind<CreateSessionFromArrayDelegate>(apiPtr, SlotCreateSessionFromArray);
        Run = Bind<RunDelegate>(apiPtr, SlotRun);
        CreateSessionOptions = Bind<CreateSessionOptionsDelegate>(apiPtr, SlotCreateSessionOptions);
        DisableMemPattern = Bind<DisableMemPatternDelegate>(apiPtr, SlotDisableMemPattern);
        SetSessionGraphOptimizationLevel = Bind<SetSessionGraphOptimizationLevelDelegate>(apiPtr, SlotSetSessionGraphOptimizationLevel);
        SetIntraOpNumThreads = Bind<SetNumThreadsDelegate>(apiPtr, SlotSetIntraOpNumThreads);
        SetInterOpNumThreads = Bind<SetNumThreadsDelegate>(apiPtr, SlotSetInterOpNumThreads);
        SessionGetInputCount = Bind<SessionGetCountDelegate>(apiPtr, SlotSessionGetInputCount);
        SessionGetOutputCount = Bind<SessionGetCountDelegate>(apiPtr, SlotSessionGetOutputCount);
        SessionGetInputTypeInfo = Bind<SessionGetTypeInfoDelegate>(apiPtr, SlotSessionGetInputTypeInfo);
        SessionGetOutputTypeInfo = Bind<SessionGetTypeInfoDelegate>(apiPtr, SlotSessionGetOutputTypeInfo);
        SessionGetInputName = Bind<SessionGetNameDelegate>(apiPtr, SlotSessionGetInputName);
        SessionGetOutputName = Bind<SessionGetNameDelegate>(apiPtr, SlotSessionGetOutputName);
        CreateTensorWithDataAsOrtValue = Bind<CreateTensorWithDataAsOrtValueDelegate>(apiPtr, SlotCreateTensorWithDataAsOrtValue);
        IsTensor = Bind<IsTensorDelegate>(apiPtr, SlotIsTensor);
        GetTensorMutableData = Bind<GetTensorMutableDataDelegate>(apiPtr, SlotGetTensorMutableData);
        CastTypeInfoToTensorInfo = Bind<CastTypeInfoToTensorInfoDelegate>(apiPtr, SlotCastTypeInfoToTensorInfo);
        GetTensorElementType = Bind<GetTensorElementTypeDelegate>(apiPtr, SlotGetTensorElementType);
        GetDimensionsCount = Bind<GetDimensionsCountDelegate>(apiPtr, SlotGetDimensionsCount);
        GetDimensions = Bind<GetDimensionsDelegate>(apiPtr, SlotGetDimensions);
        GetTensorShapeElementCount = Bind<GetTensorShapeElementCountDelegate>(apiPtr, SlotGetTensorShapeElementCount);
        GetTensorTypeAndShape = Bind<GetTensorTypeAndShapeDelegate>(apiPtr, SlotGetTensorTypeAndShape);
        CreateCpuMemoryInfo = Bind<CreateCpuMemoryInfoDelegate>(apiPtr, SlotCreateCpuMemoryInfo);
        AllocatorFree = Bind<AllocatorFreeDelegate>(apiPtr, SlotAllocatorFree);
        GetAllocatorWithDefaultOptions = Bind<GetAllocatorWithDefaultOptionsDelegate>(apiPtr, SlotGetAllocatorWithDefaultOptions);
        ReleaseEnv = Bind<ReleaseHandleDelegate>(apiPtr, SlotReleaseEnv);
        ReleaseStatus = Bind<ReleaseHandleDelegate>(apiPtr, SlotReleaseStatus);
        ReleaseMemoryInfo = Bind<ReleaseHandleDelegate>(apiPtr, SlotReleaseMemoryInfo);
        ReleaseSession = Bind<ReleaseHandleDelegate>(apiPtr, SlotReleaseSession);
        ReleaseValue = Bind<ReleaseHandleDelegate>(apiPtr, SlotReleaseValue);
        ReleaseTypeInfo = Bind<ReleaseHandleDelegate>(apiPtr, SlotReleaseTypeInfo);
        ReleaseTensorTypeAndShapeInfo = Bind<ReleaseHandleDelegate>(apiPtr, SlotReleaseTensorTypeAndShapeInfo);
        ReleaseSessionOptions = Bind<ReleaseHandleDelegate>(apiPtr, SlotReleaseSessionOptions);
    }

    /// <summary>
    /// Attempts to load Windows 11 inbox <c>%SystemRoot%\System32\onnxruntime.dll</c> with
    /// <c>LOAD_LIBRARY_SEARCH_SYSTEM32</c> and bind ORT C API v14. Never searches cwd or PATH.
    /// Returns <c>null</c> cleanly on any unavailability or ABI mismatch.
    /// </summary>
    public static OnnxRuntimeNativeApi? TryLoadSystemInbox()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        string sysDir = Environment.SystemDirectory;
        if (string.IsNullOrWhiteSpace(sysDir) || !Path.IsPathFullyQualified(sysDir))
            return null;

        string dllPath = Path.Combine(sysDir, "onnxruntime.dll");
        if (!File.Exists(dllPath))
            return null;

        nint hModule = LoadLibraryExW(dllPath, nint.Zero, LoadLibrarySearchSystem32);
        if (hModule == nint.Zero)
            return null;

        try
        {
            nint getApiBasePtr = GetProcAddress(hModule, "OrtGetApiBase");
            if (getApiBasePtr == nint.Zero)
            {
                FreeLibrary(hModule);
                return null;
            }

            var getApiBase = Marshal.GetDelegateForFunctionPointer<OrtGetApiBaseDelegate>(getApiBasePtr);
            nint apiBasePtr = getApiBase();
            if (apiBasePtr == nint.Zero)
            {
                FreeLibrary(hModule);
                return null;
            }

            // OrtApiBase: { const OrtApi* (*GetApi)(uint32_t); const char* (*GetVersionString)(void); }
            nint getApiFnPtr = Marshal.ReadIntPtr(apiBasePtr, 0);
            nint getVerFnPtr = Marshal.ReadIntPtr(apiBasePtr, nint.Size);
            if (getApiFnPtr == nint.Zero || getVerFnPtr == nint.Zero)
            {
                FreeLibrary(hModule);
                return null;
            }

            var getApi = Marshal.GetDelegateForFunctionPointer<OrtGetApiDelegate>(getApiFnPtr);
            var getVer = Marshal.GetDelegateForFunctionPointer<OrtGetVersionStringDelegate>(getVerFnPtr);

            nint apiPtr = getApi(RequiredApiVersion);
            if (apiPtr == nint.Zero)
            {
                FreeLibrary(hModule);
                return null;
            }

            string version = Marshal.PtrToStringUTF8(getVer()) ?? "unknown";
            return new OnnxRuntimeNativeApi(hModule, dllPath, version, apiPtr);
        }
        catch
        {
            FreeLibrary(hModule);
            return null;
        }
    }

    internal bool CheckAndReleaseStatus(nint status)
    {
        if (status == nint.Zero)
            return true;
        ReleaseStatus(status);
        return false;
    }

    internal static nint AllocUtf8NullTerminated(string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        nint ptr = Marshal.AllocCoTaskMem(utf8.Length + 1);
        Marshal.Copy(utf8, 0, ptr, utf8.Length);
        Marshal.WriteByte(ptr, utf8.Length, 0);
        return ptr;
    }

    private static T Bind<T>(nint apiPtr, int slotIndex) where T : Delegate
    {
        nint fnPtr = Marshal.ReadIntPtr(apiPtr, slotIndex * nint.Size);
        if (fnPtr == nint.Zero)
            throw new EntryPointNotFoundException($"ORT v{RequiredApiVersion} slot {slotIndex} ({typeof(T).Name}) is null.");
        return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
    }

    public void Dispose()
    {
        nint handle = Interlocked.Exchange(ref _hModule, nint.Zero);
        if (handle != nint.Zero)
            FreeLibrary(handle);
    }
}
