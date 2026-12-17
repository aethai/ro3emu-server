using Ro3Emu.Server;
using System.Reflection;

namespace Ro3Emu.Tests;

/// <summary>
/// The client keeps unit ids in a double array for its interaction scan (LC_InteractManager._calAllUnitInDistance through
/// UT_SceneObjectManagerHelper), so a unit id from 2^53 up cannot be resolved there: the scan throws every frame and no
/// unit nearby can be interacted with (the Mock Battle supply crates could not be picked up).
/// </summary>
public sealed class UnitUidRangeTests
{
    [Fact]
    public void EveryUnitUidNamespaceStartsBelowTwoToTheFiftyThree()
    {
        var bases = typeof(ServerHost).Assembly.GetTypes()
            .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(f => f.IsLiteral && f.FieldType == typeof(long) && f.Name.EndsWith("UidBase", StringComparison.Ordinal))
            .Select(f => (Name: $"{f.DeclaringType!.Name}.{f.Name}", Value: (long)f.GetRawConstantValue()!))
            .ToArray();
        Assert.NotEmpty(bases);
        Assert.All(bases, b => Assert.True(b.Value is > 0 and < 1L << 53, $"{b.Name} = {b.Value} is not below 2^53"));
    }
}
