using System.Text.Json;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Kill rewards: the monster's drop chains are rolled for the killer
/// (NPCConfig._iDrop / _iNormalDrop â†’ MultiverseGroupConfig â†’ NPCDropConfig[env 0 reduced / env 1 Bonus Time, inferred]
/// / additive NpcNormalDropConfig â†’ DropPoolConfig slots â†’ weighted DropGroupConfig rows). Item 100 rows are Base EXP,
/// scaled by LvExpCorrectionConfig; Job EXP is CharacterService.JobExpFromBase of it. Currencies go to the currency map, everything
/// else to the bag; then one 31322 drop notify makes
/// the client animate the loot from the corpse.
/// </summary>
public sealed class RewardService
{
    internal ExplorationNoteDrops? ExplorationNotes { get; set; }
    internal Func<GameSession, MonsterUnit, bool>? IsFieldAutoBattle { get; set; }
    internal Func<GameSession, Task>? SyncExplorationRestriction { get; set; }

    private const int BaseExpItem = 100, JobExpItem = 101;
    private const int RewardDrop = 8; // ManifestType Drop

    private readonly CharacterService _character;
    private readonly TeamService _teams;
    private readonly GameData _data;
    private readonly ILogger<RewardService> _log;
    private Random _random = Random.Shared; // thread-safe (E2); tests seed their own
    private Dictionary<int, long>? _expCorrection;
    private readonly Dictionary<long, long> _statueFieldExp;
    private readonly DropAttenuation _attenuation;
    private readonly FieldExpRule[] _configuredFieldExp; // Ro3Emu:FieldExpRates (inferred), empty unless an operator set it
    private volatile FieldExpRule[] _fieldExp; // the rules in force: the configured ones until a GM changes them
    private readonly GameLoop? _loop;
    private readonly PartyExpShareOptions? _partyShare; // Ro3Emu:PartyExpShare (inferred), null when an operator turned it off

    /// <summary>Field AFK selects the enhanced _iDrop table only for qualified ordinary field kills.
    /// Other kills use environment 0, preserving ordinary rewards (localization 10960000077; mapping inferred).</summary>
    public Func<GameSession, MonsterUnit, Task<bool>>? QualifiesForBonus { get; set; }
    /// <summary>Actual committed kill drops, after EXP correction; excludes GM, quest and other item grants.</summary>
    public AsyncHook<GameSession, MonsterUnit, IReadOnlyList<(int Entry, long Count)>> KillDropsGranted { get; } = new("RewardService.KillDropsGranted");
    internal Action<GameSession, MonsterUnit, RewardSettlement, IReadOnlyList<(int Entry, int Count)>, long, long>? StageAfkKill { get; set; }
    /// <summary>Awaited under the kill's role lock before anything is staged (WildAfkService: an in-flight lazy clock write).</summary>
    internal Func<GameSession, MonsterUnit, Task>? BeforeAfkKill { get; set; }
    /// <summary>Monster Hunt: the area drop rolled with an ordinary field kill (MonsterHuntService).</summary>
    internal OrderedHook<Func<GameSession, MonsterUnit, IEnumerable<(int Entry, int Count)>>> ExtraKillDrops { get; } = new("RewardService.ExtraKillDrops");
    /// <summary>Monster Hunt: its kill counters join the kill's own transaction, after the AFK child (MonsterHuntService).</summary>
    internal Action<GameSession, MonsterUnit, RewardSettlement>? StageHuntKill { get; set; }

    public RewardService(CombatService combat, CharacterService character, TeamService teams, GameData data, ILogger<RewardService> log,
        GameLoop? loop = null, Microsoft.Extensions.Options.IOptions<ServerOptions>? options = null)
    {
        _fieldExp = _configuredFieldExp = FieldExpRates.Valid(options?.Value);
        _statueFieldExp = ValhallaService.FieldExpBonuses(data);
        _loop = loop;
        _partyShare = options?.Value.PartyExpShare is { Enabled: true } share ? share : null;
        this._character = character;
        this._teams = teams;
        this._data = data;
        this._log = log;
        _attenuation = new DropAttenuation(data);
        combat.BeforeKilled.Subscribe(PrepareKilledAsync);
        combat.Killed.Subscribe(KilledAsync);
    }

