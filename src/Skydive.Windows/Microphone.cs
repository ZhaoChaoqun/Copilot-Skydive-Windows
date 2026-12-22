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
        using var voice = new VoiceLive();
        try
        {
            return await voice.TranscribeAsync(connection, CaptureAsync(finish), progress, cancellation);
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException)
        {
            cancellation.ThrowIfCancellationRequested();
            throw new AssistantException("无法使用麦克风。请检查默认输入设备和 Windows 的桌面应用麦克风权限。");
        }
    }

    private static async IAsyncEnumerable<byte[]> CaptureAsync(CancellationToken finish,
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var microphone = new WasapiCapture { WaveFormat = new WaveFormat(VoiceLive.SampleRate, 16, 1) };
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
            if (args.Exception != null || !stop.IsCancellationRequested)
                audio.Writer.TryComplete(new AssistantException("麦克风连接中断，已停止听写。"));
            else
                audio.Writer.TryComplete();
        };
        using var registration = stop.Token.Register(microphone.StopRecording);
        stop.Token.ThrowIfCancellationRequested();
        microphone.StartRecording();
        stop.CancelAfter(TimeSpan.FromMinutes(1));
        cancellation.ThrowIfCancellationRequested();
        await foreach (var block in audio.Reader.ReadAllAsync(cancellation).ConfigureAwait(false))
        {
            cancellation.ThrowIfCancellationRequested();
            yield return block;
        }
    }
}
