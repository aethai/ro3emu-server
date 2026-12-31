using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Tests;

/// <summary>E05e adversarial accounting at the shared event boundary, independent of gameplay eligibility fixtures.</summary>
public sealed class EventEconomyTransactionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "..", "..", "..", "..", "..")), ".loadtest-temp", "e05e-core-" + Guid.NewGuid().ToString("N"));
    private readonly AccountStore _accounts;
    private readonly RoleStore _roles;
    private readonly ItemStore _items;
    private readonly long _role, _other;
    private static readonly EconomyCatalog Catalog = new(new Dictionary<long, EconomyAssetKind>
    { [1] = EconomyAssetKind.Currency, [3] = EconomyAssetKind.Item });

    public EventEconomyTransactionTests()
    {
        _accounts = new(Options.Create(new ServerOptions { DataDir = _directory }));
        _roles = new(_accounts); _items = new(_accounts);
        _role = _roles.Create("event-account", 1, "EventActor", 1, 1000, 1)!.Id;
        _other = _roles.Create("other-account", 1, "EventOther", 1, 1000, 1)!.Id;
        var progress = _roles.LoadProgress(_role); progress.Currency[1] = 100; _roles.SaveProgress(_role, progress);
    }

    private static EconomyOwner Owner(long role) => new(EconomyOwnerKind.Role, role.ToString(CultureInfo.InvariantCulture));

    [Fact]
    public void PairedReadsReuseOnlyUnchangedRowsAndReleaseOnFailure()
    {
        FixtureSql.Execute(_accounts, """
            INSERT INTO item(guid,role_id,entry,stack,pack,sort) VALUES
              (101,$role,3,2,1,1),(102,$role,3,2,1,2),(104,$role,3,2,1,4),
              (105,$role,3,2,1,5),(106,$role,3,2,1,6),(107,$role,3,2,1,7)
            """, ("$role", _role));
        Assert.Equal(6, _accounts.WriteSync<int>(new ReadPairPlan(_role, _other)));
    }

    private sealed class ReadPairPlan(long role, long other) : DbPlan
    {
        internal override int Bytes => 128;
        internal override string Label => "test/paired-holdings";
        internal override bool AllowsUnversionedRoleMutation => true;
        internal override object Execute(SqliteConnection db, SqliteTransaction tx)
        {
            using (var failed = EconomyRoleAssetRead.Rent())
                Assert.Throws<InvalidDataException>(() => failed.Read(db, tx, -1));
            using (var pair = EconomyRoleAssetRead.Rent())
            {
                Assert.Same(DbWriter.AssetRowsOnThread, pair);
                var opening = pair.Read(db, tx, role);
                using var change = DbSql.Command(db, tx, """
                    DELETE FROM item WHERE guid=102;
                    INSERT INTO item(guid,role_id,entry,stack,pack,sort) VALUES(103,$role,3,2,1,3);
                    UPDATE item SET is_locked=1 WHERE guid=104;
                    UPDATE item SET sort=20 WHERE guid=105;
                    UPDATE item SET stack=4 WHERE guid=106;
                    """);
                change.Parameters.AddWithValue("$role", role);
                change.ExecuteNonQuery();
                var closing = pair.Read(db, tx, role);
                using var control = EconomyRoleAssetRead.Rent();
                Assert.NotSame(pair, control);
                Assert.Equal(control.Read(db, tx, role), closing);
                var old = opening.Values.Where(i => i.Asset.Kind == EconomyAssetKind.Item).ToDictionary(i => i.Location.Instance);
                var now = closing.Values.Where(i => i.Asset.Kind == EconomyAssetKind.Item).ToDictionary(i => i.Location.Instance);
                Assert.Same(old["101"], now["101"]);
                Assert.Same(old["107"], now["107"]);
                Assert.DoesNotContain("102", now.Keys);
                Assert.DoesNotContain("103", old.Keys);
                Assert.NotEqual(old["104"].Fingerprint, now["104"].Fingerprint);
                Assert.NotEqual(old["105"].Location, now["105"].Location);
                Assert.Equal(2, old["106"].Quantity);
                Assert.Equal(4, now["106"].Quantity);
                Assert.Throws<InvalidOperationException>(() => pair.Read(db, tx, role));
            }
            using var next = EconomyRoleAssetRead.Rent();
            int count = next.Read(db, tx, role).Values.Count(i => i.Asset.Kind == EconomyAssetKind.Item);
            Assert.All(next.Read(db, tx, other).Values, i => Assert.Equal(Owner(other), i.Location.Owner));
            return count;
        }
    }

    [Fact]
    public void SparseEventKeepsEqualCostAndGrantAndChecksUnrelatedAssets()
    {
        var item = new EconomyAsset(EconomyAssetKind.Item, 3);
        var coin = new EconomyAsset(EconomyAssetKind.Currency, 1);
        var slot = new EconomyLocation(Owner(_role), EconomyCompartment.Inventory, "item/1", "1");
        var wallet = new EconomyLocation(Owner(_role), EconomyCompartment.Currency, "1");
        var intent = new EventEconomyMutation(Catalog, "op", "event-account", _role, "event/test-draw",
            "src", 1_000_000, [new(item, 1)], [new(item, 1)], [], [7, 8]);
        Dictionary<(EconomyAsset, EconomyLocation), EconomyHolding> before = new()
        {
            [(coin, wallet)] = new(coin, wallet, 100),
            [(item, slot)] = new(item, slot, 5, "old"),
        };
        var after = before.ToDictionary(pair => pair.Key, pair => pair.Value with { });
        var legs = EventEconomyTransactionPlan.BuildLegs(before, after, intent);
        Assert.Equal([EconomyLegKind.Sink, EconomyLegKind.Source], legs.Select(l => l.Kind));
        Assert.Equal([-1L, 1L], legs.Select(l => l.Delta));
        Assert.All(legs, leg => Assert.Equal(slot, leg.Location));

        after[(item, slot)] = new(item, slot, 5, "new");
        var metadata = EventEconomyTransactionPlan.BuildLegs(before, after, intent).Last();
        Assert.Equal(EconomyLegKind.Metadata, metadata.Kind);
        Assert.Equal("old", metadata.BeforeFingerprint);
        Assert.Equal("new", metadata.AfterFingerprint);
        var noGrant = new EventEconomyMutation(Catalog, "op2", "event-account", _role, "event/test-draw",
            "src2", 1_000_000, [], [], [], [9]);
        var only = Assert.Single(EventEconomyTransactionPlan.BuildLegs(before, after, noGrant));
        Assert.Equal(EconomyLegKind.Metadata, only.Kind);
        Assert.Equal(slot, only.Location);
        var moved = slot with { Key = "item/1/other" };
        after.Remove((item, slot));
        after.Add((item, moved), new(item, moved, 5, "old"));
        var transfer = EventEconomyTransactionPlan.BuildLegs(before, after, noGrant);
        Assert.Equal([-5L, 5L], transfer.Select(l => l.Delta));
        Assert.All(transfer, leg => Assert.Equal(EconomyLegKind.Transfer, leg.Kind));
        after[(coin, wallet)] = new(coin, wallet, 99);
        Assert.Throws<InvalidOperationException>(() => EventEconomyTransactionPlan.BuildLegs(before, after, intent));
        var other = wallet with { Owner = Owner(_other) };
        after.Add((coin, other), new(coin, other, 1));
        Assert.Throws<InvalidOperationException>(() => EventEconomyTransactionPlan.BuildLegs(before, after, intent));
    }

    private RoleItemPlanBuilder Draw(string operation, string source, long? recipient = null, long declaredCost = 10,
        long day = 1, int bindType = 0)
    {
        long target = recipient ?? _role;
        var builder = _roles.NewTransaction();
        var before = _items.Load(target);
        var after = before.Select(i => i.Clone()).ToList();
        after.Add(new InvItem { Entry = 3, Stack = 2, Pack = 1, Sort = after.Count + 1, BindType = bindType });
        builder.ItemDelta(target, before, after);
        var progress = _roles.LoadProgress(_role); progress.Currency[1] -= 10; builder.Progress(_role, progress);
        builder.RoleBlob(_role, "lottery", JsonSerializer.SerializeToUtf8Bytes(new { Data = Array.Empty<byte>(), Day = day }));
        builder.WithEventEconomy(new(Catalog, operation, "event-account", _role, "event/test-draw", source, 1_000_000,
            [new(new(EconomyAssetKind.Currency, 1), declaredCost)], [new(new(EconomyAssetKind.Item, 3), 2)],
            [new(Owner(_role), new(EconomyAssetKind.Currency, 1), -declaredCost), new(Owner(_role), new(EconomyAssetKind.Item, 3), 2)], [7, 8]));
        return builder;
    }

    [Fact]
    public async Task HeldCommitHasNoEarlyPaymentPityItemReceiptOrApply()
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _accounts.BeforeOwnedCommitForTest = async label => { reached.TrySetResult(); await release.Task; };
        bool applied = false;
        var commit = _roles.CommitAsync(Draw("held", "draw/held"), "test/held", _ => applied = true);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.False(applied); Assert.False(commit.IsCompleted);
            Assert.Equal(100, _roles.LoadProgress(_role).Currency[1]); Assert.Empty(_items.Load(_role));
            Assert.Null(_roles.LoadLottery(_role)); Assert.Null(EconomyReceiptReader.Read(_accounts.DatabasePath, "held"));
        }
        finally { release.TrySetResult(); }
        await commit.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(applied); Assert.Equal(90, _roles.LoadProgress(_role).Currency[1]);
        Assert.Equal((3, 2), (Assert.Single(_items.Load(_role)).Entry, Assert.Single(_items.Load(_role)).Stack));
        Assert.NotNull(_roles.LoadLottery(_role));
        var ledger = EconomyLedgerReader.Read(_accounts.DatabasePath, Catalog, "auto", 0, 1);
        Assert.True(ledger.CompleteHistory, string.Join("; ", ledger.Issues));
        Assert.Equal(2, ledger.Legs.Count);
        Assert.Contains(ledger.Legs, l => l.Reason == EconomyReason.ItemUse && l.Delta == -10 && l.Asset.Id == 1);
        Assert.Contains(ledger.Legs, l => l.Reason == EconomyReason.ActivityReward && l.Delta == 2 && l.Asset.Id == 3);
    }

    [Fact]
    public async Task LostAcknowledgementReplaysOriginalIdsWithoutAnotherCostAndRejectsChangedIntent()
    {
        var first = Draw("draw", "draw/source"); var replay = Draw("draw", "draw/source");
        var altered = Draw("draw", "draw/source", declaredCost: 11);
        _accounts.FailNextEconomyAcknowledgementForTest();
        var result = await _roles.CommitAsync(first, "test/draw");
        var again = await _roles.CommitAsync(replay, "test/replay");
        Assert.Equal((long[])result[0]!, (long[])again[0]!);
        await Assert.ThrowsAsync<EconomyOperationConflictException>(() => _roles.CommitAsync(altered, "test/altered"));
        await Assert.ThrowsAsync<EconomyOperationConflictException>(() => _roles.CommitAsync(Draw("new-op", "draw/source"), "test/duplicate-source"));
        Assert.Equal(90, _roles.LoadProgress(_role).Currency[1]); Assert.Equal(2, Assert.Single(_items.Load(_role)).Stack);
        Assert.Single(EconomyLedgerReader.Read(_accounts.DatabasePath, Catalog, "auto", 0, 1).Receipts);
    }

    [Fact]
    public async Task SameTotalWrongRecipientAndUnexplainedOneUnitCostRollBack()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => _roles.CommitAsync(Draw("wrong", "draw/wrong", _other), "test/wrong-owner"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _roles.CommitAsync(Draw("amount", "draw/amount", declaredCost: 11), "test/wrong-amount"));
        Assert.Empty(_items.Load(_role)); Assert.Empty(_items.Load(_other)); Assert.Equal(100, _roles.LoadProgress(_role).Currency[1]);
        Assert.Null(_roles.LoadLottery(_role)); Assert.Null(EconomyReceiptReader.Read(_accounts.DatabasePath, "wrong"));
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(1, 1)]
    public async Task ReplayRejectsChangedChildStateAndItemMetadataBeforeApply(long day, int bindType)
    {
        var first = Draw("child", "draw/child");
        var altered = Draw("child", "draw/child", day: day, bindType: bindType);
        await _roles.CommitAsync(first, "test/child");
        bool applied = false;
        await Assert.ThrowsAsync<EconomyOperationConflictException>(() =>
            _roles.CommitAsync(altered, "test/altered-child", _ => applied = true));
        Assert.False(applied);
        Assert.Equal(0, Assert.Single(_items.Load(_role)).BindType);
        using var blob = JsonDocument.Parse(_roles.LoadLottery(_role)!);
        Assert.Equal(1, blob.RootElement.GetProperty("Day").GetInt64());
        Assert.Equal(90, _roles.LoadProgress(_role).Currency[1]);
    }

    [Theory]
    [InlineData("UPDATE operation_receipt SET realm_id='foreign'")]
    [InlineData("UPDATE operation_source SET realm_id='foreign'")]
    [InlineData("UPDATE operation_receipt SET leg_count=leg_count+1")]
    public async Task ReplayRefusesCorruptRealmSourceOrLedgerEvidence(string corrupt)
    {
        var first = Draw("realm", "draw/realm"); var replay = Draw("realm", "draw/realm");
        await _roles.CommitAsync(first, "test/realm");
        FixtureSql.Execute(_accounts, corrupt);
        bool applied = false;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _roles.CommitAsync(replay, "test/corrupt-replay", _ => applied = true));
        Assert.False(applied); Assert.Equal(90, _roles.LoadProgress(_role).Currency[1]);
    }

    [Fact]
    public async Task ExactFrozenChildrenReplayWithFreshGuardAfterUnrelatedRevisionAdvances()
    {
        RoleItemPlanBuilder Frozen()
        {
            var builder = _roles.NewTransaction();
            builder.Guard(new RoleBlobGuardPlan(_role, "settings",
                _accounts.ReadSync<RoleBlobSnapshot>(new RoleBlobSnapshotRead(_role, "settings"))));
            builder.ItemDelta(_role, [], [new InvItem { Entry = 3, Stack = 2, Pack = 1, Sort = 1 }]);
            var progress = _roles.LoadProgress(_role); progress.Currency[1] = 90;
            builder.Progress(_role, progress);
            builder.WithEventEconomy(new(Catalog, "fresh-guard", "event-account", _role, "event/test-draw",
                "draw/fresh-guard", 1_000_000,
                [new(new(EconomyAssetKind.Currency, 1), 10)], [new(new(EconomyAssetKind.Item, 3), 2)],
                [new(Owner(_role), new(EconomyAssetKind.Currency, 1), -10), new(Owner(_role), new(EconomyAssetKind.Item, 3), 2)], [7, 8]));
            return builder;
        }
        var first = await _roles.CommitAsync(Frozen(), "test/frozen");
        var unrelated = _roles.NewTransaction(); unrelated.RoleBlob(_role, "training", []);
        await _roles.CommitAsync(unrelated, "test/unrelated");
        var replay = await _roles.CommitAsync(Frozen(), "test/recaptured");
        Assert.Equal((long[])first[0]!, (long[])replay[0]!);
        Assert.Equal(90, _roles.LoadProgress(_role).Currency[1]); Assert.Equal(2, Assert.Single(_items.Load(_role)).Stack);
    }

    [Fact]
    public async Task FinalLedgerFailureRollsBackResultSourceAndAssetsThenRetryUsesSameSource()
    {
        FixtureSql.Execute(_accounts, "CREATE TRIGGER fail_e05e BEFORE INSERT ON economy_entry WHEN NEW.leg_no=1 BEGIN SELECT RAISE(ABORT,'event-last-leg'); END");
        await Assert.ThrowsAsync<SqliteException>(() => _roles.CommitAsync(Draw("failure", "draw/failure"), "test/failure"));
        Assert.Equal(100, _roles.LoadProgress(_role).Currency[1]); Assert.Empty(_items.Load(_role));
        Assert.Null(_roles.LoadLottery(_role)); Assert.Null(EconomyReceiptReader.Read(_accounts.DatabasePath, "failure"));
        FixtureSql.Execute(_accounts, "DROP TRIGGER fail_e05e");
        await _roles.CommitAsync(Draw("retry", "draw/failure"), "test/retry");
        Assert.Equal(90, _roles.LoadProgress(_role).Currency[1]); Assert.Equal(2, Assert.Single(_items.Load(_role)).Stack);
    }

    [Fact]
    public async Task RestartSameNaturalSourceCannotGrantAgain()
    {
        await _roles.CommitAsync(Draw("original", "draw/restart"), "test/first");
        _accounts.Dispose();
        using var reopened = new AccountStore(Options.Create(new ServerOptions { DataDir = _directory }));
        var store = new RoleStore(reopened);
        var builder = store.NewTransaction(); var progress = store.LoadProgress(_role);
        progress.Currency[1] += 1; builder.Progress(_role, progress);
        builder.WithEventEconomy(new(Catalog, "after-restart", "event-account", _role, "event/test-draw", "draw/restart", 2_000_000,
            [], [new(new(EconomyAssetKind.Currency, 1), 1)], [new(Owner(_role), new(EconomyAssetKind.Currency, 1), 1)], [9]));
        await Assert.ThrowsAsync<EconomyOperationConflictException>(() => store.CommitAsync(builder, "test/restart"));
        Assert.Equal(90, store.LoadProgress(_role).Currency[1]);
    }

    [Fact]
    public async Task OfflineReaderRejectsWrongBeneficiaryEvenWhenRealmTotalsAgree()
    {
        await _roles.CommitAsync(Draw("proof", "draw/proof"), "test/proof");
        FixtureSql.Execute(_accounts, "UPDATE economy_entry SET owner_id=$other WHERE asset_id=3", ("$other", _other.ToString(CultureInfo.InvariantCulture)));
        var ledger = EconomyLedgerReader.Read(_accounts.DatabasePath, Catalog, "auto", 0, 1);
        Assert.False(ledger.CompleteHistory);
        Assert.Contains(ledger.Issues, i => i.Key == "event/beneficiary/proof");
    }

    [Fact]
    public async Task IndependentSnapshotAndLedgerAgreeAtEveryOwnerAndItemLocation()
    {
        var opening = EconomySnapshotReader.Read(_accounts.DatabasePath, Catalog, "auto");
        await _roles.CommitAsync(Draw("snapshot", "draw/snapshot"), "test/snapshot");
        var closing = EconomySnapshotReader.Read(_accounts.DatabasePath, Catalog, "auto");
        var ledger = EconomyLedgerReader.Read(_accounts.DatabasePath, Catalog, "auto",
            opening.Cut.CommitSequence!.Value, closing.Cut.CommitSequence!.Value);
        Assert.True(ledger.CompleteHistory, string.Join("; ", ledger.Issues));
        var check = EconomyExactnessChecker.Check(opening, closing, ledger);
        Assert.All(check.Assets, asset => Assert.Equal("0", asset.Residual));
        Assert.All(check.Locations, location => Assert.Equal("0", location.Residual));
        Assert.DoesNotContain(check.Issues, issue => issue.Kind == EconomyIssueKind.Corruption);
    }

    public void Dispose()
    {
        _accounts.Dispose();
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".loadtest-temp"));
        if (!Path.GetFullPath(_directory).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Fixture escaped local worktree.");
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
