using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;
using Skydive.Core;

namespace Skydive.Windows;

internal enum ScrollDirection { Up = 1, Down = 2 }
internal enum ScrollStatus { Rejected, Unverified, Unchanged, Verified }
internal sealed record ScrollResult(ScrollStatus Status, double? Before, double? After, string Detail);

internal sealed class ScrollTicket(Func<ScrollDirection, CancellationToken, Task<ScrollResult>> execute)
{
    private Func<ScrollDirection, CancellationToken, Task<ScrollResult>>? _execute = execute;

    public Task<ScrollResult> ExecuteAsync(ScrollDirection direction, CancellationToken turn)
    {
        var run = Interlocked.Exchange(ref _execute, null);
        return run == null
            ? Task.FromResult(new ScrollResult(ScrollStatus.Rejected, null, null, "本帧的滚动许可已使用。"))
            : run(direction, turn);
    }
}

internal sealed record ListState(WindowFrame Frame, string FocusId, string ListId, PixelRect Bounds, double Percent);

internal interface IListSurface
{
    uint LastInput();
    Task<ListState> ObserveAsync(WindowFrame frame, CancellationToken cancellation,
        Func<ListState, CancellationToken, ScrollDirection>? authorize = null);
}

// Construct once from the local session's separate control grant, never from Wire or image consent.
internal sealed class VoiceScrollSession
{
    private readonly WindowTarget _target;
    private readonly CancellationToken _revoked;
    private readonly IListSurface _surface;
    private readonly uint _inputAtGrant;
    private readonly object _gate = new();
    private long _latest;

    public VoiceScrollSession(WindowTarget target, bool allowListScroll, CancellationToken revoked)
        : this(target, allowListScroll, revoked, new WindowsList()) { }

    internal VoiceScrollSession(WindowTarget target, bool allowListScroll, CancellationToken revoked, IListSurface surface)
    {
        if (!allowListScroll || !revoked.CanBeCanceled || revoked.IsCancellationRequested ||
            target.ProcessId == Environment.ProcessId || target.Handle == 0)
            throw new LocatorException("没有有效的外部窗口列表滚动授权。");
        _target = target;
        _revoked = revoked;
        _surface = surface;
        _inputAtGrant = surface.LastInput();
    }

    public bool UserTookOver
    {
        get
        {
            try { return _surface.LastInput() != _inputAtGrant; }
            catch (LocatorException) { return true; }
        }
    }

    public async Task<ScrollTicket> BindFrameAsync(WindowFrame frame, long frameId, CancellationToken frameEnded)
    {
        if (frame.Target != _target || !frameEnded.CanBeCanceled)
            throw new LocatorException("控制授权与窗口或画面不匹配。");
        using var binding = CancellationTokenSource.CreateLinkedTokenSource(_revoked, frameEnded);
        binding.Token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (frameId <= _latest) throw new LocatorException("画面代次已过期或已申请过滚动许可。");
            Volatile.Write(ref _latest, frameId);
        }
        long start = Stopwatch.GetTimestamp();
        uint input = _surface.LastInput();
        ListState original;
        try
        {
            original = await _surface.ObserveAsync(frame, binding.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (ProviderFailure(error))
        {
            throw new LocatorException("无法确认应用权限或列表状态，本帧不允许滚动。");
        }
        RequireCurrent(binding.Token);
        if (original.Frame != frame || !ValidPercent(original.Percent))
            throw new LocatorException("无法核对列表位置。");
        return new ScrollTicket(Execute);

        void RequireCurrent(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _latest) != frameId || Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(15) ||
                _surface.LastInput() != input)
                throw new LocatorException("画面已过期或用户已接管。");
        }

