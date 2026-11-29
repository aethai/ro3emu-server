using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The Guillotine Cross's resonance rows that a cast switches on: Rock Step's and Thomas Flare's speed, Triple Rhyme's Shadow
/// Chain and Hip-Hop Impersonation's shadow. Their skill forms (and Graffiti Mastery's, DJ Reverb's) are
/// EmblemService.ResonanceModeBuffs.
/// </summary>
public sealed partial class ResonancePassives
{
    private const int DarkIllusion = 15301, RollingCutter = 15303, ShadowLoop = 15320, ThousandShadows = 15322, ShadowGuard = 15323;
    private const int MultiRhyme = 11533101; // BuffConfig "Multi-Rhyme": _iMaxStack 3, stack type 7, +5% damage (1215) a pile

    /// <summary>The Guillotine Cross's resonance rows on a resolved cast.</summary>
    private async Task GuillotineAsync(GameSession s, SkillConfig cast)
    {
        if (s.Role is not { } role) return;
        switch ((int)cast.SkillId)
        {
            // Rock Step: "After casting [Dark Illusion], gain ${1}% Move Speed and ${2} Slow Resistance for ${3} sec." Its switch
            // 11531601 names that buff in _kLogicData (11531701: 1131 +1000, 728 +1000); the Silence is the mode row's _kBuff2.
            case DarkIllusion when Holds(s, EmblemService.RockStep):
                await SpeedBuffAsync(s, EmblemService.RockStep, 11531601, 2, role.Id);
                break;
            // Thomas Flare: "After using [Rolling Cutter], MSPD increases by ${1}% for ${2} seconds." Its switch 11531901 names
            // Accelerate 11532501 (1131 +1000).
            case RollingCutter when Holds(s, EmblemService.ThomasFlare):
                await SpeedBuffAsync(s, EmblemService.ThomasFlare, 11531901, 1, role.Id);
                break;
            // Triple Rhyme: "Using [Shadow Command], [Thousand Shadows], or [Circling Shadow] grants [Shadow Chain] for @{1} sec,
            // stacking up to @{2} times. While [Shadow Chain] is active, damage dealt increases by @{3}% per stack." Shadow Guard,
            // Thousand Shadows and Shadow Loop; the chain is Multi-Rhyme 11533101.
            case ShadowGuard or ThousandShadows or ShadowLoop when Holds(s, EmblemService.TripleRhyme):
                await _buffs.AddAsync(s, MultiRhyme, (int)(Arg(EmblemService.TripleRhyme, 0) * 1000), role.Id);
                break;
            case ShadowPierce when Holds(s, EmblemService.HipHop):
                await ShadowMimicAsync(s, cast); // its hits come later, at their points
                break;
        }
    }

    /// <summary>The buff a switch row names in _kLogicData, for the resonance row's ${n} seconds.</summary>
    private async Task SpeedBuffAsync(GameSession s, int resonance, int switchBuff, int secondsIndex, long sourceId)
    {
        if (BuffConfig.Get(_data, switchBuff)?.LogicData is [var buff, ..])
            await _buffs.AddAsync(s, (int)buff, (int)(Desc(resonance, secondsIndex) * 1000), sourceId);
    }

    /// <summary>
    /// Hip-Hop Impersonation: "The shadow left by [Move back Shadow Echo] mimics your [Piercing Shadow], dealing @{1}% of the
    /// original damage." While the shadow stands, the cast's channel hits (SkillCastingService.ChannelHits of its own row, at
    /// their points) strike again at that share on the monsters within the row's radius of the shadow (inferred).
    /// </summary>
    private Task ShadowMimicAsync(GameSession s, SkillConfig cast)
    {
        if (_combat.ShadowAt(s) is not { } shadow || SkillConfig.Get(_data, cast.Id) is not { } own) return Task.CompletedTask;
        double share = Arg(EmblemService.HipHop, 0) / 100;
        float radius = (own.Range is [var range, ..] && range > 0 ? range : 300) / 100f;
        var hits = SkillCastingService.ChannelHits(own.Row, _data.SkillTemplate(own.ScriptShow));
        if (hits.Length == 0) hits = [(0, own.Row)];
        double first = hits[0].Point;
        foreach (var (point, row) in hits)
        {
            var hit = new SkillConfig(row);
            var mimic = hit.WithDamage([.. hit.DamageParam1.Select(v => (long)Math.Round(v * share))], [.. hit.DamageParam2.Select(v => (long)Math.Round(v * share))]);
            LaterHit(s, TimeSpan.FromSeconds(Math.Max(0, point - first)), async () =>
            {
                var targets = _combat.MonstersNear(s, shadow, radius).Where(m => m.Hp > 0).Take((int)Math.Max(1, own.TargetMax)).ToList();
                if (targets.Count > 0) await _combat.CastExtraAsync(s, mimic, targets);
            }, "hip-hop shadow");
        }
        return Task.CompletedTask;
    }
}
