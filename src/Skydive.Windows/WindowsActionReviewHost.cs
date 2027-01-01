using System.Runtime.InteropServices;
using System.Windows.Threading;
using Skydive.Core;

namespace Skydive.Windows;

internal sealed class WindowsActionReviewHost(
    Dispatcher dispatcher, PhysicalMouseHookMonitor monitor) : IActionReviewHost
{
    private ActionReviewHud? _hud;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    public Task<ActionReviewTarget?> InspectAsync(WireAction action, CapturedFrame frame, DesktopPixel? anchor,
        LiveFocusIdentity focus, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // PR #194: Enterprise Guardrail hotkey & UIA button interception rules removed;
        // only model-initiated `confirm` pacing pauses invoke the local review HUD (zero UIA probes).
        if (action is not ConfirmAction pause)
            return Task.FromResult<ActionReviewTarget?>(null);

        string app = ExternalAppTracker.ResolveEffectiveApp(focus.WindowHandle, focus.ProcessId).AppName;
        if (string.IsNullOrWhiteSpace(app))
            throw new AssistantException("无法确认当前应用，操作已停止。");

        if (!DesktopEnvironmentAdapter.TryMapImagePointToDesktop(frame, pause.X, pause.Y,
                false, false, false, null, out var point, out _, out _, out _))
            throw new AssistantException("确认位置不在当前画面内。");
        return Task.FromResult<ActionReviewTarget?>(new ActionReviewTarget(ReviewActionKind.Pacing, point, focus, app));
    }

    public Task<bool> ShowAsync(ActionReviewPrompt prompt, Action<Guid, bool> respond, CancellationToken ct) =>
        dispatcher.InvokeAsync(() =>
        {
            if (_hud is not null || ActionGate.GetForegroundWindow() != prompt.Target.Focus.WindowHandle)
                return false;
            var controls = new ReviewControls(prompt, respond);
            var hud = new ActionReviewHud(prompt, controls);
            _hud = hud;
            DesktopPixel? pointer = GetCursorPos(out var pt) ? new DesktopPixel(pt.X, pt.Y) : null;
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
