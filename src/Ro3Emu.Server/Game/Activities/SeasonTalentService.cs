using System.Collections.Concurrent;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Season talents: 5050 is the durable global/plan view; 83550 pays the next
/// SeasonTalentEffectConfig level, 83552 selects a plan, 83553 renames one. The original server's path and
/// plan policies are not captured: active-plan max-parent activation, five zero-based plans, and active-plan
/// total levels for tree thresholds are inferred from the client graph and PublicParamConfig.SchemeNum=5.
/// </summary>
public sealed partial class SeasonTalentService
{
    public const uint TalentSync = 5050, Upgrade = 83550, SetPlan = 83552, RenamePlan = 83553;
    private const long TalentFunction = 1003, ParentFunction = 10, TalentTask = 10103160, ParentTask = 10101170;
    // (inferred) server-side limits: five zero-based plans, eight Unicode scalars, three-second switch cooldown.
    private const int PlanCount = 5, NameMaxRunes = 8, SwitchCooldownSeconds = 3;
    private const int PvpNodeType = 4;
    private readonly GameData _data;
    private readonly CharacterService _character;
    private readonly FunctionService _functions;
    private readonly SeasonService _seasons;
    private readonly RoleStore _roles;
    private readonly ILogger<SeasonTalentService> _log;

    public SeasonTalentService(GameData data, CharacterService character, FunctionService functions,
        SeasonService seasons, RoleStore roles, ILogger<SeasonTalentService> log)
    {
        this._data = data;
        this._character = character;
        this._functions = functions;
        this._seasons = seasons;
        this._roles = roles;
        this._log = log;
        character.TalentAttributes = Attributes;
    }

    /// <summary>Called before the first login stat snapshot; (inferred) saved plans carry across seasons without reset.</summary>
    public void Load(GameSession session)
    {
        session.Season.SeasonTalent = _roles.LoadSeasonTalent(session.Role!.Id) is { } bytes
            ? DBSeasonTalent.Parser.ParseFrom(bytes) : new DBSeasonTalent();
        session.Season.TalentEffectsEnabled = false; // TaskService has not loaded this role's quest state yet.
        session.Season.TalentPlanSwitchUtc = default;
        session.TalentSkillModifiers = [];
        session.TalentProcBuffs = [];
        session.TalentBuffAttributes = [];
        Seed(session.Season.SeasonTalent);
    }

    /// <summary>Called after 5027 and before 5056, also when quests or progress change.</summary>
    public async Task SyncAsync(GameSession session)
    {
        // A friend-count refresh can settle quests just after login. While the tree is still locked
        // this would recreate all six node maps only to find that the client already has them.
        if (session.Season.TalentIdentity is ByteString snapshot && !session.Season.TalentEffectsEnabled
            && session.Synced.SamePacked(TalentSync, snapshot) && !Available(session))
        {
            CharacterService.NextVersion(session, TalentSync);
            return;
        }
        if (session.Season.SeasonTalent == null) return;
        // The DAL expects configured tree and node keys in 5050. An empty map can crash its overlay.
        if (!HasTalentGraph()) return;
        bool before = session.Season.TalentEffectsEnabled;
        var oldTrees = session.Season.SeasonTalent.UnlockedTrees.ToDictionary(kv => kv.Key, kv => kv.Value);
        var oldNodes = session.Season.SeasonTalent.UnlockedNode.ToDictionary(kv => kv.Key, kv => kv.Value);
        session.Season.TalentEffectsEnabled = Available(session);
        BuildUnlocks(session);
        // Unlocks change in place; a combat path reading the stats before the refresh below must not reuse the old sheet.
        session.DropStatsMemo();
        await CharacterService.SyncAsync(session, TalentSync, session.Season.SeasonTalent, session.Season.SeasonTalent.Clone);
        // Seeding false map keys at login cannot alter stats; avoid an extra pre-world 31008.
        if (before != session.Season.TalentEffectsEnabled || (session.Season.TalentEffectsEnabled
            && (!Same(oldTrees, session.Season.SeasonTalent.UnlockedTrees)
                || !Same(oldNodes, session.Season.SeasonTalent.UnlockedNode)))) await _character.RefreshStatsAsync(session);
        await RefreshEffectsAsync(session);
    }

