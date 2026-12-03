using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>The monsters an area cast hits, collected by <see cref="CombatEffectsService.SelectEnemies"/>: nearest
/// first, then by uid, then as found (the stable OrderBy(distance).ThenBy(uid) order), the first <c>max</c> of them.</summary>
internal sealed class AreaHits(Func<int, bool> hostileRace)
{
    private readonly List<(float Distance, long Uid, int Index, MonsterUnit Unit)> _hits = [];
    // The row's selectors decide by race alone, so each race is read once per cast, not once per candidate.
    private ulong _known, _hostile;

    internal bool Hostile(int race)
    {
        if (race is < 0 or > 63) return hostileRace(race);
        ulong bit = 1UL << race;
        if ((_known & bit) == 0) { _known |= bit; if (hostileRace(race)) _hostile |= bit; }
        return (_hostile & bit) != 0;
    }

    internal void Add(float distance, MonsterUnit unit) => _hits.Add((distance, unit.Uid, _hits.Count, unit));

    internal List<MonsterUnit> Nearest(int max)
    {
        if (max <= 0) return [];
        _hits.Sort(static (a, b) => a.Distance.CompareTo(b.Distance) is var c and not 0 ? c
            : a.Uid.CompareTo(b.Uid) is var u and not 0 ? u : a.Index.CompareTo(b.Index));
        var result = new List<MonsterUnit>(Math.Min(max, _hits.Count));
        for (int i = 0; i < _hits.Count && i < max; i++) result.Add(_hits[i].Unit);
        return result;
    }

    /// <summary>The scripts CreateSkillObjectAsync turns into a field, trap or summon; any other creates nothing.
    /// Keep it in step with that switch.</summary>
    internal static bool MayCreateObject(string script) => script is "Fire_Wall" or "Quagmire" or "Fire_Pillar" or "Meteor_Storm"
        or "Lord_of_Vermilion" or "Lord_of_Vermilion_BD" or "Storm_Gust" or "Magnus_Exorcismus" or "Magnus_ExorcismusBD" or "Sanctuary"
        or "ZhongLiYuanYe" or "Safety_Wall" or "Pneuma" or "LandMine" or "ClaymoreTrap" or "FreezingTrap" or "BlastMine"
        || script.Contains("Summon", StringComparison.OrdinalIgnoreCase);
}
