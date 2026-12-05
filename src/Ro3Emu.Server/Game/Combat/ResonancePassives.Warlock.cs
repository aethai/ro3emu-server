using Romsg;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The Warlock's resonance rows that add hits: Voice of the Soul's ricochet, Resonance Focus's burst and Prismatic Meteor's
/// four meteors. Their skill forms (and Finale Impact's, Neon Spotlight's, Disco Accent's) are EmblemService.ResonanceModeBuffs.
/// </summary>
public sealed partial class ResonancePassives
{
    private const int SoulExpansion = 12302, Comet = 12315;
    private const int IntenseTelekinesisGroup = 12362; // BuffConfig "Intense Telekinesis" 1236201-1236205
    // BuffConfig 1235501: White Imprison's Resonance Focus form puts it on its target for 5 s (its _kBuff2, with Immobilize).
    private const int ImprisonedMark = 1235501;
    private const int ResonanceFocusHit = 1235201; // SkillConfig: Ghost, _kDamageParam1 1700, _kRange 500
    private const int CometExtra = 1233401; // SkillConfig "cometextra": 4500, _kRange 800, show 12334 with four meteors
    // The client's element enum, as its elemental rows carry it: Destructive Flame 4, Ice Fog 5, Chain Lightning 2, Petrify Curse 3.
    private static readonly long[] MeteorElements = [4, 5, 2, 3];

    private sealed class Warlock
    {
        public long FocusReadyMs;
    }

    private static readonly SessionSlot<Warlock> WarlocksSlot = new(clearOnRoleReset: false);

    private readonly SessionMap<Warlock> _warlocks = new(WarlocksSlot);

    /// <summary>The Warlock's resonance rows on a resolved cast.</summary>
    private async Task WarlockAsync(GameSession s, SkillConfig cast, ActiveSkillCast action, IReadOnlyList<MonsterUnit> processed, SkillHitInfo hit)
    {
        if (cast.SkillId == SoulExpansion)
        {
            var struck = Struck(processed, hit);
            if (Holds(s, EmblemService.VoiceOfTheSoul) && cast.Mode != 0) await RicochetAsync(s, cast, struck);
            if (Holds(s, EmblemService.ResonanceFocus)) await ResonanceFocusAsync(s, struck);
        }
        else if (cast.SkillId == Comet && Holds(s, EmblemService.PrismaticMeteor)) await MeteorsAsync(s, action);
    }

    /// <summary>
    /// Voice of the Soul: "During [Intense Telekinesis], each Musical Note can ricochet up to ${3} times among targets within ${2}
    /// meters, with damage to subsequent targets reduced by ${4}%." A note is one of the cast's _kDamageParam1 values; it
    /// bounces from the struck target to the nearest one not yet hit, each bounce at that much less than the one before (inferred).
    /// </summary>
    private async Task RicochetAsync(GameSession s, SkillConfig cast, List<MonsterUnit> struck)
    {
        long now = _loop.NowMs;
        if (struck.Count == 0 || !s.Buffs.Any(b => b.ExpireMs > now && b.ConfigId / 100 == IntenseTelekinesisGroup)) return;
        float radius = (float)Desc(EmblemService.VoiceOfTheSoul, 1);
        int bounces = (int)Desc(EmblemService.VoiceOfTheSoul, 2);
        double kept = 1 - Desc(EmblemService.VoiceOfTheSoul, 3) / 100;
        // The resolved hit is the first note only (SkillCastingService.StagedHits): the notes are the whole row's.
        var notes = (_combat.EffectiveSkillRow(s, (int)cast.Id) is { } row ? new SkillConfig(row) : cast).DamageParam1;
        foreach (long note in notes)
        {
            var from = struck[0];
            HashSet<MonsterUnit> reached = [from];
            double ratio = note;
            for (int i = 0; i < bounces; i++)
            {
                ratio *= kept;
                var next = _combat.MonstersNear(s, from.Pos, radius).Where(m => m.Hp > 0 && !reached.Contains(m))
                    .OrderBy(m => WorldCoreService.Distance(m.Pos, from.Pos)).FirstOrDefault();
                if (next == null || ratio <= 0) break;
                reached.Add(next);
                await _combat.CastExtraAsync(s, cast.AsDescribedHit((long)ratio, 0, cast.EleType), [next]);
                from = next;
            }
        }
    }

    /// <summary>
    /// Resonance Focus: "When the target takes damage from [Soul Expansion] within ${2} seconds, triggers @{1} instance of Ghost
    /// Ranged Magic damage equal to MATK * ${4}% in a ${3}-meter radius, up to @{2} times every ${5} seconds." The target is one
    /// carrying the caster's mark 1235501 (its 5 s is the window); the burst is SkillConfig 1235201 around it, as the row has it.
    /// </summary>
    private async Task ResonanceFocusAsync(GameSession s, List<MonsterUnit> struck)
    {
        var warlock = _warlocks.GetOrCreateValue(s);
        if (_loop.NowMs < warlock.FocusReadyMs || s.Role is not { } role || SkillConfig.Get(_data, ResonanceFocusHit) is not { } focus
            || struck.FirstOrDefault(m => _buffs.UnitBuffRemainingMs(m, ImprisonedMark, role.Id) > 0) is not { } marked) return;
        float radius = (focus.Range is [var range, ..] ? range : 0) / 100f;
        var center = marked.Pos.Clone(); // around it, also when the note killed it
        for (int i = 0; i < Math.Max(1, (int)Arg(EmblemService.ResonanceFocus, 0)); i++)
        {
            var targets = _combat.MonstersNear(s, center, radius).Where(m => m.Hp > 0).Take((int)Math.Max(1, focus.TargetMax)).ToList();
            if (targets.Count == 0) break;
            warlock.FocusReadyMs = _loop.NowMs + (long)(Desc(EmblemService.ResonanceFocus, 4) * 1000); // a burst that hit spends it
            await _combat.CastExtraAsync(s, focus.Row, targets);
        }
    }

    /// <summary>
    /// Prismatic Meteor: "Elemental Attunement will Enhance [Comet]. After [Comet] is cast, it triggers 4 Extra small Meteors that
    /// respectively deal Fire, Water, Wind, and Earth Ranged Magic damage equal to MATK * ${1}%." The small meteor is cometextra
    /// 1233401 (its show has the four), at the Comet's point; the enhance spends one Attunement stack like the others (inferred).
    /// </summary>
    private async Task MeteorsAsync(GameSession s, ActiveSkillCast action)
    {
        if (AttunementPiles(s) <= 0 || SkillConfig.Get(_data, CometExtra) is not { } meteor) return;
        var center = (action.Request.TargetPos ?? s.Position).Clone();
        float radius = (meteor.Range is [var range, ..] ? range : 0) / 100f;
        if (!_combat.MonstersNear(s, center, radius).Any(m => m.Hp > 0)) return; // nothing for them to strike: the stack stays
        await _buffs.ConsumeBuffPilesAsync(s, AttunementGroup, 1);
        long ratio = (long)(Desc(EmblemService.PrismaticMeteor, 0) * 100);
        foreach (long element in MeteorElements)
        {
            var targets = _combat.MonstersNear(s, center, radius).Where(m => m.Hp > 0).Take((int)Math.Max(1, meteor.TargetMax)).ToList();
            if (targets.Count == 0) break;
            await _combat.CastExtraAsync(s, meteor.AsDescribedHit(ratio, 0, element), targets);
        }
    }
}
