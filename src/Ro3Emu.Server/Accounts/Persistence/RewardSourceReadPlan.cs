using Microsoft.Data.Sqlite;

namespace Ro3Emu.Server.Accounts.Persistence;

internal sealed class RewardSourceReadPlan(string source) : DbReadPlan
{
    internal static string? ReadRealmId(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT realm_id FROM economy_meta WHERE singleton=1";
        return command.ExecuteScalar() as string;
    }

    internal override int Bytes => 1024;
    internal override string Label => "reward/read-source";
    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
    {
        using var command = DbSql.Command(db, tx, "SELECT 1 FROM operation_source WHERE source_key=$source");
        command.Parameters.AddWithValue("$source", source);
        return command.ExecuteScalar() != null;
    }
}
