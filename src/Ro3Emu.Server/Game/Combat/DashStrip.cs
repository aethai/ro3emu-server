using System.Globalization;
using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Flowing Shadow (yingliu): "a ${2}-meter-wide, ${3}-meter-long rectangular" strip from where the dash began. Its
/// _kRange is [100,0,0,0], so the size comes from the description's numbers (SkillConfig _kDescData), read once per cast.
/// </summary>
internal readonly record struct DashStrip(double Width, double Length)
{
    internal static DashStrip Of(JsonElement row)
    {
        var desc = new SkillConfig(row).DescData;
        double Metres(int i) => i < desc.Length && double.TryParse(desc[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;
        return new(Metres(1), Metres(2));
    }

    internal bool Contains(Vec3 origin, float face, Vec3 point)
    {
        var (forward, side) = CombatEffectsService.FacingOffset(point.X - origin.X, point.Z - origin.Z, face);
        return Math.Abs(side) <= Width / 2 + .1 && forward >= -.5 && forward <= Length + .1;
    }

    /// <summary>A radius around the origin that holds the whole strip <see cref="Contains"/> accepts. A filter only.</summary>
    internal float Bound => (float)Math.Sqrt(Math.Pow(Math.Max(Length + .1, .5), 2) + Math.Pow(Width / 2 + .1, 2)) + 1;
}
