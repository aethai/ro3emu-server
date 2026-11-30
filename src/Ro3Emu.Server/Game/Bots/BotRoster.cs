using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// The bots' accounts and roles: bot n is account "bot-nnnn" with one Novice role, created once at its home (a town or a
/// farming field, <see cref="BotPopulation"/>) and reused at every later start; its history comes at its first login
/// (<see cref="BotSeeder"/>).
/// </summary>
internal sealed partial class BotRoster(AccountStore accounts, RoleStore roles, WorldData world, Data.GameData data, ILogger log)
{
    /// <summary>Novice (JobConfig 1000), as a new character; the client's AreaId 1, as BotClient sends.</summary>
    private const int NoviceCareer = 1000, Area = 1;
    /// <summary>How far from a town's born point a new bot may stand (inferred).</summary>
    private const float Scatter = 14f;
    internal const int NameAttempts = 20;

    /// <summary>A bot that can log in, and the hair it wears (<see cref="BotLooks"/>; 0: whatever the server gave it).</summary>
    internal sealed record Member(string Account, long RoleId, int Hair, BotProfiles.Profile Profile);

    internal static string Account(int index) => $"{AccountStore.BotAccountPrefix}{index + 1:D4}";

    /// <summary>
    /// Bot <paramref name="index"/>'s account and role, creating them the first time; null when it cannot exist. A bot
    /// found outside its home (the towns or fields changed) is moved there before its login.
    /// </summary>
    internal async Task<Member?> EnsureAsync(int index, long home, BotFields.Field? field = null)
    {
        string account = Account(index);
        bool farms = field != null;
        if (!await accounts.EnsureBotAccountAsync(account)) return null;
        if ((field != null ? FarmSpot(index, field) : Spot(index, home)) is not { } spot) return null;
        var existing = await roles.ForAccountAsync(account);
        if (existing.Count > 0)
        {
            var role = existing[0];
            // A farmer stands at its own spawn point at every start (its fights moved it; bots save no position).
            if (role.SceneEntry != home || farms && MathF.Abs(role.X - spot.X) + MathF.Abs(role.Z - spot.Z) > 1)
                roles.SavePosition(role.Id, home, spot.X, spot.Y, spot.Z, spot.Face);
            return new Member(account, role.Id, BotLooks.Hair(data, index, role.Sex), BotProfiles.For(data, index));
        }
        int sex = new Random(index).Next(1, 3), hair = BotLooks.Hair(data, index, sex);
        for (int attempt = 0; attempt < NameAttempts; attempt++)
        {
            var role = await roles.CreateAsync(account, Area, BotNames.For(index, attempt), sex, NoviceCareer, hair,
                home, spot.X, spot.Y, spot.Z, spot.Face);
            if (role != null) return new Member(account, role.Id, hair, BotProfiles.For(data, index));
        }
        LogNoName(log, account, NameAttempts);
        return null;
    }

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
    /// Where farmer <paramref name="index"/> stands on its field: beside one of the spawn points of its ordinary monsters
    /// that the born point reaches (<see cref="BotFields.Field.Spots"/>), always the same, so the farmers of a field spread
    /// over its hunting grounds as players on auto battle do instead of crowding the born point (inferred).
    /// </summary>
    private MapPoint? FarmSpot(int index, BotFields.Field field)
    {
        var map = world.Map(field.Scene);
        if (map == null || field.Spots.Count == 0) return Spot(index, field.Scene);
        var random = new Random(index);
        var at = field.Spots[random.Next(field.Spots.Count)];
        float face = (float)(random.NextDouble() * 360);
        var shifted = map.Standable(map.Grounded(new MapPoint(at.X + (float)(random.NextDouble() * 2 - 1) * FarmScatter, at.Y,
            at.Z + (float)(random.NextDouble() * 2 - 1) * FarmScatter, face)));
        // The scatter must not cross a wall or a cliff off the spawn point the born point reaches.
        return map.Nav?.CanWalk(at.X, at.Y, at.Z, shifted.X, shifted.Z) == false ? at with { Face = face } : shifted;
    }

    /// <summary>How far from its spawn point a farmer may stand (inferred).</summary>
    private const float FarmScatter = 4f;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bot {Account}: no free name after {Attempts} attempts")]
    private static partial void LogNoName(ILogger logger, string account, int attempts);
}