    private static bool Same(IReadOnlyDictionary<long, bool> old, IDictionary<long, bool> now) =>
        old.Count == now.Count && old.All(kv => now.TryGetValue(kv.Key, out bool value) && value == kv.Value);

    private bool Available(GameSession s) => s.Role != null && s.Progress != null && s.Tasks != null
        && HasTalentGraph()
        && TaskService.IsDelivered(s, ParentTask) && TaskService.IsDelivered(s, TalentTask)
        && _functions.IsOpen(s, ParentFunction) && _functions.IsOpen(s, TalentFunction)
        && Trees().Any(Applies);

    /// <summary>Use 83552's unlock and cooldown policy when Genre changes the active talent plan.</summary>
    internal int ValidateGenrePlan(GameSession session, DBSeasonTalent state, int index, bool replaceCurrent = false)
    {
        if (index == state.CurPlanId && !replaceCurrent) return 0;
        if (!Available(session)) return ErrorCodes.FeatureUnavailable;
        if (index is < 0 or >= PlanCount || !state.Plan.ContainsKey(index)) return ErrorCodes.Parameter;
        if (index != state.CurPlanId && session.UtcNow - session.Season.TalentPlanSwitchUtc < TimeSpan.FromSeconds(SwitchCooldownSeconds)) return ErrorCodes.Cooldown;
        state.CurPlanId = index;
        BuildUnlocks(session, state);
        return 0;
    }

    internal async Task SyncGenrePlanAsync(GameSession session)
    {
        await CharacterService.SyncAsync(session, TalentSync, session.Season.SeasonTalent!, session.Season.SeasonTalent!.Clone);
        await RefreshEffectsAsync(session);
    }

    private bool HasTalentGraph() => Trees().Any(tree => tree.Id > 0) && Nodes().Count > 0;

    private bool Applies(TalentTree tree) => tree.Books.Contains(_seasons.PlayBook);

    private void Seed(DBSeasonTalent state)
    {
        // (inferred) plan keys 0..4, default 0: the client labels a key by key+1 (LC_DAL_SeasonTalent.GetPlanNameByPlan).
        if (state.CurPlanId is < 0 or >= PlanCount) state.CurPlanId = 0;
        for (int planId = 0; planId < PlanCount; planId++)
        {
            if (!state.Plan.TryGetValue(planId, out var plan)) state.Plan[planId] = plan = new SeasonTalentPlan();
            foreach (var node in Nodes())
                if (!plan.TalentNodes.ContainsKey(node.Id)) plan.TalentNodes[node.Id] = new DBSeasonTalentNode { TalentId = node.Id };
        }
    }

