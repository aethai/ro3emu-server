using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

/// <summary>The Battering Ram's circle 4900301 (born buff, duration 0, _iTime -1; MvpService.PermanentAtZero)
/// stays for the whole siege, on the server and in what the attacker's and the defender's clients hold.</summary>
public sealed partial class SiegeTests
{
    private const int RamCircle = 4900301;

    /// <summary>The unit's buffs as the client holds them: its last 31037 base, then the 31104/31105 syncs.</summary>
    private static Dictionary<int, BuffInfo> ClientBuffs(BotClient bot, long uid)
    {
        var held = new Dictionary<long, BuffInfo>();
        foreach (var e in bot.Inbox.Snapshot())
        {
            if (e.IsGame(GameAoiSink.SyncAoiView))
            {
                var view = AoIViewChangeData.Parser.ParseFrom(e.Body);
                if (view.LeaveAoi.Contains((ulong)uid)) held.Clear();
                if (view.Bases.LastOrDefault(b => b.Uuid == (ulong)uid) is { } b)
                {
                    held.Clear();
                    foreach (var buff in b.BuffData?.AddBuffs ?? []) held[buff.BuffGuid] = buff;
                }
            }
            else if (e.IsGame(BuffService.BuffUpdate) && BuffUpdateNotify.Parser.ParseFrom(e.Body) is { } add && add.UnitId == uid)
                foreach (var buff in add.Buffs) held[buff.BuffGuid] = buff;
            else if (e.IsGame(BuffService.BuffRemove) && BuffRemoveNotify.Parser.ParseFrom(e.Body) is { } gone && gone.UnitId == uid)
                foreach (long guid in gone.BuffGuids) held.Remove(guid);
        }
        return held.Values.GroupBy(b => b.ConfigId).ToDictionary(g => g.Key, g => g.Last());
    }

    private static bool SeesUnit(BotClient bot, long uid) => bot.Inbox.Snapshot().Any(e => e.IsGame(GameAoiSink.SyncAoiView)
        && AoIViewChangeData.Parser.ParseFrom(e.Body).Bases.Any(b => b.Uuid == (ulong)uid));

    [ClientDataFact]
    public async Task TheRamKeepsItsCircleForTheWholeSiegeOnTheServerAndInBothClients()
    {
        var (attack, defense) = await SeededSiege("RC");
        await using var _ = attack;
        await using var __ = defense;
        var run = Run(attack);
        var wars = Service<TerritoryWarsService>();
        var buffs = Service<BuffService>();
        var ram = run.Objects[RamPoint];
        // Server: the circle never expires. Client: it is sent without an end (expire_time 0, duration 0); upstream sent a
        // 60 s end the client applies on its own clock.
        bool ServerHolds() => buffs.UnitBuffs(ram).Any(b => b.ConfigId == RamCircle && b.ExpireMs == long.MaxValue);
        static bool Endless(Dictionary<int, BuffInfo> held) =>
            held.TryGetValue(RamCircle, out var b) && b.ExpireTime == 0 && b.Duration == 0;
        Assert.True(ServerHolds());

        // The attacker beside the ram: its client holds the circle.
        await OnLoop(() => Service<SceneService>().TeleportInMapAsync(Session(attack), new MapPoint(ram.X + 40, ram.Y, ram.Z, 270)));
        await Until(() => ClientBuffs(attack, ram.Uid).ContainsKey(RamCircle));

        // Prepare ends (275 s after the ram's birth), then 90 s more: past upstream's 60 s default.
        await GateStage(run);
        _clock.AdvanceMs(90_000);
        await OnLoop(wars.ReconcileAsync);
        Assert.True(ServerHolds());
        Assert.True(Endless(ClientBuffs(attack, ram.Uid)));

        // The defender comes into view only now: the fresh 31037 base carries the circle.
        Assert.False(SeesUnit(defense, ram.Uid));
        await OnLoop(() => Service<SceneService>().TeleportInMapAsync(Session(defense), new MapPoint(ram.X - 6, ram.Y, ram.Z, 90)));
        await Until(() => SeesUnit(defense, ram.Uid));
        Assert.True(Endless(ClientBuffs(defense, ram.Uid)));

        // The ram waits with no attacker in its 32 m circle and moves with one in it, still circled.
        await OnLoop(() => Service<SceneService>().TeleportInMapAsync(Session(attack), new MapPoint(ram.X + 40, ram.Y, ram.Z, 270)));
        await OnLoop(wars.ReconcileAsync);
        Assert.True(ram.March!.Halted);
        float startX = ram.X;
        await OnLoop(() => Service<SceneService>().TeleportInMapAsync(Session(attack), new MapPoint(ram.X + 5, ram.Y, ram.Z, 270)));
        await OnLoop(wars.ReconcileAsync);
        Assert.False(ram.March.Halted);
        await Until(() => ram.X < startX - 0.5f);
        Assert.True(ServerHolds());
        Assert.True(Endless(ClientBuffs(attack, ram.Uid)));
    }
}
