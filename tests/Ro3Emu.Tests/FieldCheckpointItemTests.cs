using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Romsg;
using Ro3Emu.LoadTest;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed class FieldGainsJournalTests
{
    [Fact]
    public void ReopeningAfterFailureOrClearPreservesOnlyTheNewBaseline()
    {
        var journal = new FieldGainsJournal(new GameSession(null!, null!), 1);
        var item = new InvItem { Guid = 1, Entry = 100, Stack = 7 };
        void Open(params InvItem[] rows) => journal.Open(rows, _ => true, new RoleProgress(), 100, 1000);

        Assert.Throws<ArgumentException>(() => Open(item, item));
        Assert.False(journal.Dirty);
        Assert.Empty(journal.BaseItems);
        Open(item);
        item.Stack++;
        Assert.Throws<InvalidOperationException>(() => Open(item));
        Assert.Equal(7, journal.BaseItems[1].Stack);
        journal.Clear();
        Assert.Empty(journal.BaseItems);
        item.Guid = 2;
        Open(item);
        Assert.False(journal.BaseItems.ContainsKey(1));
        Assert.Equal(8, journal.BaseItems[2].Stack);
    }
}

/// <summary>
/// Stage C2: reserved item guid blocks and the checkpoint's own item part (FieldCheckpointItemPlan). Nothing uses them
/// at runtime yet; these tests drive them directly. Synthetic items 1000000 and 1004000 are ordinary stackables.
/// </summary>
public sealed class FieldCheckpointItemTests : IAsyncLifetime
{
    private const int Consumable = 1000000, Other = 1004000;
    private TestServer _server = null!;

    // The plans are driven by hand: no ticker primes guid blocks between the test's own reservations.
    public async Task InitializeAsync() => _server = await TestServer.StartSyntheticAsync(o => o.FieldKillCheckpoint.Enabled = false);

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private static ExchangeRequest Kill(int items) => new()
    {
        Goods = [(Consumable, items)], Popup = false, Sync = false,
        RewardSettlement = new("kill/test/" + Guid.NewGuid().ToString("N"), "monster-kill"),
    };

    [Fact]
    public async Task ReservedBlocksAreDisjointAndOrdinaryInsertsLandAboveThem()
    {
        var accounts = _server.Service<AccountStore>();
        long first = await accounts.WriteAsync<long>(new ItemGuidBlockPlan(100));
        long second = await accounts.WriteAsync<long>(new ItemGuidBlockPlan(100));
        Assert.Equal(first + 100, second);
        var bot = await _server.InWorldAsync("Above");
        var s = _server.Session(bot);
        await _server.OnLoopAsync(async () => Assert.NotNull(await _server.Service<CharacterService>().ExchangeAsync(s, Kill(1))));
        Assert.True(s.Items.Single(i => i.Entry == Consumable).Guid > second);
    }

