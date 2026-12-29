using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using Skydive.Core;

namespace Skydive.Windows;

public partial class AssistantPane
{
    private bool _hasVoiceGrant;
    internal bool RequiresPushToTalk { get; set; }

    private async void ToggleVoice(object sender, RoutedEventArgs e) => await ToggleVoiceAsync();

    internal Task ToggleVoiceAsync()
    {
        if (!VoiceActive) return StartVoiceAsync(null);
        StopVoice();
        return Task.CompletedTask;
    }

    private async void ChooseVoiceWindow(object sender, RoutedEventArgs e) =>
        await ChooseVoiceWindowAsync(Window.GetWindow((DependencyObject)sender));

    internal async Task ChooseVoiceWindowAsync(Window owner)
    {
        if (!VoiceActive) return;
        bool revoking = _hasVoiceGrant;
        StopVoice();
        if (revoking) return;

        // Stop the old source first: no speech recorded before consent can use the new grant.
        using var choice = Begin("麦克风已关闭，正在选择窗口权限。");
        VoiceGrant? grant = null;
        try
        {
            _consent = new VoiceConsent(WindowAccess.ListWindows()) { Owner = owner };
            if (_consent.ShowDialog() == true && _operation == choice && !choice.IsCancellationRequested)
                grant = _consent.Grant;
        }
        catch (Win32Exception error)
        {
            Status.Text = $"无法列出窗口，语音已关闭（Windows 错误 {error.NativeErrorCode}）。";
            HudMessage?.Invoke(Status.Text);
            return;
        }
        finally
        {
            _consent = null;
            if (_operation == choice) End();
        }
        if (choice.IsCancellationRequested) return;
        if (grant == null)
        {
            Status.Text = "未授权，语音已关闭。";
            HudMessage?.Invoke("");
            return;
        }
        await StartVoiceAsync(grant);
    }

