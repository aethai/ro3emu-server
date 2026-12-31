using Google.Protobuf;
using System.Globalization;
using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game.Ownership;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Field MVP bosses. One cycle per active public line and MVPConfig row (cfg_id): BORN → (killed) REBORN with
/// state_time = death ms → BORN again after _iRefreshTime (3600 s). Line 1 phase/history and latest death across lines
/// are persisted; extra-line cycles expire with their runtime (inferred policy). The boss is an
/// ordinary monster entity (NPCConfig subtype 4) spawned at a random monster point of its map (the client data has no
/// MVP spawn point, §1.2, inferred). Messages: 43009 brief list, 43011 daily counters, 43012 battle report, 43013 death,
/// 43014 personal result, 43008 pre-respawn notice; marquees 603 / 604. 43010 MVP_CLIENT_AWARD_DROP_NTF is not sent: its
/// client handler only reads drop_id and shows nothing (LC_DAL_MVP.lua _proessGetAwardDropNtf). Rewards per kill (§4.2): First strike, Final
/// blow, Ranking (top 10 parties), Participation, one Rare winner, each gated by the shared daily counters (reset 05:00)
/// and rolled through MultiverseGroup → AwardConfig → DropPool. The score is MVPScoreConfig by rank in damage dealt /
/// taken / healing minus deaths (formula inferred, §4.3), team scores decayed by members out of reward counts. Boss
/// skills the client data settles (summons, ground fields, Frenzy, born and out-of-combat buffs): MvpService.Skills.cs.
/// </summary>
public sealed partial class MvpService : IShardTicker
{
    public const uint PreNotice = 43008, BriefInfo = 43009, AwardNum = 43011, ReportRank = 43012, DeadNotify = 43013, ResultNtf = 43014;
    private const uint SystemBroadcast = 1022;

    /// <summary>After a committed kill settlement, once per online participant (achievement 103011). Runs under the
    /// settlement's owner scope: listeners post their own work.</summary>
    public SyncHook<GameSession> ParticipantSettled { get; } = new("MvpService.ParticipantSettled");
    private const int RefreshMessage = 603, DieMessage = 604; // PublicParamConfig.MVPRefreshMessage / MVPDieMessage
    private const int TeamCap = 3, JoinCap = 5, FirstCap = 3, EndCap = 3; // TeamAwardNum / PartAwardNum / FirstDamageAward / LastDamage
    private const int RankedTeams = 10;                                     // TeamAwardLeaderboardLimit
    private const long NoticeBeforeMs = 120_000;                            // RefreshUIShowTime

    private sealed record Def(int CfgId, int NpcId, long MapId, int Level, long RefreshMs, long First, long Last, long Team, long Part, long Rare, int RareChance);

    private sealed class Stat
    {
        public long Attack, BeAttack, Dead;
        public long Cure { get; set; } // Healing Volume: effective skill healing of a player in this MVP's fight (OnHealed)
        public long TeamId, Leader;
    }

    private sealed class State
    {
        public required Def Def;
        public required RuntimeMapKey Runtime;
        public bool Retired;
        public int Pending;
        public readonly List<(TimeSpan Due, Func<Task> Work, MonsterUnit? Actor)> Deadlines = [];
        public readonly TaskCompletionSource Quiesced = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public MVP_STATE Phase = MVP_STATE.Born;
        public long StateTimeMs;
        public MonsterUnit? Unit;
        public bool Noticed;
        public bool Spawning;
        public bool Transitioning;
        public long FirstPlayer;
        public readonly Dictionary<long, Stat> Stats = [];
        public readonly List<long> DeadMs = [];
        public readonly Dictionary<(long Version, MVPRankType Tp), MVPReportRankInfo> Reports = [];
        public long NextCastMs;
        public bool SkillsStopped;
        public long LastFightMs;
        public bool UnFightApplied;
        public readonly Dictionary<int, long> SkillReadyMs = [];
        public readonly List<MonsterUnit> Minions = [];
        public readonly List<MvpFieldUnit> Fields = [];
    }

    private readonly GameData _data;
    private readonly TestingSwitches _testing;
    private readonly AccountStore _accounts;
    private readonly MonsterService _monsters;
    private readonly WorldData _worldData;
    private readonly CharacterService _character;
    private readonly RewardService _rewards;
    private readonly TaskService _tasks;
    private readonly TeamService _teams;
    private readonly SessionRegistry _sessions;
    private readonly ILogger<MvpService> _log;
    private readonly World _world;
    private readonly GameLoop _loop;
    private readonly CombatService _combat;
    private readonly BuffService _buffs;
    private readonly Random _random = Random.Shared; // thread-safe: map loops roll on their own threads (E2)
    private const int LordsMane = 1009015;

    /// <summary>(inferred) Chance in percent that an MVP kill drops a Lord's Mane (ServerOptions.LordsManePercent).</summary>
    internal int LordsManePercent { get; set; } = 10;
    private Dictionary<int, State>? _states;
    /// <summary>Last death per MVP over all its lines: a monotone maximum each line's loop raises (stage E1.5).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, long> _lastDeath = [];
    private void RaiseLastDeath(int cfg, long deathMs) => _lastDeath.AddOrUpdate(cfg, deathMs, (_, old) => Math.Max(old, deathMs));

    /// <summary>
    /// One boss line's keys, on that line's map loop (stage E1.5): its settlements and GM mutations exclude each other;
    /// the catalog row (<c>mvp_state</c>) is line 1's. The cooldown row every line raises is a commutative maximum
    /// (MvpWritePlan Deadline) and needs no key.
    /// </summary>
    private static ReservationKey LineKey(State st) => ReservationKey.MapEntity("mvp_line",
        FormattableString.Invariant($"{st.Def.CfgId}/{st.Runtime.LineNumber}"), st.Runtime.WorldScene);
    private static ReservationKey StateKey(State st) =>
        ReservationKey.MapEntity("mvp_state", st.Def.CfgId.ToString(CultureInfo.InvariantCulture), st.Runtime.WorldScene);
    private static ReservationKey SettlementKey(State st, string source) => ReservationKey.MapEntity("mvp_settlement", source, st.Runtime.WorldScene);
    private sealed class PreparedKill
    {
        public required State State;
        public required MvpObligationRow[] Obligations;
        public required string KillerName;
        public bool Finalizing;
        public bool DeathBroadcastSent;
        public bool DeliveryAttempted;
        public bool DeadNoticeSent;
    }
    private sealed class UnknownKill
    {
        public required State State;
        public required string Source;
        public required GameSession Killer;
        public required Role? KillerRole;
        public required AttachmentLease? KillerAttachment;
        public required long KillerSceneGeneration;
        public required long KillerWorldScene;
        public required string KillerName;
        public required long BeforeHp;
        public bool Resolving;
    }

    /// <summary>
    /// One loop's MVPs (stage E1.3 of the loop split): the field MVPs of line 1 on its maps, the states of its open lines,
    /// and the kills of their bosses still settling. The loop steps only these; the catalog of line 1 (<c>_states</c>,
    /// 43009/43012) and the cooldowns (<c>_lastDeath</c>) stay shared.
    /// </summary>
    private sealed class LoopMvps
    {
        public readonly List<State> Field = [];
        public readonly Dictionary<RuntimeMapKey, Dictionary<int, State>> Lines = [];
        public readonly Dictionary<MonsterUnit, PreparedKill> PreparedKills = [];
        public readonly Dictionary<MonsterUnit, (long RoleId, long Damage, long PreviousFirst, bool NewStat)> UnpublishedLethalHits = [];
        public readonly Dictionary<MonsterUnit, UnknownKill> UnknownKills = [];
        public readonly List<State> Pass = [];
        /// <summary>Time since the loop's last one-second check (kept per loop: each loop runs its own).</summary>
        public TimeSpan SinceCheck;

        /// <summary>The loop's states, field MVPs first, without an iterator per call.</summary>
        public void CopyStatesTo(List<State> into)
        {
            into.AddRange(Field);
            if (Lines.Count > 0) foreach (var line in Lines.Values) into.AddRange(line.Values);
        }
    }

    private readonly ShardLocal<LoopMvps> _loops;

    /// <summary>The MVPs of the loop that runs <paramref name="worldScene"/> (an access from another loop is counted).</summary>
    private LoopMvps LoopOf(long worldScene) => _loops.ForMap(worldScene);
    internal Func<string, Task>? BeforeSettlementProbeForTest { get; set; }
    internal Func<string, Task>? AfterSettlementCommitForTest { get; set; }
    internal Func<string, Task>? BeforeRetainedPublicationForTest { get; set; }

