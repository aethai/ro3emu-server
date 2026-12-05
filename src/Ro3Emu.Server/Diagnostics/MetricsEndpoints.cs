using Ro3Emu.Server.Game;
using Ro3Emu.Server.Http;
using Ro3Emu.Server.Net;

namespace Ro3Emu.Server.Diagnostics;

/// <summary>The server's metrics for the operator's tools: the same guard as <see cref="OpsEndpoints"/> (the operator token).</summary>
public static class MetricsEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/ro3emu/metrics", (ServerMetrics metrics, SessionCensus census, PublicLineManager lines) =>
            Results.Json(metrics.Snapshot(census.Current, lines))).RequireOperator();
        app.MapPost("/ro3emu/metrics/reset", (ServerMetrics metrics, LoopShards shards) =>
        {
            shards.Reset();
            return Results.Json(new { epoch = metrics.Reset() });
        }).RequireOperator();
        // Stage E1: what work touches a session or map another logical loop would own (Ro3Emu:Loops:MapLoops).
        app.MapGet("/ro3emu/metrics/shards", (LoopShards shards) => Results.Json(shards.Snapshot())).RequireOperator();
        // Slowest game messages by total loop time (MessageRoutes, audit F4.1).
        app.MapGet("/ro3emu/metrics/routes", (GameMessageHandler handler) =>
            Results.Json(handler.Routes.Snapshot(40))).RequireOperator();
        // Login snapshots, lazy position persistence, and the owner vector cache.
        app.MapGet("/ro3emu/metrics/persistence", (Accounts.AccountStore accounts,
            Game.Persistence.PositionPersistence positions, Game.Persistence.SettingsPersistence settings,
            Game.Persistence.WildAfkPersistence wildAfk,
            IEnumerable<IHostedService> hosted) => Results.Json(new
            {
                snapshots = accounts.Snapshots.Snapshot(), skippedWrites = accounts.Snapshots.SkippedWrites,
                positions = positions.Snapshot(), settings = settings.Snapshot(), wildAfk = wildAfk.Snapshot(),
                vectorCacheHits = accounts.VectorCacheHits, vectorCacheRetries = accounts.VectorCacheRetries,
                unchangedSaves = accounts.Snapshots.PersistedSkips, standingEconomyIssues = accounts.StandingEconomyIssues,
                backup = hosted.OfType<Accounts.DatabaseBackup>().SingleOrDefault()?.Snapshot(),
                retention = hosted.OfType<Accounts.ReceiptRetention>().SingleOrDefault()?.Snapshot(),
                loopWaits = accounts.AccessMetrics.LoopWaits(40)
            })).RequireOperator();
        app.MapGet("/ro3emu/metrics/public-key", (GateCrypto crypto) =>
            Results.Text(crypto.PublicKeyPem, "text/plain")).RequireOperator();
    }
}
