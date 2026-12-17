namespace Ro3Emu.Server;

/// <summary>The system clock in another time zone (Ro3Emu:TimeZone, or Ro3Emu:Testing:LocalUtcOffsetMinutes): the game
/// day, the week and every local schedule turn by it, while UTC stays the machine's.</summary>
internal sealed class ZoneClock(TimeZoneInfo zone) : TimeProvider
{
    public override TimeZoneInfo LocalTimeZone => zone;

    /// <summary>The clock of the realm's configured zone: the test offset first, then the named zone, else none (the
    /// machine's own).</summary>
    internal static ZoneClock? For(ServerOptions options) => For(options.Testing.LocalUtcOffsetMinutes) ?? For(options.TimeZone);

    internal static ZoneClock? For(int? offsetMinutes)
    {
        if (offsetMinutes is not int minutes) return null;
        if (minutes is < -14 * 60 or > 14 * 60)
            throw new ArgumentOutOfRangeException(nameof(offsetMinutes), minutes, "Ro3Emu:Testing:LocalUtcOffsetMinutes is between -840 and 840.");
        string name = $"ro3emu-test{minutes:+0;-0}";
        return new(TimeZoneInfo.CreateCustomTimeZone(name, TimeSpan.FromMinutes(minutes), name, name));
    }

    /// <summary>An IANA (Europe/Warsaw) or Windows (Central European Standard Time) zone id; an unknown one stops the start.</summary>
    internal static ZoneClock? For(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try { return new(TimeZoneInfo.FindSystemTimeZoneById(id.Trim())); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            throw new ArgumentException($"Ro3Emu:TimeZone '{id}' is not a time zone this machine knows (an IANA id such as Europe/Warsaw; Linux needs the tzdata package).", nameof(id), e);
        }
    }
}
