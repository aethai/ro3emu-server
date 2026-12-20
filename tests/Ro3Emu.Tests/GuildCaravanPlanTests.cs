using System.Text.Json;
using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Tests;

/// <summary>The caravan's reads across many roles.</summary>
public sealed class GuildCaravanPlanTests
{
    private sealed record Saved(long Day, long GuildId);

    [Fact]
    public void TheSweepReadsOnlyRolesOfAnotherDayAndTheHelpListOnlyTheAskedRoles()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var tx = db.BeginTransaction();
        using (var create = db.CreateCommand())
        {
            create.CommandText = "CREATE TABLE guild_caravan_member (role_id INTEGER PRIMARY KEY, state BLOB NOT NULL, revision INTEGER NOT NULL);" +
                "CREATE TABLE role (id INTEGER PRIMARY KEY, deleted_time INTEGER NOT NULL DEFAULT 0);" +
                // 7 is a deleted role: its row stays, but the sweep has nobody to settle for.
                "INSERT INTO role(id,deleted_time) VALUES(1,0),(2,0),(3,0),(5,0),(6,0),(7,1700000000)";
            create.Transaction = tx;
            create.ExecuteNonQuery();
        }
        foreach (var (role, day) in new[] { (1L, 100L), (2L, 101L), (3L, 99L), (5L, 0L), (6L, -1L), (7L, 100L) })
        {
            using var insert = db.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO guild_caravan_member VALUES($role,$state,1)";
            insert.Parameters.AddWithValue("$role", role);
            // 5: a state without Day, 6: not JSON at all.
            insert.Parameters.AddWithValue("$state", role switch
            {
                5 => "{}"u8.ToArray(),
                6 => (byte[])[0xFF],
                _ => JsonSerializer.SerializeToUtf8Bytes(new Saved(day, 7)),
            });
            insert.ExecuteNonQuery();
        }
        var stale = (List<long>)new CaravanStaleRoleIdsReadPlan(101).Execute(db, tx)!;
        Assert.Equal([1L, 3L, 5L, 6L], stale.Order());
        var states = (Dictionary<long, Saved>)new CaravanMembersReadPlan<Saved>([2, 3, 4]).Execute(db, tx)!;
        Assert.Equal([2L, 3L], states.Keys.Order());
        Assert.Equal(99, states[3].Day);
    }
}
