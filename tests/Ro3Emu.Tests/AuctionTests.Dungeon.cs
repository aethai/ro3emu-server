using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>Auctions of real content on the client's own data: dungeon bosses and their drops, guild challenge stages,
/// the world and event tabs (AuctionTests.World.cs, AuctionTests.Guild.cs).</summary>
public sealed partial class AuctionContentTests : AuctionTestsHost
{
    protected override string GameDataDir => Path.Combine(ClientData.RepoRoot, "data");

    [ClientDataFact]
    public async Task AuthoritativeThreePlayerBossCreatesDungeonRowsVisibleBeforeAnyBid()
    {
        await using var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        await using var carol = await InWorld("Carol");
        long runId = await ClearBossRunAsync(alice, bob, carol);
        var rows = Service<AuctionService>().DungeonRows(runId);
        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.Equal(AuctionState.Public, r.State));
        await alice.SendGameAsync(AuctionService.Self, new QuerySelfAuctionReq { AuctionType = AuctionType.Dungeon });
        var self = await Next(alice, AuctionService.Self, QuerySelfAuctionRes.Parser);
        Assert.Contains(self.SelfAuctions, r => rows.Any(row => row.Id == r.AuctionId));
        int before = rows.Count;
        await Service<AuctionService>().FinalizeDungeonRunAsync(runId);
        Assert.Equal(before, Service<AuctionService>().DungeonRows(runId).Count); // completion replay cannot mint twice
        await using var outsider = await InWorld("Outsider");
        await outsider.SendGameAsync(AuctionService.Query, new QueryAuctionReq
        { AuctionType = AuctionType.Dungeon, SrcType = 5001, StartIndex = 1, EndIndex = 100 });
        Assert.Empty((await Next(outsider, AuctionService.Query, QueryAuctionRes.Parser)).Auctions);

        // #665: a settled lot (here one that ended without a bid) leaves the party auction's live list, whose history is
        // DungeonAuctionDoneNtf's; the lots not yet settled stay.
        var sold = rows.OrderBy(r => r.Id).First();
        clock.Advance(TimeSpan.FromDays(1));
        await Service<AuctionService>().SettleAsync(sold.Id);
        Assert.Equal(AuctionState.Settled, Service<AuctionStore>().Get(sold.Id)!.State);
        int mark = alice.Inbox.Snapshot().Count;
        await alice.SendGameAsync(AuctionService.Self, new QuerySelfAuctionReq { AuctionType = AuctionType.Dungeon });
        await alice.SendGameAsync(AuctionService.Self, new QuerySelfAuctionReq { AuctionType = AuctionType.World });
        await Next(alice, AuctionService.Self, QuerySelfAuctionRes.Parser, r => r.AuctionType == AuctionType.World);
        var after = alice.Inbox.Snapshot().Skip(mark).Where(e => e.IsGame(AuctionService.Self))
            .Select(e => QuerySelfAuctionRes.Parser.ParseFrom(e.Body)).Where(r => r.AuctionType == AuctionType.Dungeon)
            .SelectMany(r => r.SelfAuctions).ToArray(); // none, and no reply, once the last lot has settled
        Assert.DoesNotContain(after, r => r.AuctionId == sold.Id);
        Assert.Equal(rows.Count - 1, after.Count(r => rows.Any(row => row.Id == r.AuctionId)));

        // Once every lot has settled there is no list to send, and the client keeps its old one across a relog: each
        // recent lot gets an 82013 isFix notice instead, which removes it from the client's "Bid Item at Auction" list.
        foreach (var row in rows.Where(r => r.Id != sold.Id)) await Service<AuctionService>().SettleAsync(row.Id);
        int cleared = alice.Inbox.Snapshot().Count;
        await alice.SendGameAsync(AuctionService.Self, new QuerySelfAuctionReq { AuctionType = AuctionType.Dungeon });
        await alice.SendGameAsync(AuctionService.Self, new QuerySelfAuctionReq { AuctionType = AuctionType.World });
        await Next(alice, AuctionService.Self, QuerySelfAuctionRes.Parser, r => r.AuctionType == AuctionType.World);
        var fixes = alice.Inbox.Snapshot().Skip(cleared).Where(e => e.IsGame(AuctionService.DungeonChanged))
            .Select(e => DungeonAuctionItemChangeNotify.Parser.ParseFrom(e.Body)).Where(n => n.IsFix)
            .Select(n => n.AuctionId).ToHashSet();
        Assert.All(rows, r => Assert.Contains(r.Id, fixes));

