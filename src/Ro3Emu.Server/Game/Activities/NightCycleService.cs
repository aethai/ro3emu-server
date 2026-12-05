using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.Options;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The optional night look (<see cref="ServerOptions.NightCycle"/>, docs/systems/night-cycle.md). The client hook
/// (Ro3Emu.ClientHooks NightCycle) draws the dark layer by the player's own PC clock; the server only switches it on and
/// says where the player is, with the client command message 77012 (the one of the GM's <c>!client</c>):
/// <list type="bullet">
/// <item><c>time on</c>, once per session: the layer may show.</item>
/// <item><c>time place outdoor|indoor</c>, on every change of place: a town or a field is outdoor; everything else
/// (instances, dungeon floors and caves, guild war, training ground, territory war, a map without a MapConfig row) is
/// indoor and never gets the layer. (inferred: the original game has no night.)</item>
/// </list>
/// Without the option the service does nothing and the client never shows the layer.
/// </summary>
public sealed class NightCycleService(IOptions<ServerOptions> options, GameData data, GameLoop loop) : IShardTicker
{
    /// <summary>MapConfig _iSceneType enum_SceneType (Lua_GameDefine): MainCity 0, OutSide 1.</summary>
    private const long MainCityScene = 0, OutSideScene = 1;

    internal const string EnableCommand = "time on";
    /// <summary>What the client was last told (outdoor or not); a new role starts untold.</summary>
    private static readonly SessionSlot<StrongBox<bool>> ToldSlot = new();

    /// <summary>A town or a field, entered outside any instance.</summary>
    internal static bool IsOutdoor(long instanceId, long? sceneType) => instanceId == 0 && sceneType is MainCityScene or OutSideScene;

    internal static string PlaceCommand(bool outdoor) => "time place " + (outdoor ? "outdoor" : "indoor");

    public TimeSpan Interval { get; } = TimeSpan.FromSeconds(1);

    public void Tick(GameTime time) => loop.TickShards(this, time);

    public void Tick(GameTime time, ShardView shard)
    {
        if (!options.Value.NightCycle) return;
        foreach (var session in shard.Players) // a bot has no client hook
        {
            if (session.SceneLoading) continue;
            bool outdoor = IsOutdoor(session.InstanceId, MapConfig.Get(data, session.SceneEntry)?.SceneType);
            var told = session.GetSlot(ToldSlot);
            if (told != null && told.Value == outdoor) continue;
            bool first = told == null;
            if (told == null) session.SetSlot(ToldSlot, new StrongBox<bool>(outdoor));
            else told.Value = outdoor;
            loop.PostRuntimeFor(session, () => TellAsync(session, first, outdoor));
        }
    }

    private static async Task TellAsync(GameSession session, bool first, bool outdoor)
    {
        if (first) await session.SendGameRawAsync(GmCommands.ClientDiagnosticsMsg, Encoding.UTF8.GetBytes(EnableCommand));
        await session.SendGameRawAsync(GmCommands.ClientDiagnosticsMsg, Encoding.UTF8.GetBytes(PlaceCommand(outdoor)));
    }
}