    private readonly RoleObligations<MvpObligationRow> _awardObligations;

    public MvpService(GameData data, AccountStore accounts, MonsterService monsters, WorldData worldData, CharacterService character,
        RewardService rewards, TaskService tasks, TeamService teams, CombatService combat, BuffService buffs, SessionRegistry sessions,
        World world, GameLoop loop, SceneService scene, PublicLineManager lines, ILogger<MvpService> log,
        TestingSwitches testing)
    {
        this._testing = testing;
        this._buffs = buffs;
        this._data = data;
        this._accounts = accounts;
        this._monsters = monsters;
        // Every monster carries its NPCConfig _kBornEventBuff from birth, not only the field MVPs (the MVPs' 900801 /
        // 900901 control immunity also stands on dungeon and story bosses).
        monsters.Born.Subscribe(ApplyBornBuffsAsync);
        this._worldData = worldData;
        this._character = character;
        this._rewards = rewards;
        this._tasks = tasks;
        this._teams = teams;
        this._sessions = sessions;
        this._log = log;
        this._world = world;
        this._loop = loop;
        _loops = new(loop, () => new LoopMvps());
        this._combat = combat;
        // No tick retry (as before the shared component): an undelivered award waits for the next kill's delivery
        // pass or the next login, and a refused delivery stops that pass.
        _awardObligations = new RoleObligations<MvpObligationRow>("MVP award", accounts, loop, loop.Time,
            sessions.ByRole, s => s.Progress != null, PayAsync,
            ObligationRetry.NextRecovery, log);
        combat.EventDamageRecorded.Subscribe((s, m, damage) => { OnDealt(s, m, damage); return Task.CompletedTask; });
        combat.Taken.Subscribe(OnTaken);
        combat.HealedRecipient.Subscribe(OnHealed);
        combat.BeforeLethalPublication.Subscribe(PrepareKilledAsync);
        combat.AfterLethalPublication.Subscribe(FinalizePreparedAsync);
        combat.LethalHitRolledBack.Subscribe(RollbackUnpublishedLethal);
        combat.Killed.Subscribe(OnKilledAsync);
        combat.IncomingDamageAdjusters.Subscribe((m, _, _, damage) => Task.FromResult(FrenzyDealt(m, damage)));
        combat.DamageAdjusters.Subscribe((_, m, _, _, damage) => FrenzyTaken(m, damage));
        scene.PublicLineOpened.Subscribe(ActivateLine);
        lines.HasPendingWork.Subscribe(HasPendingWork);
        lines.Retiring.Subscribe(RetireLineAsync, order: PublicLineManager.RetireOrderMvp);
    }

    // ---- client requests ----

    /// <summary>43009: all MVPs every time (the client replaces per cfg_id); REBORN carries the death time (+3600 s client-side).</summary>
    public Task BriefAsync(GameSession s)
    {
        var rsp = new MVPBriefInfoRsp { Result = 0 };
        foreach (var original in States().Values.OrderBy(x => x.Def.CfgId))
        {
            var st = original;
            if (s.RuntimeMap.Kind == RuntimeMapKind.PublicLine && s.LineNumber > 1 && s.SceneEntry == st.Def.MapId
                && LoopOf(s.RuntimeMap.WorldScene).Lines.TryGetValue(s.RuntimeMap, out var line)
                && line.TryGetValue(st.Def.CfgId, out var local)) st = local;
            rsp.Infos.Add(new MVPBriefInfo { CfgId = st.Def.CfgId, State = st.Phase, StateTime = st.StateTimeMs, Level = st.Def.Level });
        }
        return s.SendGameAsync(BriefInfo, rsp);
    }

    /// <summary>43011: today's used reward counts (shared by all MVPs).</summary>
    public async Task AwardNumAsync(GameSession s)
    {
        long role = s.Role!.Id;
        using var scope = _loop.Owners is { } owners
            ? await owners.EnterAsync("mvp/daily-counter", ReservationKey.Role(role)) : null;
        var (info, reset) = await LoadCountersAsync(role);
        if (reset)
        {
            var builder = new RoleItemPlanBuilder(_accounts);
            AddCounterWrites(builder, info);
            await builder.CommitAsync(_accounts, "mvp/daily-counter-reset");
        }
        // Testing UnlimitedRewards (TEST AID, not original): nothing is counted, so nothing shows as used.
        if (_testing.UnlimitedRewards) info = UnlimitedView(info);
        await s.SendGameAsync(AwardNum, new MVPAwardNumRsp { Result = 0, Info = info });
    }

    /// <summary>43012: one tab of a stored battle report (version = the kill's dead_ms; 0 = latest); no info = "No Records".</summary>
    public Task ReportAsync(GameSession s, MVPReportRankReq req)
    {
        var rsp = new MVPReportRankRsp { Result = 0 };
        if (States().TryGetValue((int)req.CfgId, out var st))
        {
            if (s.RuntimeMap.Kind == RuntimeMapKind.PublicLine && s.LineNumber > 1 && s.SceneEntry == st.Def.MapId
                && LoopOf(s.RuntimeMap.WorldScene).Lines.TryGetValue(s.RuntimeMap, out var line)
                && line.TryGetValue(st.Def.CfgId, out var local)) st = local;
            rsp.VersionList.Add(st.DeadMs.AsEnumerable().Reverse());
            long version = req.ReportVersion != 0 ? req.ReportVersion : st.DeadMs.LastOrDefault();
            if (st.Reports.TryGetValue((version, req.Tp), out var info)) rsp.Info = info;
        }
        return s.SendGameAsync(ReportRank, rsp);
    }

    // ---- GM ----

    /// <summary>GM: list, "spawn &lt;cfg&gt;" (respawn now), "where &lt;cfg&gt;" (map and position), "weaken &lt;cfg&gt;" (1 HP, for tests).</summary>
    public async Task<string> GmAsync(string[] args)
    {
        var states = States();
        if (args.Length >= 3 && int.TryParse(args[2], out var line) && line > 1)
        {
            var candidate = states.GetValueOrDefault(int.TryParse(args[1], out var selected) ? selected : 0);
            if (candidate != null && LineStates(RuntimeMapKey.Public(candidate.Def.MapId, line)) is { } local) states = local;
        }
        if (args.Length >= 2 && int.TryParse(args[1], out int cfg) && states.TryGetValue(cfg, out var st))
        {
            // A GM mutation cannot race an unpublished settlement. Spawn also declares the
            // state row that SaveStateAsync writes inside this same admitted operation.
            ReservationKey[] mutationKeys = args[0] is "spawn" or "weaken"
                ? args[0] == "spawn" && st.Runtime.LineNumber == 1 ? [LineKey(st), StateKey(st)] : [LineKey(st)]
                : [];
            using var mutation = mutationKeys.Length > 0 && _loop.Owners is { } owners
                ? await owners.EnterAsync("mvp/gm", mutationKeys) : null;
            switch (args[0])
            {
                case "spawn":
                    if (st.Unit is { Dead: false }) return $"MVP {cfg} is alive on {st.Def.MapId}.";
                    await SaveStateAsync(st, MVP_STATE.Born, _loop.NowMs);
                    return $"MVP {cfg} {NpcName(st.Def.NpcId)} respawns on {st.Def.MapId} {_data.MapName(st.Def.MapId)}.";
                case "weaken":
                    if (st.Unit is not { Dead: false } w) return $"MVP {cfg} is not alive.";
                    if (w.Hp <= 0 || st.Phase != MVP_STATE.Born || Settling(w))
                        return $"MVP {cfg} is settling its death.";
                    w.Hp = 1;
                    return $"MVP {cfg} has 1 HP.";
                case "where":
                    return st.Unit is { } u ? FormattableString.Invariant($"{st.Def.MapId} {u.X:0.0} {u.Z:0.0}") : $"MVP {cfg} is not alive ({st.Phase}).";
            }
        }
        return string.Join("; ", states.Values.OrderBy(x => x.Def.CfgId).Select(x =>
            $"{x.Def.CfgId} {NpcName(x.Def.NpcId)} @{x.Def.MapId} {x.Phase}{(x.Phase == MVP_STATE.Reborn ? $" in {(x.StateTimeMs + x.Def.RefreshMs - _loop.NowMs) / 60000} min" : "")}"));
    }

    // ---- life cycle ----

