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

internal enum VoiceDirection { Up, Down }
internal delegate Task<string> VoiceScroll(VoiceDirection direction, CancellationToken turn);

internal interface IVoiceControl
{
    bool UserTookOver { get; }
    Task<VoiceScroll?> BindAsync(WindowFrame frame, long frameId, CancellationToken frameEnded);
}

internal static class VoiceAccess
{
    internal static Func<WindowTarget, CancellationToken, IVoiceControl>? Connect { get; }

    // Only the complete user utterance is eligible. Never interpret a reply, hint or Wire as permission.
    internal static VoiceDirection? Direction(string transcript) =>
        transcript.Trim().TrimEnd('。', '！', '.', '!').ToLowerInvariant() switch
        {
            "向上滚动" or "向上滚动列表" or "向上滚动一下" or "scroll up" => VoiceDirection.Up,
            "向下滚动" or "向下滚动列表" or "向下滚动一下" or "scroll down" => VoiceDirection.Down,
            _ => null
        };
}
