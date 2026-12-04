namespace Ro3Emu.Server;

/// <summary>The system clock in a fixed time zone (Ro3Emu:Testing:LocalUtcOffsetMinutes): the game day, the week and every
/// local schedule turn by it, while UTC stays the machine's.</summary>
internal sealed class TestZoneClock(TimeZoneInfo zone) : TimeProvider
{
    public override TimeZoneInfo LocalTimeZone => zone;

    internal static TestZoneClock? For(int? offsetMinutes)
    {
        if (offsetMinutes is not int minutes) return null;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Math.Abs(minutes), 14 * 60, "Ro3Emu:Testing:LocalUtcOffsetMinutes");
        string name = $"ro3emu-test{minutes:+0;-0}";
        return new(TimeZoneInfo.CreateCustomTimeZone(name, TimeSpan.FromMinutes(minutes), name, name));
    }
}
