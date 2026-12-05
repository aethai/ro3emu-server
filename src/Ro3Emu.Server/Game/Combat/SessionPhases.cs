namespace Ro3Emu.Server.Game;

/// <summary>
/// Spreads periodic per-session work (the AFK reconcile, combat regeneration) over the ticks of its period by role id,
/// instead of posting every session in one tick (300 players made a 600-item loop queue burst every second). Each session
/// keeps the last slot it was served in, not the loop: a session moving to a loop whose clock is a slot ahead or
/// behind neither skips nor doubles a period, and a late tick serves a missed phase once.
/// </summary>
internal static class SessionPhases
{
    /// <summary>Ticks in a second: the period of once-a-second work.</summary>
    public const int Second = 20;

    /// <summary>The tick slot of a loop time.</summary>
    public static long SlotOf(TimeSpan now) => (long)(now.TotalMilliseconds / GameLoop.TickInterval.TotalMilliseconds);

    /// <summary>Whether the role's phase of a <paramref name="slots"/>-tick period came due since
    /// <paramref name="served"/> (MinValue: first seen now, due only if this is its phase slot); a due phase becomes the
    /// served one.</summary>
    public static bool Due(long roleId, long slots, long slot, ref long served)
    {
        long phase = (roleId % slots + slots) % slots;
        long due = slot - ((slot - phase) % slots + slots) % slots; // the latest slot of this role's phase
        if (served == long.MinValue) served = slot - 1;
        if (due <= served) return false;
        served = due;
        return true;
    }
}
