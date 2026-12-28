using System.Windows.Interop;

namespace Skydive.Windows;

internal sealed class OwnWindowInput
{
    private long _lastOwnTick = -1;
    private long _lastNativeTick = -1;
    private nint _composer;
    private nint _composerDownWindow;
    private volatile bool _external;

    internal bool HasExternalInput => _external;
    internal nint Composer { get => Volatile.Read(ref _composer); set => Volatile.Write(ref _composer, value); }

    internal void BeginTurn()
    {
        Volatile.Write(ref _lastOwnTick, -1);
        Volatile.Write(ref _lastNativeTick, -1);
        _composerDownWindow = 0;
        _external = false;
    }

    internal void ObserveNative(uint tick, bool own)
    {
        if (own)
            Volatile.Write(ref _lastNativeTick, tick);
        else
            _external = true;
    }

    internal void ObserveKeyboard(uint tick, nint foreground, bool keyUp)
    {
        // Escape can hide the editor between DOWN and UP. Only credit that same foreground HWND.
        bool own = foreground != 0 && (foreground == Composer || (keyUp && foreground == _composerDownWindow));
        _composerDownWindow = !keyUp && own ? foreground : 0;
        ObserveNative(tick, own);
    }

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
