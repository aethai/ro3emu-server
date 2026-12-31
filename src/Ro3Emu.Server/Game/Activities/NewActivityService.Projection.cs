using Romsg;
using Ro3Emu.Server.Data;

namespace Ro3Emu.Server.Game;

public sealed partial class NewActivityService
{
    // MergeFrom preserves unknown fields and copies both map indexes. Values are shared:
    // clone each row before editing it. No reference to a live row goes into SyncedViews.
    internal static DBNewActivityInfo CopyCalendarIndex(DBNewActivityInfo live)
    {
        var copy = new DBNewActivityInfo();
        copy.MergeFrom(live);
        return copy;
    }

    private DBNewActivityInfo ProjectCalendar(GameSession session, DBNewActivityInfo live)
    {
        // On first send the initialization markers below can introduce an await before
        // the actual projection is serialized. Use a fully independent graph in that case.
        bool borrow = session.Synced.ContainsKey(ActivitySync);
        var state = borrow ? CopyCalendarIndex(live) : live.Clone();
        if (live.ActivityInfo.TryGetValue(118, out var defense))
        {
            if (borrow) state.ActivityInfo[118] = defense.Clone();
            state.ActivityInfo[118].ActivityParam.PronteraDefense = _defense.BuildPlayerState(session);
        }
        foreach (var (id, original) in live.ActivityInfo)
        {
            if (_data.Row("NewActivityConfig", id) is not { } row || !Applies(session, row))
                state.ActivityInfo.Remove(id);
            else if (TerritoryWarState is { } territory && GameData.Int(row, "_iActivityType") == 22)
            {
                var activity = state.ActivityInfo[id];
                if (ReferenceEquals(activity, original)) state.ActivityInfo[id] = activity = original.Clone();
                activity.ActivityParam ??= new();
                activity.ActivityParam.TerritoryWar = territory(session);
            }
        }
        return state;
    }

    /// <summary>
    /// LC_ActivityParser_PronteraDefense calls pairs on global/city guild maps, and WorldExploration on node items. LC_PbHelper only initializes
    /// an empty map through an increment; a new nested map entry needs an all wrapper. Like SeasonRefineService,
    /// prime empty nested maps on a wire clone and immediately delete the zero keys. These are (inferred)
    /// transport initialization markers, never guilds, entitlements or persisted state.
    /// </summary>
    private async Task SyncProjectionAsync(GameSession session, DBNewActivityInfo state, DeadlineLease lease, DBNewActivityInfo? previous)
    {
        if (!session.Synced.ContainsKey(ActivitySync))
        {
            var wire = state.Clone();
            bool changed = false;
            if (wire.ActivityInfo.TryGetValue(118, out var activity)
                && activity.ActivityParam?.PronteraDefense?.GlobalInfo is { } prepared)
            {
                if (prepared.GuildInfo.Count == 0) { prepared.GuildInfo[0] = new DBPronteraDefenseGuildInfo(); changed = true; }
                foreach (var city in prepared.MapInfo.Values)
                {
                    if (city.DefenseGuilds.Count == 0) { city.DefenseGuilds[0] = false; changed = true; }
                    if (city.GuildContributionBoard.Count == 0) { city.GuildContributionBoard[0] = new DBPronteraDefenseGuildBoardInfo(); changed = true; }
                }
            }
            foreach (var exploration in wire.ActivityInfo.Values.Select(a => a.ActivityParam?.WorldExploration).OfType<DBWorldExploration>())
                foreach (var node in exploration.PhaseInfos.Values.SelectMany(p => p.NodeInfos.Values))
                    if (node.Items.Count == 0) { node.Items[0] = 0; changed = true; }
            if (changed) await CharacterService.SyncAsync(session, ActivitySync, wire);
            if (!_deadlines.IsCurrent(session, lease)) return;
        }
        // Recreate the likely last wire view with the preceding pass rows. A concurrent change
        // or a changed defense projection will fail the exact byte check in SyncedViews.
        DBNewActivityInfo? hint = null;
        if (previous != null)
        {
            hint = CopyCalendarIndex(state);
            foreach (var (id, info) in previous.ActivityInfo)
                if (info.ActivityParam?.BattlePass != null && hint.ActivityInfo.ContainsKey(id)) hint.ActivityInfo[id] = info;
        }
        await CharacterService.SyncAsync(session, ActivitySync, state, previousHint: hint);
    }

    /// <summary>Compatibility endpoints in msgtable; the current sender uses the result-bearing 82976 envelope.</summary>
    public async Task LevelAwardAsync(GameSession session, GetThreeDayLevelAwardReq req)
    {
        await AdmittedLocalAsync(session, "activity/level-award", async () =>
        {
            int result = await ClaimSimpleAsync(session, 103, req.LevelAwardCfgId, false);
            // (inferred) The legacy placeholder is the only status scalar. Modern clients use outer Common.result.
            await session.SendGameAsync(LevelAward, new GetThreeDayLevelAwardRsp { Placeholder = result });
        });
    }

    public async Task FunctionPreviewAsync(GameSession session, GetThreeDayFunctionPreviewAwardReq req)
    {
        await AdmittedLocalAsync(session, "activity/function-preview", async () =>
        {
            int result = await ClaimSimpleAsync(session, 104, req.FunctionPreviewCfgId, true);
            await session.SendGameAsync(FunctionPreviewAward, new GetThreeDayFunctionPreviewAwardRsp { Placeholder = result });
        });
    }
}