        async Task<ScrollResult> Execute(ScrollDirection direction, CancellationToken turn)
        {
            if (!turn.CanBeCanceled || direction is not (ScrollDirection.Up or ScrollDirection.Down))
                return new(ScrollStatus.Rejected, null, null, "仅支持可取消回合中的列表上滚或下滚。");
            using var run = CancellationTokenSource.CreateLinkedTokenSource(_revoked, frameEnded, turn);
            var token = run.Token;
            int attempted = 0;
            try
            {
                RequireCurrent(token);
                await _surface.ObserveAsync(frame, token, (live, worker) =>
                {
                    if (live != original || (direction == ScrollDirection.Up ? live.Percent == 0 : live.Percent == 100))
                        throw new LocatorException("列表、焦点或滚动位置已变化，或已到边界。");
                    RequireCurrent(worker);
                    if (Interlocked.Exchange(ref attempted, 1) != 0)
                        throw new LocatorException("禁止重复投递。");
                    return direction;
                }).ConfigureAwait(false);
                if (Volatile.Read(ref attempted) == 0) throw new LocatorException("未投递滚动请求。");

                // Reacquire the focused element; never use the pre-action pattern as verification.
                for (int i = 0; i < 3; i++)
                {
                    await Task.Delay(80, token).ConfigureAwait(false);
                    RequireCurrent(token);
                    var after = await _surface.ObserveAsync(frame, token).ConfigureAwait(false);
                    RequireCurrent(token);
                    // WPF can move focus from the item to its owning list when UIA scrolls it.
                    if (!ValidPercent(after.Percent) || after.Frame != original.Frame ||
                        after.ListId != original.ListId || after.Bounds != original.Bounds ||
                        (after.FocusId != original.FocusId && after.FocusId != original.ListId))
                        throw new LocatorException("动作后无法确认同一个列表。");
                    if (after.Percent == original.Percent) continue;
                    bool expected = direction == ScrollDirection.Down
                        ? after.Percent > original.Percent : after.Percent < original.Percent;
                    return new(expected ? ScrollStatus.Verified : ScrollStatus.Unverified,
                        original.Percent, after.Percent, expected ? "同一列表的滚动方向已核实。" : "变化方向不符，不重试。");
                }
                return new(ScrollStatus.Unchanged, original.Percent, original.Percent, "未观察到变化，不重试。");
            }
            catch (Exception error) when (error is LocatorException or OperationCanceledException || ProviderFailure(error))
            {
                return Volatile.Read(ref attempted) == 0
                    ? new(ScrollStatus.Rejected, null, null, "未通过授权、输入或目标复核，已停止。")
                    : new(ScrollStatus.Unverified, original.Percent, null, "可能已滚动，无法核实，不重试。");
            }
        }
    }

    private static bool ValidPercent(double value) => value is >= 0 and <= 100;

    private static bool ProviderFailure(Exception error) => error is ElementNotAvailableException or
        COMException or Win32Exception or InvalidOperationException or UnauthorizedAccessException or
        ArgumentException or NotSupportedException or System.Security.SecurityException;

    private sealed class WindowsList : IListSurface
    {
        public uint LastInput()
        {
            var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (!GetLastInputInfo(ref info)) throw new LocatorException("无法核对用户输入状态。");
            return info.Tick;
        }

        public Task<ListState> ObserveAsync(WindowFrame frame, CancellationToken cancellation,
            Func<ListState, CancellationToken, ScrollDirection>? authorize = null) =>
            WindowLocator.RunReaderAsync(frame, cancellation, token =>
            {
                RequireOrdinaryProcess(Environment.ProcessId);
                RequireOrdinaryProcess(frame.Target.ProcessId);
                if (!WindowLocator.ReadControls(frame, null, token).SafeForPixels)
                    throw new LocatorException("拒绝包含受保护、编辑、文档或跨进程区域的窗口。");

                var focus = AutomationElement.FocusedElement ?? throw NoList();
                var info = focus.Current;
                if (info.ProcessId != frame.Target.ProcessId || !info.HasKeyboardFocus || info.IsPassword ||
                    !info.IsEnabled || info.IsOffscreen) throw NoList();
                var walker = TreeWalker.ControlViewWalker;
                var list = info.ControlType == ControlType.ListItem ? walker.GetParent(focus) : focus;
                if (list == null) throw NoList();
                var current = list.Current;
                var rect = current.BoundingRectangle;
                if (current.ControlType != ControlType.List || current.ProcessId != frame.Target.ProcessId ||
                    current.IsPassword || !current.IsEnabled || current.IsOffscreen ||
                    !PixelRect.TryEnclose(rect.Left, rect.Top, rect.Right, rect.Bottom, out var box) ||
                    !WindowAccess.IsUncovered(frame, box)) throw NoList();

                var root = AutomationElement.FromHandle(frame.Target.Handle) ?? throw NoList();
                var node = list;
                for (int depth = 0; !Automation.Compare(node, root); depth++)
                {
                    if (depth >= 32 || node.Current.ProcessId != frame.Target.ProcessId) throw NoList();
                    token.ThrowIfCancellationRequested();
                    node = walker.GetParent(node) ?? throw NoList();
                }
                if (!list.TryGetCurrentPattern(ScrollPattern.Pattern, out var value) ||
                    value is not ScrollPattern scroll || !scroll.Current.VerticallyScrollable) throw NoList();
                var state = new ListState(frame, Identity(focus), Identity(list), box, scroll.Current.VerticalScrollPercent);
                if (!ValidPercent(state.Percent) || !focus.Current.HasKeyboardFocus ||
                    AutomationElement.FocusedElement is not { } active || !Automation.Compare(focus, active) ||
                    !WindowAccess.IsUncovered(frame, box))
                    throw NoList();
                frame.RequireCurrent(token);
                if (authorize != null)
                {
                    var direction = authorize(state, token);
                    token.ThrowIfCancellationRequested();
                    scroll.Scroll(ScrollAmount.NoAmount, direction switch
                    {
                        ScrollDirection.Up => ScrollAmount.SmallDecrement,
                        ScrollDirection.Down => ScrollAmount.SmallIncrement,
                        _ => throw NoList()
                    });
                }
                return Task.FromResult(state);
            });

        private static string Identity(AutomationElement element) =>
            element.GetRuntimeId() is { Length: > 0 } id ? string.Join(":", id) : throw NoList();

        private static LocatorException NoList() => new("焦点不在可核实的普通滚动列表内。");

        private static void RequireOrdinaryProcess(int pid)
        {
            using var process = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
            if (process.IsInvalid || !OpenProcessToken(process, 8 /* TOKEN_QUERY */, out var token))
                throw new LocatorException("无法确认进程权限。");
            using (token)
            {
                if (!GetTokenInformation(token, 20 /* TokenElevation */, out int elevated, sizeof(int), out int size) ||
                    size != sizeof(int) || elevated != 0)
                    throw new LocatorException("不控制提权或权限不明的进程。");
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LastInputInfo { public uint Size, Tick; }
        [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInputInfo info);
        [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
        [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(
            SafeProcessHandle process, int access, out SafeAccessTokenHandle token);
        [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(
            SafeAccessTokenHandle token, int infoClass, out int value, int length, out int returned);
    }
}
