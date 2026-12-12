using System.Text.Json;
using Ro3Emu.Server.Data;

namespace Ro3Emu.Server.Game;

/// <summary>TaskConfig as task definitions and, per task, the tasks it unlocks (its children). Read once by
/// <see cref="TaskService.Defs"/>.</summary>
internal static class TaskTable
{
    internal static (Dictionary<long, TaskService.TaskDef> Defs, Dictionary<long, List<long>> Children) Load(GameData data)
    {
        var defs = new Dictionary<long, TaskService.TaskDef>();
        foreach (var row in data.Table("TaskConfig").Values)
        {
            long id = GameData.Int(row, "_iTaskID");
            if (id == 0) continue;
            defs[id] = new TaskService.TaskDef(id, (int)GameData.Int(row, "_iTaskType"), TaskService.Longs(row, "_kPreTask"), GameData.Int(row, "_iCondition"),
                (int)First(row, "_kAcceptTask"), (int)First(row, "_kDeliverTask"), Targets(row), GameData.Int(row, "_iAward"),
                TaskService.Longs(row, "_kEXP") is [1, var exp, ..] ? exp : 0,
                TaskService.Longs(row, "_kAcceptTask"), TaskService.Longs(row, "_kDeliverTask"), Actions(row, "_kAcceptAction"), Actions(row, "_kEXECAction"), Actions(row, "_kTrack"));
        }
        var children = new Dictionary<long, List<long>>();
        foreach (var def in defs.Values)
            foreach (var pre in def.Pre)
                (children.TryGetValue(pre, out var list) ? list : children[pre] = []).Add(def.Id);
        return (defs, children);
    }

    private static long First(JsonElement row, string field) => TaskService.Longs(row, field) is [var first, ..] ? first : 0;

    private static long[][] Targets(JsonElement row) =>
        row.TryGetProperty("_kProgressTarget", out var a) && a.ValueKind == JsonValueKind.Array
            ? [.. a.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.Array && t.GetArrayLength() > 0).Select(t => t.EnumerateArray().Select(e => (long)(GameData.Number(e) ?? 0)).ToArray())]
            : [];

    /// <summary>Preserve action slots, order and string parameters, including the empty sentinel (§1).</summary>
    internal static string[][] Actions(JsonElement row, string field) =>
        row.TryGetProperty(field, out var array) && array.ValueKind == JsonValueKind.Array
            ? [.. array.EnumerateArray().Select(a => a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()).ToArray()
                : Array.Empty<string>())] : [];
}
