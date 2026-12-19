using Romsg;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

internal sealed class RaidRun(ReconstructedDungeons.RaidScript script)
{
    public ReconstructedDungeons.RaidScript Script { get; } = script;
    public long EngagedAtMs { get; set; }
    public long[] NextDueMs { get; } = new long[script.Trials.Count];
    public HashSet<(int Trial, int Hp)> HpFired { get; } = [];
    public TrialRun? Active { get; set; }
    public long QuietUntilMs { get; set; }
    /// <summary>Bumped when a replay starts, a trial starts/stops, or the boss resets; stale scheduled replay steps do nothing.</summary>
    public int ReplayGeneration { get; set; }
    /// <summary>Server timestamp until which an active replay holds the boss busy (so !raidtrial stop only releases replay holds).</summary>
    public long ReplayBusyUntilMs { get; set; }
    /// <summary>Rolling index into a Compose trial's replay pool so every skill in the pool appears across phases.</summary>
    public int ReplayOffset { get; set; }
}

internal sealed class TrialRun
{
    public required ReconstructedDungeons.RaidTrial Trial { get; init; }
    public required int Index { get; init; }
    public required MonsterUnit Boss { get; init; }
    public required long StartedAtMs { get; init; }
    public required long EndsAtMs { get; init; }
    public required int Players { get; init; }
    public long ShowSession { get; set; }
    public List<TrialUnit> Objects { get; } = [];
    /// <summary>Skills recorded in the exact order players activated Compose circles.</summary>
    public List<ReconstructedDungeons.TrialReplayStep> Recorded { get; } = [];
    public HashSet<long> Marked { get; } = [];
    /// <summary>The players a sweeping object has caught (and hit) in this trial.</summary>
    public HashSet<GameSession> Swept { get; } = [];
    /// <summary>When a knocked-back player may be pushed again (<see cref="ReconstructedDungeons.TrialKnock"/>).</summary>
    public Dictionary<GameSession, long> KnockedUntilMs { get; } = [];
    /// <summary>The linked pairs (<see cref="ReconstructedDungeons.TrialLink"/>), as they were marked; a pair may pull
    /// again from <c>AgainMs</c> and shows its stretched line until <c>RedMs</c>.</summary>
    public List<TrialPair> Pairs { get; } = [];
    /// <summary>True once two colliding objects of different colours have exploded in this trial.</summary>
    public bool Collided { get; set; }
    /// <summary>The walking objects that got to the boss in this trial (their shares are capped together).</summary>
    public int Arrived { get; set; }
    public bool Over { get; set; }
}

internal sealed class TrialPair(GameSession a, GameSession b)
{
    public GameSession A { get; } = a;
    public GameSession B { get; } = b;
    public long AgainMs { get; set; }
    public long RedMs { get; set; }
}

