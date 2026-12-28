using System.Diagnostics;

namespace Skydive.Core;

public enum CursorDismissReason
{
    TurnCompleted,
    Cancelled,
    Interrupted,
    PhysicalTakeover,
    SystemEnvironmentChanged,
    Disposed
}

public readonly record struct MouseObservationResult(
    bool IsPhysical,
    bool TriggeredTakeover,
    double CumulativeTravelPixels,
    double DeltaPixels = 0);

/// <summary>
/// Thread-safe, O(1) physical mouse takeover tracker distinguishing Skydive's tagged <c>SendInput</c> warps
/// from genuine user mouse movement/clicks/wheel (aligned with macOS PR #91 <c>PhysicalInputMonitor</c>).
/// Interleaved programmatic warps update the coordinate reference without resetting accumulated physical travel,
/// so multi-frame small physical deltas (e.g. 5 × 4px) reliably trigger takeover!
/// </summary>
public sealed class PhysicalMouseTakeoverTracker
{
    /// <summary>
    /// Positive 32-bit magic tag stamped onto <c>MOUSEINPUT.dwExtraInfo</c> / <c>KEYBDINPUT.dwExtraInfo</c>
    /// for all Skydive-injected OS inputs. MUST stay strictly within <c>0x0000_0001..0x7FFF_FFFF</c> because
    /// Windows <c>win32k</c> truncates <c>MOUSEINPUT.dwExtraInfo</c> to the low 32 bits when delivering
    /// <c>MSLLHOOKSTRUCT.dwExtraInfo</c> to <c>WH_MOUSE_LL</c> (v1.28.1 P0 hotfix).
    /// </summary>
    public const ulong SkydiveInjectedExtraInfoTag = 0x534B5901UL;

    public const double DefaultTakeoverTravelPixels = 20.0;
    public const int ProgrammaticWarpMatchTolerancePx = 3;
    public const double ProgrammaticWarpMatchWindowMs = 60.0;

    private readonly object _gate = new();
    private readonly double _takeoverTravelPixels;

    private DesktopPixel? _lastObservedPhysicalPixel;
    private DesktopPixel? _lastProgrammaticWarpPixel;
    private double _lastProgrammaticWarpAtMs = double.NegativeInfinity;
    private double _cumulativePhysicalTravelPx;
    private bool _hasPhysicalMovement;
    private bool _isTakenOver;
    private long _takeoverSequence;

    public PhysicalMouseTakeoverTracker(double takeoverTravelPixels = DefaultTakeoverTravelPixels)
    {
        _takeoverTravelPixels = double.IsFinite(takeoverTravelPixels) && takeoverTravelPixels > 0.0
            ? takeoverTravelPixels
            : DefaultTakeoverTravelPixels;
    }

    public double TakeoverTravelPixels => _takeoverTravelPixels;
    public bool HasPhysicalMovement { get { lock (_gate) return _hasPhysicalMovement; } }
    public bool IsTakenOver { get { lock (_gate) return _isTakenOver; } }
    public double CumulativePhysicalTravelPixels { get { lock (_gate) return _cumulativePhysicalTravelPx; } }
    public long TakeoverSequence { get { lock (_gate) return _takeoverSequence; } }

    public static bool IsSkydiveTaggedExtraInfo(ulong extraInfo) =>
        extraInfo == SkydiveInjectedExtraInfoTag;

    public void Reset()
    {
        lock (_gate)
        {
            _lastObservedPhysicalPixel = null;
            _lastProgrammaticWarpPixel = null;
            _lastProgrammaticWarpAtMs = double.NegativeInfinity;
            _cumulativePhysicalTravelPx = 0.0;
            _hasPhysicalMovement = false;
            _isTakenOver = false;
        }
    }

    /// <summary>
    /// Records an outbound programmatic cursor warp without resetting <see cref="CumulativePhysicalTravelPixels"/>
    /// (PR #91 Round-1 P0-2 invariant).
    /// </summary>
    public void RecordProgrammaticWarp(DesktopPixel target, double nowMs)
    {
        lock (_gate)
        {
            _lastProgrammaticWarpPixel = target;
            _lastProgrammaticWarpAtMs = nowMs;
            // Re-anchor physical delta baseline to target so the next physical move measures delta from where
            // the pointer actually is, while strictly preserving accumulated physical travel!
            _lastObservedPhysicalPixel = target;
        }
    }

