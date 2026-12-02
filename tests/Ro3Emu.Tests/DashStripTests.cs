using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>Flowing Shadow's strip now picks its candidates from around the dash's origin instead of the whole map: every
/// point the strip accepts must lie within that radius, whatever the size and facing.</summary>
public sealed class DashStripTests
{
    [Fact]
    public void EveryPointTheStripAcceptsLiesWithinItsBound()
    {
        var random = new Random(1202);
        int inside = 0;
        for (int i = 0; i < 20000; i++)
        {
            var strip = new DashStrip(random.NextDouble() * 8, random.NextDouble() * 15);
            var origin = new Vec3 { X = (float)(random.NextDouble() * 200 - 100), Y = 0, Z = (float)(random.NextDouble() * 200 - 100) };
            float face = (float)(random.NextDouble() * 720 - 360);
            // Around the strip's own size, so a fair share of the points falls inside it.
            double reach = Math.Max(strip.Length, strip.Width) + 2;
            var point = new Vec3
            {
                X = origin.X + (float)((random.NextDouble() * 2 - 1) * reach), Y = 0,
                Z = origin.Z + (float)((random.NextDouble() * 2 - 1) * reach),
            };
            if (!strip.Contains(origin, face, point)) continue;
            inside++;
            float distance = MathF.Sqrt((point.X - origin.X) * (point.X - origin.X) + (point.Z - origin.Z) * (point.Z - origin.Z));
            Assert.True(distance <= strip.Bound, $"{strip} face {face}: {distance} > {strip.Bound}");
        }
        Assert.True(inside > 500, $"only {inside} points inside");
    }
}
