using Ro3Emu.Server;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed class TestZoneClockTests
{
    [Fact]
    public void ATestZoneMovesLocalTimeByTheMinuteAndKeepsUtc()
    {
        var clock = TestZoneClock.For(-125)!;
        Assert.Equal(TimeSpan.FromMinutes(-125), clock.LocalTimeZone.BaseUtcOffset);
        Assert.InRange((DateTimeOffset.UtcNow - clock.GetUtcNow()).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(5));
        var local = clock.GetLocalNow();
        Assert.Equal(TimeSpan.FromMinutes(-125), local.Offset);
        Assert.Null(TestZoneClock.For(null));
        Assert.Throws<ArgumentOutOfRangeException>(() => TestZoneClock.For(15 * 60));
    }

    [Fact]
    public async Task TheServerTurnsItsGameDayInTheTestZone()
    {
        await using var server = await TestServer.StartSyntheticAsync(o => o.Testing.LocalUtcOffsetMinutes = 330);
        Assert.Equal(TimeSpan.FromMinutes(330), server.Service<GameCalendar>().Zone.BaseUtcOffset);
    }
}
