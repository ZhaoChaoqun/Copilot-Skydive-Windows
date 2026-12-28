using System.Windows.Interop;

namespace Skydive.Windows;

internal sealed class OwnWindowInput
{
    private long _lastOwnTick = -1;

    internal bool TryConsume(uint tick) => tick != 0 && Interlocked.CompareExchange(ref _lastOwnTick, -1, tick) == tick;

    internal void ObserveMessage(MSG message, bool composing)
    {
        bool keyboard = message.message is 0x100 or 0x101 or 0x104 or 0x105; // WM_[SYS]KEYDOWN/UP
        bool mouse = message.message is >= 0x200 and <= 0x20e; // WM_MOUSEMOVE..WM_MOUSEHWHEEL
        if ((!mouse && !(keyboard && composing)) || !ActionGate.IsInteractiveOwnWindow(message.hwnd))
            return;

        // MSG.time belongs to this message. Reading GetLastInputInfo here could credit a newer external key.
        Volatile.Write(ref _lastOwnTick, unchecked((uint)message.time));
    }
}
