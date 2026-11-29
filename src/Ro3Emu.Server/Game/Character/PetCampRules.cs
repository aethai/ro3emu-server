using System.Globalization;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The pet faction (camp) bonus. Deploying PublicParamConfig.PetCampLimitNum pets of one PetBaseConfig._iCamp activates
/// that camp: Lua_CFG_PetBaseConfig.GetActivateCampByData (lua:342-393, read by LC_PetHelper.GetActivateCamp over the
/// set-up pets) counts the camps of the lineup and picks one with at least 3 (the client's literal, equal to
/// PetCampLimitNum and to the pet guide's "Deploying 3 pets from the same Faction activates that Faction's effect").
/// LC_PetHelper.GetPetAttributeInfo (lua:1170-1200) then scales a deployed (enum_PetSetUpState.SetUp) pet of that camp:
/// each attribute that is the _iPreAttri of a PetCampDestinyAttribute [attribute, value] entry is multiplied by
/// (10000 + value) / 10000, before UI_Sys_Pet_LineUpWidgetCtrl's lineup total applies the slot addition. The client
/// reads PetCampDestinyAttribute for every camp (PetCampGrow/Order/PerceptionAttribute have no reader); support pets
/// and pets of other camps are not scaled.
/// </summary>
internal static class PetCampRules
{
    /// <summary>The active camp of a lineup, 0 (enum_PetCamp.None) when no camp has enough pets. With more camps above
    /// the limit, the lowest wins (inferred: the client takes the first of an unordered pairs walk, which four lineup
    /// slots and a limit of 3 never reach).</summary>
    internal static long ActiveCamp(GameData data, IEnumerable<int> setUpPets)
    {
        if (PublicParams.Of(data).PetCampLimitNum is not { } limit) return 0;
        return setUpPets.Where(id => id != 0).Distinct().Select(id => PetBaseConfig.Get(data, id)?.Camp ?? 0).Where(camp => camp != 0)
            .GroupBy(camp => camp).Where(g => g.Count() >= limit).Select(g => g.Key).DefaultIfEmpty().Min();
    }

    /// <summary>The factor a deployed pet of the active camp applies to one of its attributes (1 for the others).</summary>
    internal static double Scale(GameData data, long attribute)
    {
        double scale = 1;
        foreach (var entry in PublicParams.Of(data).PetCampDestinyAttribute ?? [])
            if (entry is [var id, var value] && AttributeConfig.Get(data, id)?.PreAttri == attribute)
                scale *= (10000 + value) / 10000.0;
        return scale;
    }

    /// <summary>
    /// The same factor from an operator's own entries for the active camp (ServerOptions.PetCampAttributes, #685; not the
    /// original game): AttributeConfig id to value in 1/10000, applied to that id's _iPreAttri as the Destiny row is.
    /// </summary>
    internal static double Scale(GameData data, long attribute, IReadOnlyDictionary<int, int> entries)
    {
        double scale = 1;
        foreach (var (id, value) in entries)
            if (AttributeConfig.Get(data, id)?.PreAttri == attribute)
                scale *= (10000 + value) / 10000.0;
        return scale;
    }

    /// <summary>
    /// The 77012 line that gives the client hook (Ro3Emu.ClientHooks.PetCampBonus) the operator's lists, so the pet
    /// panels show the bonus the server applies: "petcamp 2=1031:1500,1041:1500;3=1061:1500" (camp=attribute:value, in
    /// key order), or null when ServerOptions.PetCampAttributes is empty (the client's own Destiny row).
    /// </summary>
    internal static string? ClientCommand(IReadOnlyDictionary<int, Dictionary<int, int>> camps) =>
        camps.Count == 0 ? null
            : "petcamp " + string.Join(";", camps.OrderBy(c => c.Key).Select(c => c.Key.ToString(CultureInfo.InvariantCulture) + "="
                + string.Join(",", c.Value.OrderBy(e => e.Key).Select(e =>
                    e.Key.ToString(CultureInfo.InvariantCulture) + ":" + e.Value.ToString(CultureInfo.InvariantCulture)))));

    /// <summary>
    /// Checks ServerOptions.PetCampAttributes against the data at start: every camp is a PetBaseConfig _iCamp and every
    /// id an AttributeConfig row with an _iPreAttri, or the start stops.
    /// </summary>
    internal static void Validate(GameData data, IReadOnlyDictionary<int, Dictionary<int, int>> camps)
    {
        if (camps.Count == 0) return;
        var known = data.Table("PetBaseConfig").Values.Select(r => new PetBaseConfig(r).Camp).Where(c => c != 0).ToHashSet();
        foreach (var (camp, entries) in camps)
        {
            if (!known.Contains(camp))
                throw new InvalidOperationException($"Ro3Emu:PetCampAttributes: {camp} is not a pet faction (PetBaseConfig _iCamp).");
            foreach (int id in entries.Keys)
                if (AttributeConfig.Get(data, id) is not { PreAttri: > 0 })
                    throw new InvalidOperationException(
                        $"Ro3Emu:PetCampAttributes:{camp}: {id} is not an AttributeConfig row with an _iPreAttri.");
        }
    }
}
