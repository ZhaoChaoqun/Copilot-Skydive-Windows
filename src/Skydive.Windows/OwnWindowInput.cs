using System.Windows.Interop;

namespace Skydive.Windows;

internal sealed class OwnWindowInput
{
    private long _lastOwnTick = -1;
    private long _lastNativeTick = -1;
    private volatile bool _external;
    private int _injectedVoiceKeys;

    internal bool HasExternalInput => _external;
    internal HotKeyRegistrationReport? HotKeys { get; set; }
    internal bool TrackVoiceShortcut { get; set; }
    internal bool InjectedVoiceKeyDown => Volatile.Read(ref _injectedVoiceKeys) != 0;

    internal void ObserveVoiceShortcutKey(int key, bool up, bool injected)
    {
        int mask = key switch
        {
            0x11 => 1,
            0x12 => 2,
            0xa2 => 4,
            0xa3 => 8,
            0xa4 => 16,
            0xa5 => 32,
            (int)GlobalHotKeyManager.VkSpace => 64,
            _ => 0
        };
        if (mask == 0)
            return;
        if (up)
            Interlocked.And(ref _injectedVoiceKeys, ~mask);
        else if (injected)
            Interlocked.Or(ref _injectedVoiceKeys, mask);
    }

    internal bool OwnsCtrlAltShortcut(int key) => HotKeys is { } active && key switch
    {
        (int)GlobalHotKeyManager.VkSpace => active.VoiceToggle.Registered,
        (int)GlobalHotKeyManager.VkK => active.TextCompose.Registered,
        (int)GlobalHotKeyManager.VkEscape => active.EmergencyStop is { Registered: true, UsedFallback: false },
        (int)GlobalHotKeyManager.VkBack => active.EmergencyStop is { Registered: true, UsedFallback: true },
        _ => false
    };

    internal void BeginTurn()
    {
        Volatile.Write(ref _lastOwnTick, -1);
        Volatile.Write(ref _lastNativeTick, -1);
        Volatile.Write(ref _injectedVoiceKeys, 0);
        _external = false;
    }

    internal void ObserveNative(uint tick, bool own)
    {
        if (own)
            Volatile.Write(ref _lastNativeTick, tick);
        else
            _external = true;
    }

    internal void ObserveKeyboard(uint tick, nint foreground) =>
        ObserveNative(tick, ActionGate.IsInteractiveOwnWindow(foreground));

    internal bool TryConsume(uint tick)
    {
        if (tick == 0 || _external)
            return false;
        bool native = Interlocked.CompareExchange(ref _lastNativeTick, -1, tick) == tick;
        bool delivered = Interlocked.CompareExchange(ref _lastOwnTick, -1, tick) == tick;
        return (native || delivered) && !_external;
    }

    internal void ObserveMessage(MSG message, bool composing)
    {
        bool keyboard = message.message is 0x100 or 0x101 or 0x104 or 0x105; // WM_[SYS]KEYDOWN/UP
        bool mouse = message.message is >= 0x200 and <= 0x20e or >= 0xa0 and <= 0xad; // client and non-client mouse
        if ((!mouse && !(keyboard && composing)) || !ActionGate.IsInteractiveOwnWindow(message.hwnd))
            return;

        // MSG.time belongs to this message. Reading GetLastInputInfo here could credit a newer external key.
        Volatile.Write(ref _lastOwnTick, unchecked((uint)message.time));
    }
}
