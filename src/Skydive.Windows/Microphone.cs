using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Skydive.Core;

namespace Skydive.Windows;

internal static class Microphone
{
    public static async Task<string> DictateAsync(AzureConnection connection, IProgress<DictationUpdate> progress,
        CancellationToken finish, CancellationToken cancellation)
    {
        await Task.Run(RequireInputDevice, cancellation);
        cancellation.ThrowIfCancellationRequested();
        using var voice = new VoiceLive();
        return await voice.TranscribeAsync(connection, CaptureAsync(finish), progress, cancellation);
    }

    internal static void RequireInputDevice()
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

    internal static AssistantException DeviceError(int code) => new((unchecked((uint)code) switch
    {
        0x80070490 => "Windows 找不到默认麦克风。请在“设置 → 系统 → 声音 → 输入”选择设备，或接入 USB 麦克风。",
        0x80070005 => "Windows 拒绝访问麦克风。请在“隐私和安全性 → 麦克风”中允许桌面应用访问。",
        0x88890004 => "麦克风已断开或默认设备发生变化。请重新选择输入设备。",
        0x88890008 => "麦克风不支持所需的音频格式，请尝试其他输入设备。",
        0x8889000A => "麦克风正被其他应用独占，请关闭占用它的应用后重试。",
        0x88890010 => "Windows 音频服务未运行，请检查系统声音设置。",
        _ => "麦克风初始化或录音失败，请检查输入设备和音频驱动。"
    }) + $" (0x{code:X8})");

    private static async IAsyncEnumerable<byte[]> CaptureAsync(CancellationToken finish,
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var microphone = OpenMicrophone();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(finish, cancellation);
        var audio = Channel.CreateBounded<byte[]>(24);
        microphone.DataAvailable += (_, data) =>
        {
            if (stop.IsCancellationRequested || data.BytesRecorded == 0) return;
            if (!audio.Writer.TryWrite(data.Buffer[..data.BytesRecorded]))
            {
                audio.Writer.TryComplete(new AssistantException("语音上传跟不上录音速度，已停止听写。"));
                microphone.StopRecording();
            }
        };
        microphone.RecordingStopped += (_, args) =>
        {
            if (args.Exception != null)
                audio.Writer.TryComplete(DeviceError(args.Exception.HResult));
            else if (!stop.IsCancellationRequested)
                audio.Writer.TryComplete(new AssistantException("麦克风连接中断，已停止听写。"));
            else
                audio.Writer.TryComplete();
        };
        using var registration = stop.Token.Register(microphone.StopRecording);
        stop.Token.ThrowIfCancellationRequested();
        try { microphone.StartRecording(); }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException)
        {
            throw DeviceError(error.HResult);
        }
        stop.CancelAfter(TimeSpan.FromMinutes(1));
        cancellation.ThrowIfCancellationRequested();
        await foreach (var block in audio.Reader.ReadAllAsync(cancellation).ConfigureAwait(false))
        {
            cancellation.ThrowIfCancellationRequested();
            yield return block;
        }
    }

    private static WasapiCapture OpenMicrophone()
    {
        try { return new WasapiCapture { WaveFormat = new WaveFormat(VoiceLive.SampleRate, 16, 1) }; }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException)
        {
            throw DeviceError(error.HResult);
        }
    }
}
