using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ro3Emu.Server;

namespace Ro3Emu.Tests;

/// <summary>The Guild League sleeps with too few guilds or when it is turned off.</summary>
public sealed partial class GuildLeagueTests
{
    [ClientDataFact]
    public async Task TheLeagueSleepsWithTooFewGuildsAndWakesWithEnough()
    {
        await using var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        await using var carol = await InWorld("Carol");
        await using var dave = await InWorld("Dave");
        await Guild("Astra", alice, bob);
        await Guild("Borea", carol, dave);
        var options = Service<IOptions<ServerOptions>>().Value;
        options.GuildLeagueMinGuilds = 3;
        int letters = Letters(alice).Count;
        await Go(At(1, 3, 5, 0, 30));
        await Until(() => Read(() => League.State.Index == 1), "the sleeping registration");
        Assert.Empty((await MgrData(alice)).RankGuildInfo);
        await GroupInfo(alice);
        await Go(At(1, 6, 21, 0, 30));
        Assert.Empty(await Read(() => League.State.Cup!.Groups));
        Assert.Equal(letters, Letters(alice).Count);
        options.GuildLeagueMinGuilds = 2;
        await Go(At(3, 3, 5, 0, 30));
        await Until(() => Read(() => League.State.Index == 2), "the next registration");
        Assert.Equal(2, (await MgrData(alice)).RankGuildInfo.Count);
    }

    [ClientDataFact]
    public async Task ATournamentAlreadyDrawnStopsWhenTheLeagueIsPutToSleep()
    {
        await using var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        await using var carol = await InWorld("Carol");
        await using var dave = await InWorld("Dave");
        await Guild("Astra", alice, bob);
        await Guild("Borea", carol, dave);
        await Go(At(1, 3, 5, 0, 30));
        await Until(() => Read(() => League.State.Index == 1), "the registration");
        Assert.Equal(2, (await MgrData(alice)).RankGuildInfo.Count);
        int letters = Letters(alice).Count;
        Service<IOptions<ServerOptions>>().Value.GuildLeagueAsleep = true;
        await Go(_clock.Now + 1);
        await Until(() => Read(() => League.State.Cup is { Settled: true, Groups.Count: 0 }), "the tournament stops");
        Assert.Empty((await MgrData(alice)).RankGuildInfo);
        await GroupInfo(alice);
        // Past its three rounds and the next registration: nothing is ranked or mailed.
        await Go(At(1, 6, 21, 0, 30));
        await Go(At(3, 3, 5, 0, 30));
        await Until(() => Read(() => League.State.Index == 2), "the next registration");
        Assert.Empty(await Read(() => League.State.Cup!.Groups));
        Assert.Equal(letters, Letters(alice).Count);
    }
}