    private sealed class KillOutcome
    {
        internal required Role Role;
        internal required List<(int Entry, int Count)> Items;
        internal ExplorationNoteDrops.Roll? Note;
        internal bool NoteGranted;
        internal long BaseExp;
        internal long JobExp;
        internal List<(GameSession Member, long Exp)> Shares = [];
        internal MonsterUnit? Monster; // the kill the shares come from
        internal bool SharesPosted;
        /// <summary>The bag items the committed kill created (auto-decomposed ones are gone).</summary>
        internal List<InvItem> Granted = [];
    }
    private static readonly UnitSlot<KillOutcome> OutcomeSlot = new();
    /// <summary>Keep the outcome through retries (even after corpse removal) until presentation takes it.
    /// The committed settlement continues to guard the source against duplicate payouts.</summary>
    private readonly UnitMap<KillOutcome> _outcomes = new(OutcomeSlot);
    internal Func<GameSession, MonsterUnit, (List<(int Entry, int Count)> Items, long BaseExp, long JobExp)>? ResolveKillForTest { get; set; }
    /// <summary>Tests: the kill's drops and EXP pool (before each recipient's own level gap, field rate and catch-up).</summary>
    internal Func<GameSession, MonsterUnit, (List<(int Entry, int Count)> Items, long Pool)>? KillPoolForTest { get; set; }
    /// <summary>A party member was granted its part of a kill's EXP (PartyExpShare), after that grant committed.</summary>
    internal AsyncHook<GameSession, MonsterUnit> PartyShareGranted { get; } = new("RewardService.PartyShareGranted");

    /// <summary>Resolve and admit once before any lethal hit/death packet. A rejected pre-admission hit is
    /// not a successful kill. An accepted write retains its role owner through detach and durable completion.</summary>
    internal Task PrepareKilledAsync(GameSession player, MonsterUnit monster)
    {
        if (monster.RewardSettlement?.Committed == true) return Task.CompletedTask;
        if (monster.RewardCommit != null) return monster.RewardCommit;
        if (player.Role == null) throw new OperationCanceledException("Kill has no recipient.");
        if (monster.RewardRecipient != 0 && monster.RewardRecipient != player.Role.Id)
            throw new InvalidOperationException("Staged kill belongs to another recipient.");
        monster.RewardRecipient = player.Role.Id;
        monster.RewardSource ??= new RewardSourceId(_character.RewardRealmId, RewardSourceId.ProcessRun, monster.SpawnGeneration);
        monster.RewardSettlement ??= new RewardSettlement(monster.RewardSource.Key, "monster-kill", autoDecompose: true)
        { DeferPresentation = true, Deferrable = OrdinaryFieldKill(player, monster) };
        return monster.RewardCommit = CommitKillAsync(player, monster);
    }

    /// <summary>A plain monster of one of the map's own spawn groups (m_kWorldMonsterSpawnGroups; single spawns of events,
    /// summons and activities have group -1) on a public field line, killed outside any dungeon attempt (stage C3).</summary>
    private static bool OrdinaryFieldKill(GameSession player, MonsterUnit monster) =>
        monster.GetType() == typeof(MonsterUnit) && monster.Group.Id >= 0 && monster.InstanceId == 0 && !monster.Template.IsBoss &&
        !monster.TreasureDig && player.DungeonAttempt == null;

    private async Task CommitKillAsync(GameSession player, MonsterUnit monster)
    {
        var role = player.Role!;
        var afk = player.Activities.WildAfk;
        bool SameRole() => ReferenceEquals(player.Role, role) && ReferenceEquals(player.Activities.WildAfk, afk)
            && player.Progress != null && player.Attachment?.Cancelled != true;
        var settlement = monster.RewardSettlement!;
        try
        {
            if (await _character.RewardSourceCommittedAsync(settlement.SourceKey))
            { settlement.Committed = true; return; }
            // Bonus eligibility may wait on the AFK owner; no successful lethal output precedes admission.
            bool bonus = QualifiesForBonus != null && await QualifiesForBonus(player, monster);
            var taskParticipants = _character.GetKillTaskParticipantKeys?.Invoke(player, monster) ?? [];
            // flush: false, the exchange decides per kill whether it defers or writes the journal first (stage C3).
            using var held = await CharacterService.LockAsync(player, taskParticipants, flush: false);
            if (BeforeAfkKill?.Invoke(player, monster) is { IsCompleted: false } settling) await settling;
            if (!SameRole()) throw new OperationCanceledException("Kill recipient detached before reward admission.");
            if (_outcomes.TryGetValue(monster, out var stale) && stale.Role.Id != role.Id) _outcomes.Remove(monster);
            if (!_outcomes.TryGetValue(monster, out var outcome))
            {
                bool fieldAutoBattle = IsFieldAutoBattle?.Invoke(player, monster) == true;
                var (drops, baseExp, jobExp, shares) = ResolveKillWithParty(player, monster, bonus, fieldAutoBattle);
                // An advanced pass raises a currency's drops (PassPrivileges.CopperEffAdd).
                drops = PassPrivileges.BoostDrops(_data, player, drops);
                outcome = new KillOutcome
                {
                    Role = role, Items = drops, BaseExp = baseExp, JobExp = jobExp, Shares = shares,
                    Monster = monster
                };
                if (fieldAutoBattle) outcome.Note = ExplorationNotes?.Choose(player);
                _outcomes.Add(monster, outcome);
            }
            // Stage C3: a kill that cannot be deferred writes the role's field journal before any of it is staged.
            // An Exploration Note spends a daily restriction (life_restrict): such a kill is always written on its own.
            if (player.FieldGains is { Dirty: true } dirty && (outcome.Note != null || _character.FieldCheckpoints?.MayDefer(settlement, outcome.Items) != true))
                await dirty.FlushLockedAsync();
            while (true)
            {
                try { outcome.Granted = await StageAndExchangeAsync(player, monster, settlement, outcome); break; }
                catch (FieldJournalFirstException)
                {
                    // A deferrable kill that is written on its own after all (a level change): its stages guard the bytes
                    // the journal is about to write, so they are undone (the later one first), the journal is written and
                    // the kill stages again from the new durable state.
                    settlement.ResetHuntStage?.Invoke();
                    settlement.ResetAfkStage?.Invoke();
                    settlement.ResetTaskStage?.Invoke();
                    await player.FieldGains!.FlushLockedAsync();
                }
            }
            if (settlement.Committed) PostShares(outcome);
        }
        catch
        {
            // A failed apply/notice cannot resurrect a committed source. The owned writer quarantines
            // ambiguous/failed live state; restart and login reload the durable bag and progression.
            try
            {
                // Committed already set: this kill's reward was published, so it is never re-staged for another kill.
                if (settlement.Committed || await _character.RewardSourceCommittedAsync(settlement.SourceKey))
                {
                    settlement.Committed = true;
                    // Failed Apply cannot safely run room/quest callbacks on an old owner snapshot.
                    // Abort the attachment; process recovery reloads the committed outcome and durable obligations.
                    player.CancelPendingCharacterIntents();
                    player.AbortForRecovery();
                }
                else
                {
                    monster.RewardCommit = null;
                    // Not committed: undo the stages, the later one first as a retry does (a stage restores the wrapper it
                    // found, so undoing AFK under a hunt stage would bring back a stale one). An AFK stage left behind would
                    // hold the lazy clock writes for the session.
                    settlement.ResetHuntStage?.Invoke();
                    settlement.ResetAfkStage?.Invoke();
                    settlement.ResetTaskStage?.Invoke();
                    settlement.TaskParticipantIds = null; // the retry reserves whoever is credited by then
                }
            }
            catch
            {
                settlement.OutcomeUnknown = true;
                player.CancelPendingCharacterIntents();
                player.AbortForRecovery();
            }
            throw;
        }
    }

