using Ro3Emu.LoadTest;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>
/// Stage C1, the audit contract of the field-kill checkpoint (EconomyMutation.FieldCheckpoint): one receipt with summed
/// source legs and summed reward evidence passes the same exactness check as the kills it stands for. Nothing writes a
/// checkpoint at runtime yet; these tests write one through the ordinary reward exchange. Synthetic item 1000000 is an
/// ordinary consumable, entry 1 a currency.
/// </summary>
public sealed class FieldCheckpointContractTests : IAsyncLifetime
{
    private const int Consumable = 1000000, Zeny = 1;
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartSyntheticAsync();

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private static ExchangeRequest Gains(int items, int zeny, long baseExp, RewardSettlement settlement) => new()
    {
        Goods = [(Consumable, items), (Zeny, zeny)], BaseExp = baseExp, Popup = false, Sync = false,
        RewardSettlement = settlement,
    };

    private static RewardSettlement Kill() => new("kill/test/" + Guid.NewGuid().ToString("N"), "monster-kill");

    [Fact]
    public async Task ACheckpointOfThreeKillsPassesTheSameExactnessCheckAsTheKills()
    {
        var bot = await _server.InWorldAsync("Batch");
        var s = _server.Session(bot);
        var character = _server.Service<CharacterService>();
        var catalog = EconomyCatalog.Load(SyntheticData.Dir);
        var opening = S3EconomyReader.Read(_server.DataDir, catalog);

        for (int i = 0; i < 3; i++)
            await _server.OnLoopAsync(async () => Assert.NotNull(await character.ExchangeAsync(s, Gains(2, 5, 1, Kill()))));
        string key = RewardSourceId.FieldCheckpointKey(s.Role!.Id, 1);
        await _server.OnLoopAsync(async () => Assert.NotNull(await character.ExchangeAsync(s,
            Gains(6, 15, 3, new RewardSettlement(key, EconomyMutation.FieldCheckpoint)))));

        var closing = S3EconomyReader.Read(_server.DataDir, catalog);
        var ledger = S3EconomyReader.ReadLedger(_server.DataDir, catalog, opening, closing)!;
        var check = EconomyExactnessChecker.Check(opening, closing, ledger);
        Assert.DoesNotContain(check.Issues, x => x.Kind == EconomyIssueKind.Corruption);
        Assert.All(check.Assets, x => { Assert.Equal("0", x.Residual); Assert.Equal("0", x.LegResidual); });

        var batch = Assert.Single(ledger.Receipts, r => r.CommandKind == EconomyMutation.FieldCheckpoint);
        Assert.Equal(key, Assert.Single(batch.SourceKeys!));
        Assert.Equal(3, batch.RewardEvidence!.ResolvedBaseExp);
        var kills = ledger.Receipts.Where(r => r.CommandKind == "monster-kill").Select(r => r.OperationId).ToHashSet();
        Assert.Equal(3, kills.Count);
        // The batch's legs carry exactly what the three kills' legs carry, asset by asset, as MonsterDrop sources.
        var batchLegs = ledger.Legs.Where(l => l.OperationId == batch.OperationId).ToArray();
        Assert.All(batchLegs, l => Assert.Equal((EconomyLegKind.Source, EconomyReason.MonsterDrop), (l.Kind, l.Reason)));
        var perKill = ledger.Legs.Where(l => kills.Contains(l.OperationId)).GroupBy(l => l.Asset).ToDictionary(g => g.Key, g => g.Sum(l => l.Delta));
        Assert.Equal(perKill.OrderBy(x => x.Key.Id), batchLegs.GroupBy(l => l.Asset).ToDictionary(g => g.Key, g => g.Sum(l => l.Delta)).OrderBy(x => x.Key.Id));
    }

    [Fact]
    public async Task ACheckpointKeyPaysOnce()
    {
        var bot = await _server.InWorldAsync("Once");
        var s = _server.Session(bot);
        var character = _server.Service<CharacterService>();
        string key = RewardSourceId.FieldCheckpointKey(s.Role!.Id, 7);
        await _server.OnLoopAsync(async () => Assert.NotNull(await character.ExchangeAsync(s,
            Gains(1, 1, 0, new RewardSettlement(key, EconomyMutation.FieldCheckpoint)))));
        int stack = s.Items.Single(i => i.Entry == Consumable).Stack;
        // Another operation claiming the same batch (a batch counted twice) is refused as a conflict and pays nothing.
        await _server.OnLoopAsync(() => Assert.ThrowsAsync<EconomyOperationConflictException>(() => character.ExchangeAsync(s,
            Gains(1, 1, 0, new RewardSettlement(key, EconomyMutation.FieldCheckpoint)))));
        Assert.Equal(stack, s.Items.Single(i => i.Entry == Consumable).Stack);
    }

    [Fact]
    public void ACheckpointKeyFromThisRunExpiresWholeAndOtherShapesDoNot()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert.True(SingleUseSources.Expirable(EconomyMutation.FieldCheckpoint, RewardSourceId.FieldCheckpointKey(42, 3), now));
        Assert.False(SingleUseSources.Expirable(EconomyMutation.FieldCheckpoint, "field-checkpoint/42/3", now));
        Assert.False(SingleUseSources.Expirable(EconomyMutation.FieldCheckpoint, "kill/a/b/c", now));
        Assert.False(SingleUseSources.Expirable("monster-kill", RewardSourceId.FieldCheckpointKey(42, 3), now));
    }
}