    /// <summary>One boss cycle for each MVP configured on this active public line (inferred).</summary>
    public void ActivateLine(RuntimeMapKey runtime)
    {
        if (runtime.Kind != RuntimeMapKind.PublicLine || runtime.Id == 1) return;
        var lines = LoopOf(runtime.WorldScene).Lines;
        if (lines.ContainsKey(runtime)) return;
        var states = new Dictionary<int, State>();
        long now = _loop.NowMs;
        foreach (var basis in States().Values.Where(s => s.Def.MapId == runtime.SceneEntry))
        {
            long death = Math.Max(_lastDeath.GetValueOrDefault(basis.Def.CfgId),
                basis.Phase == MVP_STATE.Reborn ? basis.StateTimeMs : 0);
            states[basis.Def.CfgId] = new State
            {
                Def = basis.Def, Runtime = runtime,
                Phase = death > 0 && now < death + basis.Def.RefreshMs ? MVP_STATE.Reborn : MVP_STATE.Born,
                StateTimeMs = death > 0 && now < death + basis.Def.RefreshMs ? death : now,
            };
        }
        lines[runtime] = states;
    }

    public bool HasPendingWork(RuntimeMapKey runtime) => LoopOf(runtime.WorldScene).Lines.TryGetValue(runtime, out var states)
        && states.Values.Any(s => s.Pending > 0 || s.Deadlines.Count > 0);

    /// <summary>Fence MVP callbacks; MonsterService removes the owned boss/minions immediately afterwards.</summary>
    public async Task RetireLineAsync(RuntimeMapKey runtime)
    {
        var mvps = LoopOf(runtime.WorldScene);
        if (!mvps.Lines.Remove(runtime, out var states)) return;
        foreach (var key in mvps.PreparedKills.Where(kv => states.ContainsValue(kv.Value.State)).Select(kv => kv.Key).ToArray())
            mvps.PreparedKills.Remove(key);
        foreach (var key in mvps.UnknownKills.Where(kv => states.ContainsValue(kv.Value.State)).Select(kv => kv.Key).ToArray())
            mvps.UnknownKills.Remove(key);
        foreach (var key in mvps.UnpublishedLethalHits.Where(kv => states.Values.Any(s => s.Unit == kv.Key)).Select(kv => kv.Key).ToArray())
            mvps.UnpublishedLethalHits.Remove(key);
        foreach (var st in states.Values) { st.Retired = true; st.Deadlines.Clear(); }
        await Task.WhenAll(states.Values.Where(s => s.Pending > 0).Select(s => s.Quiesced.Task));
        foreach (var st in states.Values)
        {
            st.Unit = null;
            st.Minions.Clear();
            foreach (var field in st.Fields.ToList()) await RemoveFieldAsync(st, field);
            st.Stats.Clear();
        }
    }

    private static void EndPending(State st)
    {
        if (--st.Pending == 0 && st.Retired) st.Quiesced.TrySetResult();
    }

    private void Schedule(State st, TimeSpan delay, Func<Task> work, MonsterUnit? actor = null)
    {
        if (!st.Retired) st.Deadlines.Add((_loop.Now + delay, work, actor));
    }

    private async Task RunDeadlineAsync(State st, Func<Task> work)
    {
        try { if (!st.Retired) await work(); }
        catch (Exception e) { _log.LogError(e, "MVP deadline failed for {Cfg} on {Runtime}", st.Def.CfgId, st.Runtime); }
        finally { EndPending(st); }
    }

    public TimeSpan Interval => TimeSpan.Zero;

