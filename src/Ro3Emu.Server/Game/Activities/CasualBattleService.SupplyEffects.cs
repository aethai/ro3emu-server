using System.Text.Json;
using System.Text.Json.Nodes;
using Romsg;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

/// <summary>What the Combat Supplies' lasting skills do (Summon Madogear Pilot is in CasualBattleService.Madogear.cs).</summary>
public sealed partial class CasualBattleService
{
    /// <summary>
    /// A supply skill whose script (GVG_Relax_BUFF_1-5) only the original server has: besides its buff on the caster
    /// (<see cref="SupplyBuff"/>), the SkillConfig row it repeats around the caster while the buff lasts. (inferred) The
    /// pairs follow the names, icons and texts: Blazing Formation "DMG Reduction, periodically Deals DMG to nearby enemies and inflicts Burn", Tornado
    /// Incarnation "Accelerate, ... low DMG ... Slow", Soul Recall Ring "continuous Healing to allies in a large area",
    /// Protective Shield "DMG Reduction", Focused Blade "Gains ATK". The period is the row's _iCD; the heal's is 2 s.
    /// </summary>
    private sealed record SupplyEffect(int Pulse = 0, int EveryMs = 0, float Radius = 0, long[]? Debuff = null, bool Heals = false);

    private static readonly Dictionary<int, SupplyEffect> SupplyEffects = new()
    {
        [16303001] = new(16300601, 2000, 5, [902701, 10000, 4000]),
        [16303501] = new(16300501, 500, 5, [4900901, 10000, 1500]),
        [16304001] = new(16300701, 2000, 8, Heals: true),
    };

    internal Task SupplyEffectForTestAsync(GameSession s, int cast) =>
        SupplyEffectAsync(s, _active[s], new SkillConfig(_data.Row("SkillConfig", cast) ?? throw new ArgumentException("No skill row.", nameof(cast))));

    private async Task SupplyEffectAsync(GameSession s, Match m, SkillConfig skill)
    {
        if (s.Role is not { } role || SupplyBuff(skill) is not { } buff) return;
        int ms = (int)Math.Max(1000, buff.Time), buffId = (int)buff.Id;
        await _buffs.AddAsync(s, buffId, ms, m.Players[s].Id);
        if (!SupplyEffects.TryGetValue((int)skill.Id, out var effect) || effect.Pulse == 0 || _data.Row("SkillConfig", effect.Pulse) is not { } raw) return;
        var row = effect.Heals ? raw : PulseRow(raw, effect.Radius, effect.Debuff);
        var serial = m.Players[s].Pulse = new object();
        long until = _loop.NowMs + ms;
        void Next() => _combat.ScheduleRuntime(s.WorldScene, TimeSpan.FromMilliseconds(effect.EveryMs), async () =>
        {
            if (Live(s) != m || s.Dead || s.Role == null || _loop.NowMs > until || m.Players[s].Pulse != serial
                || !s.Buffs.Any(b => b.ConfigId == buffId)) return;
            if (effect.Heals) await HealCampAsync(s, m, row, effect.Radius);
            else await PulseAsync(s, row);
            Next();
        });
        Next();
    }

    /// <summary>Heals the camp-mates around the caster by the row's share of its better attack (inferred).</summary>
    private async Task HealCampAsync(GameSession s, Match m, JsonElement row, float radius)
    {
        var stats = _character.Stats(s);
        long amount = Math.Max(stats[AttributeId.Atk], stats[AttributeId.Matk]) * new SkillConfig(row).DamageParam1.FirstOrDefault() / 10000;
        if (amount <= 0) return;
        foreach (var ally in m.Players.Values.Where(p => p.Camp == m.Players[s].Camp && !p.Left && !p.Session.Dead && p.Session.Role != null
            && MonsterService.Distance(p.Session.Position.X, p.Session.Position.Z, s.Position.X, s.Position.Z) <= radius).ToArray())
            await HealCampMateAsync(s, ally.Session, (int)new SkillConfig(row).Id, amount);
    }