internal sealed class TrialUnit
{
    public required WorldUnit Unit { get; init; }
    public required ReconstructedDungeons.TrialObject Spec { get; init; }
    public int Color { get; init; } = -1;
    public bool Chosen { get; init; }
    public ReconstructedDungeons.TrialReplayStep? ReplayStep { get; init; }
    public bool Gone { get; set; }
    public bool Pickup => Spec.Use != ReconstructedDungeons.TrialUse.None;
    /// <summary>How far along its lane a sweeping object has got (metres); its unit stays at the lane's start.</summary>
    public float Travelled { get; set; }
    /// <summary>How far along its lane collision checks have already scanned (metres), so movement ticks never skip a crossing.</summary>
    public float CheckedTravelled { get; set; }
    /// <summary>How far along its lane players were last judged against a sweeping object (metres): the next check takes
    /// the whole stretch since, so a fast flyer never skips a player between two ticks.</summary>
    public float JudgedTravelled { get; set; }
    /// <summary>Each player's place along the lane relative to the body at the last check (RaidTrialGeometry.InSweptPath).</summary>
    public Dictionary<GameSession, (float Along, float Across)> SweepSeen { get; } = [];
    /// <summary>When a sweeping object's walk starts and ends (a burst's flyer); 0: the trial's window.</summary>
    public long SweepStartMs { get; init; }
    public long SweepEndMs { get; init; }
    /// <summary>A hunting object's player and its walk under way: from (FromX, FromZ) along (DirX, DirZ) at Speed m/s,
    /// from StartMs until EndMs.</summary>
    public GameSession? Hunted { get; set; }
    public float FromX { get; set; }
    public float FromZ { get; set; }
    public float DirX { get; set; }
    public float DirZ { get; set; }
    public long StartMs { get; set; }
    public long EndMs { get; set; }
    /// <summary>One of the objects that go off early (a charged bell).</summary>
    public bool Early { get; set; }
    /// <summary>A spinning beam object's active turn: from <see cref="SpinStartFace"/> at <see cref="SpinSpeed"/> deg/s
    /// between <see cref="SpinStartMs"/> and <see cref="SpinEndMs"/>, judged up to <see cref="SpinCheckedAngle"/>.</summary>
    public bool SpinActive { get; set; }
    public float SpinStartFace { get; set; }
    public float SpinSpeed { get; set; }
    public long SpinStartMs { get; set; }
    public long SpinEndMs { get; set; }
    public float SpinCheckedAngle { get; set; }
    /// <summary>The players who saw the beam fire (the effect is played once): only they can be swept, each judged
    /// along the way it walked since the last check (where it stood then).</summary>
    public Dictionary<GameSession, (float X, float Z)> SpinSeen { get; } = [];
    /// <summary>Players who were down since the last check (dead when it fired, seen down, or fallen in between): judged
    /// again only from the moment they are seen up, never for the turn behind them, and not at all once it is over.</summary>
    public HashSet<GameSession> SpinResume { get; } = [];
    /// <summary>When the beam was last judged (the players' walks since then are taken up to the beam's end at most).</summary>
    public long SpinCheckedMs { get; set; }
}

/// <summary>
/// A scene actor: NPCConfig _iNPCType 1 is created by the client as a monster unit (entity type 1, with its HP
/// and level so the head bar renders), 2 as an NPC (entity type 2, which TriggerNpcInteract looks up by config id).
/// Its buffs travel in the entity (AoIBuffInfo) and in 31104/31105 when a later step changes them.
/// </summary>
internal sealed class SceneActorUnit : WorldUnit
{
    public required int NpcId { get; init; }
    /// <summary>The scene-editor point it stands at; a shell game's shuffle moves a Bell to another (ScriptedDungeonService.Shuffle).</summary>
    public required long Point { get; set; }
    public required int EntityType { get; init; }
    public required long Camp { get; init; }
    public required string Name { get; init; }
    public MonsterTemplate? Template { get; init; }
    public long BornMs { get; init; }
    public List<BuffInfo> Buffs { get; } = [];

    /// <summary>Attribute 113 of an actor that can carry a rider: its own walking speed in cm/s, which the client moves it at.</summary>
    public long CarrySpeed { get; set; }

    /// <summary>Active server-driven movement (e.g. a sweeping trial lane) so players entering the scene mid-sweep see it move.</summary>
    public MovementInfo? ActiveMove { get; set; }

    /// <summary>Active server-driven rotation (e.g. a sweeping Death Ray pyramid) so players entering mid-spin see it turn.</summary>
    public ContinueTurningInfo? ActiveTurning { get; set; }

