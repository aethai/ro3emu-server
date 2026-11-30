using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// Where each bot is while it is online, by its profile (inferred, a popular server's spread as we picture it): a share of
/// the bots hunts on a field that suits its level, the rest stand in the towns. Every public line keeps room for a player:
/// a field takes its <see cref="BotFields.Field.Room"/>, a town half its line's soft limit (MapConfig _iRoleAlert) times its
/// popularity. A bot with no room left on a fitting map stays offline rather than crowding a town.
/// </summary>
internal sealed class BotPopulation(WorldData world, PublicLineManager lines)
{
    /// <summary>A home of 0: the bot stays offline (every map that suits it is full).</summary>
    internal const long Offline = 0;
    /// <summary>A job's line: its JobConfig id divided by this (1100 and 1400 are both swordsmen, line 1).</summary>
    internal const int LineDivisor = 1000;

    /// <summary>How full each default town is, against half its soft limit (inferred): Prontera is the hub, Geffen and Morroc
    /// the busy second towns, Payon and Archer Village the archers', Izlude and Alberta quieter. Other towns: full.</summary>
    private static readonly Dictionary<long, double> Popularity = new()
    {
        [Prontera] = 1.0, [10300] = 0.75, [10500] = 0.75, [10200] = 0.6, [10201] = 0.6, [10101] = 0.4, [10600] = 0.35,
    };

    /// <summary>
    /// Where a job line gathers below level 60 besides Prontera: the line's own guild town in the client's world (JobConfig
    /// career / <see cref="LineDivisor"/>: 1 swordsman, 2 mage, 3 archer, 4 acolyte, 5 thief, 6 merchant), as the job change NPCs stand there
    /// (inferred). Higher bots keep to Prontera, Geffen and Morroc.
    /// </summary>
    private static readonly Dictionary<int, long[]> LineTowns = new()
    {
        [1] = [10101], [2] = [10300], [3] = [10200, 10201], [4] = [Prontera], [5] = [10500], [6] = [10600],
    };
    /// <summary>Prontera (MapConfig 10100), where every level gathers.</summary>
    private const long Prontera = 10100;
    private static readonly long[] VeteranTowns = [Prontera, 10300, 10500];
    private const int VeteranLevel = 60;
    /// <summary>The first job change (CharacterService.TransformJobLevelLimit, base level 10) and the newcomers' towns.</summary>
    private const int NewcomerLevel = 10;
    private static readonly long[] NewcomerTowns = [Prontera, 10101];
    /// <summary>How much more a bot's own towns weigh than the others (inferred).</summary>
    private const double Affinity = 4;
    /// <summary>The levels a bot hunts at: most of a field's monsters from 10 below to 5 above it, as LvExpCorrectionConfig
    /// pays 100% EXP from 5 below to 5 above and DropAttenuationConfig full drops from 9 below to 10 above.</summary>
    internal const int HuntBelow = 10, HuntAbove = 5, PreferBelow = 5;
    /// <summary>A field suits a level when this share of its monsters lies in the hunting band (inferred).</summary>
    private const double FitShare = 0.15;

    /// <summary>The bots' plan for this start: each one's home, or <see cref="Offline"/>.</summary>
    /// <param name="levels">Each bot's level and job line (its profile).</param>
    /// <param name="fields">The farming fields; with <paramref name="anyLevel"/> (Ro3Emu:SoloWorld:Fields set) a farmer takes
    /// any of them whatever its level.</param>
    /// <param name="share">The share of bots that hunt (Ro3Emu:SoloWorld:FieldShare).</param>
    /// <param name="maxLevel">The highest level that hunts, and the highest monster level hunted (Ro3Emu:SoloWorld:FarmMaxLevel);
    /// a higher hunter stays offline.</param>
    internal long[] Homes(IReadOnlyList<(int Level, int Line)> levels, IReadOnlyList<long> towns, IReadOnlyList<BotFields.Field> fields,
        bool anyLevel, double share, int maxLevel)
    {
        int bots = levels.Count;
        var homes = new long[bots];
        var fieldRoom = fields.ToDictionary(f => f.Scene, f => f.Room);
        var usable = towns.Distinct().Where(town => world.Map(town)?.Born != null).ToArray();
        var townRoom = usable.ToDictionary(town => town, TownRoom);
        // Without a field (none chosen, or client data without hunting maps) every bot stands in a town.
        int farmers = fields.Count == 0 ? 0 : (int)Math.Round(bots * Math.Clamp(share, 0, 1));
        foreach (int index in Order(bots))
        {
            var (level, line) = levels[index];
            var random = new Random(unchecked(index * 0x2545F491 ^ 0x6A09E667));
            bool farms = (long)(index + 1) * farmers / bots > (long)index * farmers / bots;
            // A hunter above the farming levels hunts out of sight until bots fight with their skills: offline for now.
            if (farms && !anyLevel && level > maxLevel) continue;
            long home = farms ? PickField(fields, fieldRoom, level, maxLevel, anyLevel, random) : PickTown(usable, townRoom, level, line, random);
            homes[index] = home;
            if (home == Offline) continue;
            if (farms) fieldRoom[home]--;
            else townRoom[home]--;
        }
        return homes;
    }