    /// <summary>Stages the kill's task, AFK and Hunt records and runs its reward exchange (under the character lock).</summary>
    private async Task<List<InvItem>> StageAndExchangeAsync(GameSession player, MonsterUnit monster, RewardSettlement settlement,
        KillOutcome outcome)
    {
        var role = outcome.Role;
        _character.StageKillTaskObligations?.Invoke(player, monster, settlement);
        // A retry re-stages: the later stage is undone first, so the AFK reset never restores a stale wrapper.
        settlement.ResetHuntStage?.Invoke();
        var items = outcome.Items;
        DBRestrictInfo? restrict = null;
        if (outcome.Note is { } note && ExplorationNotes?.Spend(player, note) is { } remaining)
        {
            items = [.. items, (note.Item, 1)];
            restrict = player.Season.Restrictions!.Clone();
            restrict.RestrictCount[remaining.Id] = remaining;
        }
        StageAfkKill?.Invoke(player, monster, settlement, items, outcome.BaseExp, outcome.JobExp);
        StageHuntKill?.Invoke(player, monster, settlement);
        settlement.LibraryMonster = monster.Template.NpcId;
        return await _character.ExchangeLockedAsync(player, new ExchangeRequest
        {
            Goods = items,
            Popup = false,
            Sync = items.Count > 0,
            BaseExp = outcome.BaseExp,
            JobExp = outcome.JobExp,
            RewardSettlement = settlement,
            Persist = tx =>
            {
                settlement.Enlist?.Invoke(tx);
                if (restrict != null) tx.RoleBlob(role.Id, "life_restrict", restrict.ToByteArray());
            },
            Committed = () =>
            {
                settlement.Applied?.Invoke();
                if (restrict == null) return;
                player.Season.Restrictions = restrict;
                outcome.NoteGranted = true;
                outcome.Items = items;
            },
        }) ?? [];
    }

    /// <summary>The killer's own reward for a kill nobody shares.</summary>
    internal (List<(int Entry, int Count)> Items, long BaseExp, long JobExp) ResolveKill(GameSession player, MonsterUnit monster, bool bonus, bool fieldAutoBattle = false)
    {
        if (ResolveKillForTest != null) return ResolveKillForTest(player, monster);
        var (items, pool) = KillPool(player, monster, bonus);
        long baseExp = KillerExp(player, monster, pool, fieldAutoBattle);
        return (items, baseExp, _character.JobExpFromBase(baseExp));
    }

