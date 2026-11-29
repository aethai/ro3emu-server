using System.Text.Json;
using Romsg;

namespace Ro3Emu.LoadTest;

/// <summary>
/// What a farmer needs to fight the way the client's auto battle does (LC_AutoAttack): each bar skill's reach, height
/// window, cooldown and busy time from SkillConfig, and the server's own cooldown notices (31113).
/// </summary>
public sealed partial class ScenarioRunner
{
    /// <summary>A skill's reach and height window (m), cooldown (ms, _iCD) and the time its chant and action keep the
    /// caster busy (ms, _iChantFix + _iActionTime).</summary>
    private sealed record SkillModel(float Max, float Height, int CooldownMs, int BusyMs, int Group, float Area);

    private Dictionary<int, SkillModel>? _skills;

    private Dictionary<int, SkillModel> Skills()
    {
        if (_skills != null) return _skills;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(options.RepositoryRoot, "data", "config", "SkillConfig.json")));
        var table = new Dictionary<int, SkillModel>();
        foreach (var row in doc.RootElement.EnumerateObject())
            if (int.TryParse(row.Name, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int id))
                table[id] = new(Number(row.Value, "_iDistanceMax") / 100f, Number(row.Value, "_iHeightRange") / 100f,
                    (int)Math.Min(int.MaxValue, Number(row.Value, "_iCD")),
                    (int)Math.Min(10_000, Number(row.Value, "_iChantFix") + Number(row.Value, "_iChantVar") + Number(row.Value, "_iActionTime")),
                    (int)Number(row.Value, "_iSkillID"), AreaOf(row.Value));
        return _skills = table;

        static long Number(JsonElement row, string field) =>
            row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : 0;

        // A row that deals damage (_kDamageParam1, physical or magic) reaches its _kRange[0] around the caster; a buff has
        // no area to walk into.
        static float AreaOf(JsonElement row) => Damages(row) && row.TryGetProperty("_kRange", out var range)
            && range.ValueKind == JsonValueKind.Array && range.GetArrayLength() > 0 && range[0].ValueKind == JsonValueKind.Number
            ? range[0].GetInt64() / 100f : 0;

        static bool Damages(JsonElement row) => row.TryGetProperty("_kDamageParam1", out var ratios)
            && ratios.ValueKind == JsonValueKind.Array && ratios.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.Number && v.GetDouble() != 0);
    }

    /// <summary>The distance to close before casting <paramref name="skill"/>: its reach less half a metre, at least a metre.
    /// A row with no reach is released around the caster: a damaging one needs the target inside its area (_kRange[0]),
    /// a buff is cast where the farmer stands.</summary>
    private float ReachOf(int skill) => !Skills().TryGetValue(skill, out var row) ? float.PositiveInfinity
        : row.Max > 0 ? Math.Max(1f, row.Max - 0.5f) : row.Area > 0 ? Math.Max(1f, row.Area - 0.5f) : float.PositiveInfinity;

    /// <summary>How long an accepted <paramref name="skill"/> keeps the farmer from the next one.</summary>
    private int BusyMsOf(int skill) => Skills().TryGetValue(skill, out var row) ? row.BusyMs : 0;

    /// <summary>The nearest live monster within the skill's height window of the farmer, as the server checks it
    /// (_iHeightRange; none, any height); none in it, the nearest, whose ground the farmer walks onto.</summary>
    private EntityBase? TargetFor(BotActor actor, int skill)
    {
        var monsters = actor.Reducer.Monsters();
        if (!Skills().TryGetValue(skill, out var row) || row.Height <= 0) return monsters.MinBy(m => Distance(actor, m));
        return monsters.Where(m => MathF.Abs(m.MovementInfo.Pos.Y - actor.Y) <= row.Height).MinBy(m => Distance(actor, m))
            ?? monsters.MinBy(m => Distance(actor, m));
    }

    /// <summary>The server's cooldown notice rests each skill or group it names until the cooldown ends (31113: CD and the
    /// public CD the client checks in LC_AutoAttackHelper.IsSkillInCD). It names the cooldown group (SkillConfig._iSkillID),
    /// not the bar's row ids (_iID).</summary>
    private void FollowCooldowns(BotActor actor)
    {
        var rows = actor.Bar.Concat(actor.Attacks).Distinct().GroupBy(id => Skills().TryGetValue(id, out var row) ? row.Group : id)
            .ToDictionary(g => (long)g.Key, g => g.ToArray());
        actor.Reducer.OnCooldown = notice =>
        {
            if (actor.RestUntil == null) return;
            long now = Environment.TickCount64;
            foreach (var info in notice.Infos)
            {
                long left = info.CdEndTimestampMs - info.CdStartTimestampMs;
                foreach (int skill in rows.GetValueOrDefault(info.SkillId, [(int)info.SkillId]))
                    if (left <= 0) actor.RestUntil.TryRemove(skill, out _);
                    else actor.RestUntil[skill] = now + Math.Min(left, 600_000);
            }
        };
    }
}
