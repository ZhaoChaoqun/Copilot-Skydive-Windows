using System.Runtime.InteropServices;
using Skydive.Core;

namespace Skydive.Windows;

internal sealed class ReviewControls(ActionReviewPrompt prompt, Action<Guid, bool> respond)
{
    private const int Escape = 0x1b, Tab = 9, Return = 13;
    private readonly bool _hard = prompt.Target.Kind != ReviewActionKind.Pacing;
    private int _shortcut;
    private bool _ctrl, _waitingForCtrlUp;
    private long _buttonDown = -1, _buttonUp = -1;
    private int _resolved;

    internal Guid Id => prompt.Id;
    internal Guid? PendingId => Volatile.Read(ref _resolved) == 0 ? Id : null;
    internal bool ClickedPill => Volatile.Read(ref _resolved) == 2;
    internal nint Window => prompt.Target.Focus.WindowHandle;
    internal static bool HasOtherModifier() => Down(0x12) || Down(0x10) || Down(0x5b) || Down(0x5c);
    internal static bool HasHeldShortcut() => HasOtherModifier() || Down(0x11) || Down(Return) || Down(Tab) || Down(Escape);
    private static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    // Only the native observer calls this, and only for physical events during this specific review.
    internal bool HandleKey(int key, bool up, bool otherModifier, out bool swallow)
    {
        swallow = false;
        if (_hard && key is 0x11 or 0xa2 or 0xa3)
        {
            _ctrl = !up;
            if (up && _waitingForCtrlUp && !otherModifier)
                Resolve(true);
            return true; // Do not swallow Ctrl itself: Ctrl+Alt+Esc must still reach emergency stop.
        }
        if (_shortcut != 0 && _shortcut == key)
        {
            swallow = true;
            if (up)
            {
                _shortcut = 0;
                if (key == Return && _ctrl)
                    _waitingForCtrlUp = true;
                else
                    Resolve(key != Escape && !otherModifier);
            }
            return true;
        }
        if (otherModifier || up || _shortcut != 0)
            return false;
        if ((!_ctrl && (key == Escape || (!_hard && key == Tab))) || (_ctrl && _hard && key == Return))
        {
            _shortcut = key;
            swallow = true;
            return true;
        }
        return false;
    }

    internal void ObserveButton(uint tick, bool up)
    {
        if (up)
            Volatile.Write(ref _buttonUp, tick);
        else
            Volatile.Write(ref _buttonDown, tick);
    }

    internal bool ConsumeButton(int timestamp, bool up)
    {
        uint tick = unchecked((uint)timestamp);
        ref long field = ref (up ? ref _buttonUp : ref _buttonDown);
        return tick != 0 && Interlocked.CompareExchange(ref field, -1, tick) == tick;
    }

    internal void Resolve(bool approve, bool clickedPill = false)
    {
        if (Interlocked.CompareExchange(ref _resolved, clickedPill ? 2 : 1, 0) == 0)
            respond(prompt.Id, approve);
    }
}