    /// <summary>
    /// The drops and the EXP pool of a kill: the Base EXP items dropped, times the party bonus (TeamExpBuffNum by the
    /// killer's group on the map). Each recipient's own factors come after (<see cref="PersonalExp"/>).
    /// </summary>
    private (List<(int Entry, int Count)> Items, long Pool) KillPool(GameSession player, MonsterUnit monster, bool bonus)
    {
        if (KillPoolForTest != null) return KillPoolForTest(player, monster);
        // Team-boss personal awards have their own durable dungeon obligation; ordinary loot stays empty.
        if (player.DungeonAttempt is { Plan.Multi: not null } dungeon && monster.InstanceId == dungeon.Room.Id)
            return ([], 0);
        if (_data.Row("NPCConfig", monster.Template.NpcId) is not { } npc) return ([], 0);
        var drops = new List<(int Entry, int Count)>();
        int partyRate = _teams.DropBonus(player);
        foreach (var (row, maps) in KillDropRows(_data, npc, bonus))
            if (maps.Count == 0 || maps.Contains(player.SceneEntry)) RollPools(row, player, drops, monster.Template.Level, partyRate);

        foreach (var extra in ExtraKillDrops.Handlers) drops.AddRange(extra(player, monster));
        long pool = drops.Where(d => d.Entry == BaseExpItem).Sum(d => (long)d.Count);
        var items = drops.Where(d => d.Entry is not (BaseExpItem or JobExpItem) && _data.Row("ItemConfig", d.Entry) != null).ToList();
        if (pool > 0) pool = Math.Max(1, pool * _teams.ExpBonus(player) / 10000);
        return (items, pool);
    }

    /// <summary>
    /// One recipient's Base EXP from its part of a kill's pool: its own level gap to the monster (LvExpCorrectionConfig,
    /// at least 1 EXP from a kill that pays EXP, docs/systems/monster-ai.md), the FieldExpRates rule of its own level, and
    /// the Odin Statue's field bonus when it is the killer fighting on field auto-battle (docs/systems/leveling.md).
    /// </summary>
    private long PersonalExp(GameSession who, MonsterUnit monster, long exp, bool fieldAutoBattle)
    {
        if (exp <= 0) return 0;
        long level = who.Progress!.Level;
        exp = Math.Max(1, exp * Correction((int)Math.Clamp(level - monster.Template.Level, -200, 200)) / 10000);
        exp = ScaleFieldExp(monster.Template.NpcId, level, exp);
        if (fieldAutoBattle && who.Instances.OdinStatue is { CurLv: > 0 } statue)
            exp += exp * _statueFieldExp.GetValueOrDefault(statue.CurLv) / 10000;
        return exp;
    }

    /// <summary>The killer's Base EXP: its own factors, then the BaseExpAddConfig catch-up below the server level
    /// (CharacterService.LevelRules). A member's catch-up comes with its own grant (CharacterService.AddExpAsync).</summary>
    private long KillerExp(GameSession player, MonsterUnit monster, long part, bool fieldAutoBattle) =>
        _character.WithPursueBonus(player.Progress!.Level, PersonalExp(player, monster, part, fieldAutoBattle));

    /// <summary>
    /// PartyExpShare (inferred, an operator option, on by default): a kill's EXP pool shared with the killer's party members
    /// alive on its map line (TeamService.SameMapMembers). Split divides the pool evenly between the killer and them, Full
    /// gives each of them all of it; then each part gets its recipient's own factors (<see cref="PersonalExp"/>). The
    /// members' parts are granted after the kill commits (<see cref="PostShares"/>) as each member's own EXP grant, which
    /// adds its Job EXP and catch-up once.
    /// </summary>
    private (List<(int Entry, int Count)> Items, long BaseExp, long JobExp, List<(GameSession Member, long Exp)> Shares)
        ResolveKillWithParty(GameSession player, MonsterUnit monster, bool bonus, bool fieldAutoBattle)
    {
        var members = _partyShare != null && _loop != null ? _teams.SameMapMembers(player) : [];
        if (members.Count == 0 || ResolveKillForTest != null)
        {
            var (items, baseExp, jobExp) = ResolveKill(player, monster, bonus, fieldAutoBattle);
            var stub = StubShares(members, ref baseExp, ref jobExp);
            return (items, baseExp, jobExp, stub);
        }
        var (drops, pool) = KillPool(player, monster, bonus);
        if (pool <= 0) return (drops, 0, 0, []);
        long part = Part(pool, members.Count);
        long killer = KillerExp(player, monster, part, fieldAutoBattle);
        var shares = members.Select(m => (m, PersonalExp(m, monster, part, false))).Where(s => s.Item2 > 0).ToList();
        return (drops, killer, _character.JobExpFromBase(killer), shares);
    }

    private long Part(long pool, int members) =>
        _partyShare?.Mode == PartyExpShareMode.Split ? Math.Max(1, pool / (members + 1)) : pool;

    /// <summary>Tests that fix the killer's reward (ResolveKillForTest) share it as the pool, with no personal factors.</summary>
    private List<(GameSession Member, long Exp)> StubShares(List<GameSession> members, ref long baseExp, ref long jobExp)
    {
        if (members.Count == 0 || baseExp <= 0) return [];
        long part = Part(baseExp, members.Count);
        if (part != baseExp) (baseExp, jobExp) = (part, _character.JobExpFromBase(part));
        return [.. members.Select(m => (m, part))];
    }

