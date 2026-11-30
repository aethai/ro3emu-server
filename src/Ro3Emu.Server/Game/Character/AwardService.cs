using System.Collections.ObjectModel;
using System.Text.Json;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

/// <summary>An actual terminal grant, never a preview entry.</summary>
public sealed record AwardGrant(int Entry, int Count, int BindType = 0, long ExpireTimeStamp = 0);

/// <summary>A resolved and validated AwardConfig grant. Source services own eligibility and once-only claims.</summary>
public sealed class AwardPlan(long groupId, long awardId, IEnumerable<AwardGrant> grants)
{
    public long GroupId { get; } = groupId;
    public long AwardId { get; } = awardId;
    public IReadOnlyList<AwardGrant> Grants { get; } = new ReadOnlyCollection<AwardGrant>([.. grants]);
}

public class AwardResolutionException(string message) : InvalidOperationException(message);

/// <summary>
/// Resolves MultiverseGroupConfig type 0 to AwardConfig, including fixed tuples and actual DropPool terminals.
/// Pool slot chance/roll/pick and candidate weight/count semantics follow the current RewardService (inferred);
/// unsupported server policy fails the source grant instead of silently omitting an obligation.
/// </summary>
public sealed class AwardService(GameData data)
{
    public AwardPlan Resolve(GameSession session, long multiverseGroupId, int? playBookId = null)
        => ResolveGroup(session?.Progress, multiverseGroupId, playBookId);

    /// <summary>Resolve a persisted role's award when the recipient is offline (guild caravan help/compensation).</summary>
    public AwardPlan ResolveForProgress(RoleProgress progress, long multiverseGroupId, int? playBookId = null)
        => ResolveGroup(progress, multiverseGroupId, playBookId);

    /// <summary>
    /// An item's _iAward (box use). Rows with _kServerOpenDay pick the first inclusive range holding the server's open
    /// day, past the last range the latest started one (inferred); a [2, minLevel, maxLevel] _kCondition is the level
    /// range UI_Com_RewardSelectWidgetCtrl.BuildOptionList checks, unmet it throws <see cref="AwardConditionException"/>.
    /// </summary>
    public AwardPlan ResolveItemAward(GameSession session, long multiverseGroupId, int? playBookId, int serverOpenDay)
        => ResolveGroup(session?.Progress, multiverseGroupId, playBookId, serverOpenDay);

    private AwardPlan ResolveGroup(RoleProgress? progress, long multiverseGroupId, int? playBookId, int? serverOpenDay = null)
    {
        if (multiverseGroupId == 0) return new AwardPlan(0, 0, []);
        var group = MultiverseGroupConfig.Get(data, multiverseGroupId)
            ?? throw Fail($"missing MultiverseGroupConfig {multiverseGroupId}");
        if (group.Type != 0) throw Fail($"group {multiverseGroupId} is not an AwardConfig route");

        // Lua_CFG_MultiverseGroupConfig.GetSeasonValueID: nonzero book value wins, zero falls back to default.
        long awardId = playBookId is > 0
            ? GameData.Int(group.Row, $"_iValue_{playBookId}") is var selected and > 0 ? selected : group.ValueDefault
            : group.ValueDefault;
        if (awardId <= 0) throw Fail($"group {multiverseGroupId} has no configured award value");
        return ResolveAward(progress, multiverseGroupId, awardId, serverOpenDay);
    }

    /// <summary>
    /// A TaskConfig _iAward. Lua_CFG_TaskConfig.GetTaskAward reads it as a MultiverseGroupConfig id
    /// (Lua_CFG_MultiverseGroupConfig.GetSeasonAwardPreview). One task names an AwardConfig row with no
    /// MultiverseGroupConfig row instead: 9201101 (the novice pass's 60 daily activity, _iTaskSonType 9201), _iAward
    /// 920160 = 2000 novice pass EXP. The client then previews nothing (GetSeasonRewardType logs the missing row); the
    /// task grants the AwardConfig row it names (inferred), as the novice pass 9201 names its awards directly.
    /// </summary>
    public AwardPlan ResolveTask(GameSession session, long award, int? playBookId)
        => award != 0 && data.Row("MultiverseGroupConfig", award) == null && data.Row("AwardConfig", award) != null
            ? ResolveDirect(session, award)
            : Resolve(session, award, playBookId);

