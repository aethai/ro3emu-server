using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

/// <summary>
/// The boss special-skill scheduler on real sockets: bosses cast their own skills over time within their cooldowns, phase
/// skills fire at their HP threshold, an area hits the players inside it only, and bosses without skill data swing as before.
/// </summary>
public sealed class BossSkillSchedulerTests : IAsyncLifetime
{
    private readonly FakeTimeProvider _clock = TestServer.CreateFakeClock();
    private TestServer _server = null!;
    private GameLoop Loop => _server.Loop;
    private MonsterService Monsters => _server.Service<MonsterService>();
    private BossSkillOptions Options => _server.Service<IOptions<ServerOptions>>().Value.BossSkills;
    private GameSession Session(string name) => _server.Service<SessionRegistry>().All()
        .Single(s => string.Equals(s.Account, name, StringComparison.OrdinalIgnoreCase));

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartClientAsync(o =>
        {
            // Specials start at once and land no damage: a level 1 bot outlives a raid boss's rotation.
            o.BossSkills.FirstCastDelayMs = 0;
            o.BossSkills.DamagePercent = 0;
        }, _clock);
        SureHitRolls.Install(_server.App);
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();
    Task IAsyncLifetime.DisposeAsync() => _server.DisposeAsync().AsTask();

    private Task<BotClient> InWorld(string name) => _server.InWorldAsync(name);

    private static Task<T> Next<T>(BotClient bot, uint id, Google.Protobuf.MessageParser<T> parser, Func<T, bool>? match = null)
        where T : Google.Protobuf.IMessage<T> => TestServer.NextAsync(bot, id, parser, match);

    private Task Gm(string account, string line) => _server.GmAsync(account, line);

    /// <summary>The boss on the player's spot, not roaming or swinging (its normal attack stays out of the way), engaged on her.</summary>
    private Task<MonsterUnit> Boss(string name, int npcId, bool engage = true) => Loop.InvokeAsync(async () =>
    {
        var s = Session(name);
        var template = Monsters.Template(npcId);
        Assert.NotNull(template);
        var boss = await Monsters.SpawnSingleAsync(s.SceneEntry, npcId, new MapPoint(s.Position.X, s.Position.Y, s.Position.Z, 0),
            s.InstanceId, customTemplate: template with { RoamDistance = 0, SpeedCm = 0 });
        Assert.NotNull(boss);
        if (engage)
        {
            Monsters.Engage(boss, s);
            boss.NextSwingMs = long.MaxValue;
        }
        return boss;
    });

    private static List<UseInSkillInfo> Casts(BotClient bot, long uid) => [.. bot.Inbox.Snapshot()
        .Where(e => e.IsGame(CombatService.UseInSkill) || e.IsGame(CombatService.UseInSkillHigh))
        .Select(e => UseInSkillInfo.Parser.ParseFrom(e.Body)).Where(u => u.SrcID == uid)];

