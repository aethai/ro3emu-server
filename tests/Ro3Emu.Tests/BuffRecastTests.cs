using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>Invented content: a player skill cast again while its cover buff (_iStackType 4) is live reaches the client as the old
/// buff ending and a new buff (new GUID) starting, so the buff's sound and effect play again; a ResetTime buff (5), which the
/// client restarts itself under its GUID, and any other add of a live buff stay a refresh.</summary>
public sealed class BuffRecastTests
{
    // Every id and value below is invented.
    private const int BuffId = 89001, ResetTimeId = 89002, TimedMs = 20000;

    private static void PrepareData(string root)
    {
        foreach (string file in Directory.EnumerateFiles(SyntheticData.Dir, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(root, Path.GetRelativePath(SyntheticData.Dir, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        Directory.CreateDirectory(Path.Combine(root, "config"));
        File.WriteAllText(Path.Combine(root, "config/BuffConfig.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [$"{BuffId}"] = new { _iID = BuffId, _iBuffID = 890, _iTime = TimedMs, _iStackType = 4 },
            [$"{ResetTimeId}"] = new { _iID = ResetTimeId, _iBuffID = 891, _iTime = TimedMs, _iStackType = 5 },
        }));
    }

    [Fact]
    public async Task ASkillBuffCastAgainWhileLiveIsToldAsANewBuffButAPlainAddStaysARefresh()
    {
        string root = Path.Combine(Path.GetTempPath(), "ro3emu-recast-" + Guid.NewGuid().ToString("N"));
        try
        {
            PrepareData(root);
            await using var host = await SyntheticHost.StartAsync(o => o.GameDataDir = root);
            await using var alice = await host.InWorldAsync("Alice");
            var a = host.Service<SessionRegistry>().All().Single(s => s.Role?.Id == (long)alice.Self!.Uuid);
            var buffs = host.Service<BuffService>();
            var guids = await host.Service<GameLoop>().InvokeAsync(async () =>
            {
                await buffs.AddSkillBuffAsync(a, BuffId, TimedMs, a.Role!.Id);
                long first = a.Buffs.Single(b => b.ConfigId == BuffId).Guid;
                await buffs.AddSkillBuffAsync(a, BuffId, TimedMs, a.Role.Id);
                long recast = a.Buffs.Single(b => b.ConfigId == BuffId).Guid;
                await buffs.AddAsync(a, BuffId, TimedMs, a.Role.Id);
                long refreshed = a.Buffs.Single(b => b.ConfigId == BuffId).Guid;
                await buffs.AddSkillBuffAsync(a, ResetTimeId, TimedMs, a.Role.Id);
                long reset = a.Buffs.Single(b => b.ConfigId == ResetTimeId).Guid;
                await buffs.AddSkillBuffAsync(a, ResetTimeId, TimedMs, a.Role.Id);
                return (first, recast, refreshed, reset, resetAgain: a.Buffs.Single(b => b.ConfigId == ResetTimeId).Guid);
            });

            Assert.NotEqual(guids.first, guids.recast); // a recast is a new buff for the client
            Assert.Equal(guids.recast, guids.refreshed); // any other add of a live buff keeps its GUID
            Assert.Equal(guids.reset, guids.resetAgain); // the client restarts a ResetTime buff under its GUID
            var removed = await alice.Inbox.WaitAsync(e => e.IsGame(BuffService.BuffRemove)
                && BuffRemoveNotify.Parser.ParseFrom(e.Body).BuffGuids.Contains(guids.first), TimeSpan.FromSeconds(5));
            Assert.NotNull(removed); // the old buff is told as ended before the new one starts
            Assert.Single(a.Buffs, b => b.ConfigId == BuffId);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
