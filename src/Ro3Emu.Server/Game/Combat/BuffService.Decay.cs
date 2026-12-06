namespace Ro3Emu.Server.Game;

/// <summary>
/// SpecialStatusDecay: crowd-control diminishing returns. Row 1 (Frozen tag 9) and row 2 (Stun tag 13) are decay type
/// 10000, row 3 (control 25 and Silence 26) is 10001, the type 43 battlefields name in DungeonConfig._iDecayType
/// (Battleground of the Gods, Guild League, Mock Battle, War of Emperium, the Stronghold battles). Every other map says 0
/// and no map names 10000, so 10000 is the default set (inferred): stun and freeze decay everywhere, and on those
/// battlefields every hard control and silence decays instead. No client Lua reads the table; the per-landing
/// arithmetic below is (inferred) from its four fields.
/// </summary>
public sealed partial class BuffService
{
    private BuffRuleTables? _rules;
    private BuffRuleTables Rules => _rules ??= BuffRuleTables.For(_data);

    /// <summary>Whether a buff falls under a SpecialStatusDecay row at all (most do not: no decay state is made for them).</summary>
    private bool Decays(int configId) => Rules.DecaysByBuff.ContainsKey(configId);

    /// <summary>Whether <see cref="ApplyDecay"/> would refuse this buff now, without recording an application.</summary>
    private bool DecayRefuses(TargetBuffs? target, long sceneEntry, int configId)
    {
        if (target?.Decay is not { } decay || !Rules.DecaysByBuff.TryGetValue(configId, out var rows)) return false;
        int type = Rules.DecayTypeOf(sceneEntry);
        long now = _loop.NowMs;
        return rows.Any(rule => rule.DecayType == type && decay.TryGetValue(rule.Id, out var track)
            && BuffRuleTables.WouldRefuse(rule, track, now));
    }

    /// <summary>
    /// A hostile control landing on <paramref name="target"/> in <paramref name="sceneEntry"/>: false when the target
    /// is immune, else the duration it lasts (BuffRuleTables.Land). A buff under two rows of the map's type (in no
    /// shipped data) takes the shorter result.
    /// </summary>
    private bool ApplyDecay(TargetBuffs target, long sceneEntry, int configId, ref int durationMs)
    {
        if (!Rules.DecaysByBuff.TryGetValue(configId, out var rows)) return true;
        int type = Rules.DecayTypeOf(sceneEntry);
        long now = _loop.NowMs;
        double factor = 1;
        foreach (var rule in rows)
        {
            if (rule.DecayType != type) continue;
            var decay = target.Decay ??= [];
            if (!decay.TryGetValue(rule.Id, out var track)) decay[rule.Id] = track = new();
            if (!BuffRuleTables.Land(rule, track, now, out double decayed)) return false;
            factor = Math.Min(factor, decayed);
        }
        durationMs = (int)Math.Max(1, Math.Round(durationMs * factor));
        return true;
    }

    /// <summary>Drop finished histories every 10 s (a quiet window has passed and no immunity runs).</summary>
    private static void SweepDecay(TargetBuffs target, long now)
    {
        if (target.Decay is not { Count: > 0 } decay || now < target.NextDecaySweepMs) return;
        target.NextDecaySweepMs = now + 10_000;
        foreach (var (key, track) in decay)
            if (now >= track.ImmuneUntilMs && now - track.LastMs > 60_000) decay.Remove(key);
    }
}