    [ClientDataFact]
    public async Task ABossCastsItsSkillsOverTimeWithinTheirCooldowns()
    {
        await using var alice = await InWorld("Alice");
        Options.GlobalCooldownMs = 0; // only the rows' own timing spaces the casts
        // Phantom Realm Drake: its own 432xxxx block; each cast holds it for its action time and the next waits out the
        // row's _iPubCD (4320101 "tjpd": 7267 ms action, 9667 ms public cooldown).
        var drake = await Boss("alice", 43200000);
        var book = drake.Template.Skills;
        Assert.NotNull(book);
        await _server.AdvanceAsync(TimeSpan.FromSeconds(16));
        var firstCast = await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == drake.Uid);
        await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == drake.Uid && u.SessionId != firstCast.SessionId);
        var casts = Casts(alice, drake.Uid);
        Assert.True(casts.Count >= 2, $"{casts.Count} casts");
        Assert.All(casts, c => Assert.Contains(book.Skills, k => k.Id == c.SkillID));
        Assert.True(casts.Select(c => c.SkillID).Distinct().Count() >= 2);
        for (int i = 1; i < casts.Count; i++)
        {
            var previous = book.Skills.Single(k => k.Id == casts[i - 1].SkillID);
            // The next special waits for the previous one's cast and action to end and for its public cooldown.
            long gap = Math.Max(previous.BusyMs, previous.PublicCdMs);
            Assert.True(casts[i].StartTime - casts[i - 1].StartTime >= gap - 60,
                $"{casts[i].SkillID} {casts[i].StartTime - casts[i - 1].StartTime} ms after {previous.Id} ({gap} ms)");
        }
        foreach (var group in casts.GroupBy(c => c.SkillID))
        {
            var skill = book.Skills.Single(k => k.Id == group.Key);
            var times = group.Select(c => c.StartTime).Order().ToArray();
            for (int i = 1; i < times.Length; i++)
                Assert.True(times[i] - times[i - 1] >= skill.CdMs - 60, $"{skill.Id} recast after {times[i] - times[i - 1]} ms, cooldown {skill.CdMs}");
        }
        // Each cast carries its row's action time and a hit follows at the show's attack point.
        var first = casts[0];
        Assert.Equal(book.Skills.Single(k => k.Id == first.SkillID).ActionMs, first.SkillMs);
        Assert.True(first.SessionId > 0);
    }

    [ClientDataFact]
    public async Task AMiniBossWaitsOutItsCooldownThenCastsAgain()
    {
        await using var alice = await InWorld("Alice");
        // Rocker: one special, "Rocker Skills" 5101201 (21 s cooldown, 6.7 s action).
        var rocker = await Boss("alice", 5100000);
        await _server.AdvanceAsync(TimeSpan.FromMilliseconds(150));
        var cast = await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == rocker.Uid && u.SkillID == 5101201);
        var (ready, last) = await Loop.InvokeAsync(() => Task.FromResult((rocker.BossSkills!.ReadyMs[0], rocker.BossSkills.LastCastMs[0])));
        Assert.Equal(21000, ready - last);
        await _server.AdvanceAsync(TimeSpan.FromSeconds(8)); // past its action: only the cooldown holds it back
        Assert.Single(Casts(alice, rocker.Uid), c => c.SkillID == 5101201);
        // The cooldown ends: it casts again (a new cast session).
        await Loop.InvokeAsync(() => { rocker.BossSkills!.ReadyMs[0] = _clock.GetUtcNow().ToUnixTimeMilliseconds(); return Task.CompletedTask; });
        await _server.AdvanceAsync(TimeSpan.FromSeconds(3));
        var again = await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == rocker.Uid && u.SessionId != cast.SessionId);
        Assert.Equal(5101201, again.SkillID);
    }

    [ClientDataFact]
    public async Task PhaseVariantsOpenAtTheirHpThreshold()
    {
        await using var alice = await InWorld("Alice");
        Options.FirstCastDelayMs = 60_000; // nothing from the first phase gets in the way
        // Phantom Realm Orc Hero: "ssj"/"ssj2", "TD1"/"TD2", "DSJL"/"DSJL2", "DMLD"/"DMLD2" are its phase versions.
        var orc = await Boss("alice", 43100000);
        var book = orc.Template.Skills!;
        Assert.Equal(2, book.Phases);
        Assert.Equal([5000], book.PhaseHpBp);
        await _server.AdvanceAsync(TimeSpan.FromMilliseconds(800));
        Assert.Empty(Casts(alice, orc.Uid));
        await Loop.InvokeAsync(() => { orc.Hp = orc.Template.MaxHp * 49 / 100; return Task.CompletedTask; });
        await _server.AdvanceAsync(TimeSpan.FromMilliseconds(150));
        var opener = await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == orc.Uid);
        int[] phaseTwo = [4314601, 4314701, 4314801, 4315001];
        Assert.Contains(opener.SkillID, phaseTwo);
        // Its other phase-two skills follow it before anything else; the first-phase versions are out of the rotation.
        await _server.AdvanceAsync(TimeSpan.FromSeconds(12));
        // _iImportantSkill 1: each cast starts its cooldown on the boss panel (31125, absolute end time).
        var shown = await Next(alice, CombatService.BossSkillCd, BossSkillShowCdNotify.Parser, n => n.BossUId == orc.Uid && n.SkillId == opener.SkillID);
        Assert.Equal(opener.StartTime + book.Skills.Single(k => k.Id == opener.SkillID).CdMs, shown.EndSkillCdTime);
        var casts = Casts(alice, orc.Uid);
        Assert.All(casts, c => Assert.Contains(c.SkillID, phaseTwo));
        Assert.DoesNotContain(casts, c => c.SkillID is 4310701 or 4310801 or 4311201 or 4314301);
        Assert.Equal(1, await Loop.InvokeAsync(() => Task.FromResult(orc.BossSkills!.Phase)));
    }

    [ClientDataFact]
    public async Task AOnceOnlySkillFiresOnceAtTheThreshold()
    {
        await using var alice = await InWorld("Alice");
        Options.FirstCastDelayMs = 60_000;
        // Evil Warrior 5300042 lists 5350301 "MainStory_EvilKnightSkill3" with a 9999999 ms cooldown.
        var warrior = await Boss("alice", 5300042);
        var once = Assert.Single(warrior.Template.Skills!.Skills, k => k.Once);
        Assert.Equal(5350301, once.Id);
        await Loop.InvokeAsync(() => { warrior.Hp = warrior.Template.MaxHp / 3; return Task.CompletedTask; });
        await _server.AdvanceAsync(TimeSpan.FromMilliseconds(150));
        await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == warrior.Uid && u.SkillID == 5350301);
        await Loop.InvokeAsync(() => { warrior.Hp = warrior.Template.MaxHp / 10; return Task.CompletedTask; });
        await _server.AdvanceAsync(TimeSpan.FromSeconds(9)); // its 6.9 s action and more
        Assert.Single(Casts(alice, warrior.Uid), c => c.SkillID == 5350301);
        Assert.Equal(long.MaxValue, await Loop.InvokeAsync(() =>
            Task.FromResult(warrior.BossSkills!.ReadyMs[Array.FindIndex(warrior.Template.Skills!.Skills, k => k.Once)])));
    }

    [ClientDataFact]
    public async Task AnAreaSkillHitsThePlayersInsideAndNotOutside()
    {
        await using var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        Options.FirstCastDelayMs = 60_000;
        Options.DamagePercent = 1; // real damage, a level 99 Alice survives it
        await Gm("alice", "!lvl 99");
        // Field Orc Hero (not MvpService's: spawned here) and its Terrifying Roar 5203001: an 8 m circle around itself.
        var orc = await Boss("alice", 5020004);
        var roar = Assert.Single(orc.Template.Skills!.Skills, k => k.Id == 5203001);
        Assert.Equal((BossSkillArea.AroundSelf, 8f), (roar.Area, roar.Radius));
        await Loop.InvokeAsync(() => _server.Service<SceneService>().TeleportInMapAsync(Session("bob"),
            new MapPoint(orc.X + 12, orc.Y, orc.Z, 0)));
        await Gm("alice", "!boss cast 5203001");
        var cast = await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == orc.Uid && u.SkillID == 5203001);
        await _server.AdvanceAsync(TimeSpan.FromSeconds(3));
        var hit = await Next(alice, CombatService.SkillHit, SkillHitInfo.Parser, h => h.SrcID == orc.Uid && h.SkillId == 5203001);
        Assert.Equal(cast.SessionId, hit.SessionId);
        long aliceId = Session("alice").Role!.Id, bobId = Session("bob").Role!.Id;
        Assert.Contains(hit.Dsts, d => d.DstID == aliceId && d.Damage > 0);
        await _server.AdvanceAsync(TimeSpan.FromMilliseconds(500));
        foreach (var bot in new[] { alice, bob })
            Assert.DoesNotContain(bot.Inbox.Snapshot().Where(e => e.IsGame(CombatService.SkillHit))
                .Select(e => SkillHitInfo.Parser.ParseFrom(e.Body)), h => h.SrcID == orc.Uid && h.Dsts.Any(d => d.DstID == bobId));
    }

    [ClientDataFact]
    public async Task BossesWithoutSkillDataSwingAsBefore()
    {
        await using var alice = await InWorld("Alice");
        Assert.Null(Monsters.Template(5000001)!.Skills);  // a field Poring
        Assert.Null(Monsters.Template(5020018)!.Skills);  // Kraken: an MVP-type boss with no AI script and no skills
        var kraken = await Boss("alice", 5020018, engage: false);
        await Loop.InvokeAsync(() => { Monsters.Engage(kraken, Session("alice")); return Task.CompletedTask; });
        await _server.AdvanceAsync(TimeSpan.FromSeconds(4));
        Assert.All(Casts(alice, kraken.Uid), c => Assert.Equal(kraken.Template.NormalSkill, c.SkillID));
        Assert.Null(kraken.BossSkills);
    }

    [ClientDataFact]
    public async Task DeathInterruptsTheCastAndRemovesTheSummons()
    {
        await using var alice = await InWorld("Alice");
        Options.FirstCastDelayMs = 60_000;
        // Boss Challenge Angeling runs AngelingMVP without MvpService: its Summon Self-Destruct Poring is generic here.
        var angeling = await Boss("alice", 81000001);
        await Gm("alice", "!boss cast 5202101");
        var cast = await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == angeling.Uid && u.SkillID == 5202101);
        var world = _server.Service<World>();
        await _server.AdvanceAsync(TimeSpan.FromSeconds(5));
        bool summoned = await Loop.InvokeAsync(() => Task.FromResult(world.AllUnits().OfType<MonsterUnit>()
            .Count(m => m.Template.NpcId == 5000036 && !m.Dead) == 3));
        Assert.True(summoned, "three Self-Destruct Porings");
        // A second cast is under way when the boss dies: it ends interrupted (31103) and the porings go with it.
        await Gm("alice", "!boss cast 5201301");
        var ring = await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == angeling.Uid && u.SkillID == 5201301);
        await Gm("alice", "!boss kill");
        var end = await Next(alice, CombatService.SkillEnd, SkillEndNotify.Parser, n => n.SrcID == angeling.Uid);
        Assert.Equal((ring.SessionId, SkillEndNotify.Types.SkillEndType.Interrupted), (end.SessionId, end.Type));
        Assert.NotEqual(cast.SessionId, end.SessionId);
        await _server.AdvanceAsync(TimeSpan.FromSeconds(1));
        bool gone = await Loop.InvokeAsync(() => Task.FromResult(!world.AllUnits().OfType<MonsterUnit>().Any(m => m.Template.NpcId == 5000036)));
        Assert.True(gone, "the summons leave with their boss");
        // No hit of the interrupted Ring of Light lands afterwards.
        await _server.AdvanceAsync(TimeSpan.FromSeconds(4));
        Assert.DoesNotContain(alice.Inbox.Snapshot().Where(e => e.IsGame(CombatService.SkillHit)), e => SkillHitInfo.Parser.ParseFrom(e.Body).SessionId == ring.SessionId);
    }

    /// <summary>The Pet Tower's Drake runs the field MVP's script: his tornados came with the MVP's 100 439 360 HP and 13 298 ATK.</summary>
    [ClientDataTheory]
    [InlineData(24000147, 2_591_200, 2280)]
    [InlineData(5020008, 100_439_360, 13298)] // the field MVP's own keep their row
    public async Task ASummonIsNoStrongerThanItsBoss(int bossNpc, long hp, long atk)
    {
        await using var alice = await InWorld("Alice");
        Options.FirstCastDelayMs = 60_000;
        var drake = await Boss("alice", bossNpc);
        await Gm("alice", "!boss cast 5213101");
        await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == drake.Uid && u.SkillID == 5213101);
        (long Hp, long Atk, long Matk)[] tornados = [];
        for (int i = 0; i < 100 && tornados.Length < 3; i++)
        {
            await _server.AdvanceAsync(TimeSpan.FromMilliseconds(50));
            tornados = await Loop.InvokeAsync(() => Task.FromResult(_server.Service<World>().AllUnits().OfType<MonsterUnit>()
                .Where(m => m.Template.NpcId == 5001037).Select(m => (m.Template.MaxHp, m.Template.Atk, m.Template.Matk)).ToArray()));
        }
        Assert.Equal([(hp, atk, atk), (hp, atk, atk), (hp, atk, atk)], tornados);
    }

    [ClientDataFact]
    public async Task TheGmListsABossSkillSchedule()
    {
        await using var alice = await InWorld("Alice");
        await Gm("alice", "!boss skills 43100000");
        var reply = await alice.Inbox.WaitAsync(e => e.IsGame(GmCommands.BroadcastNotify)
            && Encoding.UTF8.GetString(e.Body).Contains("Phantom Realm"), TestServer.DefaultWait);
        Assert.Contains("phases at HP 50%", Encoding.UTF8.GetString(reply.Body));
        await alice.Inbox.WaitAsync(e => e.IsGame(GmCommands.BroadcastNotify) && Encoding.UTF8.GetString(e.Body).Contains("4314601"), TestServer.DefaultWait);
        // "!boss spawn" puts the boss beside the GM, engaged on her.
        await Gm("alice", "!boss spawn 5100000");
        await alice.Inbox.WaitAsync(e => e.IsGame(GmCommands.BroadcastNotify) && Encoding.UTF8.GetString(e.Body).Contains("Spawned"), TestServer.DefaultWait);
        Assert.True(await Loop.InvokeAsync(() => Task.FromResult(_server.Service<World>().AllUnits().OfType<MonsterUnit>()
            .Any(m => m.Template.NpcId == 5100000 && ReferenceEquals(m.Target, Session("alice"))))));
    }

    /// <summary>#652: Ring of Light hits each wave on its own ring (0-8, 8-16, 16-24 m), so a player 12 m from the boss
    /// is hit by the second wave only.</summary>
    [ClientDataFact]
    public async Task RingOfLightHitsAPlayerOnlyInItsOwnWave()
    {
        await using var alice = await InWorld("Alice");
        Options.FirstCastDelayMs = 60_000;
        var angeling = await Boss("alice", 81000001);
        await Loop.InvokeAsync(() => { Session("alice").Position.X = angeling.X + 12; return Task.CompletedTask; });
        await Gm("alice", "!boss cast 5201301");
        var ring = await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == angeling.Uid && u.SkillID == 5201301);
        await _server.AdvanceAsync(TimeSpan.FromSeconds(12));
        long me = Session("alice").Role!.Id;
        // The timer can still be awaiting the role lock. Wait for the hit itself, then count
        // every wave in the inbox (Snapshot includes events already consumed by Next).
        await Next(alice, CombatService.SkillHit, SkillHitInfo.Parser,
            h => h.SessionId == ring.SessionId && h.SrcID == angeling.Uid && h.Dsts.Any(d => d.DstID == me));
        await alice.HeartbeatAsync();
        var hits = alice.Inbox.Snapshot().Where(e => e.IsGame(CombatService.SkillHit)).Select(e => SkillHitInfo.Parser.ParseFrom(e.Body))
            .Where(h => h.SessionId == ring.SessionId && h.Dsts.Any(d => d.DstID == me)).ToList();
        Assert.Single(hits);
    }

    /// <summary>#651: the Phantom Realm Orc Hero's fan (4314601) warns its three turned eruptions with WarningRange (6)
    /// messages at the boss, turned 0, 120 and 240 degrees from its facing.</summary>
    [ClientDataFact]
    public async Task ATurningFanWarnsEachEruptionAtItsOwnAngle()
    {
        await using var alice = await InWorld("Alice");
        Options.FirstCastDelayMs = 60_000;
        var orc = await Boss("alice", 43100000);
        await Loop.InvokeAsync(() => { Session("alice").Position.Z = orc.Z + 5; return Task.CompletedTask; });
        await Gm("alice", "!boss cast 4314601");
        var cast = await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == orc.Uid && u.SkillID == 4314601);
        await _server.AdvanceAsync(TimeSpan.FromSeconds(5));
        var warnings = alice.Inbox.Snapshot().Where(e => e.IsGame(CombatService.SkillEffect))
            .Select(e => SkillEffectDisplayNotify.Parser.ParseFrom(e.Body)).Where(w => w.SourceId == orc.Uid && w.SkillId == 4314601).ToList();
        Assert.Equal([4314671, 4314672, 4314673], [.. warnings.Select(w => w.EffectId)]);
        Assert.All(warnings, w => Assert.Equal(SkillCastingService.DisplayWarningRange, w.EffectType));
        Assert.Equal([0f, 120f, 240f], [.. warnings.Select(w => ((w.Angle - cast.Face) % 360 + 360) % 360).Select(a => MathF.Round(a))]);
        Assert.All(warnings, w => Assert.True(Math.Abs(w.TargetPos.X - orc.X) < 0.01 && Math.Abs(w.TargetPos.Z - orc.Z) < 0.01));
    }

    /// <summary>The Pet Tower Orc Lord's Triple Quake 5211401: show 52114 draws one ring per quake itself (5211425-27), so
    /// the server starts none of its unshown warnings (5211407-09), which drew three more rings at once over them.</summary>
    [ClientDataFact]
    public async Task AShowThatDrawsItsOwnWarningsGetsNoMore()
    {
        await using var alice = await InWorld("Alice");
        Options.FirstCastDelayMs = 60_000;
        var orc = await Boss("alice", 24000109);
        await Gm("alice", "!boss cast 5211401");
        await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == orc.Uid && u.SkillID == 5211401);
        await _server.AdvanceAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(alice.Inbox.Snapshot().Where(e => e.IsGame(CombatService.SkillEffect))
            .Select(e => SkillEffectDisplayNotify.Parser.ParseFrom(e.Body)),
            n => n.SourceId == orc.Uid && n.SkillId == 5211401 && n.EffectType == SkillCastingService.DisplayWarningRange);
    }
}
