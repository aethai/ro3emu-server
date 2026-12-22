using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;
using static Ro3Emu.Server.Game.WhaleGuns;

namespace Ro3Emu.Server.Game;

/// <summary>
/// An Ilmata stage played over several scenes (Guild Challenge 3011108, 3011121), its seven phases (DungeonPhaseConfig
/// 1-7, dungeon var 142 CDungeonCurStage; UITips 62001 "This battle consists of seven stages"; <see cref="WhalePhase"/>).
/// The client holds each piece (the cannons' status 14/15 and their crosshairs, the slide's controller, the widget); the
/// original's server scripts that sequenced them (KunBenBoss_GVE, S01_gve01_Stat2_*) are not in the client. So the
/// triggers are (inferred): every HeavyGun shot adds <see cref="WeakPerShot"/>, phases II and IV end at <see cref="EscapeHpBp"/>
/// of the boss's health (it cannot drop below while the phase runs), the chase ends when someone reaches the Wastes' last
/// region and the slide when someone reaches the Chute's bottom regions; the boss keeps its health across the scenes.
/// Each move is the ordinary dungeon scene change into a room of the next scene (<see cref="MoveRunAsync"/>).
/// </summary>
public sealed partial class ScriptedDungeonService
{
    /// <summary>DungeonVariableConfig 142 CDungeonCurStage.</summary>
    internal const int WhaleStageVar = 142;

    /// <summary>NpcLevelPointRespawnConfig places the guns only in 3011102, a "(Test)" copy of the head's scene editor file
    /// 02_dg02 (6100011 at 56/57, 6100012 at 59-63): (inferred) the same points of 3011108/3011121.</summary>
    private const long GunPlacementScene = 3011102;
    private const long ScriptPlacedPoints = -1;

    /// <summary>The line's marker: point 57, at the editor's region 88 "传送到鲲背_副本" (teleport to the whale's back) (inferred).</summary>
    private const long LineMarkerPoint = 57;

    /// <summary>Where the line lands: the head editor's mark 39 on the whale's back, by the boss's point 46 (inferred).</summary>
    private const long WhaleBackPoint = 39;

    // ChatConfig type 16: "Fire the cannon at Almagia", "about to become Weak", "Weak! Use the grappling hook to board!",
    // "Grappling line secured! Use Interaction on the rope" (6100004 is the jellyfish one, not the line's).
    private const int ChatFireAtAlmagia = 6100001, ChatNearlyWeak = 6100002, ChatWeak = 6100003, ChatLineSecured = 6100005;
    private const int NearlyWeak = WeakTarget - 2 * WeakPerShot; // (inferred) "about to become Weak": two shots short

    /// <summary>(inferred) Almagia's Weak value per HeavyGun shot; the task's target is 100 (TaskConfig 9000002).</summary>
    private const int WeakPerShot = 10, WeakTarget = 100;

    /// <summary>(inferred) The boss's health, in basis points, at which phase II and phase IV end.</summary>
    private static readonly Dictionary<int, int> EscapeHpBp = new() { [WhalePhase.Fight] = 7000, [WhalePhase.Rally] = 4000 };

    /// <summary>The Wastes' finish line: 02_c region 28 at the course's far end (z 448.3).</summary>
    private const long BoneyardFinishRegion = 28;

    /// <summary>The Chute's bottom: 02_b regions 19-21.</summary>
    private static readonly long[] ChuteBottomRegions = [19, 20, 21];

    // LC_DunGeon_Actions.SyncWhaleBackState: 1 enters Change3C 16 GVG_Whale_Slide, 2 leaves it.
    private const string WhaleBackState = "SyncWhaleBackState";
    private const int WhaleBackSliding = 1, WhaleBackStanding = 2;

    // BuffConfig 6003001 "Slide Player Performance" and 6000001 "Adds a Lope button"; SkillConfig 4122201 Player_GVE_S0_Jump.
    private const int SlideLookBuff = 6003001, LopeButtonBuff = 6000001, LopeSkill = 4122201;

    /// <summary>(inferred) How long the slide's buffs are given for: longer than the slide; leaving the Chute removes them.</summary>
    private const int ChuteBuffMs = 600_000;

    /// <summary>(inferred) How often an escape scene checks its members and units.</summary>
    private const int WhaleWatchMs = 500;

    private static WhaleRun? Whale(Attempt? a) => a?.Mode?.Whale;

