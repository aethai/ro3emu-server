using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// A bot's looks at creation: one of the hairstyles the client's create screen offers its sex (WardRobeConfig rows of
/// the hair slot, _iDefaultLightUp 1, not _iDisable), so a crowd is not one haircut per sex. A few styles are far more
/// common than the rest, as on a live server (inferred, our own shares).
/// </summary>
internal static class BotLooks
{
    /// <summary>The default hairs of <paramref name="sex"/> (1 male, 2 female), in id order; none without the table.</summary>
    internal static int[] DefaultHairs(GameData data, int sex) =>
    [
        .. WardRobeConfig.All(data)
            .Where(row => row.Type == RoleProto.HairSlot && row.DefaultLightUp == 1 && row.Disable == 0 && (row.SexNeed == 0 || row.SexNeed == sex))
            .Select(row => (int)row.Id).Where(id => id > 0).Order(),
    ];

    /// <summary>Bot <paramref name="index"/>'s hair: 0 when the table has none (the server then takes the first).</summary>
    internal static int Hair(GameData data, int index, int sex)
    {
        int[] hairs = DefaultHairs(data, sex);
        if (hairs.Length == 0) return 0;
        // Zipf-like popularity over a fixed shuffle per sex: the first id is not always the favourite.
        var order = hairs.OrderBy(id => unchecked(id * 0x2545F491 ^ sex * 0x5BD1E995)).ToArray();
        double total = 0;
        for (int rank = 0; rank < order.Length; rank++) total += 1.0 / (rank + 1.5);
        double roll = new Random(unchecked(index * 0x27D4EB2F ^ 0x165667B1)).NextDouble() * total;
        for (int rank = 0; rank < order.Length; rank++)
        {
            roll -= 1.0 / (rank + 1.5);
            if (roll <= 0) return order[rank];
        }
        return order[^1];
    }
}
