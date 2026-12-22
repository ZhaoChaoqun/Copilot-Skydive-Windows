using System.Windows.Automation;
using Skydive.Core;

namespace Skydive.Windows;

internal sealed record Observation(ControlMatch Match, string Source);

internal static class WindowLocator
{
    private static readonly SemaphoreSlim Worker = new(1, 1);

    public static Task<Observation> FindAsync(
        WindowFrame frame, string query, bool allowOcr, CancellationToken cancellation) =>
        RunReaderAsync(frame, cancellation, async token =>
        {
            var (match, safeForPixels) = ReadControls(frame, query, token);
            if (match.Kind != MatchKind.NotFound || !allowOcr)
                return new Observation(match, "UI Automation");

            if (!safeForPixels)
                throw new LocatorException("窗口包含敏感或无法核实的区域，本次已禁止截屏和 OCR。");
            var words = await WindowOcr.ReadAsync(frame, token);
            return new Observation(ControlLocator.Find(query, frame.Bounds, words), "本地 OCR");
        });

    public static Task<WindowImage> PreviewAsync(WindowFrame frame, CancellationToken cancellation) =>
        RunReaderAsync(frame, cancellation, async token =>
        {
            if (!ReadControls(frame, null, token).SafeForPixels)
                throw new LocatorException("窗口含有密码、编辑区、文档或其他进程的内容，无法分享。");
            using var bitmap = await WindowOcr.CaptureAsync(frame, token);
            frame.RequireCurrent(token);
            if (!ReadControls(frame, null, token).SafeForPixels)
                throw new LocatorException("捕获期间窗口内容发生变化，已丢弃图片。");
            return await WindowOcr.EncodePreviewAsync(bitmap, token);
        });

    internal static async Task<T> RunReaderAsync<T>(
        WindowFrame frame, CancellationToken cancellation, Func<CancellationToken, Task<T>> read)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        var token = deadline.Token;
        if (!Worker.Wait(0))
            throw new LocatorException("上一次读取仍在等待目标程序响应，请稍后重试。");

        // UIA must stay on a windowless MTA. A stuck provider holds the single slot,
        // not the dispatcher, and cannot create an unbounded queue of readers.
        var operation = Task.Run(async () =>
        {
            try
            {
                frame.RequireCurrent(token);
                var result = await read(token);
                frame.RequireCurrent(token);
                return result;
            }
            finally
            {
                Worker.Release();
            }
        });

        try
        {
            return await operation.WaitAsync(token);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new LocatorException("窗口读取超时，已丢弃本次结果。");
        }
    }

    internal static (ControlMatch Match, bool SafeForPixels) ReadControls(
        WindowFrame frame, string? query, CancellationToken cancellation)
    {
        var root = AutomationElement.FromHandle(frame.Target.Handle);
        if (root is null || root.Current.ProcessId != frame.Target.ProcessId)
            throw new LocatorException("无法确认该窗口的辅助功能根节点。");

        var walker = TreeWalker.ControlViewWalker;
        var controls = new List<(AutomationElement Element, NamedRegion Region)>();
        var cache = new CacheRequest();
        cache.Add(AutomationElement.ProcessIdProperty);
        cache.Add(AutomationElement.IsPasswordProperty);
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.IsEnabledProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        bool safeForPixels = true;
        int visited = 0;
        Visit(root, 0);
        if (query is null) return (default, safeForPixels);
        var match = ControlLocator.Find(query, frame.Bounds, controls.Select(c => c.Region));
        if (match.Kind == MatchKind.Found)
        {
            // A toolbar can move or rebuild its children without moving its top-level window.
            foreach (var (element, region) in controls.Where(c => c.Region.Bounds == match.Bounds))
            {
                frame.RequireCurrent(cancellation);
                var current = element.Current;
                var rect = current.BoundingRectangle;
                if (current.ProcessId != frame.Target.ProcessId || current.IsPassword ||
                    current.IsOffscreen || !current.IsEnabled || current.Name != region.Name ||
                    !PixelRect.TryEnclose(rect.Left, rect.Top, rect.Right, rect.Bottom, out var liveBox) ||
                    liveBox != region.Bounds)
                    throw new LocatorException("目标控件已变化，未显示过期位置。请重新定位。");
            }
        }
        return (match, safeForPixels);

        void Visit(AutomationElement node, int depth)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!WindowAccess.IsForeground(frame.Target))
                throw new LocatorException("焦点已离开所选窗口，已停止读取。");
            if (++visited > 1200 || depth > 32)
                throw new LocatorException("控件树过大，无法确认唯一匹配。请切换到更小的窗口。");

            var info = depth == 0 ? node.Current : node.Cached;
            if (info.ProcessId != frame.Target.ProcessId || info.IsPassword)
            {
                safeForPixels = false;
                return;
            }

            var type = info.ControlType;
            if (type == ControlType.Edit || type == ControlType.Document)
                safeForPixels = false;
            if (type == ControlType.Edit) return;
            if (query != null && IsNamedControl(type) && info.IsEnabled && !info.IsOffscreen)
            {
                var rect = info.BoundingRectangle;
                if (PixelRect.TryEnclose(rect.Left, rect.Top, rect.Right, rect.Bottom, out var box) &&
                    frame.Bounds.Contains(box))
                {
                    // Names are deliberately not in the cache: check protection before reading them.
                    string name = node.Current.Name;
                    if (!string.IsNullOrWhiteSpace(name))
                        controls.Add((node, new NamedRegion(name, box)));
                }
            }

            cancellation.ThrowIfCancellationRequested();
            var child = walker.GetFirstChild(node, cache);
            while (child != null)
            {
                Visit(child, depth + 1);
                cancellation.ThrowIfCancellationRequested();
                child = walker.GetNextSibling(child, cache);
            }
        }
    }

    private static bool IsNamedControl(ControlType type) =>
        type == ControlType.Button || type == ControlType.CheckBox || type == ControlType.RadioButton ||
        type == ControlType.TabItem || type == ControlType.MenuItem || type == ControlType.Hyperlink ||
        type == ControlType.ListItem || type == ControlType.TreeItem || type == ControlType.SplitButton;
}