    /// <summary>
    /// (inferred) AwardConfig 100100087 (MultiverseGroupConfig 100087: free level 27 of BattlePass 200/201 and
    /// SeasonEveWishConfig 3) puts the preview-only placeholder item 1255010 ("Blue Cards", _iIsUse 0, _iDiscard 0,
    /// no sell/decompose/storage) directly into _kAward with _iDropPool 0. It is the only AwardConfig row in the
    /// client data that awards a 1255xxx preview item. Roll unbound Blue Cards from DropGroupConfig 203000 instead
    /// (the client's regular Blue Card pool: 77 cards of weight 1, excluding the 22 zero-weight Shadow/Sketch cards;
    /// unbound matches the row's bind 0 and most BattlePass 200 awards).
    /// </summary>
    internal const long BlueCardPlaceholderAwardId = 100100087;
    internal const int BlueCardPlaceholderItemId = 1255010;
    internal const long BlueCardDropGroupId = 203000;

    /// <summary>Resolve a direct AwardConfig ID, used only where BattlePassRewardConfig 9201 names awards directly.</summary>
    public AwardPlan ResolveDirect(GameSession session, long awardId) => ResolveAward(session?.Progress, 0, awardId);

    /// <summary>
    /// Roll <paramref name="count"/> unbound Blue Cards from DropGroupConfig 203000 when the table holds it (inferred).
    /// Returns false when the loaded data set omits that group (synthetic fixtures).
    /// </summary>
    internal bool TryRollBlueCards(RoleProgress progress, int count, out List<AwardGrant> grants)
    {
        grants = [];
        if (count <= 0 || DropGroupConfig.Get(data, BlueCardDropGroupId).Count == 0) return false;
        RollGroup(BlueCardDropGroupId, 1_000_000, count, 1, progress, grants);
        return grants.Count > 0;
    }

    private AwardPlan ResolveAward(RoleProgress? progress, long multiverseGroupId, long awardId, int? serverOpenDay = null)
    {
        if (data.Row("AwardConfig", awardId) is not { ValueKind: JsonValueKind.Array } rows || rows.GetArrayLength() == 0)
            throw Fail($"missing AwardConfig {awardId}");
        if (rows.GetArrayLength() != 1 && serverOpenDay == null)
            throw Fail($"AwardConfig {awardId} has multiple open-day rows; authoritative selector unresolved");
        var row = rows.GetArrayLength() == 1 ? rows[0] : OpenDayRow(rows, serverOpenDay!.Value, awardId);
        long baseExp = BaseExp(row, awardId);
        if (HasValues(row, "_kCondition")) CheckLevelCondition(row, progress, awardId);
        if (AwardRestricConfig.All(data).Any(r => r.RewardId == awardId))
            throw Fail($"AwardConfig {awardId} has unresolved restriction/replacement policy");

        var grants = new List<AwardGrant>();
        if (baseExp > 0) grants.Add(new AwardGrant(BaseExpItem, checked((int)baseExp)));
        if (row.TryGetProperty("_kAward", out var fixedItems))
        {
            if (fixedItems.ValueKind == JsonValueKind.Object && !fixedItems.EnumerateObject().Any()) { /* empty export */ }
            else if (fixedItems.ValueKind != JsonValueKind.Array) throw Fail($"AwardConfig {awardId} has malformed _kAward");
            if (fixedItems.ValueKind == JsonValueKind.Array) foreach (var tuple in fixedItems.EnumerateArray())
            {
                if (tuple.ValueKind != JsonValueKind.Array || tuple.GetArrayLength() is < 3 or > 4)
                    throw Fail($"AwardConfig {awardId} has malformed fixed tuple");
                int entry = ExactInt(tuple[0], "item"), count = ExactInt(tuple[1], "count"), bind = ExactInt(tuple[2], "bind");
                long expiry = tuple.GetArrayLength() == 4 ? ExactLong(tuple[3], "expiry") : 0;
                if (awardId == BlueCardPlaceholderAwardId && entry == BlueCardPlaceholderItemId)
                {
                    if (count <= 0) throw Fail($"AwardConfig {awardId} has invalid placeholder count {count}");
                    RollGroup(BlueCardDropGroupId, 1_000_000, count, 1, progress, grants);
                    continue;
                }
                ValidateGrant(entry, count, bind, expiry);
                grants.Add(new AwardGrant(entry, count, bind, expiry));
            }
        }
        long poolId = new AwardConfig(row).DropPool;
        if (poolId < 0) throw Fail($"AwardConfig {awardId} has invalid pool id");
        if (poolId > 0) RollPool(poolId, progress, grants);
        return new AwardPlan(multiverseGroupId, awardId, grants);
    }

