using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Skydive.Core;

namespace Skydive.Windows;

internal static class Microphone
{
    private static readonly SemaphoreSlim Device = new(1, 1);

    public static async Task<string> ListenAsync(AzureConnection connection, IProgress<VoiceUpdate> progress,
        CancellationToken cancellation)
    {
        await Device.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await Task.Run(RequireInputDevice, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            using var voice = new VoiceLive();
            return await voice.TranscribeAsync(connection, CaptureAsync(), progress, cancellation).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new AssistantException("麦克风长时间未返回音频，已停止语音。");
        }
        finally
        {
            Device.Release();
        }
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

    private static async IAsyncEnumerable<byte[]> CaptureAsync(
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var microphone = OpenMicrophone();
        var audio = Channel.CreateBounded<byte[]>(24);
        AssistantException? failure = null;
        int closing = 0;
        void Fail(AssistantException error)
        {
            Interlocked.CompareExchange(ref failure, error, null);
            audio.Writer.TryComplete(error);
        }
        microphone.DataAvailable += (_, data) =>
        {
            if (cancellation.IsCancellationRequested || Volatile.Read(ref closing) != 0 || data.BytesRecorded == 0) return;
            if (!audio.Writer.TryWrite(data.Buffer[..data.BytesRecorded]))
            {
                Fail(new AssistantException("语音上传跟不上录音速度，已停止语音。"));
                microphone.StopRecording();
            }
        };
        microphone.RecordingStopped += (_, args) =>
        {
            if (cancellation.IsCancellationRequested || Volatile.Read(ref closing) != 0) return;
            Fail(args.Exception == null ? new AssistantException("麦克风连接中断，已停止语音。") :
                DeviceError(args.Exception.HResult));
        };
        cancellation.ThrowIfCancellationRequested();
        try { microphone.StartRecording(); }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException)
        {
            throw DeviceError(error.HResult);
        }
        using var registration = cancellation.Register(microphone.StopRecording);
        try
        {
            while (await audio.Reader.WaitToReadAsync(cancellation).AsTask()
                       .WaitAsync(TimeSpan.FromSeconds(5), cancellation).ConfigureAwait(false))
            {
                while (audio.Reader.TryRead(out var block))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref failure) is { } error) throw error;
                    yield return block;
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref closing, 1);
            microphone.StopRecording();
            audio.Writer.TryComplete();
            if (!cancellation.IsCancellationRequested && Volatile.Read(ref failure) is { } error) throw error;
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
