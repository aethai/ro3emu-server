using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// The bots' accounts and roles: bot n is account "bot-nnnn" with one Novice role, created once in a town and reused at
/// every later start. Towns are filled in proportion to their public lines' soft limits (MapConfig _iRoleAlert).
/// </summary>
internal sealed partial class BotRoster(AccountStore accounts, RoleStore roles, WorldData world, PublicLineManager lines, ILogger log)
{
    /// <summary>Novice (JobConfig 1000), as a new character; the client's AreaId 1, as BotClient sends.</summary>
    private const int NoviceCareer = 1000, Area = 1;
    /// <summary>How far from a town's born point a new bot may stand (inferred).</summary>
    private const float Scatter = 14f;
    private const int NameAttempts = 5;

    internal sealed record Member(string Account, long RoleId);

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

    /// <summary>Bot <paramref name="index"/>'s account and role, creating them the first time; null when it cannot exist.</summary>
    internal async Task<Member?> EnsureAsync(int index, long town)
    {
        string account = Account(index);
        if (!await accounts.EnsureBotAccountAsync(account)) return null;
        var existing = await roles.ForAccountAsync(account);
        if (existing.Count > 0) return new Member(account, existing[0].Id);
        var map = world.Map(town);
        if (map?.Born is not { } born) return null;
        var random = new Random(index);
        var spot = map.Standable(born with
        {
            X = born.X + (float)(random.NextDouble() * 2 - 1) * Scatter,
            Z = born.Z + (float)(random.NextDouble() * 2 - 1) * Scatter,
            Face = (float)(random.NextDouble() * 360),
        });
        int sex = random.Next(1, 3);
        for (int attempt = 0; attempt < NameAttempts; attempt++)
        {
            var role = await roles.CreateAsync(account, Area, BotNames.For(index, attempt), sex, NoviceCareer, 0,
                town, spot.X, spot.Y, spot.Z, spot.Face);
            if (role != null) return new Member(account, role.Id);
        }
        LogNoName(log, account, NameAttempts);
        return null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bot {Account}: no free name after {Attempts} attempts")]
    private static partial void LogNoName(ILogger logger, string account, int attempts);
}
