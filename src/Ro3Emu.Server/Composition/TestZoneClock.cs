namespace Ro3Emu.Server;

/// <summary>The system clock in a fixed time zone (Ro3Emu:Testing:LocalUtcOffsetMinutes): the game day, the week and every
/// local schedule turn by it, while UTC stays the machine's.</summary>
internal sealed class TestZoneClock(TimeZoneInfo zone) : TimeProvider
{
    public override TimeZoneInfo LocalTimeZone => zone;

    internal static TestZoneClock? For(int? offsetMinutes)
    {
        if (offsetMinutes is not int minutes) return null;
        if (minutes is < -14 * 60 or > 14 * 60)
            throw new ArgumentOutOfRangeException(nameof(offsetMinutes), minutes, "Ro3Emu:Testing:LocalUtcOffsetMinutes is between -840 and 840.");
        string name = $"ro3emu-test{minutes:+0;-0}";
        return new(TimeZoneInfo.CreateCustomTimeZone(name, TimeSpan.FromMinutes(minutes), name, name));
    }
}
