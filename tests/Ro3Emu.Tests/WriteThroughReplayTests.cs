using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Tests;

/// <summary>Only a commit that ran its own statements may write its declared bytes through to the role snapshot; a
/// replay of its receipt may be older than what SQL holds by now.</summary>
public sealed class WriteThroughReplayTests
{
    private sealed class OwnedWrite(string operation) : DbPlan
    {
        internal override string? OperationId => operation;
        internal override int Bytes => 64;
        internal override string Label => "test/owned-write";
        internal override object Execute(SqliteConnection db, SqliteTransaction tx) => 1L;
    }

    [Fact]
    public async Task AReplayedOperationDoesNotCountAsRunningItsStatements()
    {
        await using var server = await TestServer.StartSyntheticAsync();
        var accounts = server.Service<AccountStore>();
        string operation = Guid.NewGuid().ToString("N");
        var first = new OwnedWrite(operation);
        await accounts.WriteAsync<long>(first);
        Assert.True(accounts.RanStatements(first));
        var replay = new OwnedWrite(operation); // the same operation submitted again: its receipt answers
        Assert.Equal(1L, await accounts.WriteAsync<long>(replay));
        Assert.False(accounts.RanStatements(replay));
    }
}
