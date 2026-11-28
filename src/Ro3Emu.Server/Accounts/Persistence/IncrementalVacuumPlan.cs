using Microsoft.Data.Sqlite;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>
/// One step of <see cref="ReceiptRetention"/>'s space return: <c>PRAGMA incremental_vacuum</c> moves up to
/// <paramref name="pages"/> free pages off the end of the file in the writer's transaction. It does something only on a
/// file in <c>auto_vacuum=INCREMENTAL</c> (new realms, or one shrunk with <c>--vacuum</c>). Returns the free pages left.
/// </summary>
internal sealed class IncrementalVacuumPlan(int pages) : DbPlan
{
    internal override int Bytes => 64;
    internal override string Label => "economy/incremental-vacuum";

    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
    {
        using (var vacuum = DbSql.Command(db, tx, $"PRAGMA incremental_vacuum({pages})"))
        using (var reader = vacuum.ExecuteReader()) while (reader.Read()) { } // the pragma works as its rows are stepped
        using var left = DbSql.Command(db, tx, "PRAGMA freelist_count");
        return left.ExecuteScalar() is long count ? count : 0L;
    }
}