    /// <summary>Whether a field suits a bot of <paramref name="level"/>, counting monsters up to <paramref name="maxMonster"/>.</summary>
    internal static bool Fits(BotFields.Field field, int level, int maxMonster = int.MaxValue) =>
        field.Share(level - HuntBelow, TopLevel(level, maxMonster)) >= FitShare;

    /// <summary>The highest monster level a bot of <paramref name="level"/> hunts: <see cref="HuntAbove"/> above it, never above
    /// the farming levels (Ro3Emu:SoloWorld:FarmMaxLevel), where monsters swing too hard for the normal attack alone (inferred).</summary>
    internal static int TopLevel(int level, int maxMonster) => (int)Math.Min((long)level + HuntAbove, maxMonster);

    private int TownRoom(long town) =>
        (int)Math.Round(Math.Max(1, lines.Limits(town).Soft / 2) * Popularity.GetValueOrDefault(town, 1.0));

    /// <summary>The bots in a spread order (a stride coprime with the count), so no part of the indices fills the maps first.</summary>
    private static IEnumerable<int> Order(int bots)
    {
        if (bots == 0) yield break;
        int stride = 7919;
        while (System.Numerics.BigInteger.GreatestCommonDivisor(stride, bots) != 1) stride++;
        for (long i = 0; i < bots; i++) yield return (int)(i * stride % bots);
    }

    /// <summary>A fitting field with room, weighted by its room left and the share of its monsters close to the bot's level.</summary>
    private static long PickField(IReadOnlyList<BotFields.Field> fields, Dictionary<long, int> room, int level, int maxLevel, bool anyLevel,
        Random random)
    {
        var weights = fields.Where(f => room[f.Scene] > 0 && (anyLevel || Fits(f, level, maxLevel)))
            .Select(f => (f.Scene, Weight: room[f.Scene] * (anyLevel ? 1 : 0.25 + f.Share(level - PreferBelow, TopLevel(level, maxLevel))))).ToArray();
        return Draw(weights, random);
    }

    private static long PickTown(long[] towns, Dictionary<long, int> room, int level, int line, Random random)
    {
        long[] own = level >= VeteranLevel ? VeteranTowns : [Prontera, .. LineTowns.GetValueOrDefault(line, [])];
        // A newcomer (below the first job change) has not left Prontera and Izlude yet where either is in the plan (inferred):
        // with both full it stays offline.
        var open = towns.Where(t => room[t] > 0).ToArray();
        if (level < NewcomerLevel && towns.Any(NewcomerTowns.Contains)) open = [.. open.Where(NewcomerTowns.Contains)];
        var weights = open.Select(t => (t, Weight: room[t] * (own.Contains(t) ? Affinity : 1.0))).ToArray();
        return Draw(weights, random);
    }

    private static long Draw((long Scene, double Weight)[] weights, Random random)
    {
        double total = weights.Sum(w => w.Weight), pick = random.NextDouble() * total;
        foreach (var (scene, weight) in weights)
            if ((pick -= weight) < 0) return scene;
        return weights.Length > 0 ? weights[^1].Scene : Offline;
    }
}
