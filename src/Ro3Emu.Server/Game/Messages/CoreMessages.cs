using Romsg;
using Ro3Emu.Server.Game.Messaging;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The login, role and session messages, the quest messages and the stubs of features that are not served. How
/// they are admitted: role creation under its account, the session's own continuations as runtime, the few that
/// change only the sender's role under that role.
/// </summary>
public sealed class CoreMessages(
    RoleSessionService roleSessions,
    ChatService chat,
    BuffService buffs,
    GmCommands gm,
    SceneService scene,
    TaskService tasks,
    DailyActivityService daily,
    TeamService teams,
    GuildService guilds,
    DungeonService dungeons,
    Ownership.RoleHandover handover,
    Micro.RankService ranks) : IMessageModule
{
    private const uint EquipGetRank = 31470;
    private const string OwnedContinuation = "dispatcher/owned continuation";
    private const string IgnoredReport = "dispatcher/ignored report";
    private const string EnterAreaOrigin = "dispatcher/31209";

    public void Map(MessageRoutes routes)
    {
        // What the client sends before its role is in the world; anything else is refused until then.
        // NW_NetworkManager pings with HEARTBEAT from the moment it connects, before the account signs in.
        routes.AllowFrom(SessionStage.Connected, id => id == MsgId.Heartbeat);
        // LC_LoginManager on the role screen: LOGIN_ROLE_CREATE, LOGIN_ROLE_SELECT, and UPLOAD_CLIENT_SDK_INFO.
        routes.AllowFrom(SessionStage.RoleScreen,
            id => id is MsgId.LoginRoleCreate or MsgId.LoginRoleSelect or MsgId.UploadClientSdkInfo);
        MapSession(routes);
        MapTasks(routes);
        MapStubs(routes);
    }

    private void MapSession(MessageRoutes routes)
    {
        routes.Map<AccountLoginCreateRoleReq>(MsgId.LoginRoleCreate, "handler", RouteAdmission.Account, roleSessions.CreateRoleAsync);
        routes.Map<AccountLoginSelectRoleReq>(MsgId.LoginRoleSelect, "handler", RouteAdmission.Runtime, roleSessions.SelectRoleAsync, runtimeOrigin: OwnedContinuation);
        routes.Map<WalkReq>(MsgId.Walk, "handler", RouteAdmission.Role, roleSessions.WalkAsync);
        routes.Map(MsgId.SaveSetting, "handler", RouteAdmission.Role, (session, _, body) =>
            roleSessions.SaveSettingAsync(session, SaveSettingReq.Parser.ParseFrom(body.Span), body));
        routes.Map(MsgId.Logout, "handover", RouteAdmission.Runtime, async session =>
        {
            await handover.Begin(session);
            // The handover moved the session to the world's loop; its reply is sent there (stage E1.4, Q169).
            Task Reply() => session.SendGameAsync(MsgId.Logout, new LogoutResp());
            await (session.Shards is { } shards ? shards.RunOnSessionAsync(session, Reply) : Reply());
        }, runtimeOrigin: OwnedContinuation);
        routes.Map(MsgId.PreSwitchRole, "handler", RouteAdmission.Runtime,
            session => session.SendGameAsync(MsgId.PreSwitchRole, new PreSwitchRoleResp { Result = 0 }),
            runtimeOrigin: OwnedContinuation);
        routes.Map(MsgId.ClientEnterMainUi, "handler", RouteAdmission.Role,
            session => session.SendGameAsync(MsgId.ClientEnterMainUi, new ClientEnterRes { NewLv = 0 }));
        routes.Map(MsgId.UploadClientSdkInfo, "handler", RouteAdmission.Runtime, _ => { },
            runtimeOrigin: IgnoredReport);
        routes.Map<ClientRemoveBuffReq>(BuffService.ClientRemoveBuff, "buffs", RouteAdmission.Role, buffs.RemoveByRequestAsync);
        routes.Map<PlayerConfirmImmuneDeadReq>(BuffService.ImmuneDeathConfirm, "buffs", RouteAdmission.Default, buffs.ConfirmImmuneDeathAsync);
        routes.Map<GeneralGMProcReq>(GmCommands.GeneralProcGm, "gm", RouteAdmission.Default, gm.PanelAsync);
        // The menu's Feedback button (Ro3Emu.ClientHooks.FeedbackButton): the report text as UTF-8.
        routes.Map(FeedbackService.SubmitMsg, "feedback", RouteAdmission.Role, async (session, _, body) =>
        {
            if (session.Role == null) return;
            var text = System.Text.Encoding.UTF8.GetString(body.Span[..Math.Min(body.Length, 16 * 1024)]);
            await chat.Feedback.SubmitAsync(session, text, "button");
        });
        routes.Map<SceneLoadedReq>(MsgId.SceneLoaded, "scene", RouteAdmission.Runtime, async (session, loadedReq) =>
        {
            var loadedRole = session.Role;
            var loadedAttachment = session.Attachment;
            long sceneGeneration = session.SceneGeneration;
            session.WorldState.NameBoardLimit = Math.Min(loadedReq.NameBoardMaxCount, 1000);
            if (!await scene.SceneLoadedAsync(session, loadedReq)) return; // a request of a connection that is gone
            // The role's id, not its record: a job change replaces the record without making the load stale.
            bool Current() => session.Role is { } now && now.Id == loadedRole?.Id && ReferenceEquals(session.Attachment, loadedAttachment)
                && session.SceneGeneration == sceneGeneration;
            bool member;
            using (session.Owners is { } loadedOwners ? await RoleSessionService.EnterSceneOwnAsync(loadedOwners, session) : null)
            {
                if (!Current()) return;
                await teams.OnEnteredAsync(session);
                session.GuildOnlinePublished = true; // undo even if the publication throws after saving
                member = guilds.Own(session) != null;
                if (!member) await guilds.SceneGuildIdAsync(session);
            }
            if (member) await GuildPublication.SceneLoadedAsync(guilds, session, Current);
        }, runtimeOrigin: OwnedContinuation);
        routes.Map<Ping>(MsgId.Heartbeat, "daily", RouteAdmission.Runtime, async (session, ping) =>
        {
            // The pong first: it answered only after the role's reservation and the realm-wide guild maintenance, so a
            // player whose role was busy (or any guild member's) got no pong for seconds and the client dropped the
            // connection ("Reconnecting to server").
            // MG_Login.proto: the client matches a Pong to its Ping by strDebugTag.
            // Scenes share the server clock in this process.
            ulong now = roleSessions.NowMs();
            await session.SendGameAsync(MsgId.Heartbeat,
                new Pong { ServerTimeMs = now, SceneServerTimeMs = now, StrDebugTag = ping.StrDebugTag });
            async Task OwnAsync() { await daily.ReconcileWindowsAsync(session); await dungeons.ReconcileAsync(session); }
            if (session.Owners is { } owners && session.Role is { } role)
                await owners.RunSessionAsync("heartbeat",
                    [Ownership.ReservationKey.Role(role.Id), Ownership.ReservationKey.Lifecycle(role.Id)], session, OwnAsync);
            else await OwnAsync();
            await guilds.ReconcileOnHeartbeatAsync();
        }, runtimeOrigin: OwnedContinuation);
    }

    private void MapTasks(MessageRoutes routes)
    {
        routes.Map<TaskResetReq>(TaskService.TaskReset, "tasks", RouteAdmission.Role, tasks.ResetAsync);
        routes.Map<TaskNpcChatReq>(TaskService.TaskNpcChat, "tasks", RouteAdmission.Role, tasks.NpcChatAsync);
        routes.Map<FinishPYDTaskReq>(TaskService.TaskFinishPyd, "tasks", RouteAdmission.Role, tasks.FinishPydAsync);
        routes.Map<SelectTaskQuestBranchReq>(TaskService.TaskSelectQuestBranch, "tasks", RouteAdmission.Role, tasks.SelectBranchAsync);
        routes.Map<LuckyTurnReq>(TaskService.TaskLuckyTurn, "tasks", RouteAdmission.Role, tasks.LuckyTurnAsync);
        routes.Map<TaskTrackTeleportReq>(TaskService.TaskTrackTeleport, "tasks", RouteAdmission.Economic,
            (session, req) => SceneLeaveAdmission.RunAsync(session, "dispatcher/30016", () => tasks.TrackTeleportAsync(session, req)));
        routes.Map<ClientNpcInteractReq>(SceneService.ClientNpcInteract, "tasks", RouteAdmission.Role, tasks.OnDialogAsync);
        routes.Map<ClientEnterAreaReq>(SceneService.ClientEnterArea, "tasks", RouteAdmission.Economic, EnterAreaAsync);
        routes.Map<TriggerTaskEventReq>(TaskService.TriggerTaskEvent, "tasks", RouteAdmission.Role, tasks.OnClientInteractAsync);
        routes.Map<PlotActingEndReq>(TaskService.PlotActingEnd, "tasks", RouteAdmission.Economic,
            (session, plotEnd) => PlotEndAsync(session, TaskService.PlotActingEnd, plotEnd.PlotId,
                () => tasks.OnPlotEndAsync(session, plotEnd)));
        routes.Map<PlotActingTriggerReq>(DungeonService.PlotSceneEvent, "tasks", RouteAdmission.Economic,
            (session, req) => PlotEndAsync(session, DungeonService.PlotSceneEvent, req.PlotId, () => Task.CompletedTask));
        routes.Map(SceneService.DialogueActionTrigger, "handler", RouteAdmission.Runtime, _ => { },
            runtimeOrigin: IgnoredReport);
        routes.Map(TaskService.ExitCutSceneState, "tasks", RouteAdmission.Role, tasks.ExitCutSceneAsync);
        routes.Map<TaskTrackReq>(TaskService.TaskTrack, "tasks", RouteAdmission.Role, tasks.TrackAsync);
        routes.Map(TaskService.GoodsStack, "tasks", RouteAdmission.Role, tasks.GoodsStackAsync);
        routes.Map<TaskFollowReq>(TaskService.TaskFollow, "tasks", RouteAdmission.Role, tasks.FollowAsync);
        routes.Map<TaskAcceptReq>(TaskService.TaskAccept, "tasks", RouteAdmission.Role, tasks.AcceptAsync);
        routes.Map<TaskDeliveryReq>(TaskService.TaskDelivery, "tasks", RouteAdmission.Role, tasks.DeliverAsync);
        routes.Map<TaskGiveUpReq>(TaskService.TaskGiveUp, "tasks", RouteAdmission.Role, tasks.GiveUpAsync);
    }

    /// <summary>
    /// 31209. An ordinary quest area report changes only this role, so it takes the role's admission instead of the
    /// realm. A region whose first action is server-hosted (613 EnterDungeon_Sever) enters a story dungeon and may
    /// bring the party, so it classifies the region before mutating quest state and runs quest progress, the region
    /// check and dungeon entry together under the realm. The test runs again under the role admission, because a
    /// queued operation can move the player into a hosted region meanwhile.
    /// </summary>
    private async Task EnterAreaAsync(GameSession session, ClientEnterAreaReq area)
    {
        if (session.Owners is not { } owners) { await EnterAreaCoreAsync(session, area); return; }
        if (session.Role is not { } role) return;
        bool handled = false;
        if (scene.ServerHostedRegion(session, area.AreaId) == null)
            await owners.RunSessionAsync(EnterAreaOrigin, [Ownership.ReservationKey.Role(role.Id)], session, async () =>
            {
                if (scene.ServerHostedRegion(session, area.AreaId) != null) return;
                handled = true;
                await tasks.OnAreaAsync(session, area);
            });
        // The realm is the world's loop's (stage E1.5): the hosted region's entry runs there, as 30400's does.
        if (!handled)
            await GameMessageHandler.OnRealmsLoop(session, [Ownership.ReservationKey.Realm], () => owners.RunSessionAsync(
                EnterAreaOrigin, [Ownership.ReservationKey.Realm], session, () => EnterAreaCoreAsync(session, area)));
    }

    /// <summary>
    /// 84011 and 84012. A story's end advances this role's quests and may finish a scripted scene's step for the room
    /// (teleport of its present members, broadcast). That step is the room's, on its map loop: interactions and walks
    /// already finish steps under the role alone, and the next step and settlement are posted to the realm. So the
    /// report takes the role's admission (stage E1.5).
    /// </summary>
    private async Task PlotEndAsync(GameSession session, uint msgId, long plotId, Func<Task> quests)
    {
        async Task CoreAsync()
        {
            await quests();
            await dungeons.PlotEndedAsync(session, plotId); // a scripted scene's story
        }
        if (session.Owners is not { } owners) { await CoreAsync(); return; }
        if (session.Role is not { } role) return;
        await owners.RunSessionAsync($"dispatcher/{msgId}", [Ownership.ReservationKey.Role(role.Id)], session, CoreAsync);
    }

    private async Task EnterAreaCoreAsync(GameSession session, ClientEnterAreaReq area)
    {
        await tasks.OnAreaAsync(session, area);
        if (scene.ServerHostedRegion(session, area.AreaId) is { } region)
            await dungeons.EnterFromRegionAsync(session, region);
    }

    private void MapStubs(MessageRoutes routes)
    {
        routes.Map(GuildChallengeService.Notify, "handler", RouteAdmission.Role, _ => { });
        routes.Map(WorldCoreService.TeleportObject, "handler", RouteAdmission.Role, (session, msgId, _) =>
        {
            if (scene.MovesOnSurface(session.SceneEntry)) return Task.CompletedTask;
            return WorldCoreService.ErrorAsync(session, msgId, ErrorCodes.Parameter);
        });
        routes.Map(LifeJobService.CheckCollect, "handler", RouteAdmission.Role,
            session => session.SendGameAsync(LifeJobService.CheckCollect, new CheckCanCollectNtf { Result = ErrorCodes.Parameter }));
        routes.Map(DungeonService.Result, "handler", RouteAdmission.Role, _ => { });
        routes.Map(DungeonService.ResultNotify, "handler", RouteAdmission.Role, _ => { });
        routes.Map(DungeonService.Event, "handler", RouteAdmission.Role, _ => { });
        routes.Map(DungeonService.AwardNotify, "handler", RouteAdmission.Role, _ => { });
        routes.Map(TowerService.Sweep, "handler", RouteAdmission.Role,
            session => session.SendGameAsync(TowerService.Sweep, new ClimTowerSweepRes { Result = ErrorCodes.FeatureUnavailable }));
        routes.Map(TowerService.End, "handler", RouteAdmission.Role, _ => { });
        routes.Map<WildAfkSaveChargeReq>(WildAfkService.SaveCharge, "handler", RouteAdmission.Role, (session, req) =>
        {
            if (session.Activities.WildAfk is { } state) state.PowerSaving = req.IsSaveCharge;
        });
        routes.Map(WildAfkService.OfflineReward, "handler", RouteAdmission.Role,
            session => session.SendGameAsync(WildAfkService.OfflineReward, new ReceiveOfflineRewardRsp { Result = ErrorCodes.AfkNoSummary }));
        routes.Map(WildAfkService.DungeonStart, "handler", RouteAdmission.Role,
            session => session.SendGameAsync(WildAfkService.DungeonStart, new AfkDungeonStartRsp { Result = ErrorCodes.FeatureUnavailable }));
        routes.Map<QueryEquipRankReq>(EquipGetRank, "handler", RouteAdmission.Role, async (session, rank) =>
        {
            await session.SendGameAsync(EquipGetRank, new QueryEquipRankRes
            {
                Rankid = rank.Rankid, Itemuid = rank.Itemuid,
                Rank = await ranks.EquipRankAsync(rank.Rankid, rank.Itemuid)
            });
        });
        routes.Map(AuctionService.Sync, "handler", RouteAdmission.Role, _ => { });
        routes.Map(AuctionService.Changed, "handler", RouteAdmission.Economic, _ => { });
        routes.Map(AuctionService.DungeonDone, "handler", RouteAdmission.Economic, _ => { });
        routes.Map(AuctionService.DungeonChanged, "handler", RouteAdmission.Economic, _ => { });
        routes.Map(AuctionService.HasAuto, "handler", RouteAdmission.Economic, _ => { });
        routes.Map(AuctionService.Reddot, "handler", RouteAdmission.Economic, _ => { });
    }
}
