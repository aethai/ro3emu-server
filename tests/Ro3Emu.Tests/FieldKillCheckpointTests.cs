using Ro3Emu.LoadTest;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

/// <summary>
/// Stage C3 (Ro3Emu:FieldKillCheckpoint on): plain field kills apply in memory, and the role's checkpoint writes them as
/// one receipt that passes the same exactness check as per-kill receipts. Every other write of the role goes after it.
/// Synthetic items: 1000000 and 1004000 plain stackables, 2010121 equipment; entry 1 a currency. EXP stays 0 (on the
/// synthetic tables a few points move the novice job level, which a deferred kill never does).
/// </summary>
public sealed class FieldKillCheckpointTests : IAsyncLifetime
{
    private const int Consumable = 1000000, Other = 1004000, Gear = 2010121, Zeny = 1, Wild = 16320099;
    private long _exp;
    private TestServer _server = null!;
    private EconomyCatalog _catalog = null!;
    private List<(int Entry, int Count)> _drops = [];

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartSyntheticAsync(o => o.FieldKillCheckpoint.Enabled = true);
        _catalog = EconomyCatalog.Load(SyntheticData.Dir);
        await _server.OnLoopAsync(() =>
        {
            var rewards = _server.Service<RewardService>();
            rewards.QualifiesForBonus = null;
            rewards.ResolveKillForTest = (_, _) => (_drops, _exp, 0);
        });
        await _server.Service<FieldGainsService>().PrimedForTest;
    }

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private static long _uid = 9000;

    private static MonsterUnit Monster(GameSession s, int npc = 10001) => new()
    {
        Uid = Interlocked.Increment(ref _uid), SceneEntry = s.SceneEntry, RuntimeMap = s.RuntimeMap,
        Template = new MonsterTemplate(npc, 1, 10, 0, 1, 1, 0, 0, 1, 0, 0, 100, 1, 1, 1, 1,
            false, 0, 1000, 5, 10, 0, 1000, .1f, 1000, 1, 500),
        Group = new SpawnGroup(1, false, 1, 0, [], []), Home = new SpawnPoint(1, 0, 0, 0, 0, 10001), Hp = 0 // a map group spawn
    };

    private Task KillAsync(GameSession s, params (int Entry, int Count)[] drops) => KillNpcAsync(s, 10001, drops);

    private Task KillNpcAsync(GameSession s, int npc, params (int Entry, int Count)[] drops)
    {
        var rewards = _server.Service<RewardService>();
        return _server.OnLoopAsync(async () =>
        {
            _drops = [.. drops];
            var monster = Monster(s, npc);
            await rewards.PrepareKilledAsync(s, monster);
            await _server.Service<CombatService>().Killed.Handlers.Single(h => h.Target == rewards)(s, monster);
        });
    }

    private long Receipts(string kind)
    {
        using var db = _server.Service<AccountStore>().Open();
        using var c = db.CreateCommand();
        c.CommandText = "SELECT count(*) FROM operation_receipt WHERE command_kind=$k";
        c.Parameters.AddWithValue("$k", kind);
        return (long)c.ExecuteScalar()!;
    }

    private void AssertExact(EconomySnapshot opening)
    {
        var closing = S3EconomyReader.Read(_server.DataDir, _catalog);
        var ledger = S3EconomyReader.ReadLedger(_server.DataDir, _catalog, opening, closing)!;
        Assert.True(ledger.CompleteHistory, string.Join("; ", ledger.Issues.Select(x => x.Detail)));
        var check = EconomyExactnessChecker.Check(opening, closing, ledger);
        Assert.True(check.Issues.Count == 0, string.Join("; ", check.Issues.Select(x => x.Kind + " " + x.Key + " " + x.Detail)));
        Assert.All(check.Assets, x => { Assert.Equal("0", x.Residual); Assert.Equal("0", x.LegResidual); });
    }

    private static int Stack(GameSession s, int entry) => s.Items.Where(i => i.Entry == entry).Sum(i => i.Stack);

    private int DurableStack(long role, int entry) =>
        _server.Service<AccountStore>().ReadSync<List<InvItem>>(new ItemReadPlan(role)).Where(i => i.Entry == entry).Sum(i => i.Stack);

    private Task BarrierAsync(GameSession s) => _server.OnLoopAsync(async () => { using var held = await CharacterService.LockAsync(s); });

    [Fact]
    public async Task MinuteHeartbeatLeavesFieldGainsOpenUntilADungeonChangeActuallyNeedsAWrite()
    {
        var s = _server.Session(await _server.InWorldAsync("Window"));
        var dungeons = _server.Service<DungeonService>();
        var initial = Stack(s, Consumable);
        await KillAsync(s, (Consumable, 2));
        await _server.OnLoopAsync(async () =>
        {
            var journal = Assert.IsType<FieldGainsJournal>(s.FieldGains);
            Assert.True(journal.Dirty);
            s.Instances.DungeonSyncMinute = long.MinValue;
            await dungeons.ReconcileAsync(s);
            Assert.True(journal.Dirty);
            Assert.Equal(1, journal.Kills);
            Assert.NotEqual(long.MinValue, s.Instances.DungeonSyncMinute);

            // Force a real season rollover. A failed barrier cannot acknowledge this minute.
            var old = Assert.IsType<DungeonService.State>(s.Instances.Dungeons);
            old.SeasonStart = long.MinValue;
            s.Instances.DungeonSyncMinute = long.MinValue;
            var write = journal.Writer;
            try
            {
                journal.Writer = _ => Task.FromException(new InvalidOperationException("Checkpoint refused"));
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => dungeons.ReconcileAsync(s));
                Assert.Equal("Checkpoint refused", error.Message);
                Assert.Same(old, s.Instances.Dungeons);
                Assert.Equal(long.MinValue, s.Instances.DungeonSyncMinute);
                Assert.True(journal.Dirty);
            }
            finally { journal.Writer = write; }
            await dungeons.ReconcileAsync(s);
            Assert.False(journal.Dirty);
            Assert.NotSame(old, s.Instances.Dungeons);
            Assert.NotEqual(long.MinValue, s.Instances.DungeonSyncMinute);
        });
        Assert.Equal(initial + 2, DurableStack(s.Role!.Id, Consumable));
    }

    [Fact]
    public async Task RepeatedPublicationReleasesKillStagesWithoutRepeatingDropsOrLosingTheCheckpoint()
    {
        var s = _server.Session(await _server.InWorldAsync("Once"));
        int items = Stack(s, Consumable);
        await _server.OnLoopAsync(async () =>
        {
            var rewards = _server.Service<RewardService>();
            var publish = _server.Service<CombatService>().Killed.Handlers.Single(h => h.Target == rewards);
            var monster = Monster(s);
            _drops = [(Consumable, 2)];
            int notices = 0;
            rewards.KillDropsGranted.Subscribe((_, _, _) => { notices++; return Task.CompletedTask; });
            await rewards.PrepareKilledAsync(s, monster);
            var settlement = Assert.IsType<RewardSettlement>(monster.RewardSettlement);
            Assert.True(settlement.Committed);
            settlement.ResetHuntStage += () => throw new InvalidOperationException("Unexpected rollback");
            await publish(s, monster);
            await publish(s, monster);
            Assert.Null(settlement.ResetHuntStage);
            Assert.Null(settlement.Enlist);
            Assert.Null(settlement.Applied);
            Assert.Equal(1, notices);
            Assert.Equal(1, s.FieldGains!.Kills);
        });
        await BarrierAsync(s);
        Assert.Equal(items + 2, DurableStack(s.Role!.Id, Consumable));
    }

    [Fact]
    public async Task PlainFieldKillsApplyInMemoryAndOneCheckpointWritesThemExactly()
    {
        var s = _server.Session(await _server.InWorldAsync("Batch"));
        long role = s.Role!.Id;
        var opening = S3EconomyReader.Read(_server.DataDir, _catalog);
        int items = Stack(s, Consumable), zeny = (int)s.Progress!.Currency.GetValueOrDefault(Zeny);

        for (int i = 0; i < 3; i++) await KillAsync(s, (Consumable, 2), (Zeny, 5), (Other, 1));

        Assert.Equal(0, Receipts("monster-kill"));
        Assert.Equal(3, s.FieldGains!.Kills);
        Assert.Equal(items + 6, Stack(s, Consumable));
        Assert.Equal(3, Stack(s, Other));
        Assert.Equal(items, DurableStack(role, Consumable));
        Assert.True(s.Items.Single(i => i.Entry == Other).Guid > 0);

        await BarrierAsync(s);

        Assert.False(s.FieldGains.Dirty);
        Assert.Equal(1, Receipts(EconomyMutation.FieldCheckpoint));
        Assert.Equal(items + 6, DurableStack(role, Consumable));
        Assert.Equal(3, DurableStack(role, Other));
        Assert.Equal(zeny + 15, s.Progress.Currency[Zeny]);
        AssertExact(opening);
    }

    /// <summary>An ordinary write of the role goes after the journal: the checkpoint, then the write, both exact.</summary>
    [Fact]
    public async Task AnOrdinaryExchangeWritesTheJournalFirst()
    {
        var s = _server.Session(await _server.InWorldAsync("After"));
        long role = s.Role!.Id;
        var opening = S3EconomyReader.Read(_server.DataDir, _catalog);
        await KillAsync(s, (Consumable, 4));
        int memory = Stack(s, Consumable);

        // A receipted reward written on its own (no field deferral): it takes the character lock with its barrier.
        await _server.OnLoopAsync(async () => Assert.NotNull(await _server.Service<CharacterService>().ExchangeAsync(s, new ExchangeRequest
        {
            Goods = [(Consumable, 2)], Popup = false, Sync = false,
            RewardSettlement = new("kill/test/" + Guid.NewGuid().ToString("N"), "monster-kill"),
        })));

        Assert.Equal(1, Receipts(EconomyMutation.FieldCheckpoint));
        Assert.Equal(1, Receipts("monster-kill"));
        Assert.Equal(memory + 2, DurableStack(role, Consumable));
        Assert.Equal(memory + 2, Stack(s, Consumable));
        AssertExact(opening);
    }

    /// <summary>An equipment drop is written on its own; a dirty journal is written before it, so the piece is rolled once.</summary>
    [Fact]
    public async Task AKillThatIsNotPlainWritesAfterTheJournal()
    {
        var s = _server.Session(await _server.InWorldAsync("Gear"));
        var opening = S3EconomyReader.Read(_server.DataDir, _catalog);
        await KillAsync(s, (Consumable, 1));
        await KillAsync(s, (Gear, 1), (Consumable, 1));

        Assert.Equal(1, Receipts(EconomyMutation.FieldCheckpoint));
        Assert.Equal(1, Receipts("monster-kill"));
        Assert.False(s.FieldGains!.Dirty);
        Assert.Equal(s.Items.Count, _server.Service<AccountStore>().ReadSync<List<InvItem>>(new ItemReadPlan(s.Role!.Id)).Count);
        AssertExact(opening);
    }

    /// <summary>A write that bypasses the barrier is refused before it reaches SQL.</summary>
    [Fact]
    public async Task AWriteThatBypassesTheBarrierIsRefused()
    {
        var s = _server.Session(await _server.InWorldAsync("Bypass"));
        await KillAsync(s, (Consumable, 1));
        var accounts = _server.Service<AccountStore>();
        await _server.OnLoopAsync(async () =>
        {
            using var held = await CharacterService.LockAsync(s, flush: false);
            var builder = accounts.NewTransaction();
            builder.Progress(s.Role!.Id, CharacterService.CloneProgress(s.Progress!));
            await Assert.ThrowsAsync<InvalidOperationException>(() => builder.CommitAsync(accounts, "test/bypass"));
        });
        Assert.True(s.FieldGains!.Dirty);
    }

    /// <summary>A hold (a writer outside the character lock) writes the journal and keeps the next kill from deferring.</summary>
    [Fact]
    public async Task AHoldWritesTheJournalAndKillsDuringItAreWrittenOnTheirOwn()
    {
        var s = _server.Session(await _server.InWorldAsync("Hold"));
        await KillAsync(s, (Consumable, 1));
        IDisposable hold = null!;
        await _server.OnLoopAsync(async () => hold = await FieldGainsService.HoldAsync(s));
        Assert.Equal(1, Receipts(EconomyMutation.FieldCheckpoint));
        await KillAsync(s, (Consumable, 1));
        Assert.Equal(1, Receipts("monster-kill"));
        Assert.False(s.FieldGains!.Dirty);
        await _server.OnLoopAsync(() => hold.Dispose());
        await KillAsync(s, (Consumable, 1));
        Assert.True(s.FieldGains.Dirty);
    }

    /// <summary>The checkpoint is due by itself after its interval (the ticker), with no other write.</summary>
    [Fact]
    public async Task ADueJournalIsWrittenByTheTicker()
    {
        var s = _server.Session(await _server.InWorldAsync("Due"));
        await KillAsync(s, (Consumable, 1));
        var journal = s.FieldGains!;
        var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Service<FieldGainsService>().FlushStartedForTest = t => started.TrySetResult(t);
        await _server.OnLoopAsync(() => journal.Postpone(0));
        await (await started.Task.WaitAsync(TimeSpan.FromSeconds(10))).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(journal.Dirty);
        Assert.Equal(1, Receipts(EconomyMutation.FieldCheckpoint));
    }

    /// <summary>A write that certainly did not commit keeps the journal (sealed: later kills are written on their own,
    /// after it) and refuses the caller; the next attempt writes it.</summary>
    [Fact]
    public async Task ACheckpointThatWasNotWrittenIsRetried()
    {
        var s = _server.Session(await _server.InWorldAsync("Retry"));
        long role = s.Role!.Id;
        int durable = DurableStack(role, Consumable);
        await KillAsync(s, (Consumable, 3));
        var accounts = _server.Service<AccountStore>();
        accounts.BeforeOwnedCommitForTest = label => label == "economy/" + EconomyMutation.FieldCheckpoint
            ? Task.FromException(new IOException("test: the disk refused")) : Task.CompletedTask;
        try { await Assert.ThrowsAsync<IOException>(() => BarrierAsync(s)); }
        finally { accounts.BeforeOwnedCommitForTest = null; }
        Assert.True(s.FieldGains!.Dirty);
        Assert.True(s.FieldGains.Sealed);
        Assert.False(s.FieldGains.Abandoned);

        await BarrierAsync(s);
        Assert.Equal(1, Receipts(EconomyMutation.FieldCheckpoint));
        Assert.Equal(durable + 3, DurableStack(role, Consumable));
    }

    /// <summary>A checkpoint that fails leaves its gains unwritten for good: the role keeps refusing other writes of its
    /// bag and progress (they would carry the gains into SQL without a receipt) and reloads from SQL.</summary>
    [Fact]
    public async Task AFailedCheckpointAbandonsItsGainsAndRefusesLaterWrites()
    {
        var s = _server.Session(await _server.InWorldAsync("Fails"));
        long role = s.Role!.Id;
        int durable = DurableStack(role, Consumable);
        await KillAsync(s, (Consumable, 3));
        var accounts = _server.Service<AccountStore>();
        accounts.BeforeOwnedCommitForTest = label => label == "economy/" + EconomyMutation.FieldCheckpoint
            ? Task.FromException(new RolePlanConflictException()) : Task.CompletedTask; // something wrote the role meanwhile
        try { await Assert.ThrowsAnyAsync<Exception>(() => BarrierAsync(s)); }
        finally { accounts.BeforeOwnedCommitForTest = null; }

        Assert.True(s.FieldGains!.Abandoned);
        Assert.Equal(0, Receipts(EconomyMutation.FieldCheckpoint));
        await _server.OnLoopAsync(async () =>
        {
            var builder = accounts.NewTransaction();
            builder.Progress(role, CharacterService.CloneProgress(s.Progress!));
            await Assert.ThrowsAnyAsync<Exception>(() => builder.CommitAsync(accounts, "test/after-abandon"));
        });
        Assert.Equal(durable, DurableStack(role, Consumable));
    }

    /// <summary>A wild monster's Codex count joins the journal: counted in memory, written by the checkpoint with its kills.</summary>
    [Fact]
    public async Task ACodexCountIsWrittenWithTheCheckpoint()
    {
        var s = _server.Session(await _server.InWorldAsync("Codex"));
        long role = s.Role!.Id;
        var opening = S3EconomyReader.Read(_server.DataDir, _catalog);
        int Stored() => Romsg.DBLibraryInfo.Parser.ParseFrom(_server.Service<RoleStore>().LoadLibrary(role) ?? []).Monsters
            .GetValueOrDefault(Wild)?.KillCount ?? 0;
        int stored = Stored();
        await KillNpcAsync(s, Wild, (Consumable, 1));
        await KillNpcAsync(s, Wild, (Consumable, 1));
        Assert.Equal(0, Receipts("monster-kill"));
        Assert.Equal(stored + 2, s.Profile.Library!.Monsters[Wild].KillCount);
        Assert.Equal(stored, Stored());

        await BarrierAsync(s);
        Assert.Equal(1, Receipts(EconomyMutation.FieldCheckpoint));
        Assert.Equal(stored + 2, Stored());
        AssertExact(opening);
    }

    /// <summary>A deferrable kill that levels up is written on its own after the journal: its stages are undone, the journal
    /// written and the kill staged again; both receipts are exact and the Codex counts both kills once each.</summary>
    [Fact]
    public async Task ALevelUpAfterDeferredKillsWritesTheJournalThenTheKill()
    {
        var s = _server.Session(await _server.InWorldAsync("LevelUp"));
        long role = s.Role!.Id;
        var opening = S3EconomyReader.Read(_server.DataDir, _catalog);
        int count = s.Profile.Library!.Monsters.GetValueOrDefault(Wild)?.KillCount ?? 0;
        await KillNpcAsync(s, Wild, (Consumable, 1));
        int level = s.Progress!.JobLevel;
        _exp = 1_000_000;
        try { await KillNpcAsync(s, Wild, (Consumable, 1)); }
        finally { _exp = 0; }

        Assert.True(s.Progress.JobLevel > level || s.Progress.Level > 1);
        Assert.Equal(1, Receipts(EconomyMutation.FieldCheckpoint));
        Assert.Equal(1, Receipts("monster-kill"));
        Assert.False(s.FieldGains!.Dirty);
        Assert.Equal(count + 2, s.Profile.Library!.Monsters[Wild].KillCount);
        Assert.Equal(count + 2, Romsg.DBLibraryInfo.Parser.ParseFrom(_server.Service<RoleStore>().LoadLibrary(role)!).Monsters[Wild].KillCount);
        AssertExact(opening);
    }

    /// <summary>A party member's EXP share of a field kill opens (or joins) the member's journal instead of its own commit;
    /// the barrier writes it as a checkpoint with EXP and no goods, which passes the exactness check.</summary>
    [Fact]
    public async Task APartyShareOfAFieldKillJoinsTheMembersJournal()
    {
        var s = _server.Session(await _server.InWorldAsync("Share"));
        var opening = S3EconomyReader.Read(_server.DataDir, _catalog);
        var character = _server.Service<CharacterService>();
        int level = s.Progress!.Level, job = s.Progress.JobLevel;
        long exp = s.Progress.Exp;
        await _server.OnLoopAsync(async () => { await character.AddExpAsync(s, 1, 0, fieldShare: true); });
        if (s.Progress.Level != level || s.Progress.JobLevel != job)
        {
            Assert.Equal(1, Receipts("cd13e/character-exp")); // a level change is written on its own
            return;
        }
        Assert.Equal(0, Receipts("cd13e/character-exp"));
        Assert.True(s.FieldGains!.Dirty);
        Assert.True(s.Progress.Exp > exp || s.Progress.JobExp > 0);

        await BarrierAsync(s);
        Assert.Equal(1, Receipts(EconomyMutation.FieldCheckpoint));
        AssertExact(opening);
    }

    /// <summary>A share that levels the member up while the member's journal is open writes the journal first and then
    /// commits from the progress the journal left (no stale revision).</summary>
    [Fact]
    public async Task AShareThatLevelsUpWritesTheJournalThenItself()
    {
        var s = _server.Session(await _server.InWorldAsync("ShareUp"));
        var opening = S3EconomyReader.Read(_server.DataDir, _catalog);
        var character = _server.Service<CharacterService>();
        await KillAsync(s, (Consumable, 1)); // the journal is open
        int level = s.Progress!.Level, job = s.Progress.JobLevel;
        await _server.OnLoopAsync(async () => { await character.AddExpAsync(s, 1_000_000, 0, fieldShare: true); });
        Assert.True(s.Progress.Level > level || s.Progress.JobLevel > job);
        Assert.Equal(1, Receipts(EconomyMutation.FieldCheckpoint));
        Assert.Equal(1, Receipts("cd13e/character-exp"));
        Assert.False(s.FieldGains!.Dirty);
        AssertExact(opening);
    }
}