    /// <summary>The SkillConfig row as an area around the caster, with this debuff ([buff, chance, ms]).</summary>
    private static JsonElement PulseRow(JsonElement row, float radius, long[]? debuff)
    {
        var json = JsonNode.Parse(row.GetRawText())!.AsObject();
        json["_iRelease"] = SkillRelease.FixCircle;
        json["_iRangeType"] = SkillRelease.Area;
        json["_iTargetMax"] = 10;
        json["_kRange"] = new JsonArray((int)(radius * 100));
        if (debuff != null) json["_kBuff2"] = new JsonArray(new JsonArray([.. debuff.Select(v => (JsonNode)v)]));
        return JsonSerializer.SerializeToElement(json);
    }

    /// <summary>Strikes the enemies (monsters and players) in the row's area around the caster; shows its Gfx effects.</summary>
    private async Task PulseAsync(GameSession s, JsonElement row)
    {
        if (s.Role == null || s.Dead) return;
        var skill = new SkillConfig(row);
        if (_data.SkillTemplate(skill.ScriptShow) is { } show && show.TryGetField("m_kShows", out var shows) && shows.ValueKind == JsonValueKind.Object)
            foreach (var entry in shows.EnumerateObject().Take(1).Where(e => e.Value.ValueKind == JsonValueKind.Array).SelectMany(e => e.Value.EnumerateArray()))
                if (entry.ValueKind == JsonValueKind.Array && entry.GetArrayLength() == 2 && entry[1].GetInt32() == CombatService.DisplayGfx)
                    await _combat.SendSkillEffectAsync(s, new SkillEffectDisplayNotify
                    {
                        SourceId = s.Role.Id, MasterId = s.Role.Id, TargetId = s.Role.Id, EffectId = entry[0].GetInt32(),
                        EffectType = CombatService.DisplayGfx, TargetPos = s.Position.Clone(), SkillId = (int)skill.Id,
                    });
        if (s.Role == null) return;
        await _combat.ApplyEffectsAsync(s, new ActiveSkillCast
        {
            Id = _combat.NextSessionId(), OwnerId = s.Role.Id, WorldScene = s.WorldScene, SceneGeneration = s.SceneGeneration,
            Attachment = s.Attachment, Row = row,
            Request = new CastSkillReq { SkillId = (int)skill.Id, TargetPos = s.Position.Clone(), Face = s.Face, IsExtraSkill = true },
            Origin = s.Position.Clone(), StartMs = _loop.NowMs, ChantMs = 0, ActionMs = 1,
        }, s.Position.Clone());
    }

    /// <summary>A fixed heal of one ally, shown and counted like a healing skill's.</summary>
    private async Task HealCampMateAsync(GameSession s, GameSession ally, int skillId, long amount)
    {
        if (s.Role == null || ally.Role == null || ally.Dead) return;
        var before = _character.Stats(ally);
        amount = CombatService.ModifiedHealing(_combat.HealerAttributes(s), before, amount);
        long actual = Math.Min(amount, Math.Max(0, before[AttributeId.MaxHp] - before[AttributeId.Hp]));
        if (actual <= 0) return;
        await _character.SetHpSpAsync(ally, before[AttributeId.Hp] + actual, null);
        var hit = new SkillHitInfo { SrcID = s.Role.Id, SkillId = skillId, SessionId = _combat.NextSessionId() };
        hit.Dsts.Add(new DamageInfo { DstID = ally.Role.Id, Damage = actual, DamageType = DamageType.Heal, HitResult = DamageHitResult.Normal, DstElement = 1 });
        await _combat.ToPlayerAndViewersAsync(ally, CombatService.SkillHit, hit);
        _combat.Healed.Invoke(s, actual);
        _combat.HealedRecipient.Invoke(s, ally, actual);
    }
}