    /// <summary>Load the field catalog and its static inputs before the first tick. Spawning, skills and respawn
    /// checks still run on the map's own loop at their normal deadlines.</summary>
    internal void PreloadFieldMaps(CancellationToken cancellationToken)
    {
        foreach (var state in States().Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_worldData.Map(state.Def.MapId) != null) _monsters.Template(state.Def.NpcId);
        }
    }

    public void Tick(GameTime time)
    {
        States(); // the field MVPs are filed on the loops of their maps when first loaded
        _loop.TickShards(this, time);
    }

    /// <summary>Each loop steps the MVPs of its own maps: their deadlines on every tick; once a second the kills left
    /// settling, the spawns, boss skills, notices and respawns.</summary>
    public void Tick(GameTime time, ShardView shard)
    {
        var mvps = _loops[shard.Shard];
        mvps.SinceCheck += time.Delta;
        bool check = mvps.SinceCheck >= TimeSpan.FromSeconds(1);
        if (check) mvps.SinceCheck = TimeSpan.Zero;
        var pass = mvps.Pass;
        pass.Clear();
        mvps.CopyStatesTo(pass);
        try
        {
            RunDeadlines(pass, time.Now);
            if (check)
            {
                ResumeSettlingKills(mvps);
                CheckStates(pass, _loop.NowMs);
            }
        }
        finally { pass.Clear(); }
    }

    private void RunDeadlines(List<State> states, TimeSpan now)
    {
        foreach (var st in states)
        {
            if (st.Retired || st.Deadlines.Count == 0) continue;
            var due = st.Deadlines.Where(d => d.Due <= now).ToArray();
            st.Deadlines.RemoveAll(d => d.Due <= now);
            foreach (var deadline in due)
            {
                st.Pending++;
                _loop.TrackRuntimeDetached(st.Runtime.WorldScene, "MVP deadline", () => RunDeadlineAsync(st, deadline.Work));
            }
        }
    }

    /// <summary>A kill whose publication stopped half way: a committed one is finished, an uncertain one resolved.</summary>
    private void ResumeSettlingKills(LoopMvps mvps)
    {
        if (mvps.PreparedKills.Count > 0)
            foreach (var (monster, prepared) in mvps.PreparedKills.ToArray())
                if (monster.Dead && !prepared.State.Retired && !prepared.Finalizing)
                    _loop.TrackRuntimeDetached(monster.WorldScene, "MVP finalize committed death", () => FinalizePreparedAsync(monster));
        if (mvps.UnknownKills.Count > 0)
            foreach (var (monster, unknown) in mvps.UnknownKills.ToArray())
                if (!unknown.Resolving && !unknown.State.Retired)
                {
                    unknown.Resolving = true;
                    _loop.TrackRuntimeDetached(monster.WorldScene, "MVP resolve uncertain death", () => ResolveUnknownDeathAsync(monster, unknown));
                }
    }

    private void CheckStates(List<State> states, long now)
    {
        foreach (var st in states)
        {
            if (st.Retired) continue;
            if (st.Phase == MVP_STATE.Born && st.Unit == null && !st.Spawning) _loop.TrackRuntimeDetached(st.Runtime.WorldScene, "MVP spawn", () => SpawnAsync(st));
            else if (st.Phase == MVP_STATE.Born && st.Unit is { Dead: false, Hp: > 0 } boss
                && !Settling(boss)) TickBossSkills(st, boss, now);
            else if (st.Phase == MVP_STATE.Reborn)
            {
                long respawn = st.StateTimeMs + st.Def.RefreshMs;
                if (!st.Noticed && now >= respawn - NoticeBeforeMs)
                {
                    st.Noticed = true;
                    foreach (var p in _world.PlayersIn(st.Runtime.WorldScene).Where(p => p.Role != null))
                        _loop.PostOwned(p, () => p.SendGameAsync(PreNotice, new MVPP2SNotice { CfgId = st.Def.CfgId, SceneId = st.Def.MapId }), "MVP notice");
                }
                // The event source may be durable while reward settlement has restored an unpublished
                // boss to 1 HP. Do not replace that actor until both barriers publish it.
                if (now >= respawn && !st.Transitioning && st.Unit is not { Dead: false })
                {
                    st.Transitioning = true;
                    _loop.TrackRuntimeDetached(st.Runtime.WorldScene, "MVP respawn", async () =>
                    {
                        try { await SaveStateAsync(st, MVP_STATE.Born, _loop.NowMs, onlyIfReborn: true); }
                        finally { st.Transitioning = false; }
                    });
                }
            }
        }
    }

    private async Task SpawnAsync(State st)
    {
        if (st.Retired || _worldData.Map(st.Def.MapId) is not { } map) return;
        st.Spawning = true;
        st.Pending++;
        try
        {
            await SpawnCoreAsync(st, map);
        }
        finally
        {
            st.Spawning = false;
            EndPending(st);
        }
    }

    private async Task SpawnCoreAsync(State st, MapWorld map)
    {
        var points = map.SpawnGroups.SelectMany(g => g.Points).ToList();
        var at = points.Count > 0 ? points[_random.Next(points.Count)] is var p ? new MapPoint(p.X, p.Y, p.Z, p.Face) : default
            : map.Born ?? default;
        st.Unit = await _monsters.SpawnSingleAsync(st.Runtime, st.Def.NpcId, at);
        if (st.Unit != null) st.Unit.SpecialsOwnedByMvp = true; // TickBossSkills paces all of its specials
        if (st.Retired) { st.Unit = null; return; }
        if (st.Unit == null) return;
        st.Stats.Clear();
        st.FirstPlayer = 0;
        st.Noticed = false;
        st.SkillReadyMs.Clear();
        st.NextCastMs = st.LastFightMs = 0;
        st.UnFightApplied = false;
        _log.LogInformation("MVP {Cfg} ({Npc} {Name}) spawned on {Map} at {X:F0},{Z:F0}", st.Def.CfgId, st.Def.NpcId, NpcName(st.Def.NpcId), st.Def.MapId, st.Unit.X, st.Unit.Z);
        await BroadcastAsync(st.Runtime, RefreshMessage, NpcName(st.Def.NpcId), _data.MapName(st.Def.MapId));
    }

    internal void StopSummonsAfterObservationForTest(MonsterUnit boss)
    {
        if (Owner(boss) is { } st) st.SkillsStopped = true;
    }

    private void OnDealt(GameSession s, MonsterUnit m, long damage)
    {
        // A committed MVP source may await the separate ordinary-kill reward barrier.
        // A retry of that same actor must not count another event hit or reroll its outcome.
        if (Owner(m) is not { } st || Settling(m) || s.Role is not { } role) return;
        bool newStat = !st.Stats.ContainsKey(role.Id);
        long previousFirst = st.FirstPlayer;
        var stat = StatOf(st, role.Id);
        stat.Attack += damage;
        // First strike: the first attacker; lost when the owner logs out or leaves the map (rules text 10960000072).
        if (st.FirstPlayer == 0 || _sessions.ByRole(st.FirstPlayer) is not { } owner
            || owner.WorldScene != st.Runtime.WorldScene)
            st.FirstPlayer = role.Id;
        if (m.Hp == 0) LoopOf(m.WorldScene).UnpublishedLethalHits[m] = (role.Id, damage, previousFirst, newStat);
    }

    private void OnTaken(MonsterUnit m, GameSession p, long damage, bool lethal)
    {
        if (Owner(m) is not { } st || p.Role is not { } role) return;
        var stat = StatOf(st, role.Id);
        stat.BeAttack += damage;
        if (lethal) stat.Dead++;
    }

    /// <summary>
    /// Healing Volume (rules text 26045, the Healing tab): effective healing, as the dungeon statistics count it
    /// (CombatService.Healed: skills and guardian pets, not potions or regeneration), of a player this MVP is fighting
    /// (in its threat table, as healing draws its hatred: MonsterService.AddHealHatred). Which heals count is inferred.
    /// </summary>
    private void OnHealed(GameSession healer, GameSession recipient, long actual)
    {
        // Field MVPs live on public lines only: a heal anywhere else looks nothing up.
        if (actual <= 0 || healer.Role is not { } role || recipient.Role == null || recipient.WorldScene != healer.WorldScene
            || healer.RuntimeMap.Kind != RuntimeMapKind.PublicLine) return;
        var mvps = LoopOf(healer.WorldScene);
        foreach (var st in mvps.Field) Credit(st);
        if (mvps.Lines.TryGetValue(healer.RuntimeMap, out var line))
            foreach (var st in line.Values) Credit(st);

        void Credit(State st)
        {
            if (!st.Retired && st.Unit is { Dead: false, Hp: > 0 } boss && boss.WorldScene == healer.WorldScene
                && boss.ThreatTable.ContainsKey(recipient) && !Settling(boss))
                StatOf(st, role.Id).Cure += actual;
        }
    }

    private void RollbackUnpublishedLethal(MonsterUnit m)
    {
        if (!m.SpecialsOwnedByMvp || !LoopOf(m.WorldScene).UnpublishedLethalHits.Remove(m, out var hit) || Owner(m) is not { } st
            || !st.Stats.TryGetValue(hit.RoleId, out var stat)) return;
        stat.Attack -= hit.Damage;
        st.FirstPlayer = hit.PreviousFirst;
        if (hit.NewStat && stat.Attack == 0 && stat.BeAttack == 0 && stat.Cure == 0 && stat.Dead == 0)
            st.Stats.Remove(hit.RoleId);
    }

    /// <summary>Durably freeze the MVP source, participants, allowances and resolved rewards before lethal packets.</summary>
    private async Task PrepareKilledAsync(GameSession killer, MonsterUnit m, long beforeHp)
    {
        // These identify the cast that earned the kill, before SettleAsync can await another role
        // or a writer. The same role id on a later attachment is a different caster.
        var killerRole = killer.Role;
        var killerAttachment = killer.Attachment;
        long killerSceneGeneration = killer.SceneGeneration, killerWorldScene = killer.WorldScene;
        if (Owner(m) is not { } st) return;
        var mvps = LoopOf(m.WorldScene);
        if (mvps.PreparedKills.ContainsKey(m)) return;
        if (mvps.UnknownKills.ContainsKey(m)) throw new EventSettlementOutcomeUnknownException(
            "MVP settlement source is awaiting resolution.", new InvalidOperationException("Frozen source is unresolved."));
        long now = _loop.NowMs;
        string parentSource = $"mvp/kill/{st.Def.CfgId}/{st.Runtime.LineNumber}/{m.Uid}/{now}";
        string killerName = killerRole?.Name ?? "";
        st.Pending++;
        try
        {
            var obligations = await SettleAsync(st, killerRole?.Id ?? 0, now, parentSource);
            if (AfterSettlementCommitForTest is { } afterCommit) await afterCommit(parentSource);
            mvps.PreparedKills.Add(m, new PreparedKill { State = st, Obligations = obligations, KillerName = killerName });
            mvps.UnpublishedLethalHits.Remove(m);
        }
        catch (Exception failure)
        {
            // A writer/apply acknowledgement can fail after commit. The source row is in that same
            // transaction, so its presence proves that the frozen obligations must be published,
            // without running the award resolver again.
            MvpSettlementSnapshot? committed;
            try { committed = await ProbeSettlementAsync(parentSource); }
            catch (Exception probeFailure)
            {
                mvps.UnknownKills[m] = new UnknownKill
                {
                    State = st, Source = parentSource, Killer = killer, KillerRole = killerRole,
                    KillerAttachment = killerAttachment, KillerSceneGeneration = killerSceneGeneration,
                    KillerWorldScene = killerWorldScene,
                    KillerName = killerName, BeforeHp = beforeHp,
                };
                _log.LogError(probeFailure, "MVP {Cfg} source probe failed; retaining frozen source {Source}", st.Def.CfgId, parentSource);
                throw new EventSettlementOutcomeUnknownException("MVP settlement outcome is unresolved.",
                    new AggregateException(failure, probeFailure));
            }
            if (committed != null)
            {
                AdoptCommittedSettlement(m, st, committed, killerName);
                _log.LogWarning(failure, "MVP {Cfg} settlement source committed; publishing frozen result after apply fault", st.Def.CfgId);
                return;
            }
            throw new EventSettlementRolledBackException("MVP settlement did not commit.", failure);
        }
        finally { EndPending(st); }
    }

    private void AdoptCommittedSettlement(MonsterUnit m, State st, MvpSettlementSnapshot committed, string killerName)
    {
        st.Phase = MVP_STATE.Reborn;
        st.StateTimeMs = committed.DeathMs;
        if (!st.DeadMs.Contains(committed.DeathMs))
        {
            st.DeadMs.Add(committed.DeathMs);
            if (st.DeadMs.Count > 20) st.DeadMs.RemoveAt(0);
        }
        RaiseLastDeath(st.Def.CfgId, committed.DeathMs);
        var mvps = LoopOf(m.WorldScene);
        if (!mvps.PreparedKills.ContainsKey(m))
            mvps.PreparedKills[m] = new PreparedKill { State = st, Obligations = committed.Obligations, KillerName = killerName };
        mvps.UnpublishedLethalHits.Remove(m);
    }

    private async Task<MvpSettlementSnapshot?> ProbeSettlementAsync(string source)
    {
        if (BeforeSettlementProbeForTest is { } before) await before(source);
        return await _accounts.ReadAsync<MvpSettlementSnapshot?>(new MvpSettlementProbeReadPlan(source));
    }

    private async Task ResolveUnknownDeathAsync(MonsterUnit m, UnknownKill unknown)
    {
        var st = unknown.State;
        var unknownKills = LoopOf(m.WorldScene).UnknownKills;
        st.Pending++;
        try
        {
            var keys = new List<ReservationKey> { LineKey(st), SettlementKey(st, unknown.Source) };
            if (st.Runtime.LineNumber == 1) keys.Add(StateKey(st));
            using (var scope = _loop.Owners is { } owners
                ? await owners.EnterAsync("mvp/resolve-uncertain", [.. keys]) : null)
            {
                var committed = await ProbeSettlementAsync(unknown.Source);
                if (!unknownKills.TryGetValue(m, out var current) || !ReferenceEquals(current, unknown) || st.Retired) return;
                if (committed == null)
                {
                    _combat.RestoreUnpublishedLethalHit(m, unknown.BeforeHp);
                    unknownKills.Remove(m);
                    return;
                }
                AdoptCommittedSettlement(m, st, committed, unknown.KillerName);
            }
            await _combat.CommitRetainedLethalRewardAsync(unknown.Killer, unknown.KillerRole,
                unknown.KillerAttachment, unknown.KillerSceneGeneration, unknown.KillerWorldScene, m, unknown.BeforeHp);
            if (BeforeRetainedPublicationForTest is { } beforePublication) await beforePublication(unknown.Source);
            await _combat.PublishRetainedLethalHitAsync(unknown.Killer, unknown.KillerRole,
                unknown.KillerAttachment, unknown.KillerSceneGeneration, unknown.KillerWorldScene, m);
            unknownKills.Remove(m);
        }
        catch (Exception error)
        {
            if (m.Dead) unknownKills.Remove(m);
            _log.LogError(error, "MVP frozen source {Source} recovery remains pending", unknown.Source);
        }
        finally { unknown.Resolving = false; EndPending(st); }
    }

    private Task OnKilledAsync(GameSession killer, MonsterUnit m) => FinalizePreparedAsync(m);

    private async Task FinalizePreparedAsync(MonsterUnit m)
    {
        if (!m.SpecialsOwnedByMvp) return; // every monster's death comes here; only an MVP boss has a settlement
        var preparedKills = LoopOf(m.WorldScene).PreparedKills;
        if (!preparedKills.TryGetValue(m, out var prepared))
        {
            if (Owner(m) != null) throw new InvalidOperationException("MVP death was published without a frozen settlement.");
            return;
        }
        if (prepared.Finalizing) return;
        prepared.Finalizing = true;
        var st = prepared.State;
        st.Pending++;
        try
        {
            st.Unit = null;
            st.Deadlines.RemoveAll(d => d.Actor == m);
            await ClearAddsAsync(st);
            if (!prepared.DeathBroadcastSent)
            {
                await BroadcastAsync(st.Runtime, DieMessage, NpcName(st.Def.NpcId), prepared.KillerName);
                prepared.DeathBroadcastSent = true;
            }
            if (!prepared.DeliveryAttempted)
            {
                await RoleFanout.EachAsync(prepared.Obligations.Select(row => _sessions.ByRole(row.PlayerId))
                    .Where(s => s != null).Cast<GameSession>(), TryDeliverPendingAsync);
                prepared.DeliveryAttempted = true; // offline/refused roles recover their durable obligation on login
            }
            if (!prepared.DeadNoticeSent)
            {
                await RoleFanout.EachAsync(_world.PlayersIn(st.Runtime.WorldScene).Where(p => p.Role != null),
                    p => p.SendGameAsync(DeadNotify, new MVPDeadNotify { CfgId = st.Def.CfgId }));
                prepared.DeadNoticeSent = true;
            }
            _log.LogInformation("MVP {Cfg} killed by {Name}; {Count} participant(s)", st.Def.CfgId, prepared.KillerName, st.Stats.Count);
            preparedKills.Remove(m);
        }
        finally { prepared.Finalizing = false; EndPending(st); }
    }

    // ---- settlement ----

    private async Task<MvpObligationRow[]> SettleAsync(State st, long killer, long deadMs, string parentSource)
    {
        var awards = st.Stats.Keys.ToDictionary(id => id, _ => new List<MVPPlayerAwardItem>());
        // Only the participants still on the MVP's map at its death are rewarded: st.Stats lives until the respawn, so a
        // player who hit it and left (or logged out) is still listed (reported by Maximus7134).
        long scene = st.Runtime.WorldScene;
        var online = _sessions.All().Where(s => s.Role != null && s.Progress != null && awards.ContainsKey(s.Role.Id) && s.WorldScene == scene)
            .ToDictionary(s => s.Role!.Id);
        await RoleFanout.EachAsync(online.Values, _tasks.PrepareProgressAsync);
        var keys = online.Keys.Select(id => ReservationKey.Role(id))
            .Concat(online.Keys.Select(id => RoleObligations<MvpObligationRow>.Key(parentSource + "/" + id, id)))
            .Append(SettlementKey(st, parentSource))
            .Append(LineKey(st));
        if (st.Runtime.LineNumber == 1)
            keys = keys.Append(StateKey(st));
        using var scope = _loop.Owners is { } owners
            ? await owners.EnterAsync("mvp/kill-settlement", keys.ToArray()) : null;
        if (st.Retired) throw new OperationCanceledException("MVP line retired before lethal settlement.");
        online = online.Where(pair => pair.Value.Role?.Id == pair.Key && pair.Value.Progress != null
            && pair.Value.Attachment?.Cancelled != true && pair.Value.WorldScene == scene).ToDictionary();
        // The parties at the kill: a participant's last hit may predate a change of party (one raid shown as several).
        foreach (var (role, stat) in st.Stats) (stat.TeamId, stat.Leader) = _teams.TeamOf(role);
        // Connect target 106012 asks for a party-mate among the participants (TaskService.Connect.cs).
        var taskPlans = online.ToDictionary(pair => pair.Key,
            pair => _tasks.StageMvpParticipant(pair.Value, parentSource, st.Def.NpcId, st.Stats.TryGetValue(pair.Key, out var me)
                && me.TeamId != 0 && st.Stats.Any(other => other.Key != pair.Key && other.Value.TeamId == me.TeamId)));
        var counters = await ParticipantCountersAsync(online.Keys);
        // Counts before this kill decide the decay; offline participants have no loaded counters (inferred: not capped).
        // Testing UnlimitedRewards (TEST AID, not original): no count is checked or spent, so nobody is capped.
        bool unlimited = _testing.UnlimitedRewards;
        var teams = Teams(st);
        // The ranked places, the rare roll and Lord's Mane go to the parties present: a party that left would take a
        // ranked slot (or the rare item) that nobody then receives. Their statistics stay in the report.
        var present = online.Keys.ToHashSet();
        var teamsRanked = RankTeams(Teams(st, present), ScorePoints,
            id => !unlimited && counters.TryGetValue(id, out var c)
                && (Remaining(c, MVP_AWARD_TYPE.Team) <= 0 || Remaining(c, MVP_AWARD_TYPE.Join) <= 0), capped => DecayPercent(_data, capped));
        var (rarePlayer, rareTeam) = RollMvpAwards(st, killer, online, counters, teamsRanked, awards, unlimited);
        var nextDeaths = st.DeadMs.Append(deadMs).TakeLast(20).ToArray();
        var (builder, obligations) = await BuildMvpSettlementPlanAsync(st, deadMs, parentSource, nextDeaths, online, counters, taskPlans, awards);
        await builder.CommitAsync(_accounts, "mvp/kill-settlement", _ =>
        {
            foreach (var plan in taskPlans.Values) plan?.Apply();
            st.Phase = MVP_STATE.Reborn;
            st.StateTimeMs = deadMs;
            st.DeadMs.Clear(); st.DeadMs.AddRange(nextDeaths);
            RaiseLastDeath(st.Def.CfgId, deadMs);
        });
        StoreReports(st, killer, deadMs, rarePlayer, rareTeam, teams, teamsRanked, awards);
        foreach (var participant in online.Values)
            foreach (var handler in ParticipantSettled.Handlers)
                try { handler(participant); }
                catch (Exception e) { _log.LogError(e, "MVP participant hook failed for {Role}", participant.Role?.Id); }
        return [.. obligations];
    }

    private (long RarePlayer, long RareTeam) RollMvpAwards(State st, long killer, Dictionary<long, GameSession> online,
        Dictionary<long, MVPPlayerInfo> counters, List<RankedTeam> teamsRanked,
        Dictionary<long, List<MVPPlayerAwardItem>> awards, bool unlimited)
    {
        void Give(long player, MVP_AWARD_TYPE tp, long awardId)
        {
            if (!online.TryGetValue(player, out var s)) return;
            var counter = counters[player];
            if (Remaining(counter, tp) <= 0 && !unlimited) return; // 26051 "Today's Reward Count has been exhausted"
            if (!unlimited && tp != MVP_AWARD_TYPE.Probability) Spend(counter, tp);
            foreach (var (entry, count) in _rewards.RollAward(awardId, s))
                awards.GetValueOrDefault(player)?.Add(new MVPPlayerAwardItem { ItemId = entry, Count = count, Tp = tp });
        }

        if (st.FirstPlayer != 0 && awards.ContainsKey(st.FirstPlayer)) Give(st.FirstPlayer, MVP_AWARD_TYPE.First, st.Def.First);
        if (awards.ContainsKey(killer)) Give(killer, MVP_AWARD_TYPE.End, st.Def.Last);
        var rankedMembers = teamsRanked.Take(RankedTeams).SelectMany(t => t.Members).ToHashSet();
        foreach (var id in rankedMembers) Give(id, MVP_AWARD_TYPE.Team, st.Def.Team);
        foreach (var id in st.Stats.Keys) Give(id, MVP_AWARD_TYPE.Join, st.Def.Part);
        // One rare winner per kill, among the ranked/participation receivers, weighted towards better ranks (inferred).
        long rarePlayer = 0, rareTeam = 0;
        if (st.Stats.Count > 0 && _random.Next(10000) < st.Def.RareChance)
        {
            var pool = teamsRanked.SelectMany((t, i) => t.Members.Select(id => (Id: id, Team: t.Key, Weight: Math.Max(1, teamsRanked.Count - i)))).ToList();
            long roll = _random.Next(pool.Sum(x => x.Weight));
            foreach (var x in pool)
            {
                roll -= x.Weight;
                if (roll >= 0) continue;
                rarePlayer = x.Id;
                rareTeam = x.Team;
                break;
            }
            if (rarePlayer != 0) Give(rarePlayer, MVP_AWARD_TYPE.Probability, st.Def.Rare);
        }
        // Lord's Mane (1009015, "A mane dropped by the boss", the Starshatter Dragon's unseal material) has no source in
        // the client data: one per kill at LordsManePercent, to a member picked as the rare winner is (inferred).
        if (st.Stats.Count > 0 && _random.Next(100) < LordsManePercent)
        {
            var pool = teamsRanked.SelectMany((t, i) => t.Members.Select(id => (Id: id, Weight: Math.Max(1, teamsRanked.Count - i)))).ToList();
            long roll = pool.Count == 0 ? 0 : _random.Next(pool.Sum(x => x.Weight));
            foreach (var x in pool)
            {
                roll -= x.Weight;
                if (roll >= 0) continue;
                awards.GetValueOrDefault(x.Id)?.Add(new MVPPlayerAwardItem { ItemId = LordsMane, Count = 1, Tp = MVP_AWARD_TYPE.Probability });
                break;
            }
        }
        return (rarePlayer, rareTeam);
    }

    private async Task<(RoleItemPlanBuilder Builder, List<MvpObligationRow> Obligations)> BuildMvpSettlementPlanAsync(State st, long deadMs,
        string parentSource, long[] nextDeaths, Dictionary<long, GameSession> online, Dictionary<long, MVPPlayerInfo> counters,
        Dictionary<long, CharacterService.FirstCardSightPlan?> taskPlans, Dictionary<long, List<MVPPlayerAwardItem>> awards)
    {
        var settlement = new MvpSettlementPlan(parentSource, st.Def.CfgId, deadMs);
        var state = st.Runtime.LineNumber == 1
            ? new MvpWritePlan(st.Def.CfgId, (int)MVP_STATE.Reborn, deadMs, string.Join(',', nextDeaths)) : null;
        var obligations = new List<MvpObligationRow>(online.Count);
        foreach (var player in online.Keys)
        {
            var items = awards[player];
            var ntf = new MVPResultNtf { CfgId = st.Def.CfgId, PlayerInfo = counters[player].Clone() };
            ntf.Awards.Add(items);
            var grants = items.Select(item => new AwardGrant(checked((int)item.ItemId), checked((int)item.Count))).ToArray();
            obligations.Add(new(parentSource + "/" + player, st.Def.CfgId, deadMs, player,
                JsonSerializer.SerializeToUtf8Bytes(grants), ntf.ToByteArray()));
        }
        var create = obligations.Count > 0 ? RoleObligations<MvpObligationRow>.CreatePlan(obligations) : null;

        // The settlement, line and recipient keys remain reserved across the read. Keep the original write order.
        var keys = settlement.EntityWrites.Concat(state?.EntityWrites ?? []).Concat(create?.EntityWrites ?? []).ToArray();
        var revisions = await _accounts.ReadAsync<OwnerRevisionValue[]>(new OwnerRevisionsReadPlan(keys));
        var builder = new RoleItemPlanBuilder(_accounts);
        foreach (var revision in revisions) builder.CaptureEntity(revision.Key, revision);
        builder.Add(settlement);
        if (state != null) builder.Add(state);
        builder.Add(new MvpWritePlan(st.Def.CfgId, deadMs));
        foreach (var player in online.Keys)
        {
            AddCounterWrites(builder, counters[player]);
            taskPlans[player]?.Persist(builder);
        }
        if (create != null) builder.Add(create);
        AttachSettlementEconomy(builder, st, deadMs, parentSource, obligations);
        return (builder, obligations);
    }

    private void AttachSettlementEconomy(RoleItemPlanBuilder builder, State st, long deadMs, string parentSource,
        List<MvpObligationRow> obligations)
    {
        var catalog = EventEconomy.Catalog(_data);
        var minted = obligations.SelectMany(row => JsonSerializer.Deserialize<AwardGrant[]>(row.Awards)!
            .Where(grant => grant.Entry is not (100 or 101))
            .Select(grant => (row.PlayerId, Grant: grant))).ToArray();
        if (minted.Length > 0)
        {
            var goods = minted.Select(x => new EconomyQuantity(catalog.TryAsset(x.Grant.Entry, out var asset)
                ? asset : throw new InvalidOperationException("MVP award has an unknown economic item."), x.Grant.Count)).ToArray();
            var deltas = minted.Select((x, index) => new EventEconomyOwnerDelta(
                new EconomyOwner(EconomyOwnerKind.Role, x.PlayerId.ToString(CultureInfo.InvariantCulture)),
                goods[index].Asset, x.Grant.Count)).ToArray();
            builder.WithEventEconomy(new EventEconomyMutation(catalog, Guid.NewGuid().ToString("N"), "realm", 0,
                "event/mvp-settlement", parentSource, _loop.NowMs,
                [], goods, deltas, JsonSerializer.SerializeToUtf8Bytes(new
                {
                    st.Def.CfgId, DeadMs = deadMs,
                    Recipients = obligations.Select(row => new
                    {
                        row.PlayerId, row.SourceKey,
                        AwardHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(row.Awards)),
                        ResultHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(row.Result))
                    }).ToArray()
                })));
        }
    }

    internal sealed record RankedTeam(long Key, long Leader, List<long> Members, long Score, bool Decayed);

    /// <summary>A party's totals in one fight: a solo player is a party of one (key -role id).</summary>
    internal sealed record TeamTotals(long Key, long Leader, List<long> Members, long Attack, long BeAttack, long Cure, long Dead);

    private static List<TeamTotals> Teams(State st, HashSet<long>? only = null) =>
        [.. st.Stats.Where(kv => only == null || only.Contains(kv.Key)).GroupBy(kv => kv.Value.TeamId != 0 ? kv.Value.TeamId : -kv.Key).Select(g => new TeamTotals(g.Key,
            g.First().Value.Leader, [.. g.Select(kv => kv.Key)], g.Sum(kv => kv.Value.Attack), g.Sum(kv => kv.Value.BeAttack),
            g.Sum(kv => kv.Value.Cure), g.Sum(kv => kv.Value.Dead)))];

    /// <summary>The parties with any of a statistic, best first (ties by key): their 1-based place is their rank in it.</summary>
    internal static List<TeamTotals> CategoryOrder(IEnumerable<TeamTotals> teams, Func<TeamTotals, long> value) =>
        [.. teams.Where(t => value(t) > 0).OrderByDescending(value).ThenBy(t => t.Key)];

    /// <summary>
    /// Parties ranked by points (rules text 26045 / 10960000073: points are calculated for all participating parties from
    /// damage dealt, damage taken, Healing Volume and death count, deaths deduct a small number of points). Each party
    /// takes MVPScoreConfig _iDemage / _iDemageSuffer / _iHeal at its own rank in that statistic, and loses _iDeath at the
    /// row of its death count (25 per death up to 10, then 250: "a small number"), never below 1. A party with members who
    /// have no remaining Ranking or Participation count keeps 100 - RewardDecayRatio percent of a positive score, at least 1
    /// (<see cref="DecayPercent"/>); the Point tab shows the decay icon for param2 0. Which counts make a member capped
    /// (either one) is inferred; the client's own score breakdown (LC_MVPScoreBreakdown) computes the same.
    /// </summary>
    internal static List<RankedTeam> RankTeams(IReadOnlyList<TeamTotals> teams, Func<int, string, long> points,
        Func<long, bool> capped, Func<int, int> decayPercent)
    {
        var score = teams.ToDictionary(t => t.Key, _ => 0L);
        void Rank(Func<TeamTotals, long> value, string field)
        {
            int rank = 0;
            foreach (var t in CategoryOrder(teams, value)) score[t.Key] += points(Math.Min(++rank, MaxScoreRank), field);
        }
        Rank(t => t.Attack, "_iDemage");
        Rank(t => t.BeAttack, "_iDemageSuffer");
        Rank(t => t.Cure, "_iHeal");
        return [.. teams.Select(t =>
        {
            long raw = score[t.Key];
            if (t.Dead > 0) raw = Math.Max(1, raw - points((int)Math.Min(t.Dead, MaxScoreRank), "_iDeath"));
            int kept = decayPercent(t.Members.Count(capped));
            bool decayed = kept < 100 && raw > 0;
            return new RankedTeam(t.Key, t.Leader, t.Members, decayed ? Math.Max(1, raw * kept / 100) : raw, decayed);
        }).OrderByDescending(t => t.Score).ThenBy(t => t.Key)];
    }

    /// <summary>MVPScoreConfig has rows 1 to 500.</summary>
    private const int MaxScoreRank = 500;

    private long ScorePoints(int row, string field) => _data.Row("MVPScoreConfig", row) is { } r ? GameData.Int(r, field) : 0;

    /// <summary>The percent of its score a party keeps: PublicParamConfig RewardDecayRatio [50,60,70,80,90] in its own order
    /// is the percent removed for one, two ... five or more capped members ("MVP Ranking Point Decay"; "the more such
    /// members, the greater the reduction").</summary>
    internal static int DecayPercent(GameData data, int capped)
    {
        if (capped <= 0 || Data.Config.PublicParams.Of(data).RewardDecayRatio is not { Length: > 0 } raw) return 100;
        return 100 - (int)Math.Clamp(raw[Math.Min(capped, raw.Length) - 1], 0, 100);
    }

    /// <summary>
    /// The five report tabs (43012). Points: the ranked parties with their score, param2 1 when not decayed. Damage, Damage
    /// Taken and Healing: only the parties with any of it, in the order their points were taken (a party at 0 would be shown
    /// as "Best Healing"). Deaths: every party, most deaths first, so each party's death count can be read back.
    /// </summary>
    private void StoreReports(State st, long killer, long deadMs, long rarePlayer, long rareTeam, List<TeamTotals> teams,
        List<RankedTeam> ranked, Dictionary<long, List<MVPPlayerAwardItem>> awards)
    {
        foreach (MVPRankType tp in Enum.GetValues<MVPRankType>())
        {
            Func<Stat, long> value = tp switch
            {
                MVPRankType.Attack => s => s.Attack,
                MVPRankType.BeAttack => s => s.BeAttack,
                MVPRankType.Cure => s => s.Cure,
                MVPRankType.Dead => s => s.Dead,
                _ => _ => 0,
            };
            Func<TeamTotals, long> teamValue = tp switch
            {
                MVPRankType.Attack => t => t.Attack,
                MVPRankType.BeAttack => t => t.BeAttack,
                MVPRankType.Cure => t => t.Cure,
                MVPRankType.Dead => t => t.Dead,
                _ => _ => 0,
            };
            long total = Math.Max(1, st.Stats.Values.Sum(value));
            var info = new MVPReportRankInfo
            {
                CfgId = st.Def.CfgId, Tp = tp, FirstPlayerId = st.FirstPlayer, EndPlayerId = killer, TimeStamp = deadMs, DeadMs = deadMs,
                RarePlayerId = rarePlayer, RareTeamId = rareTeam,
            };
            IEnumerable<(long Key, long Leader, List<long> Members, long Param1, long Param2)> rows = tp switch
            {
                MVPRankType.Total => ranked.Select(t => (t.Key, t.Leader, t.Members, t.Score, t.Decayed ? 0L : 1L)),
                MVPRankType.Dead => teams.OrderByDescending(t => t.Dead).ThenBy(t => t.Key).Select(t => (t.Key, t.Leader, t.Members, t.Dead, 0L)),
                _ => CategoryOrder(teams, teamValue).Select(t => (t.Key, t.Leader, t.Members, teamValue(t), teamValue(t) * 10000 / total)),
            };
            foreach (var t in rows.Take(100))
            {
                var team = new MVPReportTeamInfo { TeamId = t.Key, LeaderId = t.Leader, Param1 = t.Param1, Param2 = t.Param2 };
                foreach (var m in t.Members)
                {
                    long v = tp == MVPRankType.Total ? 0 : value(st.Stats[m]);
                    var player = new MVPReportPlayerInfo
                    {
                        PlayerId = m, Param1 = v, Param2 = tp is MVPRankType.Total or MVPRankType.Dead ? 0 : v * 10000 / total,
                    };
                    player.Items.Add(awards.GetValueOrDefault(m) ?? []);
                    team.Players.Add(player);
                }
                info.Teams.Add(team);
            }
            st.Reports[(deadMs, tp)] = info;
        }
        foreach (var key in st.Reports.Keys.Where(k => !st.DeadMs.Contains(k.Version)).ToList()) st.Reports.Remove(key);
    }

    // ---- helpers ----

    /// <summary>The live MVP whose boss <paramref name="m"/> is, looked up on its map's loop (only an MVP boss: every
    /// monster's hits come here).</summary>
    private State? Owner(MonsterUnit m)
    {
        if (!m.SpecialsOwnedByMvp) return null;
        var mvps = LoopOf(m.WorldScene);
        foreach (var st in mvps.Field)
            if (!st.Retired && st.Unit == m) return st;
        if (mvps.Lines.TryGetValue(m.RuntimeMap, out var line))
            foreach (var st in line.Values)
                if (!st.Retired && st.Unit == m) return st;
        return null;
    }

    /// <summary>The boss's kill is frozen for publication or waits for its settlement's outcome.</summary>
    private bool Settling(MonsterUnit boss)
    {
        if (!boss.SpecialsOwnedByMvp) return false;
        var mvps = LoopOf(boss.WorldScene);
        return mvps.PreparedKills.ContainsKey(boss) || mvps.UnknownKills.ContainsKey(boss);
    }

    /// <summary>A line's MVP states, found without placing its map (a GM may name a line that is not open).</summary>
    private Dictionary<int, State>? LineStates(RuntimeMapKey runtime)
    {
        foreach (var mvps in _loops.All)
            if (mvps.Lines.TryGetValue(runtime, out var states)) return states;
        return null;
    }

    private Stat StatOf(State st, long role)
    {
        if (!st.Stats.TryGetValue(role, out var stat)) st.Stats[role] = stat = new Stat();
        // The party as it is now: one taken at the first hit split a raid when members joined or changed party later.
        (stat.TeamId, stat.Leader) = _teams.TeamOf(role);
        return stat;
    }

    private string NpcName(int npcId) => _data.Row("NPCConfig", npcId) is { } row ? _data.TextOf(row, "_kName") : npcId.ToString();

    /// <summary>1022 marquee: ChatConfig 603 "${1} has spawned on the ${2} map." / 604 "${1} was defeated by ${2}." (param encoding inferred).</summary>
    private async Task BroadcastAsync(RuntimeMapKey runtime, int chatId, params string[] args)
    {
        var ntf = new SystemBoardCastMsgNtf { Source = MsgSource.System, ChatId = chatId };
        for (int i = 0; i < args.Length; i++) ntf.ParamList[i + 1] = new ChatParameter { Params = { args[i] }, Type = ChatParamType.ChatParamString };
        await RoleFanout.EachAsync(_world.PlayersIn(runtime.WorldScene).Where(p => p.Role != null),
            p => p.SendGameAsync(SystemBroadcast, ntf));
    }

    /// <summary>The field MVP catalog, loaded once (it places each MVP on its map's loop): a map loop may ask first.</summary>
    private Dictionary<int, State> States()
    {
        if (Volatile.Read(ref _states) is { } ready) return ready;
        lock (_statesSync)
            return _states ?? LoadStates();
    }

    private readonly Lock _statesSync = new();

    private Dictionary<int, State> LoadStates()
    {
        var states = new Dictionary<int, State>();
        foreach (var row in _data.Table("MVPConfig").Values)
        {
            int cfg = (int)GameData.Int(row, "_iID"), npc = (int)GameData.Int(row, "_iNPCID");
            if (cfg == 0 || _data.Row("NPCConfig", npc) is not { } npcRow) continue;
            var def = new Def(cfg, npc, GameData.Int(row, "_iMapID"), (int)(GameData.Int(npcRow, "_iLevel") + GameData.Int(row, "_iLevelDiff")),
                Math.Max(60, GameData.Int(row, "_iRefreshTime")) * 1000, GameData.Int(row, "_iFirstDamageAward"), GameData.Int(row, "_iLastDamageAward"),
                GameData.Int(row, "_iTeamAward"), GameData.Int(row, "_iPartAward"), GameData.Int(row, "_iRareAward"), (int)GameData.Int(row, "_iRareRewardProbability"));
            states[cfg] = new State { Def = def, Runtime = RuntimeMapKey.Public(def.MapId), StateTimeMs = _loop.NowMs };
        }
        foreach (var row in _accounts.ReadSync<List<MvpStateRow>>(new MvpReadPlan(MvpReadKind.States)))
        {
            if (!states.TryGetValue(row.Config, out var st)) continue;
            st.Phase = (MVP_STATE)row.Phase == MVP_STATE.Reborn ? MVP_STATE.Reborn : MVP_STATE.Born;
            st.StateTimeMs = row.Time;
            st.DeadMs.AddRange(row.Dead.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse));
        }
        foreach (var row in _accounts.ReadSync<List<(int Config, long Death)>>(new MvpReadPlan(MvpReadKind.Cooldowns)))
            _lastDeath[row.Config] = row.Death;
        foreach (var st in states.Values.Where(s => s.Phase == MVP_STATE.Reborn))
            RaiseLastDeath(st.Def.CfgId, st.StateTimeMs);
        // Each field MVP is stepped by the loop of its map (placed here, not counted: a catalog load, not a map access).
        // Line 1 never retires (PublicLineManager.RetireEmptyAsync), so its map is never unplaced and keeps that loop.
        foreach (var st in states.Values) _loops[_loop.Shards?.ShardOf(st.Runtime.WorldScene) ?? LoopShards.World].Field.Add(st);
        Volatile.Write(ref _states, states);
        _log.LogInformation("MVP: {Count} field MVPs", states.Count);
        return states;
    }

    private async Task SaveStateAsync(State st, MVP_STATE phase, long time, bool onlyIfReborn = false)
    {
        if (st.Runtime.LineNumber == 1)
        {
            using var scope = _loop.Owners is { } owners ? await owners.EnterAsync("mvp/state", StateKey(st)) : null;
            if (onlyIfReborn && st.Phase != MVP_STATE.Reborn) return;
            var write = new MvpWritePlan(st.Def.CfgId, (int)phase, time, string.Join(',', st.DeadMs));
            var revision = await _accounts.ReadAsync<OwnerRevisionValue>(new OwnerRevisionReadPlan(write.EntityWrites.Single()));
            var builder = new RoleItemPlanBuilder(_accounts);
            builder.CaptureEntity(revision.Key, revision);
            builder.Add(write);
            await builder.CommitAsync(_accounts, "mvp/state");
        }
        else if (onlyIfReborn && st.Phase != MVP_STATE.Reborn) return;
        st.Phase = phase;
        st.StateTimeMs = time;
    }

    private async Task<Dictionary<long, MVPPlayerInfo>> ParticipantCountersAsync(Dictionary<long, GameSession>.KeyCollection players)
    {
        var counters = new Dictionary<long, MVPPlayerInfo>(players.Count);
        if (players.Count <= 1)
        {
            foreach (long player in players) counters.Add(player, (await LoadCountersAsync(player)).Info);
            return counters;
        }
        var rows = await _accounts.ReadAsync<Dictionary<long, MvpCounterRead?>>(new MvpCountersReadPlan(players));
        foreach (long player in players) counters.Add(player, ProjectCounters(player, rows[player]).Info);
        return counters;
    }

    private async Task<(MVPPlayerInfo Info, bool Reset)> LoadCountersAsync(long player)
    {
        var read = await _accounts.ReadAsync<MvpCounterRead?>(new MvpReadPlan(MvpReadKind.Counters, player));
        return ProjectCounters(player, read);
    }

    /// <summary>The player's shared daily counters (and banks), projected at 05:00; a mutation persists the reset.</summary>
    private (MVPPlayerInfo Info, bool Reset) ProjectCounters(long player, MvpCounterRead? read)
    {
        var info = new MVPPlayerInfo { PlayerId = player };
        if (read?.Counters is { } row)
        {
            info.FirstNum = row.First;
            info.EndNum = row.End;
            info.JoinNum = row.Join;
            info.TeamNum = row.Team;
            info.LastTime = row.Last;
        }
        long lastResetMs = GameCalendar.DayStart(_loop.Time).ToUnixTimeMilliseconds();
        long days = info.LastTime < lastResetMs ? GameCalendar.CurrentDayNumber(_loop.Time)
            - GameCalendar.GameDayOf(DateTimeOffset.FromUnixTimeMilliseconds(info.LastTime), _loop.Time.LocalTimeZone).DayNumber : 0;
        if (info.LastTime < lastResetMs) days = Math.Max(1, days);
        bool banks = ProjectBanks(info, read?.Bank, days);
        if (info.LastTime < lastResetMs)
        {
            info.FirstNum = info.EndNum = info.JoinNum = info.TeamNum = 0;
            info.LastTime = _loop.NowMs;
            return (info, true);
        }
        return (info, banks);
    }

    /// <summary>The role's pending obligations, read before the role select admits so it can reserve them.</summary>
    internal Task<ReservationKey[]> LoginKeysAsync(long roleId) => _awardObligations.LoginKeysAsync(roleId);

    /// <summary>On login and after a kill, complete frozen rewards without rolling again.</summary>
    public Task RecoverAsync(GameSession session) => DeliverPendingAsync(session);

    private async Task TryDeliverPendingAsync(GameSession session)
    {
        try { await DeliverPendingAsync(session); }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            _log.LogError(error, "MVP reward remains durable and pending for role {Role}", session.Role?.Id);
        }
    }

    private async Task DeliverPendingAsync(GameSession session)
    {
        long? role = session.Role?.Id;
        if (role == null || session.Progress == null
            || session.Owner?.State == RoleOwnerState.RecoveryRequired) return;
        var attachment = session.Attachment;
        // Inside the role select only the obligations it reserved are delivered; a later one stays durable and
        // pending for the next kill or login.
        await _awardObligations.DeliverPendingAsync(session, role.Value, () => session.Role?.Id == role
            && ReferenceEquals(session.Attachment, attachment) && attachment?.Cancelled != true && session.Progress != null
            && session.Owner?.State != RoleOwnerState.RecoveryRequired);
    }

    /// <summary>One frozen award: its goods and the delivered mark in one commit (event/mvp-delivery), then the result
    /// popup and the source-linked quest follow-up. False stops the delivery pass (refused, or the role moved on).</summary>
    private async Task<bool> PayAsync(GameSession session, MvpObligationRow row)
    {
        var attachment = session.Attachment;
        using (var held = await CharacterService.Lock(session, [RoleObligations<MvpObligationRow>.Key(row.SourceKey, row.RoleId)]))
        {
            if (session.Role?.Id != row.PlayerId) return false;
            var delivery = RoleObligations<MvpObligationRow>.DeliverPlan(row);
            var revision = await _accounts.ReadAsync<OwnerRevisionValue>(new OwnerRevisionReadPlan(delivery.EntityWrites.Single()));
            var grants = JsonSerializer.Deserialize<AwardGrant[]>(row.Awards)
                ?? throw new InvalidDataException("Invalid frozen MVP award obligation.");
            var economy = grants.Any(grant => grant.Entry is not (100 or 101))
                ? EventEconomy.ForRole(_data, session, "mvp-delivery", "mvp/delivery/" + row.SourceKey,
                    [], [],
                    new
                    {
                        row.SourceKey, row.PlayerId,
                        AwardHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(row.Awards))
                    }) : null;
            if (!await _character.ApplyAwardAsync(session, new AwardPlan(0, 0, grants), persist: builder =>
                {
                    builder.CaptureEntity(revision.Key, revision);
                    builder.Add(delivery);
                    if (economy != null) builder.WithEventEconomy(economy);
                }, stateLockHeld: true)) return false;
        }
        if (session.Role?.Id != row.PlayerId || !ReferenceEquals(session.Attachment, attachment)
            || attachment?.Cancelled == true) return false;
        await session.SendGameAsync(ResultNtf, MVPResultNtf.Parser.ParseFrom(row.Result));
        await _tasks.RefreshAsync(session); // settles the source-linked 103022 task follow-up.
        return true;
    }
}
