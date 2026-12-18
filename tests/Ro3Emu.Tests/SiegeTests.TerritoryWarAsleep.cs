using Microsoft.Extensions.Options;
using Ro3Emu.Server;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed partial class SiegeTests
{
    [ClientDataFact]
    public void AnAsleepTerritoryWarOpensNoStage()
    {
        var clock = Service<TerritoryWarsClock>();
        var open = Service<IOptions<ServerOptions>>().Value.OpenContent;
        long during = clock.Stages[0].StartTime + 1;
        Assert.NotEqual(99, clock.At(during).Type);
        open.TerritoryWarAsleep = true;
        Assert.Empty(clock.Stages);
        Assert.Equal(99, clock.At(during).Type);
        open.TerritoryWarAsleep = false;
        Assert.NotEqual(99, clock.At(during).Type);
    }
}
