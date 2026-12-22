namespace Skydive.Windows;

internal sealed record VoiceGrant(WindowTarget Target, bool ShareWindow, bool AllowListScroll)
{
    public string Label => (ShareWindow, AllowListScroll) switch
    {
        (true, true) => "看屏+滚动",
        (true, false) => "只看屏",
        (false, true) => "只滚动",
        _ => throw new InvalidOperationException("未授予窗口权限。")
    };
}

internal static class VoiceAccess
{
    // Only the complete user utterance is eligible. Never interpret a reply, hint or Wire as permission.
    internal static ScrollDirection? Direction(string transcript) =>
        transcript.Trim().TrimEnd('。', '！', '.', '!').ToLowerInvariant() switch
        {
            "向上滚动" or "向上滚动列表" or "向上滚动一下" or "scroll up" => ScrollDirection.Up,
            "向下滚动" or "向下滚动列表" or "向下滚动一下" or "scroll down" => ScrollDirection.Down,
            _ => null
        };

    internal static string Describe(ScrollResult result) => result.Status switch
    {
        ScrollStatus.Verified => $"已滚动列表（{result.Before:0.##}% → {result.After:0.##}%）。",
        ScrollStatus.Unchanged => "列表位置没有变化，不重试。",
        ScrollStatus.Unverified => "无法核实列表是否移动，不重试。",
        ScrollStatus.Rejected => $"未执行滚动。{result.Detail}",
        _ => throw new ArgumentOutOfRangeException(nameof(result))
    };
}