    /// <summary>The player slides down the Chute: its client moves it faster than it walks.</summary>
    internal static bool WhaleSliding(GameSession s) =>
        Whale(s.DungeonAttempt) is { Phase: WhalePhase.Chute } whale && s.SceneEntry == whale.Chute;

    internal void WireWhale()
    {
        _combat.GrantedSkill.Subscribe(WhaleSkill);
        var raids = _combat.AimsFromSeat;
        _combat.AimsFromSeat = (s, skill) => raids?.Invoke(s, skill) == true || FiresWhaleGun(s, skill);
        _combat.CastLanded.Subscribe(WhaleShotAsync);
        _combat.DamageAdjusters.Subscribe(WhaleBossDamage);
        _combat.DealtAsync.Subscribe(WhaleBossHitAsync);
        var evades = _combat.EvadesBossHit;
        _combat.EvadesBossHit = (m, p) => evades?.Invoke(m, p) == true || EvadesMelodyWave(m, p);
        _staff = new MelodyStaffService(_dungeons, _world, _buffs, _combat, _monsters, s => InLopeForm(s) ? LopeTransform : 0, NextSceneActorUid);
        _buffs.Changed.Subscribe(_staff.FormAsync);
        _scenes.Resync.Subscribe(s => Active(s) is { } a && _melodyRuns.ContainsKey(a) ? _staff.ResyncAsync(a, s) : Task.CompletedTask);
        _bullets = new MelodyBulletsService(_dungeons, _world, _combat, _monsters, NextSceneActorUid);
        _combat.ScriptedBlow = SendsBullets;
        _scenes.Loaded.Subscribe(GiveLopeAsync);
        var form = _combat.FormSkill;
        _combat.FormSkill = (s, req) => form?.Invoke(s, req) is int f and > 0 ? f : LopeFormSkill(s, req);
    }

    /// <summary>The head scene's DungeonStart: phase I. False for any other stage.</summary>
    internal async Task<bool> BeginWhaleAsync(Attempt a)
    {
        if (Whale(a) is not { } whale || a.Plan.SceneEntry != whale.Head) return false;
        whale.Weak = whale.Passed = 0;
        whale.BossHp = 0;
        await BeginCannonsAsync(a, whale, WhalePhase.Cannons);
        await BroadcastAsync(a, DungeonService.BaseInfo, _dungeons.Snapshot(a));
        await SayAsync(a, ChatFireAtAlmagia);
        return true;
    }

    /// <summary>A cannon phase (I, VI) in the head's room: the guns, the HeavyGun's gate open.</summary>
    private async Task BeginCannonsAsync(Attempt a, WhaleRun whale, int phase)
    {
        whale.Weak = 0;
        whale.Hooked = whale.Boarded = false;
        await SetPhaseAsync(a, whale, phase);
        foreach (var (npc, point) in _catalog.LevelPoints(GunPlacementScene, ScriptPlacedPoints))
        {
            if (npc is not (HookGunNpc or HeavyGunNpc) || a.Room.Closed) continue;
            int[] gate = npc == HeavyGunNpc ? [HeavyGunGate] : [];
            await PlaceActorAsync(a, new ReconstructedDungeons.SceneActor(npc, point, gate));
        }
    }

    private async Task SetPhaseAsync(Attempt a, WhaleRun whale, int phase)
    {
        whale.Phase = phase;
        if (a.Room.Closed) return;
        await _dungeons.SendToRoomAsync(a, DungeonService.Event, new DungeonEventNotify
        {
            DungeonEntry = a.Plan.SceneEntry, EventType = DungeonEventType.DungeonEventDungeonVarChange,
            StageNum = 1, LevelNum = 1, Vars = { new DungeonVar { VarId = WhaleStageVar, Vi64 = { phase } } },
        });
    }

    private Task SayAsync(Attempt a, int chat) =>
        BroadcastAsync(a, SystemBroadcast, new SystemBoardCastMsgNtf { Source = MsgSource.System, ChatId = chat });

    /// <summary>The run's tracker moved on (or the Weak value changed): each member's dungeon task is shown again.</summary>
    private void TrackWhale(Attempt a, WhaleRun whale) =>
        _dungeons.TrackRun(a, Present(a).Where(a.Loaded.Contains), a.Plan.SceneEntry == whale.Head ? whale.Passed : 0);