    private void RollPool(long poolId, RoleProgress? progress, List<AwardGrant> grants)
    {
        var pool = data.Row("DropPoolConfig", poolId) ?? throw Fail($"missing DropPoolConfig {poolId}");
        for (int slot = 1; slot <= 16; slot++)
        {
            if (!pool.TryGetProperty($"_iDropGroup_{slot}", out var tuple) || tuple.ValueKind == JsonValueKind.Object && !tuple.EnumerateObject().Any()) continue;
            if (tuple.ValueKind != JsonValueKind.Array || tuple.GetArrayLength() != 4)
                throw Fail($"DropPoolConfig {poolId} slot {slot} has unresolved tuple");
            long groupId = ExactLong(tuple[0], "drop group");
            int chance = ExactInt(tuple[1], "chance"), rolls = ExactInt(tuple[2], "rolls"), picks = ExactInt(tuple[3], "picks");
            if (groupId <= 0 || chance is < 0 or > 1_000_000 || rolls is < 1 or > 1000 || picks is < 1 or > 1000)
                throw Fail($"DropPoolConfig {poolId} slot {slot} has unsupported range");
            RollGroup(groupId, chance, rolls, picks, progress, grants);
        }
    }

    private void RollGroup(long groupId, int chance, int rolls, int picks, RoleProgress? progress, List<AwardGrant> grants)
    {
        var candidates = EligibleRows(groupId, progress);
        long weight = candidates.Sum(r => new DropGroupConfig(r).Weights);
        if (weight <= 0) return;
        // (inferred) RewardService's current [group,chance-per-million,rolls,picks] interpretation.
        for (int r = 0; r < rolls; r++)
        {
            if (Random.Shared.NextInt64(1_000_000) >= chance) continue;
            foreach (var candidate in DropPicks.Distinct(candidates, picks, Random.Shared.NextInt64))
            {
                var drop = new DropGroupConfig(candidate);
                int min = checked((int)drop.MinNumber);
                int max = checked((int)drop.MaxNumber);
                if (min < 1 || max < min) throw Fail($"DropGroupConfig {groupId} has invalid quantity range");
                int count = checked((int)Random.Shared.NextInt64(min, (long)max + 1));
                int entry = checked((int)drop.DropItem);
                int bind = PoolBindType(candidate, groupId);
                ValidateGrant(entry, count, bind, 0);
                grants.Add(new AwardGrant(entry, count, bind));
            }
        }
    }

    private List<JsonElement> EligibleRows(long groupId, RoleProgress? progress)
    {
        var rows = DropGroupConfig.Get(data, groupId);
        if (rows.Count == 0 && data.Row("DropGroupConfig", groupId) is not { ValueKind: JsonValueKind.Array })
            throw Fail($"missing DropGroupConfig {groupId}");
        var eligible = new List<JsonElement>();
        foreach (var drop in rows)
        {
            long weight = drop.Weights;
            if (weight <= 0) continue;
            // A declared but empty/zero-weight pool still resolves fixed grants without a recipient.
            // Only an eligible weighted candidate needs role level and career.
            if (progress == null) throw Fail($"DropGroupConfig {groupId} requires a recipient");
            long min = drop.MinLevelLimit, max = drop.MaxLevelLimit;
            if (progress.Level < min || max > 0 && progress.Level > max) continue;
            if (drop.JobLimit.Length > 0 && !drop.JobLimit.Contains(progress.Career)) continue;
            if (drop.Row.TryGetProperty("_iJobLimit", out var jobs) && jobs.ValueKind == JsonValueKind.Object && jobs.EnumerateObject().Any())
                throw Fail($"DropGroupConfig {groupId} has unresolved job filter");
            // DropAttenuationConfig scales by the player/monster level gap; an award has no slain monster, so a row
            // with _iAttenuationPlanID drops in full (DropAttenuation, inferred).
            if (drop.QuestLimit != 0 || drop.Activityid != 0
                || drop.Coefficient != 0
                || drop.Bind != 0 || HasValues(drop.ServerLevel))
                throw Fail($"DropGroupConfig {groupId} has unresolved eligibility or bind policy");
            int bind = PoolBindType(drop.Row, groupId);
            int entry = checked((int)drop.DropItem);
            int low = checked((int)drop.MinNumber);
            int high = checked((int)drop.MaxNumber);
            if (low <= 0 || high < low) throw Fail($"DropGroupConfig {groupId} has invalid quantity range");
            ValidateGrant(entry, low, bind, 0);
            eligible.Add(drop.Row);
        }
        return eligible;
    }