    public void SeedPosition(DesktopPixel position)
    {
        lock (_gate)
            _lastObservedPhysicalPixel ??= position;
    }

    public void ObserveOwnWindowInput(DesktopPixel position)
    {
        lock (_gate)
        {
            // Rebase the next delta and suppress cursor snap-back without claiming external takeover.
            _lastObservedPhysicalPixel = position;
            _hasPhysicalMovement = true;
        }
    }

    public MouseObservationResult ObserveMouseMove(
        DesktopPixel position,
        bool isInjected,
        ulong extraInfo,
        double nowMs,
        bool scoped = false)
    {
        lock (_gate)
        {
            if (isInjected && IsSkydiveTaggedExtraInfo(extraInfo))
            {
                _lastObservedPhysicalPixel = position;
                return new MouseObservationResult(false, false, _cumulativePhysicalTravelPx);
            }

            // Only the legacy tracker tolerates stripped tags. Scoped attribution requires proof of origin.
            if (!scoped && isInjected &&
                _lastProgrammaticWarpPixel is { } warp &&
                (nowMs - _lastProgrammaticWarpAtMs) <= ProgrammaticWarpMatchWindowMs &&
                Math.Abs(position.X - warp.X) <= ProgrammaticWarpMatchTolerancePx &&
                Math.Abs(position.Y - warp.Y) <= ProgrammaticWarpMatchTolerancePx)
            {
                _lastObservedPhysicalPixel = position;
                return new MouseObservationResult(false, false, _cumulativePhysicalTravelPx);
            }

            // Genuine external / physical mouse movement!
            _hasPhysicalMovement = true;
            double delta = 0;
            if (_lastObservedPhysicalPixel is { } prev)
            {
                delta = double.Hypot((double)position.X - prev.X, (double)position.Y - prev.Y);
                if (double.IsFinite(delta) && delta > 0.0)
                    _cumulativePhysicalTravelPx += delta;
            }
            _lastObservedPhysicalPixel = position;

            bool newlyTakenOver = false;
            if (!scoped && !_isTakenOver && _cumulativePhysicalTravelPx >= _takeoverTravelPixels)
            {
                _isTakenOver = true;
                _takeoverSequence++;
                newlyTakenOver = true;
            }

            return new MouseObservationResult(true, newlyTakenOver, _cumulativePhysicalTravelPx, delta);
        }
    }

    public bool ObserveMouseButtonOrWheel(bool isInjected, ulong extraInfo)
    {
        lock (_gate)
        {
            if (isInjected && IsSkydiveTaggedExtraInfo(extraInfo))
                return false;

            _hasPhysicalMovement = true;
            if (_isTakenOver)
                return false;

            _isTakenOver = true;
            _takeoverSequence++;
            return true;
        }
    }

    public static double CurrentMonotonicMs() =>
        Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
}

/// <summary>
/// Single authoritative pointer-session state machine for Windows virtual <c>AgentCursor</c> decoupling
/// (aligned with macOS PR #91 + 3/3 Windows Playbook A consensus: zero <c>SetSystemCursor</c> global mutation,
/// action-semantic virtual glide vs temporary OS borrow, stationary <c>UserCursorAnchorWindow</c> pinning,
/// monotonic <c>CursorDismissEpoch</c> anti-resurrection, and physical takeover restore cancellation).
/// </summary>
public sealed class VirtualCursorSessionController
{
    private readonly object _gate = new();

    private long _activeTurnEpoch;
    private long _cursorDismissEpoch;
    private bool _turnActive;
    private bool _hasBorrowedOsCursor;
    private bool _agentCursorVisible;
    private bool _restoreEligible;
    private DesktopPixel? _savedUserCursorPixel;
    private DesktopPixel? _lastProgrammaticPixel;

    public PhysicalMouseTakeoverTracker TakeoverTracker { get; }