    /// <summary>A gun seats its user (32702, LC_CannonComponent); the line's marker takes them to the whale's back.</summary>
    internal async Task WhaleInteractedAsync(Attempt a, GameSession s, SceneActorUnit actor, long interaction)
    {
        if (Whale(a) is not { } whale || a.Plan.SceneEntry != whale.Head) return;
        if (interaction is HeavyGunInteraction or HookGunInteraction or WhaleBackService.RapidGunInteraction)
        {
            long token = await _vehicles.SeatOnCannonAsync(s, actor.Uid, actor.NpcId, (int)interaction);
            if (token != 0) a.Riders[s] = token;
        }
        else if (interaction == LineMarkerInteraction) await BoardWhaleAsync(a, whale, s);
    }

    /// <summary>A gunner seated on a gun of the head fires its skill: the Heavy and Hook Guns in a cannon phase, the
    /// Rapid-Fire Cannon in a fight on the back.</summary>
    private bool FiresWhaleGun(GameSession s, int skill) => Active(s) is { } a && Whale(a) is { } whale && a.Plan.SceneEntry == whale.Head
        && _vehicles.CannonNpc(s) == skill switch { HookGunFire => HookGunNpc, HeavyGunFire => HeavyGunNpc, WhaleBackService.RapidGunFire => WhaleBackService.RapidGunNpc, _ => -1 }
        && (skill == WhaleBackService.RapidGunFire ? WhaleBackService.FightsOnBack(whale) && !whale.Moving : whale.Phase is WhalePhase.Cannons or WhalePhase.CannonsAgain);

    /// <summary>The skills the stage lends: its guns while seated, Lope while its button buff is on (the Chute, the Temple
    /// of Melody).</summary>
    private bool WhaleSkill(GameSession s, int skill) => FiresWhaleGun(s, skill)
        || SkillConfig.Get(_data, skill) is { } row && IsLope(row.Row) && s.Buffs.Any(b => b.ConfigId == LopeButtonBuff) && Active(s) != null;

    private async Task WhaleShotAsync(GameSession s, JsonElement row)
    {
        int skill = (int)new SkillConfig(row).Id;
        if (IsLope(row)) await JumpedAsync(s, skill);
        if (!FiresWhaleGun(s, skill) || Active(s) is not { } a || Whale(a) is not { } whale) return;
        if (skill == HeavyGunFire && whale.Weak < WeakTarget)
        {
            whale.Weak = Math.Min(WeakTarget, whale.Weak + WeakPerShot);
            if (whale.Weak == NearlyWeak) await SayAsync(a, ChatNearlyWeak);
            if (whale.Weak == WeakTarget)
            {
                whale.Passed++;
                await SetGunGatesAsync(a, hook: true);
                await SayAsync(a, ChatWeak);
            }
            TrackWhale(a, whale);
        }
        else if (skill == HookGunFire && whale.Weak >= WeakTarget && !whale.Hooked)
        {
            whale.Hooked = true;
            whale.Passed++;
            await SetGunGatesAsync(a, hook: false);
            await PlaceActorAsync(a, new ReconstructedDungeons.SceneActor(LineMarkerNpc, LineMarkerPoint, [HookGunGate]));
            await SayAsync(a, ChatLineSecured);
            TrackWhale(a, whale);
        }
    }

    /// <summary>Weak: the HeavyGuns close and the HookGuns open (<paramref name="hook"/>); the line is up: both close.</summary>
    private async Task SetGunGatesAsync(Attempt a, bool hook)
    {
        foreach (var gun in a.SceneActors.Where(u => u.NpcId is HookGunNpc or HeavyGunNpc).ToArray())
            await SetActorBuffsAsync(gun, hook && gun.NpcId == HookGunNpc ? [HookGunGate] : []);
    }

    /// <summary>The line takes a player to the whale's back; the first one there starts the fight (phase II, or VII).</summary>
    private async Task BoardWhaleAsync(Attempt a, WhaleRun whale, GameSession s)
    {
        if (_catalog.ScenePoint(whale.Head, WhaleBackPoint) is { } back) await _scenes.TeleportInMapAsync(s, back);
        if (whale.Boarded || a.Settled || a.Room.Closed) return;
        whale.Boarded = true;
        whale.Passed++;
        await SetPhaseAsync(a, whale, whale.Phase == WhalePhase.Cannons ? WhalePhase.Fight : WhalePhase.Final);
        await FightBossAsync(a, whale);
        TrackWhale(a, whale);
    }