    /// <summary>The checkpoint grows one stack in place and inserts one row under a reserved guid; the receipt passes the
    /// same exactness check as ordinary kills, and the rows are what memory holds.</summary>
    [Fact]
    public async Task ACheckpointThatGrowsAStackAndInsertsAReservedRowPassesExactness()
    {
        var bot = await _server.InWorldAsync("Rows");
        var s = _server.Session(bot);
        var character = _server.Service<CharacterService>();
        var accounts = _server.Service<AccountStore>();
        var catalog = EconomyCatalog.Load(SyntheticData.Dir);
        await _server.OnLoopAsync(async () => Assert.NotNull(await character.ExchangeAsync(s, Kill(2))));
        long reserved = await accounts.WriteAsync<long>(new ItemGuidBlockPlan(16));
        var opening = S3EconomyReader.Read(_server.DataDir, catalog);
        long role = s.Role!.Id;
        long[] expected = [];
        int grownTo = 0;
        await _server.OnLoopAsync(async () =>
        {
            var row = s.Items.Single(i => i.Entry == Consumable);
            var before = row.Clone();
            // What the kills already did in memory: three more in the stack, one new row with a guid from the block.
            row.Stack += 3;
            var created = new InvItem { Guid = reserved - 15, Entry = Other, Stack = 4, Pack = row.Pack, Sort = s.Items.Max(i => i.Sort) + 1 };
            s.Items.Add(created);
            using var owned = await CharacterService.LockAsync(s);
            var progress = CharacterService.CloneProgress(s.Progress!);
            var builder = accounts.NewTransaction();
            builder.FieldCheckpointItems(role, [(before, row)], [created]);
            builder.Progress(role, progress);
            builder.WithEconomy(character.RewardMutation(s, new(RewardSourceId.FieldCheckpointKey(role, 1), EconomyMutation.FieldCheckpoint),
                progress, progress, [], [(Consumable, 3), (Other, 4)], 0, 0, new ItemAutoDecomposeTipsNtf()));
            var receipts = await builder.CommitAsync(accounts, "test/field-checkpoint");
            (expected, grownTo) = ([before.Guid, created.Guid], row.Stack);
            Assert.Equal(expected, (long[])receipts[0]!);
        });

        var rows = accounts.ReadSync<List<InvItem>>(new ItemReadPlan(role));
        Assert.Equal(grownTo, rows.Single(i => i.Guid == expected[0]).Stack);
        Assert.Equal((Other, 4), rows.Where(i => i.Guid == expected[1]).Select(i => (i.Entry, i.Stack)).Single());
        var closing = S3EconomyReader.Read(_server.DataDir, catalog);
        var ledger = S3EconomyReader.ReadLedger(_server.DataDir, catalog, opening, closing)!;
        Assert.True(ledger.CompleteHistory, string.Join("; ", ledger.Issues.Select(x => x.Detail)));
        var check = EconomyExactnessChecker.Check(opening, closing, ledger);
        Assert.True(check.Issues.Count == 0, string.Join("; ", check.Issues.Select(x => x.Kind + " " + x.Key + " " + x.Detail)));
        Assert.All(check.Assets, x => { Assert.Equal("0", x.Residual); Assert.Equal("0", x.LegResidual); });
        var batch = Assert.Single(ledger.Receipts, r => r.CommandKind == EconomyMutation.FieldCheckpoint);
        var legs = ledger.Legs.Where(l => l.OperationId == batch.OperationId).ToDictionary(l => l.Asset.Id, l => l.Delta);
        Assert.Equal(3, legs[Consumable]);
        Assert.Equal(4, legs[Other]);
    }

    /// <summary>What the plan refuses: a row that moved or changed besides its stack, a shrinking stack, a row named twice,
    /// a row without a guid; and the plan anywhere but first in a field checkpoint.</summary>
    [Fact]
    public async Task TheCheckpointItemPartRefusesAnythingButGrowingAndInserting()
    {
        var a = new InvItem { Guid = 5, Entry = Consumable, Stack = 2, Pack = 1, Sort = 1 };
        InvItem With(Action<InvItem> change) { var x = a.Clone(); change(x); return x; }
        Assert.Throws<InvalidOperationException>(() => new FieldCheckpointItemPlan(1, [(a, With(x => { x.Stack = 3; x.Sort = 2; }))], []));
        Assert.Throws<InvalidOperationException>(() => new FieldCheckpointItemPlan(1, [(a, With(x => { x.Stack = 3; x.IsLocked = true; }))], []));
        Assert.Throws<InvalidOperationException>(() => new FieldCheckpointItemPlan(1, [(a, With(x => x.Stack = 1))], []));
        Assert.Throws<InvalidOperationException>(() => new FieldCheckpointItemPlan(1, [(a, With(x => x.Stack = 3))], [With(x => x.Stack = 1)]));
        Assert.Throws<InvalidOperationException>(() => new FieldCheckpointItemPlan(1, [], [With(x => x.Guid = 0)]));

        var bot = await _server.InWorldAsync("Misused");
        var s = _server.Session(bot);
        var character = _server.Service<CharacterService>();
        var accounts = _server.Service<AccountStore>();
        await _server.OnLoopAsync(async () =>
        {
            long role = s.Role!.Id;
            using var owned = await CharacterService.LockAsync(s);
            var progress = CharacterService.CloneProgress(s.Progress!);
            var builder = accounts.NewTransaction();
            builder.FieldCheckpointItems(role, [], []);
            builder.Progress(role, progress);
            builder.WithEconomy(character.RewardMutation(s, new("kill/test/" + Guid.NewGuid().ToString("N"), "monster-kill"),
                progress, progress, [], [], 0, 0, new ItemAutoDecomposeTipsNtf()));
            await Assert.ThrowsAsync<InvalidOperationException>(() => builder.CommitAsync(accounts, "test/misused"));
        });
    }

