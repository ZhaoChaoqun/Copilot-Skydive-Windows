using System.ComponentModel;
using System.Runtime.InteropServices;
using Skydive.Core;

namespace Skydive.Windows;

internal sealed class LocalAccessCheck(
    Func<nint?, CancellationToken, Task> verifyScreen,
    Action checkInputDevice)
{
    internal const string ScreenDeniedMessage = "Windows 拒绝截图。请右键悬浮条 → 权限与设备，检查系统设置后重新做本机检查。";
    internal const string MicrophoneDeniedMessage = "Windows 拒绝访问麦克风。请右键悬浮条 → 权限与设备 → Windows 麦克风隐私设置允许桌面应用访问；不使用麦克风仍可输入文字。";

    private readonly object _gate = new();
    private CancellationTokenSource? _pending;
    private volatile bool _screenDenied;
    private volatile bool _microphoneDenied;

    public bool ScreenDenied => _screenDenied;
    public bool MicrophoneDenied => _microphoneDenied;

    public void MarkMicrophoneDenied()
    {
        lock (_gate)
            _microphoneDenied = true;
    }

    public void ClearMicrophoneDenied()
    {
        lock (_gate)
            _microphoneDenied = false;
    }

    public void Invalidate(bool denied = false)
    {
        CancellationTokenSource? pending;
        lock (_gate)
        {
            if (denied)
                _screenDenied = true;
            pending = _pending;
            _pending = null;
        }
        Cancel(pending);
    }

    private static void Cancel(CancellationTokenSource? source)
    {
        try { source?.Cancel(); }
        catch (ObjectDisposedException) { } // A superseded check has already finished.
    }

    public async Task<string?> RunAsync(bool includeScreen, nint? monitor)
    {
        using var check = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        CancellationToken ct = check.Token;
        CancellationTokenSource? previous;
        lock (_gate)
        {
            previous = _pending;
            _pending = check;
        }
        Cancel(previous);

        string? screen = null;
        try
        {
            // A device driver may ignore cancellation. Wait only for this check's own lifetime.
            screen = includeScreen
                ? await Task.Run(() => ProbeScreenAsync(monitor, ct), ct).WaitAsync(ct)
                : "屏幕：仅对话模式，不检查截图。";
            ct.ThrowIfCancellationRequested();
            string microphone = await Task.Run(() => CheckMicrophone(ct), ct).WaitAsync(ct);
            lock (_gate)
            {
                if (!ReferenceEquals(check, _pending))
                    return null;
                return $"{screen}\n{microphone}\n不使用麦克风也可以输入文字。";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(check, _pending))
                    return null;
                return screen is null ? "本机检查超时，未确认权限。请稍后重试。" :
                    $"{screen}\n麦克风检查超时，仍可输入文字。";
            }
        }
        finally
        {
            lock (_gate)
                if (ReferenceEquals(check, _pending))
                    _pending = null;
        }
    }

    private async Task<string> ProbeScreenAsync(nint? monitor, CancellationToken ct)
    {
        bool denied;
        try
        {
            ct.ThrowIfCancellationRequested();
            await verifyScreen(monitor, ct).ConfigureAwait(false);
            denied = false;
        }
        catch (Exception ex) when (ScreenCaptureService.IsAccessDenied(ex))
        {
            denied = true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or HandoffCaptureUnavailableException or
            COMException or NotSupportedException or Win32Exception or TimeoutException)
        {
            return "屏幕：暂时无法验证截图。请解锁桌面、检查显示器或离开受保护窗口后重试。";
        }

        // Bind the result before optional microphone enumeration. A stale success must
        // never lift the denial of a newer check or Windows session.
        lock (_gate)
        {
            if (_pending?.Token == ct && !ct.IsCancellationRequested)
                _screenDenied = denied;
        }
        return denied ? ScreenDeniedMessage : "屏幕：已获取并丢弃一帧，未保存或上传。";
    }

    private string CheckMicrophone(CancellationToken ct)
    {
        try
        {
            checkInputDevice();
            bool previouslyDenied = _microphoneDenied;
            return previouslyDenied
                ? "麦克风：已找到默认输入设备，但上次录音被系统拒绝。请确认系统麦克风隐私设置后重新开启语音验证。"
                : "麦克风：已找到默认输入设备，未录音。录音权限在开启语音时验证。";
        }
        catch (Exception ex) when (AudioCaptureEngine.IsMicrophoneAccessDenied(ex))
        {
            lock (_gate)
            {
                if (_pending?.Token == ct && !ct.IsCancellationRequested)
                    _microphoneDenied = true;
            }
            return MicrophoneDeniedMessage;
        }
        catch (AssistantException ex)
        {
            return ex.Message;
        }
    }
}