    private void BuildUnlocks(GameSession s, DBSeasonTalent? candidate = null)
    {
        var state = candidate ?? s.Season.SeasonTalent!;
        s.Season.TalentEffectsEnabled = Available(s);
        Seed(state);
        var active = state.Plan[state.CurPlanId];
        long total = TalentLevel(state, active);
        state.UnlockedTrees.Clear();
        long? oathMax = null;
        foreach (var tree in Trees())
        {
            if (tree.Id <= 0) continue;
            bool unlocked = s.Season.TalentEffectsEnabled && Applies(tree)
                && _functions.ConditionMet(s, tree.Condition) && total >= tree.NeedLevel;
            state.UnlockedTrees[tree.Id] = unlocked;
            // (inferred) the oath cap is the largest cap marker on an eligible, unlocked tree.
            if (unlocked) oathMax = Math.Max(oathMax ?? long.MinValue, tree.PvpLimit);
        }
        state.BattleOathMaxLevel = oathMax ?? 0;
        // Every configured node is rewritten below, so existing entries are updated in place (a login used to
        // rebuild both maps several times: ~22% of the loop's allocations in a login storm); entries of nodes the
        // table no longer has are dropped as the old clear did.
        var nodes = Nodes();
        var plans = state.Plan.Values.ToArray(); // once, not two map views and enumerators per node
        foreach (var node in nodes)
        {
            long id = node.Id, tree = node.Tree;
            bool pvp = node.Type == PvpNodeType;
            bool activated = state.UnlockedTrees.GetValueOrDefault(tree) && (pvp
                ? state.BattleOathMaxLevel > 0 : total >= node.NeedLevel
                    && (node.Start || ParentMaxed(active, id, tree)));
            state.UnlockedNode[id] = activated;
            // (inferred) the global node view exposes highest paid level across plans; selected-plan levels remain separate.
            long level = 0;
            if (pvp) level = state.BattleOathLevel;
            else foreach (var p in plans) if (p.TalentNodes.TryGetValue(id, out var n) && n.CurrentLevel > level) level = n.CurrentLevel;
            if (state.TalentNodes.TryGetValue(id, out var global)) { global.TalentId = id; global.CurrentLevel = level; global.IsActivated = activated; }
            else state.TalentNodes[id] = new DBSeasonTalentNode { TalentId = id, CurrentLevel = level, IsActivated = activated };
            foreach (var plan in plans)
            {
                plan.TalentNodes[id].IsActivated = activated;
                // The DAL overlays selected plan nodes after global nodes, including the shared oath node.
                if (pvp) plan.TalentNodes[id].CurrentLevel = state.BattleOathLevel;
            }
        }
        if (state.UnlockedNode.Count != _nodeIds!.Count)
            foreach (long stale in state.UnlockedNode.Keys.Where(k => !_nodeIds.Contains(k)).ToArray()) state.UnlockedNode.Remove(stale);
        if (state.TalentNodes.Count != _nodeIds.Count)
            foreach (long stale in state.TalentNodes.Keys.Where(k => !_nodeIds.Contains(k)).ToArray()) state.TalentNodes.Remove(stale);
    }

    private sealed record TalentNode(long Id, long Tree, long Type, long NeedLevel, bool Start);
    private sealed record TalentTree(long Id, long[] Books, long Condition, long NeedLevel, long PvpLimit);

    /// <summary>SeasonTalentTreeConfig's rows (table order), read once: a login rebuilt the unlocks several times,
    /// each time looking every field up in the JSON rows.</summary>
    private TalentTree[] Trees() => _trees ??= [.. SeasonTalentTreeConfig.All(_data).Select(row =>
        new TalentTree(row.Id, row.MultiverseArray, row.TreeCondition, row.NeedLevel, row.UpPvPLvLimit))];
    private TalentTree[]? _trees;

