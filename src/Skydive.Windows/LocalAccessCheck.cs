using System.ComponentModel;
using System.Runtime.InteropServices;
using Skydive.Core;

namespace Skydive.Windows;

internal sealed class LocalAccessCheck(
    Func<nint?, CancellationToken, Task> verifyScreen,
    Action checkInputDevice)
{
    internal const string ScreenDeniedMessage = "Windows 拒绝截图。请右键悬浮条 → 权限与设备，检查系统设置后重新做本机检查。";

    private readonly object _gate = new();
    private CancellationTokenSource? _pending;
    private volatile bool _screenDenied;

    public bool ScreenDenied => _screenDenied;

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
        CancellationTokenSource? previous;
        lock (_gate)
        {
            previous = _pending;
            _pending = check;
        }
        Cancel(previous);

        try
        {
            // Return to the invoking dispatcher before accepting the result. Neither device
            // enumeration nor frame acquisition requires a model, a voice session or a login.
            var result = await Task.Run(() => ProbeAsync(includeScreen, monitor, check.Token), check.Token);
            lock (_gate)
            {
                if (!ReferenceEquals(check, _pending))
                    return null;
                check.Token.ThrowIfCancellationRequested();
                // An unavailable display is not an authorization and cannot lift a previous denial.
                if (result.Denied is { } denied)
                    _screenDenied = denied;
                return $"{result.Screen}\n{result.Microphone}\n不使用麦克风也可以输入文字。";
            }
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested)
        {
            lock (_gate)
                return ReferenceEquals(check, _pending) ? "本机检查超时，未确认权限。请稍后重试。" : null;
        }
        finally
        {
            lock (_gate)
                if (ReferenceEquals(check, _pending))
                    _pending = null;
        }
    }

    private async Task<(bool? Denied, string Screen, string Microphone)> ProbeAsync(
        bool includeScreen, nint? monitor, CancellationToken ct)
    {
        bool? denied = null;
        string screen = "屏幕：仅对话模式，不检查截图。";
        if (includeScreen)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                await verifyScreen(monitor, ct).ConfigureAwait(false);
                denied = false;
                screen = "屏幕：已获取并丢弃一帧，未保存或上传。";
            }
            catch (Exception ex) when (ScreenCaptureService.IsAccessDenied(ex))
            {
                denied = true;
                screen = ScreenDeniedMessage;
            }
            catch (Exception ex) when (ex is InvalidOperationException or HandoffCaptureUnavailableException or
                COMException or NotSupportedException or Win32Exception or TimeoutException)
            {
                screen = "屏幕：暂时无法验证截图。请解锁桌面、检查显示器或离开受保护窗口后重试。";
            }
        }

        ct.ThrowIfCancellationRequested();
        string microphone;
        try
        {
            checkInputDevice();
            microphone = "麦克风：已找到默认输入设备，未录音。录音权限在开启语音时验证。";
        }
        catch (AssistantException ex)
        {
            microphone = ex.Message;
        }
        return (denied, screen, microphone);
    }
}
