using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using Skydive.Core;

namespace Skydive.Windows;

internal sealed class WindowsActionReviewHost(
    Dispatcher dispatcher, PhysicalMouseHookMonitor monitor, DesktopActions actions) : IActionReviewHost
{
    private static readonly SemaphoreSlim ProbeSlots = new(2, 2);
    private static readonly TimeSpan ProbeBudget = TimeSpan.FromMilliseconds(15);
    private ActionReviewHud? _hud;

    public async Task<ActionReviewTarget?> InspectAsync(WireAction action, CapturedFrame frame, DesktopPixel? anchor,
        LiveFocusIdentity focus, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string app = ExternalAppTracker.ResolveEffectiveApp(focus.WindowHandle, focus.ProcessId).AppName;
        if (string.IsNullOrWhiteSpace(app))
            throw new AssistantException("无法确认当前应用，操作已停止。");

        if (action is ConfirmAction pause)
        {
            if (!DesktopEnvironmentAdapter.TryMapImagePointToDesktop(frame, pause.X, pause.Y,
                    false, false, false, null, out var point, out _, out _, out _))
                throw new AssistantException("确认位置不在当前画面内。");
            return new(ReviewActionKind.Pacing, point, focus, app);
        }

        if (action is ClickAction { Button: "left" } or HoldAction { Target: "left" or "primary" or "lmb" })
        {
            if (action is HoldAction { X: { } x, Y: { } y } hold)
            {
                if (!DesktopEnvironmentAdapter.TryMapImagePointToDesktop(frame, x, y, hold.RelativeX, hold.RelativeY,
                        !hold.RelativeX && !hold.RelativeY && DesktopEnvironmentAdapter.IsImplicitNormalized(x, y),
                        null, out var holdPixel, out _, out _, out _))
                    throw new AssistantException("无法核对按住鼠标的目标。");
                anchor = holdPixel;
            }
            if (anchor is null && action is HoldAction && actions.TryGetCurrentCursorPixel(out var current))
                anchor = current;
            return anchor is { } click ? await InspectButtonAsync(click, focus, app, ct).ConfigureAwait(false) : null;
        }

        var kind = DesktopActions.GuardedShortcut(action, app, actions.HeldInputs);
        if (kind is null)
            return null;
        PixelRect bounds = ExternalAppTracker.GetWindowBounds(focus.WindowHandle);
        if (!bounds.IsValid)
            throw new AssistantException("无法核对目标窗口，操作已停止。");
        return new(kind.Value, new(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2), focus, app);
    }

    internal static ReviewActionKind? ClassifyButton(ControlType role, string label)
    {
        if (role != ControlType.Button && role != ControlType.MenuItem && role != ControlType.SplitButton)
            return null;
        return label.Trim().ToLowerInvariant() switch
        {
            "发送" or "发送邮件" or "发送消息" or "send" or "send email" or "send message" => ReviewActionKind.Send,
            "删除" or "永久删除" or "delete" or "delete permanently" => ReviewActionKind.Delete,
            "提交" or "submit" => ReviewActionKind.Submit,
            "支付" or "确认付款" or "购买" or "pay" or "purchase" or "confirm payment" or "buy now" => ReviewActionKind.Payment,
            _ => null
        };
    }

    private static Task<ActionReviewTarget?> InspectButtonAsync(
        DesktopPixel point, LiveFocusIdentity focus, string app, CancellationToken ct) =>
        ProbeButtonAsync(() =>
        {
            var element = AutomationElement.FromPoint(new Point(point.X, point.Y));
            if (element is null)
                return null;
            var info = element.Current;
            string label = info.Name?.Trim() ?? string.Empty;
            var role = info.ControlType;
            var kind = ClassifyButton(role, label);
            if (kind is null)
                return null;
            return (new ActionReviewTarget(kind.Value, point, focus, app, label), () =>
            {
                if (!ActionGate.IsPointOnWindow(point, focus.WindowHandle))
                    return null;
                int[]? runtimeId = element.GetRuntimeId();
                return runtimeId is { Length: > 0 } ? $"{info.ProcessId}:{role.Id}:{string.Join('.', runtimeId)}" : null;
            });
        }, ct);

    internal static async Task<ActionReviewTarget?> ProbeButtonAsync(
        Func<(ActionReviewTarget Target, Func<string?> ReadIdentity)?> lookup, CancellationToken ct)
    {
        if (!ProbeSlots.Wait(0))
            return null;
        ActionReviewTarget? classified = null;
        // A timed-out UIA call still owns its slot until the provider really returns.
        var probe = Task.Run(() =>
        {
            try
            {
                if (lookup() is not { } hit)
                    return null;
                // Once a dangerous button is known, a missing RuntimeId must fail closed, not look like a miss.
                Volatile.Write(ref classified, hit.Target);
                return hit.Target with { ControlIdentity = hit.ReadIdentity() };
            }
            catch (Exception e) when (e is ElementNotAvailableException or COMException or InvalidOperationException
                or UnauthorizedAccessException or Win32Exception)
            {
                return Volatile.Read(ref classified);
            }
            finally { ProbeSlots.Release(); }
        }, CancellationToken.None);
        try { return await probe.WaitAsync(ProbeBudget, ct).ConfigureAwait(false); }
        catch (TimeoutException) { return Volatile.Read(ref classified); }
    }

    internal static async Task<bool> VerifyButtonAsync(ActionReviewTarget target, CancellationToken ct) =>
        target.ControlIdentity is not null && ActionGate.IsPointOnWindow(target.Point, target.Focus.WindowHandle) &&
        await InspectButtonAsync(target.Point, target.Focus, target.App, ct).ConfigureAwait(false) == target;

    public Task<bool> ShowAsync(ActionReviewPrompt prompt, Action<Guid, bool> respond, CancellationToken ct) =>
        dispatcher.InvokeAsync(() =>
        {
            if (_hud is not null || ActionGate.GetForegroundWindow() != prompt.Target.Focus.WindowHandle)
                return false;
            var controls = new ReviewControls(prompt, respond);
            var hud = new ActionReviewHud(prompt, controls);
            _hud = hud;
            DesktopPixel? pointer = null;
            if (prompt.Target.ControlIdentity is not null)
            {
                if (!actions.TryGetCurrentCursorPixel(out var live))
                    return false;
                pointer = live;
            }
            return hud.Show(pointer) && monitor.ArmReview(prompt.TurnEpoch, controls);
        }, DispatcherPriority.Send, ct).Task;

    public Task HideAsync(Guid id) => dispatcher.InvokeAsync(() =>
    {
        if (_hud is not { } hud || hud.Id != id)
            return;
        _hud = null;
        monitor.DisarmReview(hud.Controls);
        hud.Dispose();
    }, DispatcherPriority.Send).Task;
}