    /// <summary>SeasonTalentConfig's nodes (id &gt; 0, table order) and each node's same-tree parents with their caps,
    /// indexed once: ParentMaxed scanned all 232 rows for every node of every rebuild.</summary>
    private IReadOnlyList<TalentNode> Nodes()
    {
        if (_nodes != null) return _nodes;
        var rows = SeasonTalentConfig.All(_data).ToArray();
        var parents = new Dictionary<(long Node, long Tree), List<(long Parent, long Max)>>();
        foreach (var candidate in rows)
        {
            long tree = candidate.TalentTreeId, parent = candidate.Id, max = candidate.MaxLevel;
            foreach (long child in candidate.Afterids)
            {
                var key = (child, tree);
                if (!parents.TryGetValue(key, out var list)) parents[key] = list = [];
                list.Add((parent, max));
            }
        }
        _parents = parents.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());
        var nodes = rows.Select(r => new TalentNode(r.Id, r.TalentTreeId, r.Type, r.NeedLevel, r.IsStartPoint == 1))
            .Where(n => n.Id > 0).ToArray();
        _nodeIds = [.. nodes.Select(n => n.Id)];
        return _nodes = nodes;
    }

    private TalentNode[]? _nodes;
    private HashSet<long>? _nodeIds;
    private Dictionary<(long Node, long Tree), (long Parent, long Max)[]>? _parents;

    private bool ParentMaxed(SeasonTalentPlan active, long nodeId, long tree)
    {
        Nodes();
        if (_parents!.TryGetValue((nodeId, tree), out var parents))
            foreach (var (parent, max) in parents)
                if (max > 0 && active.TalentNodes.TryGetValue(parent, out var n) && n.CurrentLevel >= max) return true;
        return false; // (inferred) one maxed incoming parent opens a branch, never an unearned child.
    }

    /// <summary>The "total Talent Lv" a tree's or node's _iNeedLevel names: the grade the talent panel shows
    /// (UI_Sys_Skill_SeasonTalentPanelCtrl._buildGradeNodeIDs/_refreshGrade), the sum of every node's level except the
    /// SkillPoint nodes. The chosen Profession_L/Profession_M count, and the battle oath at its shared level. A changed
    /// choice zeroes the old path before it sets the new one, so switching never raises the total. (inferred) The server
    /// checks the total the client shows.</summary>
    private long TalentLevel(DBSeasonTalent state, SeasonTalentPlan plan) => plan.TalentNodes.Sum(kv =>
        SeasonTalentConfig.Get(_data, kv.Key) is not { } row || row.Type == ChoiceNodeType ? 0
            : Math.Max(0, row.Type == PvpNodeType ? state.BattleOathLevel : kv.Value.CurrentLevel));

    /// <summary>The generated views decode JSON arrays on each access. Keep the immutable parts of the
    /// selected row with the lookup result. Equipment, buffs, skills and eligibility still come from the session.</summary>
    private sealed class TalentEffect
    {
        public SeasonTalentEffectConfig Config { get; }
        public long[][] Attrs { get; }
        public long[] SpecialEffectList { get; }
        public bool Supported { get; }

        public TalentEffect(SeasonTalentEffectConfig row)
        {
            Config = row;
            Attrs = row.Attrs;
            SpecialEffectList = row.SpecialEffectList;
            Supported = Attrs.Length > 0 && row.Costs.Length > 0 && SpecialEffectList.Length == 0
                && row.ProfessionId.Length == 0 && row.SkillPoint == 0 && row.SkillPointCosts == 0;
        }
    }

    private readonly ConcurrentDictionary<(long Group, long Level, int Career), TalentEffect?> _effects = new();

    private TalentEffect? Effect(long group, long level, int career) =>
        _effects.GetOrAdd((group, level, career), static (key, self) =>
            self.FindEffect(key.Group, key.Level, key.Career) is { } row ? new TalentEffect(row) : null, this);

    private SeasonTalentEffectConfig? FindEffect(long group, long level, int career)
    {
        SeasonTalentEffectConfig? generic = null;
        foreach (var row in SeasonTalentEffectConfig.All(_data))
        {
            if (row.Group != group || row.Level != level) continue;
            var jobs = row.JobId;
            if (jobs.Length == 0) generic = row;
            else if (jobs.Contains(career)) return row;
            else if (jobs.Contains(0)) generic = row;
        }
        return generic; // Lua CFG GetCfgByJob falls back to job 0.
    }

    private List<(int Entry, long Count)>? Costs(SeasonTalentEffectConfig effect)
    {
        var costs = new List<(int, long)>();
        foreach (var pair in effect.Costs)
        {
            if (pair.Length < 2) continue;
            long id = pair[0], amount = pair[1];
            if (id <= 0 || id > int.MaxValue || amount <= 0 || ItemConfig.Get(_data, id) == null) return null;
            costs.Add(((int)id, amount));
        }
        return costs.Count > 0 ? costs : null;
    }

    /// <summary>83550: lock validation, payment, plan/oath mutation and durable save as one role operation.</summary>
    public async Task UpgradeAsync(GameSession s, SeasonTalentUpgradeReq req)
    {
        if (SeasonTalentConfig.Get(_data, req.TalentId) is { Type: ProfessionBranchType or ProfessionOptionType })
        {
            await SelectProfessionAsync(s, req);
            return;
        }
        int result;
        using (await CharacterService.Lock(s))
        {
            result = UpgradeLocked(s, req.TalentId, out var cost, out var node, out var isOath);
            if (result == 0)
            {
                var next = s.Season.SeasonTalent!.Clone();
                if (isOath) next.BattleOathLevel++;
                else next.Plan[next.CurPlanId].TalentNodes[node].CurrentLevel++; // (inferred) ordinary purchases belong to one plan
                BuildUnlocks(s, next);
                if (cost!.Count == 0) result = await RefillAsync(s, next, node);
                else result = await PayAsync(s, next, node, isOath, cost);
            }
        }
        _log.LogInformation("{Name} talent {Node}: {Result}", s.Role?.Name, req.TalentId, result);
        await s.SendGameAsync(Upgrade, new SeasonTalentUpgradeResp { Result = result, TalentId = req.TalentId });
    }

    /// <summary>A level bought for the first time: the items paid and the plan saved in one operation.</summary>
    private async Task<int> PayAsync(GameSession s, DBSeasonTalent next, long node, bool isOath, List<(int Entry, long Count)> cost)
    {
        int result = 0;
        List<InvItem>? paid = null;
        try
        {
            var economy = _character.ProgressionEconomy(s, "cd13c/season-talent-upgrade", cost, [],
                new
                {
                    Node = node, Oath = isOath, Level = isOath ? next.BattleOathLevel
                    : next.Plan[next.CurPlanId].TalentNodes[node].CurrentLevel, Plan = next.CurPlanId
                });
            paid = await _character.ExchangeLockedAsync(s, new ExchangeRequest
            {
                Cost = cost,
                Popup = false,
                Sync = false,
                Persist = tx => { tx.RoleBlob(s.Role!.Id, "season_talent", next.ToByteArray()); tx.WithEconomy(economy); },
                Committed = () => s.Season.SeasonTalent = next,
                AsyncCommit = true,
            });
        }
        catch (Exception e) when (e is SqliteException or Accounts.Persistence.PersistenceException
            or InvalidOperationException)
        {
            _log.LogError(e, "Talent purchase {Node} for role {Role} rolled back", node, s.Role!.Id);
            result = ErrorCodes.Unknown;
        }
        if (result == 0 && paid == null) result = _character.ShortageOf(s, cost);
        if (paid != null)
        {
            await _character.ItemsChangedAsync(s, stats: false); // 5009 before 5050 and the reply
            await CharacterService.SyncAsync(s, TalentSync, next.Clone());
            await _character.RefreshStatsAsync(s);
            await RefreshEffectsAsync(s);
        }
        return result;
    }

    /// <summary>
    /// (inferred) A level this role has already paid for in another plan is set again for free: the global node view
    /// already shows the highest paid level across plans (BuildUnlocks), and a plan is a layout of those levels, not
    /// another purchase. Paying again for every level made a second plan cost a second build, and kept its Job Talents
    /// locked behind the plan's total Talent Lv until then.
    /// </summary>
    private async Task<int> RefillAsync(GameSession s, DBSeasonTalent next, long node)
    {
        if (s.Role is not { Id: var roleId }) return ErrorCodes.Parameter;
        try
        {
            var transaction = _roles.NewTransaction();
            transaction.RoleBlob(roleId, "season_talent", next.ToByteArray());
            await _roles.CommitAsync(transaction, "season-talent/refill", _ => s.Season.SeasonTalent = next);
        }
        catch (Exception e) when (e is SqliteException or Accounts.Persistence.PersistenceException or InvalidOperationException)
        {
            LogRefillFailed(_log, e, node, roleId);
            return ErrorCodes.Unknown;
        }
        await CharacterService.SyncAsync(s, TalentSync, next.Clone());
        await _character.RefreshStatsAsync(s);
        await RefreshEffectsAsync(s);
        return 0;
    }

    private int UpgradeLocked(GameSession s, long id, out List<(int Entry, long Count)>? cost, out long node, out bool oath)
    {
        cost = null; node = id; oath = false;
        if (s.Season.SeasonTalent == null || s.Progress == null || !Available(s)) return ErrorCodes.FeatureUnavailable;
        if (SeasonTalentConfig.Get(_data, id) is not { } row) return ErrorCodes.TalentInvalid;
        BuildUnlocks(s);
        s.DropStatsMemo(); // the unlocks changed in place (also when the upgrade is then refused)
        var state = s.Season.SeasonTalent;
        if (!state.UnlockedNode.GetValueOrDefault(id)) return ErrorCodes.TalentLocked;
        oath = row.Type == PvpNodeType;
        long current = oath ? state.BattleOathLevel : state.Plan[state.CurPlanId].TalentNodes[id].CurrentLevel;
        long cap = oath ? state.BattleOathMaxLevel : row.MaxLevel;
        if (cap <= 0 || current >= cap) return ErrorCodes.SkillMaxLevel;
        long group = row.LevelGroupId;
        if (group <= 0 || Effect(group, current + 1, s.Progress.Career) is not { Supported: true } effect)
            return ErrorCodes.FeatureUnavailable; // no invented connector, missing group or profession/special engine
        if (!oath && current < PaidLevel(state, id))
        {
            cost = [];
            return 0;
        }
        cost = Costs(effect.Config);
        if (cost == null) return ErrorCodes.FeatureUnavailable;
        return cost.GroupBy(c => c.Entry).Any(g => _character.CountOf(s, g.Key) < g.Sum(c => c.Count))
            ? _character.ShortageOf(s, cost) : 0;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Talent refill {Node} for role {Role} failed")]
    private static partial void LogRefillFailed(ILogger logger, Exception exception, long node, long role);

    /// <summary>The highest level of a node paid for in any plan.</summary>
    private static long PaidLevel(DBSeasonTalent state, long id) =>
        state.Plan.Values.Max(p => p.TalentNodes.TryGetValue(id, out var n) ? n.CurrentLevel : 0);

    /// <summary>83552: all plans have complete node maps so the client's overlay clears old levels; (inferred) 3s cooldown.</summary>
    public async Task SetPlanAsync(GameSession s, SeasonTalentSetCurPlanReq req)
    {
        int result;
        using (await CharacterService.Lock(s))
        {
            result = !Available(s) || s.Season.SeasonTalent == null ? ErrorCodes.FeatureUnavailable
                : req.PlanId is < 0 or >= PlanCount ? ErrorCodes.Parameter
                : s.UtcNow - s.Season.TalentPlanSwitchUtc < TimeSpan.FromSeconds(SwitchCooldownSeconds) ? ErrorCodes.Cooldown : 0;
            if (result == 0)
            {
                var next = s.Season.SeasonTalent!.Clone();
                next.CurPlanId = req.PlanId;
                BuildUnlocks(s, next);
                try
                {
                    var transaction = _roles.NewTransaction();
                    transaction.RoleBlob(s.Role!.Id, "season_talent", next.ToByteArray());
                    await _roles.CommitAsync(transaction, "season-talent/set-plan", _ =>
                    {
                        s.Season.SeasonTalent = next;
                        s.Season.TalentPlanSwitchUtc = s.UtcNow;
                    });
                    await CharacterService.SyncAsync(s, TalentSync, next.Clone());
                    await _character.RefreshStatsAsync(s);
                    await RefreshEffectsAsync(s);
                }
                catch (Exception e) when (e is SqliteException or Accounts.Persistence.PersistenceException
                    or InvalidOperationException)
                {
                    _log.LogError(e, "Talent plan switch for role {Role} failed", s.Role!.Id);
                    result = ErrorCodes.Unknown;
                }
            }
        }
        await s.SendGameAsync(SetPlan, new SeasonTalentSetCurPlanResp { Result = result, Req = req });
    }

    /// <summary>83553: (inferred) trim, nonempty/no-control and eight-Unicode-scalar server validation from PublicParamConfig.SchemeNameNumMax=8.</summary>
    public async Task RenameAsync(GameSession s, SeasonTalentSetPlanNameReq req)
    {
        int result;
        using (await CharacterService.Lock(s))
        {
            string name = req.PlanName.Trim();
            result = !Available(s) || s.Season.SeasonTalent == null ? ErrorCodes.FeatureUnavailable
                : req.PlanId is < 0 or >= PlanCount || name.Length == 0 || name.EnumerateRunes().Count() > NameMaxRunes
                    || name.Any(char.IsControl) ? ErrorCodes.Parameter : 0;
            if (result == 0)
            {
                var next = s.Season.SeasonTalent!.Clone();
                next.Plan[req.PlanId].PlanName = name;
                try
                {
                    var transaction = _roles.NewTransaction();
                    transaction.RoleBlob(s.Role!.Id, "season_talent", next.ToByteArray());
                    await _roles.CommitAsync(transaction, "season-talent/rename", _ => s.Season.SeasonTalent = next);
                    await CharacterService.SyncAsync(s, TalentSync, next.Clone());
                }
                catch (Exception e) when (e is SqliteException or Accounts.Persistence.PersistenceException
                    or InvalidOperationException)
                {
                    _log.LogError(e, "Talent plan rename for role {Role} failed", s.Role!.Id);
                    result = ErrorCodes.Unknown;
                }
            }
        }
        await s.SendGameAsync(RenamePlan, new SeasonTalentSetPlanNameResp { Result = result, Req = req });
    }

    /// <summary>Only bought target-level totals contribute once; profession rows add their special effects'
    /// attributes (SeasonTalentService.Effects).</summary>
    public IEnumerable<(long Id, double Value)> Attributes(GameSession s)
    {
        foreach (var row in ActiveEffects(s))
        {
            if (row.Supported)
                foreach (var pair in row.Attrs)
                    if (pair.Length >= 2) yield return (pair[0], pair[1]);
            if (row.SpecialEffectList.Length != 0)
                foreach (var pair in SpecialAttributes(s, row.SpecialEffectList)) yield return pair;
        }
    }

    /// <summary>The active plan's SeasonTalentEffectConfig rows at their bought levels, and the oath's at its level.</summary>
    private IEnumerable<TalentEffect> ActiveEffects(GameSession s)
    {
        if (!Available(s) || s.Season.SeasonTalent is not { } state || s.Progress == null
            || !state.Plan.TryGetValue(state.CurPlanId, out var plan)) yield break;
        long total = TalentLevel(state, plan);
        foreach (var (id, saved) in plan.TalentNodes)
        {
            if (id == 10100000 || saved.CurrentLevel <= 0 || SeasonTalentConfig.Get(_data, id) is not { } node) continue;
            if (!TreeEligible(s, node.TalentTreeId, total) || total < node.NeedLevel
                || (node.IsStartPoint != 1 && !ParentMaxed(plan, id, node.TalentTreeId))) continue;
            if (Effect(node.LevelGroupId, saved.CurrentLevel, s.Progress.Career) is { } row) yield return row;
        }
        if (state.BattleOathLevel > 0 && SeasonTalentConfig.Get(_data, 10100000) is { } oath
            && TreeEligible(s, oath.TalentTreeId, total)
            && Effect(oath.LevelGroupId, state.BattleOathLevel, s.Progress.Career) is { } oathRow)
            yield return oathRow;
    }

    private bool TreeEligible(GameSession s, long treeId, long total)
    {
        foreach (var tree in Trees())
            if (tree.Id == treeId)
                return Applies(tree) && _functions.ConditionMet(s, tree.Condition) && total >= tree.NeedLevel;
        return false;
    }

}