    /// <summary>A grown row that no longer holds its captured stack (a write the barriers missed) and a reserved guid that
    /// is already taken (here by another role's row) both fail the whole checkpoint: nothing it carried is written.</summary>
    [Fact]
    public async Task AStaleStackOrATakenGuidFailsTheWholeCheckpoint()
    {
        var s = _server.Session(await _server.InWorldAsync("Stale"));
        var other = _server.Session(await _server.InWorldAsync("Holder"));
        var character = _server.Service<CharacterService>();
        var accounts = _server.Service<AccountStore>();
        await _server.OnLoopAsync(async () => Assert.NotNull(await character.ExchangeAsync(s, Kill(2))));
        await _server.OnLoopAsync(async () => Assert.NotNull(await character.ExchangeAsync(other, Kill(1))));
        long role = s.Role!.Id;
        var durable = s.Items.Single(i => i.Entry == Consumable).Clone();
        var taken = other.Items.Single(i => i.Entry == Consumable).Clone();
        long reserved = await accounts.WriteAsync<long>(new ItemGuidBlockPlan(4));

        Task<Exception?> TryCheckpoint(long sequence, InvItem before, long createdGuid) => Record.ExceptionAsync(() => _server.OnLoopAsync(async () =>
        {
            var after = before.Clone();
            after.Stack += 5;
            var created = new InvItem { Guid = createdGuid, Entry = Other, Stack = 1, Pack = durable.Pack, Sort = 99 };
            using var owned = await CharacterService.LockAsync(s);
            var progress = CharacterService.CloneProgress(s.Progress!);
            var builder = accounts.NewTransaction();
            builder.FieldCheckpointItems(role, [(before, after)], [created]);
            builder.Progress(role, progress);
            builder.WithEconomy(character.RewardMutation(s, new(RewardSourceId.FieldCheckpointKey(role, sequence), EconomyMutation.FieldCheckpoint),
                progress, progress, [], [(Consumable, 5), (Other, 1)], 0, 0, new ItemAutoDecomposeTipsNtf()));
            await builder.CommitAsync(accounts, "test/field-checkpoint");
        }));

        var stale = durable.Clone();
        stale.Stack -= 1;
        Assert.IsType<RolePlanConflictException>(await TryCheckpoint(1, stale, reserved));
        // SQLITE_CONSTRAINT_PRIMARYKEY: the insert itself refused the guid, after the stack update ran and was rolled back.
        Assert.Equal(1555, Assert.IsType<SqliteException>(await TryCheckpoint(2, durable, taken.Guid)).SqliteExtendedErrorCode);

        var rows = accounts.ReadSync<List<InvItem>>(new ItemReadPlan(role));
        Assert.Equal(durable.Stack, rows.Single(i => i.Guid == durable.Guid).Stack);
        Assert.DoesNotContain(rows, i => i.Entry == Other);
        var holder = accounts.ReadSync<List<InvItem>>(new ItemReadPlan(other.Role!.Id)).Single(i => i.Guid == taken.Guid);
        Assert.Equal((Consumable, taken.Stack), (holder.Entry, holder.Stack));
    }

