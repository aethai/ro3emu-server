using System.Runtime.CompilerServices;

namespace Ro3Emu.Tests;

/// <summary>
/// Options every test host starts with unless the test sets its own. The web panel listens on a fixed port (5381) by
/// default, which hundreds of parallel test hosts cannot share, so it is off here; PanelTests turn it on with a free
/// port. The update manager never asks GitHub from a test (UpdateTests give it a local feed). The walk check only reports
/// ("log"): most tests put a bot where they need it with one walk; AntiCheatTests set "enforce". The travel check too:
/// bots go to a map with a raw 30012; TravelCheckTests set "enforce". A guild is Normal at once ("instant"): most tests need
/// one to work with, not its founding; GuildTests.Responders set "responders". The game data is the synthetic fixture: a host without GameDataDir would read its tables from its data dir and the economy catalogue from
/// the client's export above the binaries, so it ran on other data on your machine than in CI (docs/guide/testing.md);
/// a client-data test sets GameDataDir to data/ itself. Every host has the same operator token (<see cref="Operator"/>),
/// so the tests reach the loopback tools through one helper. Every reuse of a memoized stat sheet is checked against a fresh
/// build (Testing:VerifyStatsCache), so a test that changes a stat input the memo does not notice fails. A stop waits at most 5 seconds for
/// logouts (ShutdownDrainSeconds), as before that setting existed. Environment variables reach every ServerHost.Create through
/// its configuration; a test's configure wins.
/// </summary>
internal static class TestHostDefaults
{
    [ModuleInitializer]
    internal static void Apply()
    {
        Environment.SetEnvironmentVariable("Ro3Emu__Panel__Enabled", "false");
        Environment.SetEnvironmentVariable("Ro3Emu__Updates__Check", "false");
        Environment.SetEnvironmentVariable("Ro3Emu__WalkCheck", "log");
        Environment.SetEnvironmentVariable("Ro3Emu__TravelCheck", "log");
        Environment.SetEnvironmentVariable("Ro3Emu__GuildFounding", "instant");
        Environment.SetEnvironmentVariable("Ro3Emu__GameDataDir", SyntheticData.Dir);
        Environment.SetEnvironmentVariable("Ro3Emu__OperatorToken", Operator.Token);
        Environment.SetEnvironmentVariable("Ro3Emu__Testing__VerifyStatsCache", "true");
        // A test host stops with at most a few bots online; a stuck logout should fail fast, not hold the run 2 minutes.
        Environment.SetEnvironmentVariable("Ro3Emu__ShutdownDrainSeconds", "5");
    }
}
