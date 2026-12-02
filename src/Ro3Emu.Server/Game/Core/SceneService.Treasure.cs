using Romsg;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

public sealed partial class SceneService
{
    /// <summary>Custom data ScenePointId (Config/Define/Lua_CustomDataDefine.lua): LC_InteractCondition.CheckTreasureIsHunt
    /// offers the NPC's interaction only while it equals SeasonTreasureHunt.iPointId, the hunt's 5064 point.</summary>
    private const long ScenePointIdCustomData = 105;
    private const int TreasureNpcId = 21070002;
    /// <summary>Treasure hunt NPC UIDs: 2^46 + role id, below 2^53 (the client keeps unit ids in a double array, see
    /// DungeonService.SceneActorUidBase).</summary>
    internal const long TreasureUidPrefix = 1L << 46;
    internal Func<GameSession, Task<int>>? TreasureComplete { get; set; }

    private static long TreasureUid(GameSession session) => TreasureUidPrefix | session.Role!.Id;

    /// <summary>The hunt's configured map point must exist in the actual scene-editor map export.</summary>
    internal (long Scene, MapPoint Position)? TreasurePoint(long pointId)
    {
        if (data.Row("TreasureHuntMapPointConfig", pointId) is not { } row) return null;
        long mapId = Data.GameData.Int(row, "_iMapId"), mapPoint = Data.GameData.Int(row, "_iMapPointId");
        if (worldData.Map(mapId) is not { } map || !map.Points.TryGetValue(mapPoint, out var position)) return null;
        // A few authored points float above the ground (1033 by 3.5 m). The client measures the dig spot in three dimensions
        // against _iInteractDistance 2 (LC_InteractManager), so without this no Dig button ever shows there.
        return (mapId, position with { Y = map.Nav?.WalkHeight(position.X, position.Z, position.Y) ?? position.Y });
    }

    internal MapPoint? ConfiguredPoint(long sceneEntry, long pointId) =>
        worldData.Map(sceneEntry) is { } map && map.Points.TryGetValue(pointId, out var point) ? point : null;

    /// <summary>On scene load or map use, make this player's active hunt target visible as a real NPC entity.</summary>
    internal async Task SpawnTreasureNpcAsync(GameSession session)
    {
        if (session.Role == null || session.SceneLoading) return;
        var hunt = session.Activities.ActivityRuntime.AdventureTreasure;
        if (hunt.PointId == 0 || hunt.Began + 10800 <= clock.GetUtcNow().ToUnixTimeSeconds()
            || TreasurePoint(hunt.PointId) is not { } target || target.Scene != session.SceneEntry
            || data.Row("NPCConfig", TreasureNpcId) is not { } npcRow) return;
        var npc = new WorldNpc(TreasureUid(session), target.Scene, WorldNpcKind.Npc, TreasureNpcId,
            data.TextOf(npcRow, "_kName"), (int)Data.GameData.Int(npcRow, "_iCamp"),
            target.Position.X, target.Position.Y, target.Position.Z, target.Position.Face, default);
        var entity = NpcEntity(npc);
        entity.CustomDatas.Add(ScenePointData(hunt.PointId));
        var view = new AoIViewChangeData();
        view.Bases.Add(entity);
        await session.SendGameAsync(GameAoiSink.SyncAoiView, view);
    }

    internal Task RemoveTreasureNpcAsync(GameSession session)
    {
        var view = new AoIViewChangeData();
        view.LeaveAoi.Add((ulong)TreasureUid(session));
        return session.SendGameAsync(GameAoiSink.SyncAoiView, view);
    }

    private static CustomData ScenePointData(long pointId) => new()
    {
        Id = ScenePointIdCustomData,
        CustomParam = new CustomParam { Tp = CustomParam.Types.ParamType.Long, LongParam = pointId },
    };

    /// <summary>A dig's elite or boss, tagged with its hunt point as the dig NPC is: a client that follows a hunt finds
    /// the units it dug up by ScenePointId (the Genesis client's treasure Auto Hunt does when its rate group is not
    /// configured, Rare Treasure Map 1112002). 0 when the point is no longer known (a respawn after a restart).
    /// On the player's own public line while it still takes players (nobody cleans up a retired line's map). Marked
    /// <see cref="MonsterUnit.TreasureDig"/>, the dig's and the restored fight's spawn alike.</summary>
    internal Task<MonsterUnit?> SpawnTreasureMonsterAsync(GameSession session, int npcId, MapPoint at, long pointId = 0) =>
        session.Role is { } role && lines.IsOpen(session.RuntimeMap)
            ? monsters.SpawnSingleAsync(session.RuntimeMap, npcId, at, customData: pointId > 0 ? [ScenePointData(pointId)] : null, treasureOwner: role.Id)
            : Task.FromResult<MonsterUnit?>(null);

    internal Task RemoveTreasureMonsterAsync(MonsterUnit monster) => world.RemoveUnitAsync(monster);

    /// <summary>A dug monster with this uid still stands. Uids restart with the process, so after a restart a saved pending uid
    /// can belong to an ordinary field monster or to another player's dig: only the role's own one counts.</summary>
    internal bool HasTreasureMonster(GameSession session, long uid) => session.Role is { } role
        && world.AllUnits().Any(u => u.Uid == uid && u is MonsterUnit { Dead: false } m && m.TreasureOwner == role.Id);

    /// <summary>The dig: the client sends the NPC's own NPCConfig._iInteractID. Only the owner's dynamic UID takes this
    /// branch, so the same interaction on a static NPC keeps its normal route.</summary>
    private async Task<bool> TryTreasureInteractAsync(GameSession session, NpcInteractionReq req)
    {
        if (session.Role == null || req.NpcUid != TreasureUid(session)
            || Data.Config.NPCConfig.Get(data, TreasureNpcId) is not { } npc || !npc.InteractId.Contains(req.InteractionId)) return false;
        var hunt = session.Activities.ActivityRuntime.AdventureTreasure;
        if (hunt.PointId != 0 && TreasurePoint(hunt.PointId) is { } spot && !session.SceneLoading && spot.Scene == session.SceneEntry
            && MonsterService.Distance(session.Position.X, session.Position.Z, spot.Position.X, spot.Position.Z) > 4f + InteractSlack)
        {
            // ETreasureEventNum_TooFar: LC_DAL_SeasonTreasure shows UIWords SeasonTreasureDistance "Distance to the Treasure:
            // ${1} meters" with param[1], and the hunt goes on.
            int meters = (int)MathF.Ceiling(MonsterService.Distance(session.Position.X, session.Position.Z, spot.Position.X, spot.Position.Z));
            await session.SendGameAsync(NewActivityService.TreasureNotice, new TreasureEventNotify { Type = ETreasureEventNum.TooFar, Param = { meters } });
            await session.SendGameAsync(NpcInteraction, new NpcInteractionRsp { Result = 0, Req = req });
            return true;
        }
        int result = hunt.PointId == 0 || TreasurePoint(hunt.PointId) is not { } target
            ? ErrorCodes.NpcMissing
            : session.SceneLoading || target.Scene != session.SceneEntry ? ErrorCodes.SwitchingScenes
            : TreasureComplete == null ? ErrorCodes.FeatureUnavailable
            : await TreasureComplete(session);
        await session.SendGameAsync(NpcInteraction, new NpcInteractionRsp { Result = result, Req = req });
        return true;
    }
}