    /// <summary>A checkpoint's operation retried with the rows it committed replays; retried under another reserved guid
    /// (memory would hold one guid, the database another) it is refused. A lost acknowledgement resolves to the rows.</summary>
    [Fact]
    public async Task ARetriedCheckpointReplaysOnlyWithTheRowsItCommitted()
    {
        var s = _server.Session(await _server.InWorldAsync("Retry"));
        var character = _server.Service<CharacterService>();
        var accounts = _server.Service<AccountStore>();
        long role = s.Role!.Id;
        long reserved = await accounts.WriteAsync<long>(new ItemGuidBlockPlan(4));
        EconomyMutation? mutation = null;
        Task<object?[]> Commit(long guid) => _server.OnLoopAsync(async () =>
        {
            using var owned = await CharacterService.LockAsync(s);
            var progress = CharacterService.CloneProgress(s.Progress!);
            mutation ??= character.RewardMutation(s, new(RewardSourceId.FieldCheckpointKey(role, 1), EconomyMutation.FieldCheckpoint),
                progress, progress, [], [(Other, 2)], 0, 0, new ItemAutoDecomposeTipsNtf());
            var builder = accounts.NewTransaction();
            builder.FieldCheckpointItems(role, [], [new InvItem { Guid = guid, Entry = Other, Stack = 2, Pack = 1, Sort = 99 }]);
            builder.Progress(role, progress);
            builder.WithEconomy(mutation);
            return await builder.CommitAsync(accounts, "test/field-checkpoint");
        });

        accounts.FailNextEconomyAcknowledgementForTest();
        var first = await Record.ExceptionAsync(() => Commit(reserved));
        var rows = accounts.ReadSync<List<InvItem>>(new ItemReadPlan(role));
        Assert.Equal(2, rows.Single(i => i.Guid == reserved).Stack);
        Assert.Equal([reserved], (long[])(await Commit(reserved))[0]!);
        await Assert.ThrowsAsync<EconomyOperationConflictException>(() => Commit(reserved - 1));
        Assert.DoesNotContain(accounts.ReadSync<List<InvItem>>(new ItemReadPlan(role)), i => i.Guid == reserved - 1);
        // The checkpoint owns its receipt: a lost acknowledgement resolves by reading it, the caller sees the commit.
        Assert.Null(first);
        // A resolution for the same operation under another guid is another operation's outcome.
        Assert.Throws<EconomyOperationConflictException>(() => accounts.ReadSync<object?[]?>(new EconomyReceiptResolveReadPlan(
            mutation!, 1, 0, new FieldCheckpointItemPlan(role, [], [new InvItem { Guid = reserved - 1, Entry = Other, Stack = 2, Pack = 1, Sort = 99 }]))));
    }

    /// <summary>The checkpoint's intent binds its whole plan: retried with the same total but stacks split otherwise over the
    /// same guids, or with another part, it is a conflict, never the earlier receipt accepted as this plan's outcome.</summary>
    [Fact]
    public async Task ARetryWithAnotherPlanUnderTheSameOperationIsAConflict()
    {
        var s = _server.Session(await _server.InWorldAsync("Split"));
        var character = _server.Service<CharacterService>();
        var accounts = _server.Service<AccountStore>();
        long role = s.Role!.Id;
        long last = await accounts.WriteAsync<long>(new ItemGuidBlockPlan(4));
        EconomyMutation? mutation = null;
        Task<object?[]> Commit(int first, bool hunt) => _server.OnLoopAsync(async () =>
        {
            using var owned = await CharacterService.LockAsync(s);
            var progress = CharacterService.CloneProgress(s.Progress!);
            mutation ??= character.RewardMutation(s, new(RewardSourceId.FieldCheckpointKey(role, 1), EconomyMutation.FieldCheckpoint),
                progress, progress, [], [(Other, 3)], 0, 0, new ItemAutoDecomposeTipsNtf());
            var builder = accounts.NewTransaction();
            builder.FieldCheckpointItems(role, [], [new InvItem { Guid = last - 1, Entry = Other, Stack = first, Pack = 1, Sort = 98 },
                new InvItem { Guid = last, Entry = Other, Stack = 3 - first, Pack = 1, Sort = 99 }]);
            builder.Progress(role, progress);
            if (hunt) builder.RoleBlob(role, "area_concur", new DBAreaConcurInfo().ToByteArray());
            builder.WithEconomy(mutation);
            return await builder.CommitAsync(accounts, "test/field-checkpoint");
        });

        await Commit(1, hunt: false);
        await Assert.ThrowsAsync<EconomyOperationConflictException>(() => Commit(2, hunt: false));
        await Assert.ThrowsAsync<EconomyOperationConflictException>(() => Commit(1, hunt: true));
        Assert.Equal([last - 1, last], (long[])(await Commit(1, hunt: false))[0]!);
        var rows = accounts.ReadSync<List<InvItem>>(new ItemReadPlan(role)).Where(i => i.Entry == Other).OrderBy(i => i.Guid);
        Assert.Equal([1, 2], rows.Select(i => i.Stack));
    }