        // A role that was never eligible for a dungeon lot gets no isFix notice: only the lots of its own runs.
        int quiet = outsider.Inbox.Snapshot().Count;
        await outsider.SendGameAsync(AuctionService.Self, new QuerySelfAuctionReq { AuctionType = AuctionType.Dungeon });
        await outsider.SendGameAsync(AuctionService.Self, new QuerySelfAuctionReq { AuctionType = AuctionType.World });
        await Next(outsider, AuctionService.Self, QuerySelfAuctionRes.Parser, r => r.AuctionType == AuctionType.World);
        Assert.DoesNotContain(outsider.Inbox.Snapshot().Skip(quiet), e => e.IsGame(AuctionService.DungeonChanged));
    }

    [ClientDataFact]
    public async Task AuctionInsertFailureCannotHideCommittedDungeonResultAndJournalRetries()
    {
        await using var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        await using var carol = await InWorld("Carol");
        foreach (var bot in new[] { alice, bob, carol }) await Gm(bot, "!lvl 99");
        await Party(alice, bob, carol);
        await alice.SendGameAsync(DungeonService.Enter, new EnterDungeonReq
        {
            SceneEntry = Scene,
            InitData = new DungeonInitData
            {
                MultiDungeonInitData = new MultiDungeonInitData
                { MultiDungeonId = Multi, MarkId = 1 }
            },
        });
        Assert.Equal(0, (await Next(alice, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
        foreach (var member in new[] { bob, carol })
        {
            await Next(member, DungeonService.ReadyQueue, TeamEnterReadyQueueNotify.Parser, n => n.ReadyQueue.Count == 3);
            await member.SendGameAsync(DungeonService.Confirm, new ConfirmTeamDungeonReq { IsAgree = true });
            Assert.Equal(0, (await Next(member, DungeonService.Confirm, ConfirmTeamDungeonRsp.Parser)).Result);
        }
        long runId = await Load(alice);
        await Load(bob);
        await Load(carol);
        FixtureSql.Execute(Service<AccountStore>(), "CREATE TRIGGER fail_auction_insert BEFORE INSERT ON auction_item "
            + "BEGIN SELECT RAISE(ABORT, 'test auction publication failure'); END");
        await Kill(alice, await BossIn(runId));
        foreach (var bot in new[] { alice, bob, carol })
        {
            Assert.Equal((DungeonRes)1, (await Next(bot, DungeonService.Result, DungeonResNotify.Parser)).Res);
            Assert.NotEmpty((await Next(bot, DungeonService.AwardNotify, SyncMultiDungeonAwardNotify.Parser)).NormalAward);
        }
        Assert.Empty(Service<AuctionService>().DungeonRows(runId));
        Assert.Contains(Service<AuctionStore>().PendingRuns(), r => r.Id == runId && r.Ready && !r.Finalized);
        FixtureSql.Execute(Service<AccountStore>(), "DROP TRIGGER fail_auction_insert");
        await Service<AuctionService>().FinalizeDungeonRunAsync(runId);
        Assert.NotEmpty(Service<AuctionService>().DungeonRows(runId));
        await alice.SendGameAsync(AuctionService.Self, new QuerySelfAuctionReq { AuctionType = AuctionType.Dungeon });
        Assert.NotEmpty((await Next(alice, AuctionService.Self, QuerySelfAuctionRes.Parser)).SelfAuctions);
    }

    [ClientDataFact]
    public async Task AuctionEconomyGuildPublicationSourcesEachResolvedLotOnce()
    {
        await using var alice = await InWorld("Alice");
        long guild = await AuctionGuild(alice);
        await Gm(alice, "!zeny 100000000");
        var opening = AuctionCut();
        Assert.Equal(0, await Service<AuctionService>().PublishGuildChallengeAsync(
            "economy-source", guild, 1001, 1, [(long)alice.Self!.Uuid]));

        var lots = Service<AuctionStore>().Items().Where(x => x.GuildId == guild).ToArray();
        Assert.NotEmpty(lots);
        var closing = AuctionCut();
        var ledger = AuctionWindow(opening, closing);
        Assert.Single(ledger.Receipts);
        var sources = ledger.Legs.Where(x => x.Kind == EconomyLegKind.Source).ToArray();
        Assert.Equal((long)lots.Length, sources.Sum(x => x.Delta));
        Assert.Equal(lots.Select(x => $"auction/lot/{x.Id}").Order(),
            sources.Select(x => x.Location.Key).Order());
        Assert.Equal(lots.Length, sources.Select(x => x.Location.Key).Distinct().Count());
        Assert.All(sources,
            leg => Assert.Equal(EconomyReason.ActivityReward, leg.Reason));
        var check = EconomyExactnessChecker.Check(opening, closing, ledger);
        Assert.All(check.Assets, value => Assert.Equal("0", value.Residual));
        Assert.All(check.Locations, value => Assert.Equal("0", value.Residual));

        // A later sibling lot must retain its own identity through sale; the source is not recreated.
        var later = lots.OrderBy(x => x.Id).Skip(1).First();
        clock.Advance(TimeSpan.FromMinutes(5));
        await Service<AuctionService>().ProcessPrebuysAsync();
        Assert.Equal(0, (await Bid(alice, later.Id, later.FixedPrice, BiddingType.Fixed)).Result);
        Assert.Equal(later.SourceKey, Service<AuctionStore>().Get(later.Id)!.SourceKey);
        Assert.Single(Mailbox(alice).Letters, m => m.DeliveryKey == $"auction:{later.Id}:award");
        var afterSale = AuctionCut();
        var wholeWindow = AuctionWindow(opening, afterSale);
        Assert.Equal((long)lots.Length, wholeWindow.Legs.Where(x => x.Kind == EconomyLegKind.Source)
            .Sum(x => x.Delta));
        var wholeCheck = EconomyExactnessChecker.Check(opening, afterSale, wholeWindow);
        Assert.All(wholeCheck.Assets, value => Assert.Equal("0", value.Residual));
        Assert.All(wholeCheck.Locations, value => Assert.Equal("0", value.Residual));
    }

    /// <summary>The three bots clear the configured boss run as a party; returns the run's instance.</summary>
    private async Task<long> ClearBossRunAsync(BotClient alice, BotClient bob, BotClient carol, Func<Task>? beforeKill = null)
    {
        foreach (var bot in new[] { alice, bob, carol }) await Gm(bot, "!lvl 99");
        await Party(alice, bob, carol);
        await alice.SendGameAsync(DungeonService.Enter, new EnterDungeonReq
        {
            SceneEntry = Scene,
            InitData = new DungeonInitData
            {
                MultiDungeonInitData = new MultiDungeonInitData
                { MultiDungeonId = Multi, MarkId = 1 }
            },
        });
        Assert.Equal(0, (await Next(alice, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
        foreach (var member in new[] { bob, carol })
        {
            await Next(member, DungeonService.ReadyQueue, TeamEnterReadyQueueNotify.Parser, n => n.ReadyQueue.Count == 3);
            await member.SendGameAsync(DungeonService.Confirm, new ConfirmTeamDungeonReq { IsAgree = true });
            Assert.Equal(0, (await Next(member, DungeonService.Confirm, ConfirmTeamDungeonRsp.Parser)).Result);
        }
        long runId = await Load(alice);
        Assert.Equal(runId, await Load(bob));
        Assert.Equal(runId, await Load(carol));
        var actor = await BossIn(runId);
        if (beforeKill != null) await beforeKill();
        await Kill(alice, actor);
        foreach (var bot in new[] { alice, bob, carol })
        {
            Assert.Equal((DungeonRes)1, (await Next(bot, DungeonService.Result, DungeonResNotify.Parser)).Res);
            var award = await Next(bot, DungeonService.AwardNotify, SyncMultiDungeonAwardNotify.Parser);
            Assert.NotEmpty(award.AutionAward);
        }
        return runId;
    }

    /// <summary>
    /// A boss clear on its room's map loop: the members' reward deliveries reserve the run's auction record there (Q167
    /// item 6), and the realm's first-clear record (the Hall of Fame) is written on the world's loop.
    /// </summary>
    [ClientDataFact]
    public async Task ABossRunsRewardDeliveriesReserveItsAuctionRecordOnTheRoomsLoop()
    {
        await app.StopAsync(); await app.DisposeAsync();
        MapLoops = 2;
        await StartHostAsync();
        await using var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        await using var carol = await InWorld("Carol");
        var shards = Service<LoopShards>();
        long runId = await ClearBossRunAsync(alice, bob, carol,
            () => Service<GameLoop>().InvokeAsync(() => { shards.Reset(); return Task.CompletedTask; }));
        Assert.NotEmpty(Service<AuctionService>().DungeonRows(runId));
        var snapshot = System.Text.Json.JsonSerializer.SerializeToElement(shards.Snapshot(400));
        Assert.Equal(2, snapshot.GetProperty("mapLoops").GetInt32());
        var origins = snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}").ToList();
        // The settlement runs from the kill's schedule on the room's loop; the realm's first-clear record on the world's.
        Assert.DoesNotContain(origins, o => o.StartsWith("reserve-world M->W", StringComparison.Ordinal)
            || o.StartsWith("reserve-map", StringComparison.Ordinal) || o.Contains("hall-of-fame", StringComparison.Ordinal));
    }
}
