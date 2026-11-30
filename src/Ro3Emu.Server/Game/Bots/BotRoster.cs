using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// The bots' accounts and roles: bot n is account "bot-nnnn" with one Novice role, created once at its home (a town or a
/// farming field) and reused at every later start. Towns are filled in proportion to their public lines' soft limits
/// (MapConfig _iRoleAlert).
/// </summary>
internal sealed partial class BotRoster(AccountStore accounts, RoleStore roles, WorldData world, PublicLineManager lines, Data.GameData data,
    ILogger log)
{
    /// <summary>Novice (JobConfig 1000), as a new character; the client's AreaId 1, as BotClient sends.</summary>
    private const int NoviceCareer = 1000, Area = 1;
    /// <summary>How far from a town's born point a new bot may stand (inferred).</summary>
    private const float Scatter = 14f;
    internal const int NameAttempts = 20;

    /// <summary>A bot that can log in, and the hair it wears (<see cref="BotLooks"/>; 0: whatever the server gave it).</summary>
    internal sealed record Member(string Account, long RoleId, int Hair, BotProfiles.Profile Profile);

    internal static string Account(int index) => $"{AccountStore.BotAccountPrefix}{index + 1:D4}";

    /// <summary>The town of bot <paramref name="index"/>: the towns repeat in proportion to their soft limits.</summary>
    internal long[] TownCycle(IReadOnlyList<long> towns)
    {
        var usable = towns.Where(town => world.Map(town)?.Born != null).ToArray();
        if (usable.Length == 0) return [];
        // Weights in their exact ratio: 200 and 75 repeat 8 and 3 times (divided by their greatest common divisor).
        int[] weights = [.. usable.Select(town => Math.Max(1, lines.Limits(town).Soft))];
        int divisor = weights.Aggregate(weights[0], (a, b) => (int)System.Numerics.BigInteger.GreatestCommonDivisor(a, b));
        return [.. usable.SelectMany((town, i) => Enumerable.Repeat(town, weights[i] / divisor))];
    }

    /// <summary>
    /// Each bot's home: the farmers (<paramref name="share"/> of them, at most half of each field's soft limit, inferred)
    /// spread evenly over the indices and round the fields in turn; every other bot keeps its town of <see cref="TownCycle"/>.
    /// </summary>
    internal long[] Homes(int bots, IReadOnlyList<long> towns, IReadOnlyList<long> fields, double share)
    {
        var cycle = TownCycle(towns);
        if (cycle.Length == 0) return [];
        var usable = fields.Where(field => world.Map(field)?.Born != null).ToArray();
        int[] room = [.. usable.Select(field => Math.Max(1, lines.Limits(field).Soft / 2))];
        int farmers = (int)Math.Min(Math.Round(bots * Math.Clamp(share, 0, 1)), room.Sum());
        var slots = new List<long>(farmers);
        for (int round = 0; slots.Count < farmers; round++)
            for (int i = 0; i < usable.Length && slots.Count < farmers; i++)
                if (round < room[i]) slots.Add(usable[i]);
        var homes = new long[bots];
        for (int index = 0, farmer = 0; index < bots; index++)
        {
            bool farms = farmers > 0 && (long)(index + 1) * farmers / bots > (long)index * farmers / bots;
            homes[index] = farms ? slots[farmer++] : cycle[index % cycle.Length];
        }
        return homes;
    }

    /// <summary>
    /// Bot <paramref name="index"/>'s account and role, creating them the first time; null when it cannot exist. A bot
    /// found outside its home (the towns or fields changed) is moved there before its login.
    /// </summary>
    internal async Task<Member?> EnsureAsync(int index, long home, bool farms = false)
    {
        string account = Account(index);
        if (!await accounts.EnsureBotAccountAsync(account)) return null;
        if ((farms ? FarmSpot(index, home) : Spot(index, home)) is not { } spot) return null;
        var existing = await roles.ForAccountAsync(account);
        if (existing.Count > 0)
        {
            var role = existing[0];
            // A farmer stands at its own spawn point at every start (its fights moved it; bots save no position).
            if (role.SceneEntry != home || farms && MathF.Abs(role.X - spot.X) + MathF.Abs(role.Z - spot.Z) > 1)
                roles.SavePosition(role.Id, home, spot.X, spot.Y, spot.Z, spot.Face);
            return new Member(account, role.Id, BotLooks.Hair(data, index, role.Sex), ProfileOf(index, farms));
        }
        int sex = new Random(index).Next(1, 3), hair = BotLooks.Hair(data, index, sex);
        for (int attempt = 0; attempt < NameAttempts; attempt++)
        {
            var role = await roles.CreateAsync(account, Area, BotNames.For(index, attempt), sex, NoviceCareer, hair,
                home, spot.X, spot.Y, spot.Z, spot.Face);
            if (role != null) return new Member(account, role.Id, hair, ProfileOf(index, farms));
        }
        LogNoName(log, account, NameAttempts);
        return null;
    }

    /// <summary>A farmer of the early fields is a newcomer (a level-1 Novice); every other bot has the history of its profile.</summary>
    private BotProfiles.Profile ProfileOf(int index, bool farms) =>
        farms ? new(1, 1000, 1, 0) : BotProfiles.For(data, index);

    /// <summary>Where bot <paramref name="index"/> stands on <paramref name="home"/>: near its born point, always the same.</summary>
    private MapPoint? Spot(int index, long home)
    {
        var map = world.Map(home);
        if (map?.Born is not { } born) return null;
        var random = new Random(index);
        return map.Standable(born with
        {
            X = born.X + (float)(random.NextDouble() * 2 - 1) * Scatter,
            Z = born.Z + (float)(random.NextDouble() * 2 - 1) * Scatter,
            Face = (float)(random.NextDouble() * 360),
        });
    }

    /// <summary>
    /// Where farmer <paramref name="index"/> stands on its field: beside one of the map's monster spawn points
    /// (m_kWorldMonsterSpawnGroups), always the same, so the farmers of a field spread over its hunting grounds as players
    /// on auto battle do instead of crowding the born point (inferred).
    /// </summary>
    private MapPoint? FarmSpot(int index, long field)
    {
        var map = world.Map(field);
        var points = map?.SpawnGroups.SelectMany(group => group.Points).ToArray() ?? [];
        if (map == null || points.Length == 0) return Spot(index, field);
        var random = new Random(index);
        var at = points[random.Next(points.Length)];
        return map.Standable(new MapPoint(at.X + (float)(random.NextDouble() * 2 - 1) * FarmScatter, at.Y,
            at.Z + (float)(random.NextDouble() * 2 - 1) * FarmScatter, (float)(random.NextDouble() * 360)));
    }

    /// <summary>How far from its spawn point a farmer may stand (inferred).</summary>
    private const float FarmScatter = 4f;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bot {Account}: no free name after {Attempts} attempts")]
    private static partial void LogNoName(ILogger logger, string account, int attempts);
}