    /// <summary>Each member's part as that role's own EXP grant, once, after the killer's reward committed. A part lost to a
    /// crash in between is not granted again (inferred: an operator option, not a durable obligation of the kill).</summary>
    private static readonly TimeSpan SharePatience = TimeSpan.FromSeconds(60);

    private void PostShares(KillOutcome outcome)
    {
        if (outcome.SharesPosted || _loop == null || outcome.Monster is not { } monster) return;
        outcome.SharesPosted = true;
        foreach (var (member, exp) in outcome.Shares)
        {
            var role = member.Role;
            bool Current() => role != null && ReferenceEquals(member.Role, role) && member.Progress != null
                && member.Attachment?.Cancelled != true;
            _loop.PostOwned(member, async () =>
            {
                // A share of an ordinary field kill may join the member's field journal (stage C3.5). A full writer queue
                // refuses it before anything applies: it waits for room instead of losing the member's EXP.
                await _character.AddExpAsync(member, exp, 0, Current, fieldShare: monster.RewardSettlement?.Deferrable == true,
                    patience: SharePatience);
                if (Current()) await PartyShareGranted.InvokeAsync(member, monster);
            }, "party exp share");
        }
    }

    /// <summary>FieldExpRates (inferred): an open-field monster (NPCConfig._iWildMonsters 1) pays the rate of the killer's level.</summary>
    internal long ScaleFieldExp(int npcId, long level, long exp)
    {
        var rules = _fieldExp;
        return rules.Length > 0 && NPCConfig.Get(_data, npcId)?.WildMonsters == 1 ? FieldExpRates.Scale(rules, level, exp) : exp;
    }

    /// <summary>Tests: the drop rolls follow this seed, so two kills of one monster roll the same.</summary>
    internal void SeedRollsForTest(int seed) => _random = new Random(seed);

    /// <summary>The field EXP rules in force.</summary>
    public IReadOnlyList<FieldExpRule> FieldExpRules => _fieldExp;

    /// <summary>"!fieldexp": replaces the rules in force, in memory until the next start (the configuration is not written).</summary>
    public void SetFieldExpRules(IEnumerable<FieldExpRule> rules) => _fieldExp = FieldExpRates.Valid(rules);

    /// <summary>"!fieldexp reset": the rules of Ro3Emu:FieldExpRates again.</summary>
    public void ResetFieldExpRules() => _fieldExp = _configuredFieldExp;

    private async Task KilledAsync(GameSession player, MonsterUnit monster)
    {
        await PrepareKilledAsync(player, monster); // also covers existing service/test callbacks
        if (!_outcomes.Remove(monster, out var outcome)) return;
        monster.RewardSettlement!.ReleaseCommittedStages();
        var role = outcome.Role;
        if (!ReferenceEquals(player.Role, role) || player.Attachment?.Cancelled == true) return;
        using (await CharacterService.LockAsync(player, flush: false)) // presentation only: no field checkpoint
        {
            if (!ReferenceEquals(player.Role, role) || player.Attachment?.Cancelled == true) return;
            await monster.RewardSettlement!.PresentAsync();
            if (outcome.NoteGranted && SyncExplorationRestriction != null) await SyncExplorationRestriction(player);
            if (outcome.Items.Count > 0)
            {
                var notify = new GetRewardNotify
                {
                    Position = monster.Pos, TargetEntry = monster.Template.NpcId,
                    TargetUid = role.Id, RewardType = { RewardDrop }
                };
                var unshown = new List<InvItem>(outcome.Granted);
                foreach (var (entry, count) in outcome.Items)
                    notify.Rewards.AddRange(DropInfos(unshown, entry, count));
                await player.SendGameAsync(CharacterService.GetRewardNotify, notify);
            }
        }
        var granted = outcome.Items.Select(i => (i.Entry, Count: (long)i.Count)).ToList();
        if (outcome.BaseExp > 0) granted.Add((BaseExpItem, outcome.BaseExp));
        if (outcome.JobExp > 0) granted.Add((JobExpItem, outcome.JobExp));
        foreach (var handler in KillDropsGranted.Handlers)
        {
            if (!ReferenceEquals(player.Role, role) || player.Attachment?.Cancelled == true) return;
            await handler(player, monster, granted);
        }
        if (_log.IsEnabled(LogLevel.Debug))
            _log.LogDebug("{Name} durable loot from {Npc}: exp {Exp}, source {Source}",
                role.Name, monster.Template.NpcId, outcome.BaseExp, monster.RewardSource!.Key);
    }
    /// <summary>
    /// The 31322 drop notice's entries for one looted row. The client keeps these infos for the pickup float and passes them to
    /// FastUseManager.AddFastUse (LC_DroppedItemManager -> LC_TipHelper.PopRewardTip, ManifestTypeFloat), whose
    /// LC_EquipmentHelper.CanFastEquip offers to wear a piece only when its kEquipInfo is appraised, it has an
    /// instance id and its iScore beats the worn one. So each piece of equipment that reached the bag is described as
    /// the bag item itself; anything else stays entry and count. (inferred) the original's drop notice carries the same.
    /// </summary>
    private IEnumerable<ItemBaseInfo> DropInfos(List<InvItem> unshown, int entry, int count)
    {
        for (int index; count > 0 && (index = unshown.FindIndex(item => item.Entry == entry)) >= 0; count--)
        {
            var piece = unshown[index];
            unshown.RemoveAt(index);
            if (_character.EquipmentInfo(piece) is not { } info) break;
            yield return info;
        }
        if (count > 0)
        {
            var info = _character.NoticeItem(entry, count);
            info.ItemInfos[10001] = new ItemAttrValue { LongVal = 0 };
            yield return info;
        }
    }

