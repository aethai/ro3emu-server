using Romsg;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The Arch Bishop's Battle Chant Harmony and the stage-3 Songs of Suffering: Highness Heal's followers (Consonance,
/// Rhythm), Psalm's shield cooldown, Murmur's Low Hum and Sacred Music Incarnate's Voice Part.
/// </summary>
public sealed partial class ResonancePassives
{
    private const int HighnessHeal = 14301, HolySpiritSurge = 14312;
    private const int MelodicFlow = 11430301; // SkillConfig "Melodic Flow", Consonance's Sound Stream (Harmony_Heal)
    private const int HarmonyResonance = 11430501; // SkillConfig "Battle Chant Harmony - Resonance" (Clarify)
    private const int RhythmBuff = 11430501, RhythmGroup = 114305; // BuffConfig "Battle Chant Harmony: Rhythm"
    private const int LowHumHit = 11431301; // SkillConfig "Song of Suffering - Murmur": the Low Hum hit
    private const int LowHumGroup = 114313;
    // BuffConfig "Battle Chant Harmony: Psalm": Highness Heal mode 1's _kBuff1, one row a level (11430701-11430710), _iBuffID 114307.
    internal const int PsalmShield = 11430701, PsalmShieldGroup = 114307;

    private sealed class Harmony
    {
        public long SoundStreamReadyMs, ResonanceReadyMs, PsalmReadyMs, PsalmCastId = -1; // the cast that last granted the shield
    }

    private static readonly SessionSlot<Harmony> HarmonySlot = new(clearOnRoleReset: false);

    private readonly SessionMap<Harmony> _harmony = new(HarmonySlot);

    /// <summary>The Arch Bishop's resonance rows on a resolved cast, before the other classes' (one cast may feed several).</summary>
    private async Task ArchBishopAsync(GameSession s, SkillConfig cast, ActiveSkillCast action, IReadOnlyList<MonsterUnit> processed,
        SkillHitInfo hit)
    {
        if (cast.SkillId == HighnessHeal && hit.Dsts.Any(d => d.DamageType == DamageType.Heal))
        {
            if (Holds(s, EmblemService.Consonance)) await SoundStreamAsync(s);
            if (Holds(s, EmblemService.Rhythm)) await RhythmAsync(s, hit.Dsts.Count(d => d.DamageType == DamageType.Heal));
        }
        else if (cast.SkillId == Judex && Holds(s, EmblemService.Murmur)) await MurmurAsync(s, action, processed);
        else if (cast.SkillId == HolySpiritSurge && cast.Mode != 0 && Holds(s, EmblemService.SacredMusicIncarnate)) await FullVoiceAsync(s);
    }

    /// <summary>
    /// Consonance: "When your [Highness Heal] hits an ally, it casts [Sound Stream] on up to ${2} allies within ${1}m of
    /// you." Sound Stream is Melodic Flow (11430301, Harmony_Heal: 30%, a party member 60%), held to its own 6 s _iCD.
    /// </summary>
    private async Task SoundStreamAsync(GameSession s)
    {
        if (SkillConfig.Get(_data, MelodicFlow) is not { } flow) return;
        var harmony = _harmony.GetOrCreateValue(s);
        if (_loop.NowMs < harmony.SoundStreamReadyMs) return;
        var allies = _combat.AlliesNear(s, s.Position, (float)Desc(EmblemService.Consonance, 0)).Take((int)Math.Max(1, Desc(EmblemService.Consonance, 1))).ToList();
        if (allies.Count == 0) return;
        harmony.SoundStreamReadyMs = _loop.NowMs + flow.Cd;
        await _combat.CastExtraOnAlliesAsync(s, flow.Row, allies);
    }

    /// <summary>
    /// Rhythm: "Each HIT with your [Highness Heal] grants one [Rhythm] effect lasting ${1} seconds. Upon reaching ${2}
    /// Floors, you cast [Resonance] on yourself and clear all [Rhythm] Floors." Resonance (11430501, Clarify) heals up to its
    /// _iTargetMax allies within its range of the caster, held to its 2.5 s _iCD (a full Rhythm before then waits).
    /// </summary>
    private async Task RhythmAsync(GameSession s, int hits)
    {
        if (s.Role is not { } role) return;
        int ms = (int)(Desc(EmblemService.Rhythm, 0) * 1000), floors = (int)Math.Max(1, Desc(EmblemService.Rhythm, 1));
        for (int i = 0; i < hits; i++) await _buffs.AddAsync(s, RhythmBuff, ms, role.Id);
        var harmony = _harmony.GetOrCreateValue(s);
        if (Piles(s, RhythmGroup) < floors || _loop.NowMs < harmony.ResonanceReadyMs
            || SkillConfig.Get(_data, HarmonyResonance) is not { } resonance) return;
        await _buffs.ConsumeBuffPilesAsync(s, RhythmGroup, Piles(s, RhythmGroup));
        harmony.ResonanceReadyMs = _loop.NowMs + resonance.Cd;
        float radius = (resonance.Range is [var range, ..] ? range : 0) / 100f;
        var allies = _combat.AlliesNear(s, s.Position, radius).Take((int)Math.Max(1, resonance.TargetMax)).ToList();
        await _combat.CastExtraOnAlliesAsync(s, resonance.Row, allies);
    }

    /// <summary>
    /// Psalm (Highness Heal mode 1): "granting both you and the target a damage-absorbing Shield ... The Shield-granting
    /// effect has a ${2}-second Cooldown." One cast shields both; the next shield waits the row's _iCD (inferred). The
    /// client's Shield Cooldown Buff (11439601) is _iSync 0 and _iShowIcon 0, so the server keeps the time itself.
    /// </summary>
    internal bool PsalmShieldAllowed(GameSession caster, GameSession recipient, int buff, long castId)
    {
        if (buff / 100 != PsalmShieldGroup) return true;
        var harmony = _harmony.GetOrCreateValue(caster);
        if (castId == harmony.PsalmCastId) return true; // the same cast's other recipient
        long now = _loop.NowMs;
        if (now < harmony.PsalmReadyMs) return false;
        (harmony.PsalmCastId, harmony.PsalmReadyMs) = (castId, now + (SkillConfig.Get(_data, EmblemService.Psalm)?.Cd ?? 0));
        return true;
    }

    /// <summary>
    /// Murmur: "After your [Judex] is cast, it triggers [Low Hum] once and grants you stacks of the [Low Hum] effect. At
    /// ${1} stacks, all stacks are removed, triggering [Organum] at the [Judex] impact location." Low Hum's hit is
    /// 11431301 on the Judex target; one stack per cast (inferred), Baptism's phrases add theirs too.
    /// </summary>
    private async Task MurmurAsync(GameSession s, ActiveSkillCast action, IReadOnlyList<MonsterUnit> processed)
    {
        var target = processed.FirstOrDefault(m => m.Uid == action.Request.TargetId) ?? (processed.Count > 0 ? processed[0] : null);
        if (target is { Hp: > 0 } && SkillConfig.Get(_data, LowHumHit) is { } hum) await _combat.CastExtraAsync(s, hum.Row, [target]);
        if (s.Role is not { } role) return;
        int humMs = (int)((BuffConfig.Get(_data, LowHum)?.DescriptionArgs() is [var seconds, ..] ? seconds : 0) * 1000);
        await _buffs.AddAsync(s, LowHum, humMs, role.Id);
        await LowHumFullAsync(s, target?.Pos ?? action.Request.TargetPos ?? s.Position);
    }

    /// <summary>At Murmur's ${1} Low Hum stacks: clear them and trigger Organum around the point.</summary>
    private async Task LowHumFullAsync(GameSession s, Vec3 at)
    {
        if (!Holds(s, EmblemService.Murmur) || Piles(s, LowHumGroup) < (int)Math.Max(1, Desc(EmblemService.Murmur, 0))
            || SkillConfig.Get(_data, OrganumRow) is not { } organum) return;
        await _buffs.ConsumeBuffPilesAsync(s, LowHumGroup, Piles(s, LowHumGroup));
        float radius = (organum.Range is [var range, ..] ? range : 0) / 100f;
        var targets = _combat.MonstersNear(s, at, radius).Take((int)Math.Max(1, organum.TargetMax)).ToList();
        if (targets.Count > 0) await _combat.CastExtraAsync(s, organum.Row, targets);
    }

    /// <summary>
    /// Sacred Music Incarnate: "Extends the duration of your [Holy Spirit Surge] to ${1} seconds. During this time, [Part]
    /// will remain at its maximum Floors and cannot be removed." The mode-1 cast's _kBuff1 carries the duration; Voice
    /// Part is set to its _iMaxStack for that long (stacks it already had too), and Baptism counts it full while the true
    /// form lasts.
    /// </summary>
    private async Task FullVoiceAsync(GameSession s)
    {
        if (s.Role is not { } role || BuffConfig.Get(_data, VoicePart) is not { MaxStack: > 0 } voice) return;
        int ms = (int)(Desc(EmblemService.SacredMusicIncarnate, 0) * 1000);
        await _buffs.SetPileCountAsync(s, VoicePart, ms, role.Id, (int)voice.MaxStack);
    }

    /// <summary>Sacred Music True Form (BuffConfig 11431501, its _iBuffID 114315) is active.</summary>
    private bool TrueForm(GameSession s) => s.Buffs.Any(b => b.ConfigId / 100 == SacredMusicTrueFormGroup && b.ExpireMs > _loop.NowMs);

    internal const int SacredMusicTrueFormGroup = 114315;
}
