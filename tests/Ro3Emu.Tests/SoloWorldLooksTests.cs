using System.Text.Json;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Bots;

namespace Ro3Emu.Tests;

/// <summary>What a player sees of a bot first: its name and its hair.</summary>
public sealed class SoloWorldLooksTests : IDisposable
{
    // Invented hair rows: three per sex, one more that is not a default and one that is disabled.
    private static readonly object[] Hairs =
    [
        new { _iID = 9100001, _iType = 7, _iDefaultLightUp = 1, _iDisable = 0, _iSexNeed = 1 },
        new { _iID = 9100002, _iType = 7, _iDefaultLightUp = 1, _iDisable = 0, _iSexNeed = 1 },
        new { _iID = 9100003, _iType = 7, _iDefaultLightUp = 1, _iDisable = 0, _iSexNeed = 1 },
        new { _iID = 9200001, _iType = 7, _iDefaultLightUp = 1, _iDisable = 0, _iSexNeed = 2 },
        new { _iID = 9200002, _iType = 7, _iDefaultLightUp = 1, _iDisable = 0, _iSexNeed = 2 },
        new { _iID = 9200003, _iType = 7, _iDefaultLightUp = 1, _iDisable = 0, _iSexNeed = 2 },
        new { _iID = 9100009, _iType = 7, _iDefaultLightUp = 0, _iDisable = 0, _iSexNeed = 1 },
        new { _iID = 9100010, _iType = 7, _iDefaultLightUp = 1, _iDisable = 1, _iSexNeed = 1 },
    ];

    private readonly string _gameData = Path.Combine(Path.GetTempPath(), "ro3emu-looks-" + Guid.NewGuid().ToString("N"));
    private readonly string _db = Path.Combine(Path.GetTempPath(), "ro3emu-looks-db-" + Guid.NewGuid().ToString("N"));

    public SoloWorldLooksTests()
    {
        foreach (string file in Directory.EnumerateFiles(SyntheticData.Dir, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(_gameData, Path.GetRelativePath(SyntheticData.Dir, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        var table = Hairs.Select(row => JsonSerializer.SerializeToElement(row))
            .ToDictionary(row => row.GetProperty("_iID").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture), row => row);
        File.WriteAllText(Path.Combine(_gameData, "config", "WardRobeConfig.json"), JsonSerializer.Serialize(table));
    }

    public void Dispose()
    {
        foreach (string dir in new[] { _gameData, _db })
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void NamesAreClientValidVariedAndKeepTheirBotsNumber()
    {
        string[] names = [.. Enumerable.Range(0, 5000).Select(index => BotNames.For(index))];
        Assert.All(names, name => Assert.True(BotNames.Valid(name), name));
        Assert.Equal(names, Enumerable.Range(0, 5000).Select(index => BotNames.For(index))); // the same at every start
        Assert.True(names.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 3500, "most names differ; a taken one gets another draw");
        Assert.Contains(names, name => name.All(char.IsLower));
        Assert.Contains(names, name => name.Any(char.IsDigit));
        Assert.Contains(names, name => name.Contains('_'));
        Assert.True(names.Count(name => name.Any(char.IsDigit)) < 1000, "numbers are a style, not a suffix of every bot");
        Assert.NotEqual(BotNames.For(7), BotNames.For(7, attempt: 1));
    }

    private Task<TestServer> StartAsync(bool withHairs, int bots) => TestServer.StartSyntheticAsync(o =>
    {
        if (withHairs) o.GameDataDir = _gameData;
        o.SoloWorld.Bots = bots;
        o.SoloWorld.Towns = [SyntheticData.Town];
        o.SoloWorld.Fields = [];
    }, dataDir: _db);

    private static async Task<GameSession[]> OnlineAsync(TestServer server)
    {
        var director = server.Service<BotDirector>();
        await director.Started.WaitAsync(TimeSpan.FromSeconds(60));
        return await server.OnLoopAsync(() => Task.FromResult(director.Online.ToArray()));
    }

    private static Task<int[]> WornAsync(TestServer server, GameSession[] bots) => server.OnLoopAsync(() => Task.FromResult(
        bots.Select(bot => bot.Profile.Wardrobe!.CurUseAppearances.GetValueOrDefault(RoleProto.HairSlot)).ToArray()));

    [Fact]
    public async Task NewBotsWearTheirOwnDefaultHair()
    {
        await using var server = await StartAsync(withHairs: true, bots: 12);
        var bots = await OnlineAsync(server);
        Assert.Equal(12, bots.Length);
        var data = server.Service<GameData>();
        int[] worn = await WornAsync(server, bots);
        for (int i = 0; i < bots.Length; i++)
            Assert.Contains(worn[i], BotLooks.DefaultHairs(data, bots[i].Role!.Sex));
        Assert.True(worn.Distinct().Count() > 2, "not one haircut per sex");
        Assert.Equal(0, server.Service<AccountStore>().BotWrites);
    }

    [Fact]
    public async Task ABotMadeWithoutItsHairChangesItOnceThroughTheWardrobeRequest()
    {
        await using (var first = await StartAsync(withHairs: false, bots: 6)) // no hair table: the bots keep the server's
            await OnlineAsync(first);
        Dictionary<long, long> revisions;
        await using (var server = await StartAsync(withHairs: true, bots: 6))
        {
            var bots = await OnlineAsync(server);
            var data = server.Service<GameData>();
            int[] worn = await WornAsync(server, bots);
            var roster = Enumerable.Range(0, 6).ToDictionary(BotRoster.Account);
            for (int i = 0; i < bots.Length; i++)
                Assert.Equal(BotLooks.Hair(data, roster[bots[i].Account!], bots[i].Role!.Sex), worn[i]);
            Assert.Equal(0, server.Service<AccountStore>().BotWrites); // changed during the login, before the bots were steady
            revisions = Wardrobes(server, bots);
        }
        await using var third = await StartAsync(withHairs: true, bots: 6); // once: the next start sends nothing
        Assert.Equal(revisions, Wardrobes(third, await OnlineAsync(third)));
    }

    private static Dictionary<long, long> Wardrobes(TestServer server, GameSession[] bots) => bots.ToDictionary(
        bot => bot.Role!.Id, bot => server.Service<AccountStore>().RoleVector(bot.Role!.Id, sqlOnly: true).Revision("wardrobe"));

    [Fact]
    public void EveryOneOf5000BotsGetsANameWithinItsAttempts()
    {
        // As the role table's unique name (COLLATE NOCASE) and BotRoster's retries see it.
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int failed = 0;
        for (int index = 0; index < 5000; index++)
        {
            int attempt = 0;
            while (attempt < BotRoster.NameAttempts && !taken.Add(BotNames.For(index, attempt))) attempt++;
            if (attempt == BotRoster.NameAttempts) failed++;
        }
        Assert.Equal(0, failed);
    }
}