    /// <summary>The boss appears (the stage's wave) with the health it had when the run left the head scene, on the
    /// stage's clock (the time limit runs from DungeonStart over every scene). In phase II and IV it cannot drop below the
    /// health that ends the phase, whatever hurts it (<see cref="MonsterUnit.GuardHp"/>), and the room is watched for it.</summary>
    private async Task FightBossAsync(Attempt a, WhaleRun whale)
    {
        await _dungeons.BeginFightAsync(a, keepClock: true);
        if (Boss(a) is not { } boss) return;
        if (whale.BossHp > 0)
        {
            boss.Hp = Math.Clamp(whale.BossHp, 1, boss.Template.MaxHp);
            _monsters.SendHealth(boss);
        }
        await _dungeons.WhaleBack.BeginAsync(a, boss);
        if (!EscapeHpBp.ContainsKey(whale.Phase)) return;
        boss.GuardHp = EscapeFloor(boss, whale);
        int generation = whale.Generation;
        WatchLater(a, whale, generation);
    }

    private void WatchLater(Attempt a, WhaleRun whale, int generation) =>
        InRoomLater(a, TimeSpan.FromMilliseconds(WhaleWatchMs), () => WatchAsync(a, whale, generation), "ilmata escape watch");

    /// <summary>The health that ends phase II or IV; 0 in any other phase.</summary>
    private static long EscapeFloor(MonsterUnit boss, WhaleRun whale) =>
        EscapeHpBp.TryGetValue(whale.Phase, out int bp) ? Math.Max(1, boss.Template.MaxHp * bp / 10000) : 0;

    private static MonsterUnit? Boss(Attempt a) => a.Room.Monsters.FirstOrDefault(m => !m.Dead && !a.ScriptSpawned.Contains(m.Uid));

    /// <summary>While phase II or IV runs the boss does not drop below the health that ends it.</summary>
    private long WhaleBossDamage(GameSession s, MonsterUnit m, JsonElement row, DamageHitResult hit, long damage)
    {
        // (inferred) Lope (SkillConfig 4122201, _kDamageParam1 200000) is the stage's dodge, not an attack: it hurts no one.
        if (IsLope(row)) return 0;
        if (Active(s) is not { } a || Whale(a) is not { } whale || a.Plan.SceneEntry != whale.Head || a.ScriptSpawned.Contains(m.Uid))
            return damage;
        long floor = EscapeFloor(m, whale);
        return floor > 0 ? Math.Clamp(m.Hp - floor, 0, damage) : damage;
    }

    /// <summary>The hit that ends phase II or IV: the run leaves once the hit is published (a scene change is not run
    /// inside the hit's resolution).</summary>
    private Task WhaleBossHitAsync(GameSession s, MonsterUnit m, JsonElement row, long damage)
    {
        if (Active(s) is { } a && Whale(a) is { } whale && !a.ScriptSpawned.Contains(m.Uid)) TryEscape(a, whale, m);
        return Task.CompletedTask;
    }

    /// <summary>The boss is down to the health that ends phase II or IV: the run leaves for the Wastes or the Chute.</summary>
    private void TryEscape(Attempt a, WhaleRun whale, MonsterUnit boss)
    {
        long floor = EscapeFloor(boss, whale);
        if (whale.Moving || a.Plan.SceneEntry != whale.Head || a.Settled || a.Room.Closed || floor <= 0
            || boss.Hp > floor && !boss.Invulnerable) return;
        whale.Moving = true;
        int phase = whale.Phase;
        _loop.PostLegacy(async () => _loop.ScheduleLegacy(await _dungeons.WhaleBack.PrepareEscapeAsync(boss, phase == WhalePhase.Fight),
            () => whale.Phase == phase && !a.Settled && !a.Room.Closed
                ? EscapeAsync(a, whale, phase == WhalePhase.Fight ? whale.Boneyard : whale.Chute) : Unmove(a, whale), "ilmata escape"), "ilmata escape preparation");
    }

    /// <summary>A posted escape that no longer applies; a stop asked for meanwhile is carried out.</summary>
    private Task Unmove(Attempt a, WhaleRun whale)
    {
        whale.Moving = false;
        if (!whale.StopPending) return Task.CompletedTask;
        whale.StopPending = false;
        return a.Settled || a.Room.Closed ? Task.CompletedTask : _dungeons.SettleAsync(a, false);
    }
}