    internal async Task StartVoiceAsync(VoiceGrant? grant)
    {
        if (_operation != null) return;
        if (RequiresPushToTalk)
        {
            Status.Text = "按住说话仅支持桌面 Agent。请返回悬浮条开启桌面 Agent 模式，或使用文字输入。";
            HudMessage?.Invoke(Status.Text);
            return;
        }
        ClearPicture();
        ClearActive();
        Targets.ItemsSource = null;
        AttachmentPicker.IsExpanded = false;
        using var run = Begin("");
        _frameId = 0;
        _hasVoiceGrant = grant != null;
        VoiceActive = true;
        VoiceButton.Content = "关闭语音";
        VoiceButton.IsEnabled = true;
        VoiceStrip.Visibility = Visibility.Visible;
        Permissions.Content = grant == null ? "窗口权限" : "撤销并停止";
        string scope = grant == null ? "不看屏 · 不控制" :
            $"{grant.Label} · {grant.Target.App} ({grant.Target.ProcessId}) · {grant.Target.Title}";
        VoiceState.ToolTip = grant == null ? scope : $"{grant.Label} · {grant.Target.Caption}";
        void State(string state)
        {
            VoiceState.Text = $"{state} · {scope}";
            Status.Text = "语音终稿自动发送 · 再次点击麦克风停止";
        }
        try
        {
            WindowFrame? frame = null;
            if (grant != null)
            {
                State("切换窗口");
                frame = await WindowAccess.ActivateAsync(grant.Target, run.Token, message =>
                {
                    if (_operation != run) return;
                    Status.Text = message;
                    HudMessage?.Invoke(message);
                });
                frame.RequireCurrent(run.Token);
                if (_operation != run) return;
                HudMessage?.Invoke("");
                _capturing = frame;
                _watch.Start();
                if (grant.AllowListScroll)
                    _voiceControl = new VoiceScrollSession(grant.Target, grant.AllowListScroll, run.Token);
            }
            VoiceFrameSource? screen = grant?.ShareWindow == true && frame != null
                ? new VoiceFrameSource(token => WindowLocator.PreviewAsync(frame, token), frame.RequireCurrent)
                : null;
            while (_operation == run && !run.IsCancellationRequested)
            {
                State("连接中");
                frame?.RequireCurrent(run.Token);
                bool accepting = true;
                var progress = new Progress<VoiceUpdate>(update =>
                {
                    if (!accepting || _operation != run || run.IsCancellationRequested) return;
                    State(update.Phase switch
                    {
                        VoicePhase.Listening => "监听中",
                        VoicePhase.Speaking => "说话中",
                        VoicePhase.Recognizing => "转写中 · 麦克风已关",
                        _ => throw new ArgumentOutOfRangeException()
                    });
                    if (update.Text.Length == 0) return;
                    Interim.Visibility = Visibility.Visible;
                    Interim.Text = update.Text;
                    Interim.ScrollToEnd();
                    // Never emit live voice transcripts onto the top HUD (macOS parity: no transcripts on top HUD).
                });
                string final;
                try { final = (await _listen(Connection, progress, run.Token)).Trim(); }
                finally { accepting = false; }
                if (_operation != run || run.IsCancellationRequested) return;
                Interim.Clear();
                Interim.Visibility = Visibility.Collapsed;
                if (final.Length == 0)
                {
                    HudMessage?.Invoke("没有听清，请再说一次。");
                    continue;
                }
                State("回答中 · 麦克风已关");
                await AnswerVoiceAsync(final, frame, screen, _voiceControl, run);
            }
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (Exception error) when (error is AssistantException or LocatorException or ElementNotAvailableException
            or COMException or Win32Exception or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or NotSupportedException or IOException or TimeoutException or OperationCanceledException)
        {
            if (_operation != run) return;
            string reason = error is AssistantException or LocatorException ? error.Message :
                $"无法完成语音或窗口读取（0x{error.HResult:X8}）。";
            Cancel(reason + " 语音已关闭，窗口权限已撤销。");
            HudMessage?.Invoke(Status.Text);
        }
        finally
        {
            if (_operation == run) StopVoice();
        }
    }

    private async Task AnswerVoiceAsync(string final, WindowFrame? frame, VoiceFrameSource? screen,
        VoiceScrollSession? control, CancellationTokenSource run)
    {
        using var frameEnded = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(frameEnded.Token);
        var token = turn.Token;
        var direction = VoiceAccess.Direction(final);
        try
        {
            frame?.RequireCurrent(token);
            Welcome.Visibility = Visibility.Collapsed;
            ActivePanel.Visibility = Visibility.Visible;
            ActiveQuestion.Text = final;
            Answer.Clear();
            Feed.ScrollToEnd();
            ScrollTicket? ticket = null;
            string notExecuted = "未授权控制，未执行。";
            if (control?.UserTookOver == true) throw new LocatorException("用户已接管，未执行。");
            if (direction != null && control != null && frame != null)
            {
                try { ticket = await control.BindFrameAsync(frame, ++_frameId, frameEnded.Token); }
                catch (LocatorException error)
                {
                    notExecuted = $"本轮只读，未执行滚动。{error.Message}";
                }
            }
            token.ThrowIfCancellationRequested();
            frame?.RequireCurrent(token);
            if (control?.UserTookOver == true) throw new LocatorException("用户已接管，未执行。");
            var progress = new Progress<string>(text =>
            {
                if (_operation != run || token.IsCancellationRequested || direction != null) return;
                Answer.Text = text;
                HudMessage?.Invoke(text);
                Feed.ScrollToEnd();
            });
            var reply = await _service.AskVoiceAsync(Connection, final, _history.ToArray(), screen, progress, token);
            token.ThrowIfCancellationRequested();
            frame?.RequireCurrent(token);
            string answer = reply.Text;
            if (direction is { } requested)
            {
                if (control?.UserTookOver == true) throw new LocatorException("用户已接管，未执行。");
                // Never display an unverified model claim as the result of a local action.
                answer = ticket == null ? notExecuted : VoiceAccess.Describe(await ticket.ExecuteAsync(requested, token));
                token.ThrowIfCancellationRequested();
            }
            if (_operation != run) return;
            if (screen == null && direction == null) Remember(final, answer);
            else Answer.Text = answer;
            HudMessage?.Invoke(answer);
            Feed.ScrollToEnd();
        }
        finally
        {
            turn.Cancel();
            frameEnded.Cancel();
        }
    }
}
