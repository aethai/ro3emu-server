using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// Who bot n is in a world that has been running for a while: its level, its job line and rank, its job level and the
/// skill school (JobProfessConfig) it follows. The shares are those of a popular server some 45 days old, by our own
/// estimate (inferred): levels 4% 1-9, 11% 10-29, 22% 30-49, 28% 50-69, 23% 70-89, 12% 90-99; ranged attackers and
/// knights most common, supports and the Crusader line rarer. Ranks change at the earliest base level the client lets a
/// player change job (CharacterService.TransformJobLevelLimit: 10, 30, 40, 50).
/// </summary>
internal static class BotProfiles
{
    internal readonly record struct Profile(int Level, int Career, int JobLevel, long School);

    private static readonly (int Share, int Low, int High)[] Levels =
        [(4, 1, 9), (11, 10, 29), (22, 30, 49), (28, 50, 69), (23, 70, 89), (12, 90, 99)];

    /// <summary>The final jobs' shares (rank 5, JobConfig _iNotTransformJob 1); a final job not listed weighs 10.</summary>
    private static readonly Dictionary<long, int> LineShares = new()
    {
        [3400] = 18, [1400] = 16, [2400] = 16, [5400] = 15, [4400] = 13, [6400] = 11, [1410] = 7,
    };

    private const int NoviceCareer = 1000;
    private static readonly int[] RankLevel = [0, 1, 10, 30, 40, 50]; // the base level each rank starts at

    /// <summary>Bot <paramref name="index"/>'s profile; a Novice at level 1 when the job tables are missing.</summary>
    internal static Profile For(GameData data, int index)
    {
        var random = new Random(unchecked(index * 0x61C88647 ^ 0x2B992DDF));
        int level = LevelOf(random);
        int[] chain = Chain(data, LineOf(data, random));
        if (chain.Length == 0) return new(1, NoviceCareer, 1, 0);
        int rank = Math.Min(chain.Length, Enumerable.Range(1, RankLevel.Length - 1).Last(r => level >= RankLevel[r]));
        int career = chain[rank - 1];
        return new(level, career, JobLevelOf(level, rank, random), SchoolOf(data, career, random));
    }

    private static int LevelOf(Random random)
    {
        int roll = random.Next(Levels.Sum(l => l.Share));
        foreach (var (share, low, high) in Levels)
        {
            if (roll < share) return random.Next(low, high + 1);
            roll -= share;
        }
        return 1;
    }

    private static long LineOf(GameData data, Random random)
    {
        long[] finals = [.. JobConfig.All(data).Where(job => job.JobRank == 5 && job.NotTransformJob == 1).Select(job => job.Id).Order()];
        if (finals.Length == 0) return 0;
        int roll = random.Next(finals.Sum(id => LineShares.GetValueOrDefault(id, 10)));
        foreach (long id in finals)
        {
            roll -= LineShares.GetValueOrDefault(id, 10);
            if (roll < 0) return id;
        }
        return finals[^1];
    }

    /// <summary>The careers from the Novice to <paramref name="final"/> by JobConfig _iParentId, rank 1 first.</summary>
    internal static int[] Chain(GameData data, long final)
    {
        var chain = new List<int>();
        for (long id = final; id != 0 && JobConfig.Get(data, id) is { } job && chain.Count < 8; id = job.ParentId) chain.Add((int)id);
        chain.Reverse();
        return chain.Count > 0 && chain[0] == NoviceCareer ? [.. chain] : [];
    }

    /// <summary>A job level that grows through the rank's base levels: up to 10 as a Novice, then 1-40 (15-40 for rank 2, whose
    /// first 14 levels are free: CharacterService.SkipFreeJobLevels).</summary>
    private static int JobLevelOf(int level, int rank, Random random)
    {
        if (rank <= 1) return Math.Clamp(level, 1, 10);
        int start = RankLevel[rank], end = rank < RankLevel.Length - 1 ? RankLevel[rank + 1] : 80;
        double through = Math.Clamp((level - start) / (double)Math.Max(1, end - start), 0, 1);
        int low = rank == 2 ? 15 : 1;
        return Math.Clamp((int)Math.Round(low + (40 - low) * through) + random.Next(-2, 3), low, 40);
    }

    /// <summary>One of the schools the career's skill window offers (JobConfig _kProfessionID with a JobProfessConfig row).</summary>
    private static long SchoolOf(GameData data, int career, Random random)
    {
        long[] schools = JobConfig.Get(data, career) is { } job
            ? [.. job.ProfessionId.Where(id => JobProfessConfig.Get(data, id) != null)] : [];
        return schools.Length == 0 ? 0 : schools[random.Next(schools.Length)];
    }
}
