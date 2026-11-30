using Ro3Emu.Server.Game.Bots;

namespace Ro3Emu.Server;

/// <summary>In-process players of a single-player realm (Ro3Emu:SoloWorld:Bots); nothing is registered when it is 0.</summary>
internal static class BotComposition
{
    /// <summary>Call last: hosted services stop in reverse order, so the bots leave before the loop quiesces.</summary>
    internal static void AddBots(IServiceCollection services, ServerOptions options)
    {
        if (options.SoloWorld.Bots <= 0) return;
        services.AddSingleton<BotServices>();
        services.AddSingleton<BotSeeder>();
        services.AddSingleton<BotDirector>();
        services.AddHostedService(sp => sp.GetRequiredService<BotDirector>());
    }
}
