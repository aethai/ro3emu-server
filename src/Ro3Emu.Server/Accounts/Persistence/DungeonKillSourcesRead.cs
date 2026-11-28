using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>
/// The terminal monster kills that dungeon reward obligations name (<c>KillSourceKey</c> in their frozen state): receipt
/// expiry keeps those kills, which the ledger audit re-checks against an obligation's earned receipt. Read once per
/// retention run: an obligation is frozen before its kill commits, so every one naming an old enough kill exists already.
/// </summary>
internal sealed class DungeonKillSourcesRead : DbReadPlan
{
    internal override int Bytes => 4096;
    internal override string Label => "economy/dungeon-kill-sources";

    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        using (var exists = DbSql.Command(db, tx, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='dungeon_reward_obligation'"))
            if ((long)exists.ExecuteScalar()! == 0) return keys;
        using var states = DbSql.Command(db, tx, "SELECT state FROM dungeon_reward_obligation");
        using var row = states.ExecuteReader();
        // An unreadable state throws: expiry then waits for the next run rather than guess which kill it named.
        while (row.Read())
            if (EconomyDungeonPending.Decode((byte[])row.GetValue(0)).KillSourceKey is { Length: > 0 } kill) keys.Add(kill);
        return keys;
    }
}
