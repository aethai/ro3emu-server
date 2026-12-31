using System.Text.Json;
using Google.Protobuf;
using Microsoft.Extensions.ObjectPool;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

public sealed partial class CharacterStatsService(CharacterService character, GameData data, World world,
    Microsoft.Extensions.Options.IOptions<ServerOptions>? options = null)
{
    private const uint OnePropertyChange = CharacterService.OnePropertyChange;
    private const uint AoiAttrChange = CharacterService.AoiAttrChange;
    private const int EquipInfoSlots = CharacterService.EquipInfoSlots;
    private const int MaxHp = CharacterService.MaxHp, MaxSp = CharacterService.MaxSp, Speed = CharacterService.Speed,
        BaseAspd = CharacterService.BaseAspd, Hp = CharacterService.Hp, Sp = CharacterService.Sp, Lv = CharacterService.Lv;

    /// <summary>Always in the self property list, even when no table contributes to them.</summary>
    private static readonly int[] SelfProperties = [1, 2, 3, 4, 5, 6, 101, 102, 103, 104, 105, 106, 107, 108, 109, 110, 111, 112, 113, 114, 115, 116, Hp, Sp, Lv];
    private static readonly int[] AoiProperties = [MaxHp, Hp, MaxSp, Sp, Speed, Lv, 2003];
    private static readonly int[] HpSpProperties = [Hp, Sp];

    // ---- entity data ----

    /// <summary>
    /// Recomputes what ENTITYSELF and AOI bases show of this player (RoleSessionService.PlayerEntity reads it from the
    /// session): the property list (base stats, derived stats, HP/SP, level) and the equipment look.
    /// </summary>
    public void Refresh(GameSession session) => RefreshSheet(session, keepBase: false);

    /// <summary><see cref="Refresh"/>, returning the sheet it published: built from the inputs, and kept as the memo for
    /// the combat paths that read it next (a buff change refreshed, then rebuilt twice more).</summary>
    /// <param name="keepBase">A refresh after a change of buffs only (<see cref="RefreshBuffStatsAsync"/>): the base layer
    /// is kept while its inputs are unchanged.</param>
    private StatSheet RefreshSheet(GameSession session, bool keepBase)
    {
        var stats = Sheet(session, fresh: true, out _, keepBase);
        session.EntityProperties = EntityPropertiesOf(stats);
        session.Profile.EquipLook = EquipInfo(session);
        // A slower speed (getting off a mount, a speed buff ending) counts from now: what the faster one saved up until now
        // is kept, so the leg the client was riding when it changed is not judged at the walking speed.
        if (stats[Speed] < session.Speed) session.WalkAllowance.Bank(session.UtcNow, SceneService.WalkSpeed(session));
        session.Speed = stats[Speed];
        return stats;
    }

    /// <summary>
    /// romsg.RoleDetailInfo (MG_PublicServer.proto): a role's public card, its worn equipment (5007's shape) and its full
    /// property list, as LC_DAL_RolePublic.ParseRolePublicBaseInfo / _parseEquipInfo / _parseAllProperty read them. Used for
    /// snapshots other players see later (the Realm of the Gods hall of fame).
    /// </summary>
    internal RoleDetailInfo DetailInfo(GameSession session)
    {
        var role = session.Role!;
        var p = session.Progress!;
        var stats = Stats(session);
        var info = new RoleDetailInfo
        {
            Rolebase = new RolePublicBaseInfo
            {
                Roleid = role.Id, Name = role.Name, Career = p.Career, BaseLevel = p.Level,
                JobLevel = p.JobLevel, Gender = role.Sex, Title = character.TitleOf?.Invoke(session) ?? 0
            },
            EquipInfo = character.BuildEquip(session),
            Selfproperty = new AllProperty { EntityID = role.Id },
        };
        info.Rolebase.Appearances.Add(session.Profile.Wardrobe?.CurUseAppearances.ToDictionary(a => a.Key, a => a.Value) ?? RoleProto.Appearances(role));
        foreach (var id in PropertyIds(stats))
            info.Selfproperty.Propertys.Add(new Property { PropertyId = id, Data = stats[id], BaseData = stats.Base.GetValueOrDefault(id, stats[id]), Vd64 = stats[id] });
        return info;
    }

    /// <summary>EntityBase.equipInfo: ItemConfig ids of grids 1..7, 0 for empty.</summary>
    internal static long[] EquipInfo(GameSession session)
    {
        var slots = new long[EquipInfoSlots];
        foreach (var item in CharacterInventoryService.Equipped(session))
            if (item.Grid is >= 1 and <= EquipInfoSlots) slots[item.Grid - 1] = item.Entry;
        return slots;
    }

    /// <summary>A combat/ticker path (cast, hit, swing, guardian pulse, team/power tick) allows <see cref="Stats"/> to reuse
    /// the build part while tracked inputs are unchanged and no <see cref="Refresh"/> ran. Everywhere else (GM ops, trades,
    /// equipment) the sheet is fresh.</summary>
    internal void ReuseStatsInThisWork(GameSession session)
    {
        if (character.WorkSerial?.Invoke() is { } serial) session.StatsReuseSerial = serial;
    }

    /// <summary>
    /// The character's full stat sheet. A cast, swing, hit taken, guardian pet pulse, team refresh and power probe read it
    /// repeatedly while nothing it depends on changes. Within an allowed work item (<see cref="ReuseStatsInThisWork"/>) the
    /// build part is memoized for up to <see cref="StatsMemoMaxAgeMs"/> (3 s) while its inputs are unchanged
    /// (<see cref="StatsMemoEntry"/>) and no buff reached its expiry, and dropped on every <see cref="Refresh"/>. A build
    /// in progress (a totem's HP condition asks for MaxHP) and a projected plan (GenreService) neither read nor store it.
    /// HP, SP and the dynamic properties are applied on every call.
    /// </summary>
    public StatSheet Stats(GameSession session) => Stats(session, out _);

    /// <param name="readsHp">The sheet depends on the current HP (a totem's HP condition, SpecialEffectConfig op 10): a
    /// new HP needs a new sheet, not only new HP values.</param>
    internal StatSheet Stats(GameSession session, out bool readsHp) => Sheet(session, fresh: false, out readsHp);

    // The active Build follows PetService's refresh. Reuse its tracked sheet only in that work item.
    internal StatSheet LoginPlanStats(GameSession session) => Sheet(session, false, out _, loginPlan: true);

    /// <param name="fresh">A <see cref="Refresh"/>: always from the inputs, and kept as the memo in any work item.</param>
    private StatSheet Sheet(GameSession session, bool fresh, out bool readsHp, bool keepBase = false, bool loginPlan = false)
    {
        var p = session.Progress!;
        long serial = character.WorkSerial?.Invoke() ?? -1;
        if (fresh) session.StatsMemo = null; // a refresh publishes what changed
        // Not in a hot path's work, inside a build or a projection: always fresh.
        bool nested = session.StatsBuildDepth != 0 || session.StatsMemoBypass != 0;
        bool reuse = !fresh && !nested && !loginPlan && serial >= 0 && serial == session.StatsReuseSerial;
        long now = session.NowMs; // one reading for the memo's checks and its verification
        StatSheet sheet;
        if (session.StatsMemo is StatsMemoEntry memo && (reuse || loginPlan && !nested && serial >= 0 && memo.Work == serial)
            && Unchanged(memo, session, p, now))
        {
            sheet = memo.Sheet.Share();
            readsHp = memo.ReadHp;
            if (_verifyMemo) VerifyMemo(session, p, sheet, memo);
        }
        else
        {
            // The base layer: kept on a combat path and across a refresh after a buff change; rebuilt by any other refresh.
            var mode = nested ? BaseMode.Off : fresh ? (keepBase ? BaseMode.Reuse : BaseMode.Rebuild)
                : reuse ? BaseMode.Reuse : BaseMode.Off;
            if (mode != BaseMode.Off) session.StatsBaseReused = false; // a match build (Survivor Battle) reads no layer
            sheet = TrackedBuild(session, p, out readsHp, mode: mode);
            if (_verifyMemo && mode != BaseMode.Off && session.StatsBaseReused) VerifyBaseSheet(session, p, sheet, readsHp, now);
            // A Survivor Battle build reads the match's own career and pack, which the memo does not track.
            // The memo keeps the built sheet and the caller writes on a share of it (StatSheet.Share).
            if ((reuse || fresh && !nested) && character.MatchAttributes?.Invoke(session) == null)
            {
                session.StatsMemo = Memo(session, p, now, readsHp, sheet, serial);
                sheet = sheet.Share();
            }
        }
        ApplyHpSp(session, sheet);
        foreach (var provider in character.DynamicProperties.Handlers)
            foreach (var (id, value) in provider(session))
            {
                // Independent active shield owners (totems and timed buffs) contribute to property 2003.
                if (id == 2003) sheet[id] = (long)Math.Clamp((decimal)sheet[id] + value, 0, long.MaxValue);
                else sheet[id] = value;
            }
        sheet[Lv] = p.Level;
        return sheet;
    }

    /// <summary>HP and SP (2000/2001) are the session's current values within the sheet's maxima; unset means full.</summary>
    private static void ApplyHpSp(GameSession session, StatSheet sheet)
    {
        long maxHp = sheet[MaxHp], maxSp = sheet[MaxSp];
        sheet[Hp] = Math.Clamp(session.CurrentHp ?? maxHp, 0, maxHp);
        sheet[Sp] = Math.Clamp(session.CurrentSp ?? maxSp, 0, maxSp);
    }

    private StatSheet BuildStats(GameSession session, RoleProgress p, BaseMode mode)
    {
        var pool = data.Derived("CharacterStats.Raw", static _ =>
            new DefaultObjectPool<Dictionary<int, double>>(new StatCalculator.ScratchPolicy<double>(), maximumRetained: 16));
        var raw = pool.Get();
        try { return BuildStats(session, p, mode, raw); }
        finally { pool.Return(raw); }
    }

    private StatSheet BuildStats(GameSession session, RoleProgress p, BaseMode mode, Dictionary<int, double> raw)
    {
        void Add(long id, double v) => raw[(int)id] = raw.GetValueOrDefault((int)id) + v;

        var matchAttributes = character.MatchAttributes?.Invoke(session);
        if (matchAttributes != null)
        {
            // A Survivor Battle career replaces the character's own build for the match (TimedBattleService.Chicken):
            // EatChickenGameCareer._iJobAttr and the worn match equipment, plus the buffs of the match.
            foreach (var (id, value) in matchAttributes) Add(id, value);
            foreach (var buff in session.Buffs)
                foreach (var (id, v) in buff.Changes) Add(id, v);
        }
        else AddOwnAttributes(session, p, Add, mode);
        foreach (int grouped in GroupedAttributes)
            if (AttributeConversionConfig.Get(data, grouped) is { } conversion) AddGroupedConversion(raw, grouped, conversion);
        if (!raw.ContainsKey(Speed)) raw[Speed] = RoleSessionService.DefaultSpeed;
        raw[Speed] += session.Combat.SpeedBonus;
        if (!raw.ContainsKey(BaseAspd)) raw[BaseAspd] = 100;

        var sheet = new StatCalculator.Calculation(raw, data);
        sheet.Refresh();
        if (EquipmentStunts.ApplyConversions(session, raw, sheet, data)) sheet.Refresh();
        if (matchAttributes == null && EmblemService.ApplyResonanceConversions(session, raw, sheet, data)) sheet.Refresh();
        if (AddSpeedOverflow(raw, id => sheet[id])) sheet.Refresh();
        return sheet.Finish();
    }

    /// <summary>AttributeConfig 30 "Other Elemental Damage Reduction%" and 31 "Crowd Control Resistance". Rows 20-24 of the
    /// conversion table are not here: no data gives those ids.</summary>
    private static readonly int[] GroupedAttributes = [23, 24, 30, 31]; // 23 "PATK/MATK" and 24 "PDEF/MDEF" the same way

    /// <summary>
    /// A grouped attribute is read through its members only (_kTips "Converted to other elemental damage", "Converted to
    /// other crowd-control debuff attributes"): AttributeConversionConfig 30 gives 312-320, 31 gives 702 ... 728, each 1:1 and
    /// the same in both columns. It counts whatever gave it, including a negative value (Shadow Card: Deviling's 30 is -200;
    /// LC_TotemHelper multiplies a conversion by the value as it is).
    /// </summary>
    internal static void AddGroupedConversion(Dictionary<int, double> raw, int grouped, AttributeConversionConfig conversion)
    {
        if (!raw.TryGetValue(grouped, out double value)) return;
        foreach (var pair in conversion.Attribute1)
            if (pair is [var id, var perPoint]) raw[(int)id] = raw.GetValueOrDefault((int)id) + perPoint * value;
    }

    /// <summary>
    /// Speed past its cap turns into damage: ASPD (115) above FinalAtkSpdThdAndCastSpdThd[0] (500) adds Physical ATK%
    /// (OverflowAtkSpd2PhysDmgR [115, 1, 1034, 10, 2000]) and cast speed (116) above [1] (400) adds Magic ATK%
    /// (OverflowCastSpd2MagicDmgR [116, 1, 1044, 10, 2000]): every step of excess gives perStep, up to the cap. The
    /// client's own tooltips say so (AttributeConfig 115/116 _kTips: "Every 1 excess ASPD is converted to 0.1% Physical
    /// ATK (Max: 20%)") and its panel shows the excess (LC_PlayerInfoHelper._doFormulaOverThreshold).
    /// </summary>
    internal StatSheet ApplySpeedOverflow(Dictionary<int, double> raw, StatSheet sheet) =>
        AddSpeedOverflow(raw, id => sheet[id]) ? StatCalculator.Compute(raw, data) : sheet;

    private bool AddSpeedOverflow(Dictionary<int, double> raw, Func<int, long> read)
    {
        var p = Data.Config.PublicParams.Of(data);
        if (p.FinalAtkSpdThdAndCastSpdThd is not { Length: >= 2 } limits) return false;
        bool changed = ApplyRule(p.OverflowAtkSpd2PhysDmgR, limits[0])
            | ApplyRule(p.OverflowCastSpd2MagicDmgR, limits[1]);
        return changed;

        bool ApplyRule(long[]? rule, long threshold)
        {
            if (rule is not { Length: >= 5 }) return false;
            (int source, double step, int target, double perStep, double cap) = ((int)rule[0], rule[1], (int)rule[2], rule[3], rule[4]);
            double excess = read(source) - threshold;
            if (excess <= 0 || step <= 0) return false;
            raw[target] = raw.GetValueOrDefault(target) + Math.Min(Math.Floor(excess / step) * perStep, cap);
            return true;
        }
    }

    /// <summary>
    /// The character's own raw contributions, in the order they were always added (a different order can move a
    /// fractional sum across a floor): gear, enchants, stunts, grids, cards and worn echoes; season talents; the attribute
    /// providers in their order; buffs; STR..LUK; the level and job rows; then the conversions of STR..LUK. What buffs do
    /// not change comes from the base layer (<see cref="BaseLayer"/>): the first group as partial sums, each base
    /// provider's output and the rows. Talents, volatile providers and buffs are read on every build.
    /// </summary>
    private void AddOwnAttributes(GameSession session, RoleProgress p, Action<long, double> Add, BaseMode mode)
    {
        var layer = BaseLayer(session, p, mode);
        foreach (var (id, v) in layer.Raw) Add(id, v); // the first contributions to an empty raw: the same sums
        var baseStats = (double[])layer.Eligible.Clone();
        void AddEligible(long id, double value)
        {
            if (id is >= 1 and <= 6) baseStats[id - 1] += value;
            else Add(id, value);
        }
        // LC_SeasonTalent's property overview reads the selected plan's target-level effect once.
        // Base stats 1..6 must feed conversion below; other attrs enter StatCalculator as raw contributions (inferred).
        foreach (var (id, value) in character.TalentAttributes?.Invoke(session) ?? []) AddEligible(id, value);
        var providers = layer.Handlers; // the layer's own snapshot: its Providers are indexed by it
        for (int i = 0; i < providers.Length; i++)
            foreach (var (id, value) in layer.Providers[i] ?? providers[i](session)) AddEligible(id, value);
        // (inferred) STR..LUK from a buff count like gear's toward the conversions below (owner's decision 2.11).
        foreach (var buff in session.Buffs)
            foreach (var (id, v) in buff.Changes) AddEligible(id, v);
        for (int i = 0; i < 6; i++) Add(i + 1, baseStats[i]);
        foreach (var (id, v) in layer.Rows) Add(id, v);
        bool ranged = data.Row("JobConfig", p.Career) is { } job && GameData.Int(job, "_iDistanceType") == 2;
        for (int stat = 1; stat <= 6; stat++)
        {
            if (data.Row("AttributeConversionConfig", stat) is not { } conversion) continue;
            foreach (var (id, perPoint) in GameData.Pairs(conversion, ranged ? "_kAttribute2" : "_kAttribute1")) Add(id, perPoint * Math.Max(0, baseStats[stat - 1]));
        }
    }

    /// <summary>
    /// What buffs do not change: the raw partial sums and the six STR..LUK conversion inputs (allocated stats and every
    /// eligible contribution) of gear, enchants, stunts, grids, cards and worn echoes; the output of each base attribute
    /// provider by its position in <see cref="CharacterService.ExtraAttributes"/> (null for a volatile one,
    /// <see cref="CharacterService.VolatileAttributeProviders"/>); the level and job rows, which go straight to raw after
    /// STR..LUK and never fed the conversions.
    /// </summary>
    private sealed class BaseContributions
    {
        internal Dictionary<int, double> Raw { get; } = [];
        internal double[] Eligible { get; } = new double[6];
        internal required System.Collections.Immutable.ImmutableArray<Func<GameSession, IEnumerable<(long Id, double Value)>>> Handlers { get; init; }
        internal required (long Id, double Value)[]?[] Providers { get; init; }
        internal List<(long Id, double Value)> Rows { get; } = [];

        internal void Add(long id, double value) => Raw[(int)id] = Raw.GetValueOrDefault((int)id) + value;

        internal void AddEligible(long id, double value)
        {
            if (id is >= 1 and <= 6) Eligible[id - 1] += value;
            else Add(id, value);
        }
    }

    private BaseContributions BuildBase(GameSession session, RoleProgress p)
    {
        var inv = character.Inventory;
        var handlers = character.ExtraAttributes.Handlers;
        var b = new BaseContributions { Handlers = handlers, Providers = new (long, double)[]?[handlers.Length] };
        for (int i = 0; i < 6; i++) b.Eligible[i] = p.Stats[i];
        AddGear(session, b);
        // Grid levels: StrengthenTable / RefiningTable _kAttr are totals at a level, counted for a
        // worn grid (inferred; a two-handed weapon wears grid 2 too); resonance (§5) adds the reached
        // Strengthen/RefiningEffectTable row's _kEffect.
        foreach (int grid in inv.WornGrids(CharacterInventoryService.Equipped(session)))
        {
            var equipRows = new[]
            {
                inv.StrengthenRow(grid, session.Profile.EquipLevels.Strength.GetValueOrDefault(grid)),
                inv.RefineRow(grid, session.Profile.EquipLevels.Refine.GetValueOrDefault(grid))
            };
            foreach (var row in equipRows)
                if (row is { } r)
                    foreach (var (id, v) in GameData.Pairs(r, "_kAttr")) b.Add(id, v);
        }
        foreach (var table in new[] { "StrengthenEffectTable", "RefiningEffectTable" })
            if (inv.ResonanceRow(session, table) is { } effect)
                foreach (var (id, v) in GameData.Pairs(effect, "_kEffect")) b.Add(id, v);
        AddCards(session, b);
        // The active Soul Echo plan contributes raw attributes; applying the shared final-stat
        // pipeline is inferred because the original server aggregation order is not captured.
        foreach (var emblem in EmblemService.Worn(session))
            foreach (var (id, value) in EmblemService.Attributes(emblem, data)) b.AddEligible(id, value);
        for (int i = 0; i < handlers.Length; i++)
            if (!character.VolatileAttributeProviders.ContainsKey(handlers[i])) b.Providers[i] = [.. handlers[i](session)];
        if (BaseRow(p.Career, p.Level) is { } flat) b.Rows.AddRange(GameData.Pairs(flat, "_kAttri"));
        foreach (var (id, v) in data.JobAttributes(p.Career)) b.Rows.Add((id, v));
        return b;
    }

    /// <summary>Worn gear: base attributes and affixes, enchants (per instance; base stats also feed their derived
    /// conversions) and the stunts' flat attributes.</summary>
    private void AddGear(GameSession session, BaseContributions b)
    {
        var inv = character.Inventory;
        foreach (var item in CharacterInventoryService.Equipped(session))
        {
            if (inv.EquipRow(item.Entry) is not { } equip) continue;
            foreach (var (id, v) in CharacterInventoryService.BaseAttributes(item, equip).Concat(EquipmentAffixes.Entries(item)))
                b.AddEligible(id, v);
            foreach (var (enchantId, enchant) in item.Enchantments)
                foreach (var (id, v) in enchant.Attr.Select(a => (a.Key, (double)a.Value))
                    .Concat(EnchantService.SkillAttributes(session, enchantId, data).Select(a => (a.Id, a.Value))))
                    b.AddEligible(id, v);
        }
        foreach (var (id, value) in EquipmentStunts.FlatAttributes(session, data)) b.AddEligible(id, value);
    }

    /// <summary>Active cards: their basic attributes and their upgrade row's.</summary>
    private void AddCards(GameSession session, BaseContributions b)
    {
        var inv = character.Inventory;
        foreach (var card in EquipmentStunts.ActiveCards(session, data))
        {
            int tier = (int)(card.Attrs?.GetValueOrDefault(CharacterInventoryService.AttrCardStar) ?? 0);
            int level = (int)(card.Attrs?.GetValueOrDefault(CharacterInventoryService.AttrCardLevel) ?? 0);
            if (inv.CardRow(card.Entry, tier) is not { } cardRow) continue;
            foreach (var (id, v) in GameData.Pairs(cardRow, "_kBasicAttribute")) b.AddEligible(id, v);
            if (data.Row("ItemConfig", card.Entry) is { } itemRow)
            {
                long part = GameData.Int(itemRow, "_iCardPart"), quality = GameData.Int(itemRow, "_iQuality");
                if (inv.CardUpgradeRow(level, part, quality) is { } upgrade)
                    foreach (var (id, v) in GameData.Pairs(upgrade, "_iAttr")) b.AddEligible(id, v);
            }
        }
    }

    /// <summary>The self property list: the fixed set plus every member attribute the sheet carries (1031 ...).</summary>
    private static IEnumerable<int> PropertyIds(StatSheet sheet) => SelfProperties.Union(sheet.Ids).Order();

    /// <summary>
    /// ENTITYSELF's property list with the same baseData as 31008: the client files both through
    /// LC_DAL_PlayerInfo._changeProperty into ServerAttrBaseInfo (baseData, or data when baseData is 0), the Base bucket
    /// its stat point preview (_refreshFinalLocalVal) rebuilds each group from. The final value there made the preview
    /// apply the percentages twice after every login and map change.
    /// </summary>
    private static (long Id, long Value, long Base)[] EntityPropertiesOf(StatSheet stats) =>
        [.. PropertyIds(stats).Select(id => (Id: (long)id, Value: stats[id], Base: stats.Base.GetValueOrDefault(id, stats[id])))];

    private JsonElement? BaseRow(int career, int level)
    {
        // Every job has rows 1..100; fall back to the Novice table for unknown careers.
        return data.Row("AttriBaseLvConfig", career * 1000L + level) ?? data.Row("AttriBaseLvConfig", 1000L * 1000 + level);
    }

    /// <summary>After any change of stats: the window (31008, owner) and head-info/HP bars (31048, owner and viewers).</summary>
    /// <summary>Stats changed outside this service (buffs): the window, HP bars and the AOI.</summary>
    public Task RefreshStatsAsync(GameSession session) => SendStatsAsync(session);

    /// <summary><see cref="RefreshStatsAsync"/> after a change of buffs only: the sheet is built again, but the base layer
    /// (gear, cards, echoes, the base providers) is kept while its inputs are unchanged.</summary>
    public Task RefreshBuffStatsAsync(GameSession session) => SendStatsAsync(session, keepBase: true);

    /// <summary>
    /// EAttrModType.EAttrModTypeBase in 31008 attrModTypes: the client (LC_DAL_PlayerInfo._changeProperty) then floats
    /// each changed attribute ("HP 37" with an up arrow, UI_Sys_Main_PowerChangeWidget). It shows the popups only for
    /// types listed in PublicParamConfig.AttrChangeCoverdType, which includes 0.
    /// </summary>
    private const int AttrModTypeBase = 0;

    /// <param name="showChange">Base level up or committed stat points: the client floats the attribute changes.</param>
    internal async Task SendStatsAsync(GameSession session, bool showChange = false, bool keepBase = false)
    {
        var previous = session.EntityProperties;
        var stats = RefreshSheet(session, keepBase);
        // RefreshSheet already built the current property list. Include old ids to clear removed buffs on the client.
        var sent = session.Profile.SentPropertyIds;
        foreach (var property in previous) sent.Add((int)property.Id);
        foreach (var property in session.EntityProperties) sent.Add((int)property.Id);
        var all = new AllProperty { EntityID = session.Role!.Id };
        foreach (var id in sent.Order())
        {
            long value = stats[id];
            all.Propertys.Add(new Property { PropertyId = id, Data = value, BaseData = stats.Base.GetValueOrDefault(id, value), Vd64 = value });
        }
        var change = new Romsg.OnePropertyChange { Property = all };
        if (showChange) change.AttrModTypes.Add(AttrModTypeBase);
        await session.SendGameAsync(OnePropertyChange, change);

        var aoi = new AOIAttrChange { EntityUuid = (ulong)session.Role.Id };
        foreach (var id in AoiProperties) aoi.Property.Add(new AoIProperty { Idx = id, Data = stats[id], BaseData = stats[id] });
        await ToSelfAndViewersAsync(session, AoiAttrChange, aoi);
    }

    /// <summary>No work or await between reading the cap and applying Soul Drain. SP alone cannot change HP conditions.</summary>
    internal Task RestoreSpPercentAsync(GameSession session, double percent)
    {
        var stats = Stats(session);
        long sp = Math.Min(stats[MaxSp], stats[Sp] + (long)Math.Round(stats[MaxSp] * percent / 100));
        if (sp <= stats[Sp]) return Task.CompletedTask;
        session.CurrentSp = sp;
        ApplyHpSp(session, stats);
        return PublishHpSpAsync(session, stats);
    }

    /// <summary>
    /// Sets current HP and/or SP (clamped to the maxima; null = unchanged) and tells the player (31008) and everyone
    /// around (31048)
    /// </summary>
    public async Task SetHpSpAsync(GameSession session, long? hp, long? sp)
    {
        var stats = Stats(session, out bool readsHp);
        if (hp is { } h) session.CurrentHp = Math.Clamp(h, 0, stats[MaxHp]);
        if (sp is { } s) session.CurrentSp = Math.Clamp(s, 0, stats[MaxSp]);
        // Only HP and SP moved: the same sheet with them, unless a totem's HP condition reads HP (one build, not two).
        if (readsHp && hp != null) stats = Stats(session);
        else ApplyHpSp(session, stats);
        await PublishHpSpAsync(session, stats);
    }

    private async Task PublishHpSpAsync(GameSession session, StatSheet stats)
    {
        session.EntityProperties = EntityPropertiesOf(stats);
        var all = new AllProperty { EntityID = session.Role!.Id };
        var aoi = new AOIAttrChange { EntityUuid = (ulong)session.Role.Id };
        foreach (var id in HpSpProperties)
        {
            all.Propertys.Add(new Property { PropertyId = id, Data = stats[id], BaseData = 0, Vd64 = stats[id] });
            aoi.Property.Add(new AoIProperty { Idx = id, Data = stats[id] });
        }
        await session.SendGameAsync(OnePropertyChange, new Romsg.OnePropertyChange { Property = all });
        await ToSelfAndViewersAsync(session, AoiAttrChange, aoi);
    }

    internal async Task ToSelfAndViewersAsync(GameSession session, uint msgId, IMessage body)
    {
        if (!session.HoldsOwn(msgId)) await session.SendGameAsync(msgId, body);
        if (!session.Owners!.AllowsPresentation(session)) return;
        var viewers = world.Viewers(session);
        if (viewers.Count == 0) return;
        var prepared = new PreparedMessage(msgId, body); // serialized once for every observer
        foreach (var viewer in viewers)
        {
            if (!session.Owners!.AllowsPresentation(session)) break;
            try { await viewer.SendPreparedAsync(prepared); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        }
    }
}