    /// <summary>Taking guids on the loop fetches the next block without leaving a continuation behind on the loop.</summary>
    [Fact]
    public async Task TakingOnTheLoopRefillsWithoutOrphanContinuations()
    {
        var accounts = _server.Service<AccountStore>();
        long orphans = _server.Loop.OrphanContinuations;
        await _server.OnLoopAsync(() => Assert.False(accounts.ItemGuids.TryTake(out _)));
        await accounts.ItemGuids.PendingRefill.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(ItemGuidBlocks.DefaultBlockSize, accounts.ItemGuids.Available);
        long taken = 0;
        await _server.OnLoopAsync(() => Assert.True(accounts.ItemGuids.TryTake(out taken)));
        Assert.True(taken > 1000000);
        Assert.Equal(orphans, _server.Loop.OrphanContinuations);
    }
}

/// <summary>Stage C2: the loop-side hand-out of reserved item guids.</summary>
public sealed class ItemGuidBlocksTests
{
    [Fact]
    public void GuidsComeFromReservedBlocksInOrderAndTheNextBlockIsFetchedAtAQuarterLeft()
    {
        var requests = new List<TaskCompletionSource<long>>();
        var blocks = new ItemGuidBlocks(size => { Assert.Equal(8, size); var t = new TaskCompletionSource<long>(); requests.Add(t); return t.Task; }, 8);
        // Nothing in hand yet: taking fails without waiting and asks for a block once.
        Assert.False(blocks.TryTake(out _));
        Assert.False(blocks.TryTake(out _));
        Assert.Single(requests);
        requests[0].SetResult(108); // guids 101..108
        var taken = new List<long>();
        for (int i = 0; i < 6; i++) { Assert.True(blocks.TryTake(out long g)); taken.Add(g); }
        Assert.Equal([101L, 102, 103, 104, 105, 106], taken);
        Assert.Equal(2, requests.Count); // 2 of 8 left: the next block is on its way
        requests[1].SetResult(500); // 493..500
        Assert.Equal(10, blocks.Available);
        for (int i = 0; i < 3; i++) { Assert.True(blocks.TryTake(out long g)); taken.Add(g); }
        Assert.Equal([107L, 108, 493], taken[6..]);
        Assert.Equal(2, requests.Count);
    }

    [Fact]
    public void ABlockEndingAtTheLastGuidEmptiesInsteadOfWrapping()
    {
        int calls = 0;
        // One block at the top of the range; the guid space is spent after it.
        var blocks = new ItemGuidBlocks(_ => calls++ == 0 ? Task.FromResult(long.MaxValue)
            : Task.FromException<long>(new OverflowException()), 2);
        blocks.Prime();
        Assert.True(blocks.TryTake(out long a));
        Assert.True(blocks.TryTake(out long b));
        Assert.Equal((long.MaxValue - 1, long.MaxValue), (a, b));
        Assert.Equal(0, blocks.Available);
        Assert.False(blocks.TryTake(out _));
    }

    [Fact]
    public void AReservationEndingBelowItsSizeCountsAsAFailure()
    {
        var blocks = new ItemGuidBlocks(_ => Task.FromResult(3L), 8);
        Assert.False(blocks.TryTake(out _));
        Assert.Equal(0, blocks.Available);
        Assert.IsType<InvalidOperationException>(blocks.LastFailure);
    }

    [Fact]
    public void AFailedReservationIsRetriedOnlyAfterAPause()
    {
        int calls = 0;
        var blocks = new ItemGuidBlocks(_ => { calls++; return Task.FromException<long>(new IOException("writer down")); }, 8);
        Assert.False(blocks.TryTake(out _));
        Assert.False(blocks.TryTake(out _));
        Assert.Equal(1, calls);
        Assert.IsType<IOException>(blocks.LastFailure);
    }
}