    private static int PoolBindType(JsonElement row, long groupId)
    {
        if (!row.TryGetProperty("_kIsBindGive", out var value)
            || value.ValueKind == JsonValueKind.Object && !value.EnumerateObject().Any()
            || value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0) return 0;
        // (inferred) The supplied [1] with _iBind=0 means a permanent bound terminal item.
        if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 1
            && value[0].ValueKind == JsonValueKind.Number && value[0].TryGetInt64(out long bind) && bind == 1) return 1;
        throw Fail($"DropGroupConfig {groupId} has unresolved _kIsBindGive policy");
    }

    private void ValidateGrant(int entry, int count, int bind, long expiry)
    {
        if (entry <= 0 || count <= 0 || ItemConfig.Get(data, entry) is not { } item) throw Fail($"unknown or invalid award item {entry} x{count}");
        if (bind is < 0 or > 2 || expiry < 0 || bind == 2 && expiry <= 0)
            throw Fail($"unsupported binding/expiry for item {entry}");
        if (entry is 100 or 101 && (bind != 0 || expiry != 0)) throw Fail("virtual EXP cannot be bound or expire");
        if (item.Type == 1 && (expiry != 0 || bind == 2
            || bind == 1 && (!item.Row.TryGetProperty("_iTrade", out var trade) || GameData.Number(trade) != 0)))
            throw Fail($"currency {entry} has unsupported binding, expiry, or trade policy");
    }

    private const int BaseExpItem = 100;

    /// <summary>
    /// _kEXP [1, n]: n base EXP, read the way TaskConfig's _kEXP is (TaskService). Any other EXP kind stays unresolved.
    /// </summary>
    private static long BaseExp(JsonElement row, long awardId)
    {
        if (!HasValues(row, "_kEXP")) return 0;
        var exp = row.GetProperty("_kEXP");
        if (exp.ValueKind == JsonValueKind.Array && exp.GetArrayLength() == 2 && GameData.Number(exp[0]) == 1
            && ExactLong(exp[1], "EXP") is var amount and > 0 and <= int.MaxValue)
            return amount;
        throw Fail($"AwardConfig {awardId} has unresolved EXP policy");
    }

    private static bool HasValues(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) && HasValues(value);

    private static bool HasValues(JsonElement? value) => value is { } v && (v.ValueKind switch
    {
        JsonValueKind.Array => v.GetArrayLength() > 0,
        JsonValueKind.Object => v.EnumerateObject().Any(),
        JsonValueKind.Number => GameData.Number(v) != 0,
        JsonValueKind.Null or JsonValueKind.Undefined => false,
        _ => true,
    });

    private static int ExactInt(JsonElement value, string field) => checked((int)ExactLong(value, field));
    private static long ExactLong(JsonElement value, string field) => GameData.Number(value) is { } n && n >= 0 && n <= long.MaxValue && Math.Truncate(n) == n
        ? (long)n : throw Fail($"invalid {field} in award tuple");
    private static AwardResolutionException Fail(string reason) => new(reason);

    private static JsonElement OpenDayRow(JsonElement rows, int openDay, long awardId)
    {
        (long From, long To) Range(JsonElement row) => row.TryGetProperty("_kServerOpenDay", out var days)
            && days.ValueKind == JsonValueKind.Array && days.GetArrayLength() >= 2
            ? ((long)(GameData.Number(days[0]) ?? 1), (long)(GameData.Number(days[1]) ?? long.MaxValue))
            : throw Fail($"AwardConfig {awardId} has a row without an open-day range");
        var all = rows.EnumerateArray().ToArray();
        foreach (var row in all)
            if (Range(row) is var (from, to) && openDay >= from && openDay <= to) return row;
        return all.Where(r => Range(r).From <= openDay).OrderBy(r => Range(r).From).LastOrDefault() is { ValueKind: JsonValueKind.Object } latest
            ? latest : throw Fail($"AwardConfig {awardId} has no row for open day {openDay}");
    }

    private static void CheckLevelCondition(JsonElement row, RoleProgress? progress, long awardId)
    {
        var conditions = row.GetProperty("_kCondition");
        if (conditions.ValueKind != JsonValueKind.Array || progress == null) throw Fail($"AwardConfig {awardId} has unresolved condition policy");
        foreach (var c in conditions.EnumerateArray())
        {
            if (c.ValueKind != JsonValueKind.Array || c.GetArrayLength() != 3 || GameData.Number(c[0]) != 2)
                throw Fail($"AwardConfig {awardId} has unresolved condition policy");
            if (progress.Level < (GameData.Number(c[1]) ?? 0) || progress.Level > (GameData.Number(c[2]) ?? int.MaxValue))
                throw new AwardConditionException($"AwardConfig {awardId} needs level {c[1]}..{c[2]}");
        }
    }
}

/// <summary>The recipient does not meet an AwardConfig _kCondition the source may refuse on.</summary>
public sealed class AwardConditionException(string message) : AwardResolutionException(message);
