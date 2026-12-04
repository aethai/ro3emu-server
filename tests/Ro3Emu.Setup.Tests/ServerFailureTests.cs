namespace Ro3Emu.Setup.Tests;

public class ServerFailureTests
{
    private const string Malformed = """
        Unhandled exception. Microsoft.Data.Sqlite.SqliteException (0x80004005): SQLite Error 11: 'database disk image is malformed'.
           at Microsoft.Data.Sqlite.SqliteException.ThrowExceptionForRC(Int32 rc, sqlite3 db)
           at Ro3Emu.Server.Accounts.AccountStore..ctor(IOptions`1 options) in /_/src/Ro3Emu.Server/Accounts/AccountStore.cs:line 93
           at Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService[T](IServiceProvider provider)
           at Ro3Emu.Server.CoreComposition.WireCore(WebApplication app) in /_/src/Ro3Emu.Server/Composition/CoreComposition.cs:line 145
           at Program.<Main>$(String[] args) in /_/src/Ro3Emu.Server/Program.cs:line 17
        """;

    [Fact]
    public void ADamagedDatabaseShowsItsErrorAndAdvisesARestoreNotAnExport()
    {
        var (message, fix) = ServerFailure.Describe(Malformed, @"F:\game\server\Ro3Emu.Server.exe", @"F:\game\data");
        Assert.Contains("--Ro3Emu:DataDir=", fix);
        Assert.Contains("database disk image is malformed", message);
        Assert.Contains("--restore-backup", fix);
        Assert.DoesNotContain("--reexport", fix);
    }

    [Fact]
    public void AnyOtherFailureKeepsTheExportAdviceAndShowsTheExceptionLine()
    {
        var (message, fix) = ServerFailure.Describe("""
            Unhandled exception. System.InvalidOperationException: Game data version 3 is older than 4.
               at Ro3Emu.Server.Data.GameData.Load() in /_/src/Ro3Emu.Server/Data/GameData.cs:line 40
            """, "server.exe", "data");
        Assert.Contains("Game data version 3 is older than 4", message);
        Assert.Contains("--reexport", fix);
    }

    [Fact]
    public void AWrappedFailureShowsItsInnermostCauseOnce()
    {
        var (message, _) = ServerFailure.Describe("""
            info: Ro3Emu.Server.Game[0] some Exception: in a log line
            Unhandled exception. System.InvalidOperationException: The host could not start.
             ---> Microsoft.Data.Sqlite.SqliteException (0x80004005): SQLite Error 26: 'file is not a database'.
               at Microsoft.Data.Sqlite.SqliteException.ThrowExceptionForRC(Int32 rc, sqlite3 db)
            """, "server.exe", "data");
        Assert.Contains("SQLite Error 26", message);
        Assert.Equal(1, message.Split("SQLite Error 26").Length - 1);
        Assert.DoesNotContain("in a log line", message);
    }
}