    public VirtualCursorSessionController(double takeoverTravelPixels = PhysicalMouseTakeoverTracker.DefaultTakeoverTravelPixels)
    {
        TakeoverTracker = new PhysicalMouseTakeoverTracker(takeoverTravelPixels);
    }

    public long ActiveTurnEpoch { get { lock (_gate) return _activeTurnEpoch; } }
    public long CursorDismissEpoch { get { lock (_gate) return _cursorDismissEpoch; } }
    public bool IsTurnActive { get { lock (_gate) return _turnActive; } }
    public bool HasBorrowedOsCursor { get { lock (_gate) return _hasBorrowedOsCursor; } }
    public bool RestoreEligible { get { lock (_gate) return _restoreEligible && !TakeoverTracker.HasPhysicalMovement && !TakeoverTracker.IsTakenOver; } }
    public DesktopPixel? SavedUserCursorPixel { get { lock (_gate) return _savedUserCursorPixel; } }
    public DesktopPixel? LastProgrammaticPixel { get { lock (_gate) return _lastProgrammaticPixel; } }

    public static bool IsMouseHoldTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
            return false;
        return target.Trim().ToLowerInvariant() switch
        {
            "left" or "primary" or "lmb" or "right" or "secondary" or "rmb" or "middle" or "mmb" => true,
            _ => false
        };
    }

    public static bool IsMouseHoldAction(WireAction? action) =>
        action is HoldAction hold && IsMouseHoldTarget(hold.Target);

    /// <summary>
    /// Action-semantic rule (3/3 Playbook A consensus + Round-1 P1/P2 hardening):
    /// Pure virtual glide (skipping OS hardware warp) ONLY when moving without a held mouse button, without an
    /// explicit speed override, and immediately followed by an action that consumes the current logical anchor:
    /// <see cref="ClickAction"/>, a coordinate-less mouse <see cref="HoldAction"/>, or a coordinate-less
    /// <see cref="ScrollAction"/>. Keyboard holds (<c>hold shift</c>), explicit <c>scroll at=x,y</c>, standalone
    /// hovers, and drags keep real OS movement.
    /// </summary>
    public static bool ShouldVirtualizeMove(MoveAction move, WireAction? nextActionInBatch, bool isMouseButtonHeld)
    {
        ArgumentNullException.ThrowIfNull(move);
        if (isMouseButtonHeld)
            return false;
        if (move.Speed is >= 1.0)
            return false;
        return nextActionInBatch switch
        {
            ClickAction => true,
            HoldAction hold when IsMouseHoldTarget(hold.Target) && !hold.X.HasValue && !hold.Y.HasValue => true,
            ScrollAction scroll when !scroll.AtX.HasValue && !scroll.AtY.HasValue => true,
            _ => false
        };
    }

    public long BeginPointerTurn(long turnEpoch)
    {
        lock (_gate)
        {
            _activeTurnEpoch = turnEpoch;
            _turnActive = true;
            _hasBorrowedOsCursor = false;
            _agentCursorVisible = false;
            _restoreEligible = false;
            _savedUserCursorPixel = null;
            _lastProgrammaticPixel = null;
            TakeoverTracker.Reset();
            return _cursorDismissEpoch;
        }
    }

    public bool IsAuthorized(long expectedTurnEpoch, long expectedDismissEpoch)
    {
        lock (_gate)
        {
            return _turnActive &&
                   _activeTurnEpoch == expectedTurnEpoch &&
                   _cursorDismissEpoch == expectedDismissEpoch &&
                   !TakeoverTracker.IsTakenOver;
        }
    }

    internal bool TryShowCursor(long expectedTurnEpoch, long expectedDismissEpoch)
    {
        lock (_gate)
        {
            if (!_turnActive || _activeTurnEpoch != expectedTurnEpoch || _cursorDismissEpoch != expectedDismissEpoch)
                return false;
            _agentCursorVisible = true;
            return true;
        }
    }

    internal long? SuspendForUserInput(long expectedTurnEpoch)
    {
        lock (_gate)
        {
            if (!_turnActive || _activeTurnEpoch != expectedTurnEpoch || (!_agentCursorVisible && !_hasBorrowedOsCursor))
                return null;
            _agentCursorVisible = false;
            _hasBorrowedOsCursor = false;
            _restoreEligible = false;
            _savedUserCursorPixel = null;
            _lastProgrammaticPixel = null;
            return ++_cursorDismissEpoch;
        }
    }

    /// <summary>
    /// Acquires permission to temporarily borrow the real OS cursor before a real warp/click/scroll/drag.
    /// On the first borrow in a turn, reads and pins <see cref="SavedUserCursorPixel"/> via
    /// <paramref name="readLiveCursorPixel"/>; fails closed (never falls back to <c>(0,0)</c>) if the live read fails.
    /// </summary>
    public bool TryAcquireOsBorrow(
        long expectedTurnEpoch,
        long expectedDismissEpoch,
        Func<DesktopPixel?> readLiveCursorPixel,
        out DesktopPixel? newlyPinnedAnchor)
    {
        ArgumentNullException.ThrowIfNull(readLiveCursorPixel);
        newlyPinnedAnchor = null;

        lock (_gate)
        {
            if (!_turnActive ||
                _activeTurnEpoch != expectedTurnEpoch ||
                _cursorDismissEpoch != expectedDismissEpoch ||
                TakeoverTracker.IsTakenOver)
            {
                return false;
            }

            if (_hasBorrowedOsCursor)
                return true;

            DesktopPixel? live = readLiveCursorPixel();
            if (live is null)
                return false;

            _savedUserCursorPixel = live.Value;
            _hasBorrowedOsCursor = true;
            _restoreEligible = !TakeoverTracker.HasPhysicalMovement && !TakeoverTracker.IsTakenOver;
            newlyPinnedAnchor = live.Value;
            return true;
        }
    }

    public void RecordProgrammaticWarp(DesktopPixel target, double? nowMs = null)
    {
        lock (_gate)
        {
            _lastProgrammaticPixel = target;
            TakeoverTracker.RecordProgrammaticWarp(target, nowMs ?? PhysicalMouseTakeoverTracker.CurrentMonotonicMs());
        }
    }

    /// <summary>
    /// Atomically invalidates the active pointer epoch (preventing any queued async UI callbacks from resurrecting
    /// cursors) and determines whether the OS cursor should be restored to <see cref="SavedUserCursorPixel"/>.
    /// Restoration is granted ONLY on clean <see cref="CursorDismissReason.TurnCompleted"/> when no physical
    /// mouse movement, takeover, or display/power disruption occurred and (when provided) the live OS cursor is
    /// still near the last programmatic target.
    /// </summary>
    public long Dismiss(
        CursorDismissReason reason,
        out DesktopPixel? pixelToRestore,
        Func<DesktopPixel?>? verifyCurrentCursorPixel = null)
    {
        lock (_gate)
        {
            _cursorDismissEpoch++;
            _turnActive = false;
            _agentCursorVisible = false;

            bool allowRestore =
                reason == CursorDismissReason.TurnCompleted &&
                _hasBorrowedOsCursor &&
                _restoreEligible &&
                _savedUserCursorPixel is not null &&
                !TakeoverTracker.HasPhysicalMovement &&
                !TakeoverTracker.IsTakenOver;

            if (allowRestore && verifyCurrentCursorPixel is not null && _lastProgrammaticPixel is { } lastProg)
            {
                DesktopPixel? live = verifyCurrentCursorPixel();
                if (live is null ||
                    Math.Abs(live.Value.X - lastProg.X) > PhysicalMouseTakeoverTracker.ProgrammaticWarpMatchTolerancePx * 4 ||
                    Math.Abs(live.Value.Y - lastProg.Y) > PhysicalMouseTakeoverTracker.ProgrammaticWarpMatchTolerancePx * 4)
                {
                    allowRestore = false;
                }
            }

            pixelToRestore = allowRestore ? _savedUserCursorPixel : null;
            _hasBorrowedOsCursor = false;
            _restoreEligible = false;
            _savedUserCursorPixel = null;
            _lastProgrammaticPixel = null;
            return _cursorDismissEpoch;
        }
    }
}
