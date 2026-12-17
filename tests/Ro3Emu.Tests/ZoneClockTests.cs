using Ro3Emu.Server;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed class ZoneClockTests
{
    [Fact]
    public void ATestZoneMovesLocalTimeByTheMinuteAndKeepsUtc()
    {
        var clock = ZoneClock.For(-125)!;
        Assert.Equal(TimeSpan.FromMinutes(-125), clock.LocalTimeZone.BaseUtcOffset);
        Assert.InRange((DateTimeOffset.UtcNow - clock.GetUtcNow()).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(5));
        var local = clock.GetLocalNow();
        Assert.Equal(TimeSpan.FromMinutes(-125), local.Offset);
        Assert.Null(ZoneClock.For((int?)null));
        Assert.Throws<ArgumentOutOfRangeException>(() => ZoneClock.For(15 * 60));
    }

    [Fact]
    public async Task TheServerTurnsItsGameDayInTheTestZone()
    {
        await using var server = await TestServer.StartSyntheticAsync(o => o.Testing.LocalUtcOffsetMinutes = 330);
        Assert.Equal(TimeSpan.FromMinutes(330), server.Service<GameCalendar>().Zone.BaseUtcOffset);
    }

    [Fact]
    public async Task ARealmRunsItsGameDayInItsConfiguredZone()
    {
        Assert.Null(ZoneClock.For((string?)" "));
        Assert.Throws<ArgumentException>(() => ZoneClock.For("Nowhere/Atlantis"));
        await using var server = await TestServer.StartSyntheticAsync(o => o.TimeZone = "Asia/Tokyo");
        Assert.Equal(TimeSpan.FromHours(9), server.Service<GameCalendar>().Zone.BaseUtcOffset);
    }

    [Theory]
    [InlineData(-125)]
    [InlineData(330)]
    [InlineData(840)]
    [InlineData(-840)]
    public async Task BonusTimeAndTheDailyResetAgreeOnTheGameDayInATestZone(int minutes)
    {
        await using var server = await TestServer.StartSyntheticAsync(o => o.Testing.LocalUtcOffsetMinutes = minutes);
        var s = server.Session(await server.InWorldAsync("Zone"));
        var (afk, daily) = await server.OnLoopAsync(() => Task.FromResult((s.Activities.WildAfk?.DailyEpoch, s.Activities.Daily?.DailyEpoch)));
        Assert.NotNull(afk);
        Assert.Equal(daily, afk);
    }
}