    /// <summary>MultiverseGroupConfig id â†’ the playbook's value, else _iValue_default (playbook 0 here).</summary>
    private long Resolve(long multiverseId) => Resolve(_data, multiverseId);

    private static long Resolve(GameData data, long multiverseId) =>
        multiverseId > 0 && data.Row("MultiverseGroupConfig", multiverseId) is { } mg ? GameData.Int(mg, "_iValue_default") : 0;

    /// <summary>
    /// The drop rows a kill of <paramref name="npc"/> rolls, each with the maps it is limited to (empty: every map):
    /// the NPCDropConfig environment row of _iDrop, then each _iNormalDrop NpcNormalDropConfig row. The web panel's
    /// monster database lists the same rows.
    /// </summary>
    internal static IEnumerable<(JsonElement Row, IReadOnlyList<long> Maps)> KillDropRows(GameData data, JsonElement npc, bool bonus)
    {
        // (inferred) NPCDropConfig environment 0 is reduced and 1 is Bonus Time: the former carries
        // small EXP at player levels 1-99, the latter larger EXP. Fatigue environment 2 has no proven trigger.
        // _iNormalDrop remains additive under its own level/map conditions; no numeric multiplier is invented.
        if (Resolve(data, GameData.Int(npc, "_iDrop")) is var dropId and > 0 && data.Row("NPCDropConfig", dropId) is { } nd
            && nd.ValueKind == JsonValueKind.Object && nd.TryGetProperty(bonus ? "1" : "0", out var env))
            yield return (env, []);
        if (!npc.TryGetProperty("_iNormalDrop", out var normals) || normals.ValueKind != JsonValueKind.Array) yield break;
        foreach (var n in normals.EnumerateArray())
        {
            if (GameData.Number(n) is not { } nid || Resolve(data, (long)nid) is not (var id and > 0) || data.Row("NpcNormalDropConfig", id) is not { } row) continue;
            var maps = new List<long>();
            if (row.TryGetProperty("_iMapId", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var m in list.EnumerateArray())
                    if (GameData.Number(m) is { } map) maps.Add((long)map);
            yield return (row, maps);
        }
    }

    /// <summary>The DropPoolConfig ids a drop row names in its _iDropPoolN fields.</summary>
    internal static IEnumerable<long> DropPools(JsonElement row)
    {
        foreach (var p in row.EnumerateObject().Where(p => p.Name.StartsWith("_iDropPool", StringComparison.Ordinal)))
            if (GameData.Number(p.Value) is { } poolId) yield return (long)poolId;
    }

    /// <summary>A DropPoolConfig row's slots _iDropGroup_1..16: [group, chance per million, rolls, picks].</summary>
    internal static IEnumerable<(long Group, double Chance, int Rolls, int Picks)> PoolSlots(JsonElement pool)
    {
        for (int slot = 1; slot <= 16; slot++)
        {
            if (!pool.TryGetProperty($"_iDropGroup_{slot}", out var g) || g.ValueKind != JsonValueKind.Array || g.GetArrayLength() < 2) continue;
            long group = (long)(GameData.Number(g[0]) ?? 0);
            double chance = GameData.Number(g[1]) ?? 0;
            int rolls = g.GetArrayLength() >= 3 ? Math.Clamp((int)(GameData.Number(g[2]) ?? 1), 1, 1000) : 1;
            int picks = g.GetArrayLength() >= 4 ? Math.Max(1, (int)(GameData.Number(g[3]) ?? 1)) : 1;
            yield return (group, chance, rolls, picks);
        }
    }

    /// <summary>
    /// Every _iDropPoolN of a row; each pool slot [group, chance per million, rolls, picks] is rolled "rolls" times
    /// independently (MVP first-strike pool 21001 = [2020, 100%, 30, 1] = 30 x 1000 Minted Coin).
    /// </summary>
    /// <summary>A kill's pools: <paramref name="monsterLevel"/> is the slain monster's level (DropAttenuationConfig); a
    /// DropGroupConfig row with an _iQuestLimit drops only while the killer has that quest under way.</summary>
    /// <param name="rate">â€± applied to each slot's chance, capped at certain (TeamService.DropBonus): a slot that always
    /// drops, like the EXP slots, is not drawn twice.</param>
    private void RollPools(JsonElement row, GameSession player, List<(int, int)> drops, int monsterLevel, int rate = 10000)
    {
        foreach (long poolId in DropPools(row))
            RollPool(poolId, player.Progress!, drops, null, monsterLevel, quest => TaskService.IsActive(player, quest), rate);
    }

    private void RollPool(long poolId, GameSession player, List<(int, int)> drops, List<(int Entry, int Count, int Bind)>? bound = null)
        => RollPool(poolId, player.Progress!, drops, bound);

    private void RollPool(long poolId, RoleProgress progress, List<(int, int)> drops, List<(int Entry, int Count, int Bind)>? bound = null,
        int monsterLevel = DropAttenuation.NoMonster, Func<long, bool>? questActive = null, int rate = 10000)
    {
        if (_data.Row("DropPoolConfig", poolId) is not { } pool) return;
        foreach (var (group, chance, rolls, picks) in PoolSlots(pool))
        {
            double odds = Math.Min(1_000_000d, (double)chance * rate / 10000);
            for (int r = 0; r < rolls; r++)
            {
                if (_random.NextDouble() * 1_000_000 >= odds) continue;
                PickFromGroup(group, progress, drops, bound, monsterLevel, questActive, picks);
            }
        }
    }

    /// <summary>
    /// An award id (MultiverseGroupConfig â†’ AwardConfig[0]._iDropPool â†’ DropPoolConfig), rolled for this player;
    /// same item ids merged. Used for MVP rewards.
    /// </summary>
    public List<(int Entry, int Count)> RollAward(long multiverseId, GameSession player)
    {
        var drops = new List<(int, int)>();
        if (AwardPool(_data, multiverseId) is var pool and > 0) RollPool(pool, player, drops);
        return [.. drops.GroupBy(d => d.Item1).Select(g => (g.Key, g.Sum(d => d.Item2)))];
    }

    /// <summary>The DropPoolConfig id an award id rolls (MultiverseGroupConfig â†’ AwardConfig[0]._iDropPool), else 0.
    /// The web panel's monster database lists an MVP's rewards from the same pools.</summary>
    internal static long AwardPool(GameData data, long multiverseId) =>
        Resolve(data, multiverseId) is var awardId and > 0 && data.Row("AwardConfig", awardId) is { ValueKind: JsonValueKind.Array } rows
            && rows.GetArrayLength() > 0 && GameData.Int(rows[0], "_iDropPool") is var pool and > 0 ? pool : 0;

    /// <summary>One DropPoolConfig draw for this player, each chosen DropGroupConfig._iBind retained, same goods merged.</summary>
    public List<(int Entry, int Count, int Bind)> RollPoolBound(long poolId, RoleProgress progress)
    {
        var bound = new List<(int Entry, int Count, int Bind)>();
        RollPool(poolId, progress, [], bound);
        return [.. bound.GroupBy(x => (x.Entry, x.Bind)).Select(g => (g.Key.Entry, g.Sum(x => x.Count), g.Key.Bind))];
    }

    /// <summary>Stage-box pool draw with each chosen DropGroupConfig._iBind retained (draw rules inferred).</summary>
    public List<(int Entry, int Count, int Bind)> RollAwardBound(long awardId, GameSession player)
        => RollAwardBound(awardId, player.Progress!);

    /// <summary>Roll the same configured award for a committed offline dungeon participant.</summary>
    public List<(int Entry, int Count, int Bind)> RollAwardBound(long awardId, RoleProgress progress)
    {
        var bound = new List<(int Entry, int Count, int Bind)>();
        if (_data.Row("AwardConfig", awardId) is { } raw)
        {
            var row = raw.ValueKind == JsonValueKind.Array && raw.GetArrayLength() > 0 ? raw[0] : raw;
            if (row.ValueKind == JsonValueKind.Object && GameData.Int(row, "_iDropPool") is var pool and > 0)
                RollPool(pool, progress, [], bound);
        }
        return [.. bound.GroupBy(x => (x.Entry, x.Bind)).Select(g => (g.Key.Entry, g.Sum(x => x.Count), g.Key.Bind))];
    }

    /// <summary>
    /// Auction source awards include fixed _kAward grants as well as _iDropPool draws. Lua_CFG_AwardConfig
    /// GetAwardList reads fixed tuples including binding; guild award arrays carry _kServerOpenDay ranges.
    /// (inferred) Those ranges are inclusive and choose the first matching row. Keep the pool-only overload above
    /// unchanged because DailyActivityService already grants its fixed rewards separately.
    /// </summary>
    public List<(int Entry, int Count, int Bind)> RollAuctionAwardBound(long awardId, RoleProgress progress, int serverOpenDay)
    {
        if (_data.Row("AwardConfig", awardId) is not { } raw)
            throw new InvalidOperationException($"Invalid auction award {awardId}.");
        var candidates = raw.ValueKind == JsonValueKind.Array ? raw.EnumerateArray().ToArray() : [raw];
        var row = candidates.FirstOrDefault(candidate => candidate.ValueKind == JsonValueKind.Object
            && (!candidate.TryGetProperty("_kServerOpenDay", out var days) || days.ValueKind != JsonValueKind.Array
                || days.GetArrayLength() < 2 || serverOpenDay >= (GameData.Number(days[0]) ?? 1)
                    && serverOpenDay <= (GameData.Number(days[1]) ?? int.MaxValue)));
        if (row.ValueKind != JsonValueKind.Object) return [];
        var goods = new List<(int Entry, int Count, int Bind)>();
        if (row.TryGetProperty("_kAward", out var fixedGoods) && fixedGoods.ValueKind == JsonValueKind.Array)
            foreach (var tuple in fixedGoods.EnumerateArray())
            {
                if (tuple.ValueKind != JsonValueKind.Array || tuple.GetArrayLength() < 2)
                    throw new InvalidOperationException($"Invalid fixed auction award {awardId}.");
                goods.Add((checked((int)(GameData.Number(tuple[0]) ?? 0)),
                    checked((int)(GameData.Number(tuple[1]) ?? 0)),
                    tuple.GetArrayLength() > 2 ? checked((int)(GameData.Number(tuple[2]) ?? 0)) : 0));
            }
        if (GameData.Int(row, "_iDropPool") is var pool and > 0)
            RollPool(pool, progress, [], goods);
        return [.. goods.GroupBy(g => (g.Entry, g.Bind)).Select(g => (g.Key.Entry, g.Sum(x => x.Count), g.Key.Bind))];
    }

    private void PickFromGroup(long group, GameSession player, List<(int, int)> drops, List<(int Entry, int Count, int Bind)>? bound = null)
        => PickFromGroup(group, player.Progress!, drops, bound);

    /// <summary>
    /// Up to <paramref name="picks"/> different rows by weight (DropPicks). A row with _iQuestLimit is a quest drop (DropGroupConfig 144: Card: Poring, _iQuestLimit 10102100,
    /// the quest the dropping Egg Thief wave plays): it is a candidate only when <paramref name="questActive"/> says the
    /// quest is accepted and not yet delivered (inferred); without one (awards, AFK stages) it never is.
    /// </summary>
    internal void PickFromGroup(long group, RoleProgress progress, List<(int, int)> drops, List<(int Entry, int Count, int Bind)>? bound = null,
        int monsterLevel = DropAttenuation.NoMonster, Func<long, bool>? questActive = null, int picks = 1)
    {
        if (_data.Row("DropGroupConfig", group) is not { ValueKind: JsonValueKind.Array } rows) return;
        var p = progress;
        var candidates = rows.EnumerateArray().Where(r =>
        {
            if (GameData.Int(r, "_iWeights") <= 0 || GameData.Int(r, "_iActivityid") != 0) return false;
            if (GameData.Int(r, "_iQuestLimit") is var quest and not 0 && questActive?.Invoke(quest) != true) return false;
            long min = GameData.Int(r, "_iMinLevelLimit"), max = GameData.Int(r, "_iMaxLevelLimit");
            if (p.Level < min || max > 0 && p.Level > max) return false;
            return !r.TryGetProperty("_iJobLimit", out var jobs) || jobs.ValueKind != JsonValueKind.Array || jobs.GetArrayLength() == 0
                   || jobs.EnumerateArray().Any(j => GameData.Number(j) == p.Career);
        }).ToList();
        foreach (var r in DropPicks.Distinct(candidates, picks, _random.NextInt64))
        {
            int count = _random.Next((int)GameData.Int(r, "_iMinNumber"), (int)Math.Max(GameData.Int(r, "_iMinNumber"), GameData.Int(r, "_iMaxNumber")) + 1);
            int entry = (int)GameData.Int(r, "_kDropItem");
            int amount = _attenuation.Apply(r, Math.Max(1, count), p.Level, monsterLevel, _random);
            if (amount <= 0) continue;
            drops.Add((entry, amount));
            bound?.Add((entry, amount, (int)GameData.Int(r, "_iBind")));
        }
    }

    /// <summary>LvExpCorrectionConfig: player level â’ monster level â†’ ratio per 10000.</summary>
    private long Correction(int gap)
    {
        _expCorrection ??= _data.Table("LvExpCorrectionConfig").Values
            .GroupBy(r => (int)GameData.Int(r, "_iBaseLvGap"))
            .ToDictionary(g => g.Key, g => GameData.Int(g.First(), "_iLvDifferenceCorrection"));
        return _expCorrection.GetValueOrDefault(gap, 10000);
    }
}
