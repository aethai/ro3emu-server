using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;

namespace Ro3Emu.Tests;

/// <summary>Issue #667: giving the space retention frees back to the disk (DatabaseVacuum, ReceiptRetention's incremental
/// vacuum).</summary>
public sealed class DatabaseVacuumTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ro3-vacuum-" + Guid.NewGuid().ToString("N"));
    private AccountStore Store() => new(Options.Create(new ServerOptions { DataDir = _dir }));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static long Pragma(string path, string name)
    {
        using var db = new SqliteConnection($"Data Source={path};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA " + name;
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>About 8 MB of rows in a scratch table, then the table dropped: its pages are free inside the file.</summary>
    private static void FillAndFree(AccountStore accounts)
    {
        FixtureSql.Execute(accounts, "CREATE TABLE scratch(b BLOB)");
        FixtureSql.Execute(accounts, """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<2000) INSERT INTO scratch SELECT randomblob(4000) FROM n
            """);
        FixtureSql.Execute(accounts, "DROP TABLE scratch");
    }

    [Fact]
    public void ANewRealmIsCreatedInIncrementalAutoVacuumMode()
    {
        string path;
        using (var accounts = Store()) path = accounts.DatabasePath;
        Assert.Equal(2L, Pragma(path, "auto_vacuum"));
    }

    [Fact]
    public async Task RetentionGivesFreedPagesBackToTheDiskInSmallSteps()
    {
        using var accounts = Store();
        FillAndFree(accounts);
        var retention = new ReceiptRetention(Options.Create(new ServerOptions { DataDir = _dir }), accounts, TimeProvider.System,
            NullLogger<ReceiptRetention>.Instance);
        var before = await retention.ReadStatusAsync();
        Assert.True(before.FreelistCount > ReceiptRetention.VacuumStepPages);
        await retention.ReturnFreePagesAsync(before);
        var after = await retention.ReadStatusAsync();
        // Down to the reserve the next hour's receipts fill, and not below it.
        long reserve = ReceiptRetention.ReservePages(before);
        Assert.InRange(after.FreelistCount, reserve, reserve + ReceiptRetention.VacuumStepPages);
        Assert.True(after.PageCount < before.PageCount);
        Assert.True(retention.LastPagesReturned >= before.FreelistCount - after.FreelistCount);
    }

    [Fact]
    public async Task FreePagesWithinTheReserveStayInTheFile()
    {
        using var accounts = Store();
        FillAndFree(accounts);
        var retention = new ReceiptRetention(Options.Create(new ServerOptions { DataDir = _dir }), accounts, TimeProvider.System,
            NullLogger<ReceiptRetention>.Instance);
        var before = await retention.ReadStatusAsync();
        // The same free pages in a file large enough that they are its reserve: an hour of compaction on a big realm.
        long large = (before.FreelistCount + ReceiptRetention.VacuumStepPages) * 100 / ReceiptRetention.FreeReservePercent;
        await retention.ReturnFreePagesAsync(before with { PageCount = large });
        Assert.Equal(0, retention.LastPagesReturned);
        Assert.Equal(before.FreelistCount, (await retention.ReadStatusAsync()).FreelistCount);
    }

    [Fact]
    public void VacuumShrinksAnOldRealmIntoIncrementalModeAndKeepsThePreviousFile()
    {
        long role;
        using (var accounts = Store())
        {
            role = new RoleStore(accounts).Create("vacuum", 1, "Vacuum", 1, 1000, 1)!.Id;
            FillAndFree(accounts);
        }
        string live = Path.Combine(_dir, "ro3emu.db");
        using (var db = new SqliteConnection($"Data Source={live};Pooling=False")) // an older realm: no auto-vacuum
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA auto_vacuum=NONE; VACUUM; CREATE TABLE scratch(b BLOB);"
                + "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<2000) INSERT INTO scratch SELECT randomblob(4000) FROM n;"
                + "DROP TABLE scratch;";
            command.ExecuteNonQuery();
        }
        Assert.Equal(0L, Pragma(live, "auto_vacuum"));

        var (before, after, saved) = DatabaseVacuum.Vacuum(_dir);
        Assert.True(after < before / 2, $"{before} -> {after}");
        Assert.Equal(2L, Pragma(live, "auto_vacuum"));
        Assert.True(File.Exists(Path.Combine(saved!, "ro3emu.db")));
        Assert.False(File.Exists(live + ".vacuumed"));
        using var reopened = Store();
        Assert.NotNull(new RoleStore(reopened).Get(role));
    }

    [Fact]
    public void VacuumRefusesWhileTheRealmIsOpen()
    {
        using var held = RealmLock.Acquire(_dir); // what a running server holds
        using (var accounts = Store()) { }
        var refused = Assert.Throws<InvalidOperationException>(() => DatabaseVacuum.Vacuum(_dir));
        Assert.Contains("in use", refused.Message);
    }

    [Fact]
    public void VacuumRefusesWithoutTheDiskSpaceForItsCopies()
    {
        using (var accounts = Store()) new RoleStore(accounts).Create("full", 1, "Full", 1, 1000, 1);
        var refused = Assert.Throws<IOException>(() => DatabaseVacuum.Vacuum(_dir, _ => 1024));
        Assert.Contains("free disk space", refused.Message);
        Assert.False(File.Exists(Path.Combine(_dir, "ro3emu.db.vacuumed")));
    }
}
