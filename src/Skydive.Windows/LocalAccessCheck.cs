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
        LocalAccessProbeResult result = await RunStructuredAsync(includeScreen, monitor).ConfigureAwait(false);
        return result.Superseded ? null : result.SummaryMessage;
    }

    /// <summary>
    /// Single-flight, generation-fenced structured WGC + WASAPI local probe (5s hard timeout, zero polling).
    /// Returns explicit positive evidence (<see cref="LocalScreenProbeState.Verified"/>) rather than inferring
    /// readiness from <c>!ScreenDenied</c>, and never clears a confirmed <see cref="MicrophoneDenied"/> via device enumeration.
    /// </summary>
    public async Task<LocalAccessProbeResult> RunStructuredAsync(
        bool includeScreen,
        nint? monitor,
        CancellationToken externalCt = default)
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var check = externalCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, externalCt)
            : CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);
        CancellationToken ct = check.Token;
        CancellationTokenSource? previous;
        lock (_gate)
        {
            previous = _pending;
            _pending = check;
        }
        Cancel(previous);

        LocalScreenProbeState screenState = includeScreen
            ? LocalScreenProbeState.Unknown
            : LocalScreenProbeState.SkippedConversationOnly;
        string? screenMsg = null;
        try
        {
            // A device driver may ignore cancellation. Wait only for this check's own lifetime.
            if (includeScreen)
            {
                (screenState, screenMsg) = await Task.Run(() => ProbeScreenStructuredAsync(monitor, ct), ct).WaitAsync(ct);
            }
            else
            {
                screenMsg = "屏幕：仅对话模式，不检查截图。";
            }

            ct.ThrowIfCancellationRequested();
            (LocalMicrophoneProbeState micState, string micMsg) =
                await Task.Run(() => CheckMicrophoneStructured(ct), ct).WaitAsync(ct);

            lock (_gate)
            {
                if (!ReferenceEquals(check, _pending))
                {
                    return new LocalAccessProbeResult(
                        LocalScreenProbeState.Unknown,
                        LocalMicrophoneProbeState.Unknown,
                        string.Empty,
                        Superseded: true);
                }
                return new LocalAccessProbeResult(
                    screenState,
                    micState,
                    $"{screenMsg}\n{micMsg}\n不使用麦克风也可以输入文字。");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            bool timedOut = timeoutCts.IsCancellationRequested && !externalCt.IsCancellationRequested;
            lock (_gate)
            {
                if (!ReferenceEquals(check, _pending) || !timedOut)
                {
                    return new LocalAccessProbeResult(
                        LocalScreenProbeState.Unknown,
                        LocalMicrophoneProbeState.Unknown,
                        string.Empty,
                        Superseded: true);
                }
                string msg = screenMsg is null
                    ? "本机检查超时，未确认权限。请稍后重试。"
                    : $"{screenMsg}\n麦克风检查超时，仍可输入文字。";
                return new LocalAccessProbeResult(
                    screenMsg is null ? LocalScreenProbeState.Unavailable : screenState,
                    LocalMicrophoneProbeState.Unavailable,
                    msg,
                    TimedOut: true);
            }
        }
        finally
        {
            lock (_gate)
                if (ReferenceEquals(check, _pending))
                    _pending = null;
        }
    }

    private async Task<(LocalScreenProbeState State, string Message)> ProbeScreenStructuredAsync(nint? monitor, CancellationToken ct)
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
            return (LocalScreenProbeState.Unavailable,
                "屏幕：暂时无法验证截图。请解锁桌面、检查显示器或离开受保护窗口后重试。");
        }

        // Bind the result before optional microphone enumeration. A stale success must
        // never lift the denial of a newer check or Windows session.
        lock (_gate)
        {
            if (_pending?.Token == ct && !ct.IsCancellationRequested)
                _screenDenied = denied;
        }
        return denied
            ? (LocalScreenProbeState.Denied, ScreenDeniedMessage)
            : (LocalScreenProbeState.Verified, "屏幕：已获取并丢弃一帧，未保存或上传。");
    }

    private (LocalMicrophoneProbeState State, string Message) CheckMicrophoneStructured(CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            checkInputDevice();
            bool previouslyDenied = _microphoneDenied;
            return previouslyDenied
                ? (LocalMicrophoneProbeState.Denied,
                    "麦克风：已找到默认输入设备，但上次录音被系统拒绝。请确认系统麦克风隐私设置后重新开启语音验证。")
                : (LocalMicrophoneProbeState.DeviceFoundUnverified,
                    "麦克风：已找到默认输入设备，未录音。录音权限在开启语音时验证。");
        }
        catch (Exception ex) when (AudioCaptureEngine.IsMicrophoneAccessDenied(ex))
        {
            lock (_gate)
            {
                if (_pending?.Token == ct && !ct.IsCancellationRequested)
                    _microphoneDenied = true;
            }
            return (LocalMicrophoneProbeState.Denied, MicrophoneDeniedMessage);
        }
        catch (AssistantException ex)
        {
            return (LocalMicrophoneProbeState.Unavailable, ex.Message);
        }
    }
}