    public override EntityBase Entity()
    {
        var entity = new EntityBase
        {
            Uuid = (ulong)Uid, EntityTemplateID = (ulong)NpcId, EntityType = EntityType, Name = Name, EntityCamp = Camp,
            // An NPC (type 2) is shaped exactly like the server's world NPCs (SceneService.NpcEntity: portals, Kafras,
            // whose 32700 the live client sends): no born time, so it never enters a born state. A monster-type actor
            // keeps it, as MonsterUnit does.
            Face = Face, State = EntityState.Alive, BornTimeMs = EntityType == 2 ? 0 : BornMs,
            NotifyType = EntityBase.Types.NotifyType.All,
            MovementInfo = ActiveMove?.Clone() ?? new MovementInfo
            {
                Pos = Pos, Face = Face, ServerTime = NowMs,
                MoveType = MovementType.MoveTypeNone
            },
            ContinueTurningInfo = ActiveTurning?.Clone(),
        };
        if (Template is { } t)
            foreach (var (idx, value) in new (long, long)[] { (AttributeId.MaxHp, t.MaxHp), (AttributeId.Hp, t.MaxHp), (2002, t.Level), (AttributeId.Speed, t.SpeedCm),
                         (102, t.MaxSp), (AttributeId.Sp, t.MaxSp) })
                entity.Property.Add(new AoIProperty { Idx = idx, Data = value, BaseData = value });
        if (CarrySpeed > 0) entity.Property.Add(new AoIProperty { Idx = AttributeId.Speed, Data = CarrySpeed, BaseData = CarrySpeed });
        if (Buffs.Count > 0) entity.BuffData = new AoIBuffInfo { AddBuffs = { Buffs.Select(b => b.Clone()) } };
        return entity;
    }
}

/// <summary>
/// A ride after its route: the seated driver steers the carrier (its client controls the vehicle, LC_PassengerComponent
/// ChangeControlUnit) until someone reaches Region; then Arrived runs.
/// </summary>
internal sealed record Drive(SceneActorUnit Carrier, long Region, Func<Task> Arrived, int Generation);

/// <summary>
/// Mode-specific hooks for special dungeon runs (Guild Challenge, Dracula's Lair) so <see cref="DungeonService"/>
/// and <see cref="DungeonService.Attempt"/> stay free of feature-specific fields.
/// </summary>
internal interface IDungeonMode
{
    bool SuppressesStandardKillObligation => false;
    bool WaitsForManualStart => false;
    bool SuppressesDungeonReturn => false;
    bool ClearsSceneActorsOnSettle => false;
    int TrackerStep(DungeonService.Attempt attempt) => attempt.Settled ? TaskService.RunOver : attempt.Wave;
    void PopulateSnapshot(DungeonService.Attempt attempt, DungeonBaseInfoNotify snapshot) { }
    void PopulateWaveEvent(DungeonService.Attempt attempt, DungeonEventNotify change) { }
    Task OnWaveSpawnedAsync(DungeonService.Attempt attempt) => Task.CompletedTask;
    Task<bool> TryHandleClientEventAsync(GameSession session, ClientDungeonEvent req) => Task.FromResult(false);
    Task OnPlayerLeftAsync(DungeonService.Attempt attempt, GameSession session) => Task.CompletedTask;
    /// <summary>A member ended a story (84011 or 84012, also on Skip).</summary>
    Task OnPlotEndedAsync(DungeonService.Attempt attempt, GameSession session, long plot) => Task.CompletedTask;
    /// <summary>A member finished loading the room (once per room).</summary>
    Task OnLoadedAsync(DungeonService.Attempt attempt, GameSession session) => Task.CompletedTask;
    Task SettleAsync(DungeonService.Attempt attempt, bool won);
    int InteractionError(DungeonService.Attempt attempt, GameSession session, int npcId) => 0;
    Task OnInteractedAsync(DungeonService.Attempt attempt, GameSession session, int npcId) => Task.CompletedTask;
    /// <summary>An Ilmata stage played over several scenes keeps its state here, across its rooms.</summary>
    WhaleRun? Whale => null;
    /// <summary>The run went on in <paramref name="to"/>, a room of another scene of its play group.</summary>
    void OnMoved(DungeonService.Attempt to) { }
}
