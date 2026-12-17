using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ro3Emu.Server.Data.Config;

/// <summary>SkillConfig rows the server derives from the client's for its own casts.</summary>
internal static class SkillRows
{
    /// <summary>The row as a circle of <paramref name="radius"/> m around the caster (release, range type), hitting up to
    /// <paramref name="targets"/>, with this debuff ([buff, chance, ms]) in _kBuff2 when given.</summary>
    public static JsonElement AreaAroundCaster(JsonElement row, int release, int rangeType, float radius, int targets, long[]? debuff)
    {
        var json = JsonNode.Parse(row.GetRawText())!.AsObject();
        json["_iRelease"] = release;
        json["_iRangeType"] = rangeType;
        json["_iTargetMax"] = targets;
        json["_kRange"] = new JsonArray((int)(radius * 100));
        if (debuff != null) json["_kBuff2"] = new JsonArray(new JsonArray([.. debuff.Select(v => (JsonNode)v)]));
        return JsonSerializer.SerializeToElement(json);
    }
}
