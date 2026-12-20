using Microsoft.Extensions.Configuration.Memory;

namespace Ro3Emu.Server;

/// <summary>The released server's settings below every configuration source (Program, ServerHost.Create shipped).</summary>
public static class ShippedDefaults
{
    /// <summary>
    /// What the released server runs with unless appsettings, the environment or the command line say otherwise: the
    /// game loop split into map loops, each on a thread of its own (stage E). Measured 16-19.12 (S10 soaks, 300 bots
    /// for 12-24 h; 2000 bots on 8 cores with 8 loops: overruns 0.06%, request p99 15 ms). One map loop per core, from 2
    /// to 8. The options' own defaults stay off so the tests keep one thread; Program passes <c>shipped</c> to ServerHost.Create.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> Values() => new Dictionary<string, string?>
    {
        ["Ro3Emu:Loops:MapLoops"] = Math.Clamp(Environment.ProcessorCount, MinShippedMapLoops, MaxShippedMapLoops)
            .ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Ro3Emu:Loops:Threads"] = "true",
    };

    private const int MinShippedMapLoops = 2, MaxShippedMapLoops = 8;

    /// <summary>The shipped defaults under every other source, so any setting of the operator's wins.</summary>
    internal static void AddTo(ConfigurationManager configuration) =>
        ((IConfigurationBuilder)configuration).Sources.Insert(0, new MemoryConfigurationSource
        {
            InitialData = Values(),
        });
}
