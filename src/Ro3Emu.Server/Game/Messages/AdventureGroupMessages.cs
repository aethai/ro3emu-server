using Romsg;
using Ro3Emu.Server.Game.Messaging;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Adventure Group 34000-34023 (AdventureGroupService). The group requests are economic: the handler reserves the
/// sender, the roles and groups the request names (AdventureGroupService.Ownership). The ritual start (34006, 34014)
/// keeps the default Realm reservation: it forms a party, opens a room and starts the members' quests. 34019 moves
/// only the sender (SceneLeaveAdmission). The read-only queries take the sender's role admission.
/// </summary>
public sealed class AdventureGroupMessages(AdventureGroupService adventureGroups) : IMessageModule
{
    public void Map(MessageRoutes routes)
    {
        const string owner = "advguild";
        routes.Map<CreateAdventureGroupReq>(AdventureGroupService.Create, owner, RouteAdmission.Economic, adventureGroups.CreateAsync);
        routes.Map(AdventureGroupService.Delete, owner, RouteAdmission.Economic, adventureGroups.DeleteAsync);
        routes.Map<PullHelperAdventureGroupListReq>(AdventureGroupService.HelperList, owner, RouteAdmission.Role, adventureGroups.HelperListAsync);
        routes.Map<PullHelperAdventureGroupApplyerReq>(AdventureGroupService.HelperApplicants, owner, RouteAdmission.Role, adventureGroups.HelperApplicantsAsync);
        routes.Map<HelperAdventureGroupApplyerOpeReq>(AdventureGroupService.HelperOpe, owner, RouteAdmission.Economic, adventureGroups.HelperOpeAsync);
        routes.Map(AdventureGroupService.StartBrothers, owner, RouteAdmission.Default, adventureGroups.StartBrothersAsync);
        routes.Map<AdventureGroupEditReq>(AdventureGroupService.Edit, owner, RouteAdmission.Economic, adventureGroups.EditAsync);
        routes.Map<PullAdventureGroupReq>(AdventureGroupService.NormalList, owner, RouteAdmission.Role, adventureGroups.NormalListAsync);
        routes.Map<NormalAdventureGroupOpeReq>(AdventureGroupService.NormalOpe, owner, RouteAdmission.Economic, adventureGroups.NormalOpeAsync);
        routes.Map(AdventureGroupService.MemberData, owner, RouteAdmission.Role, adventureGroups.MemberDataAsync);
        routes.Map(AdventureGroupService.CheckBrothers, owner, RouteAdmission.Role, adventureGroups.CheckBrothersAsync);
        routes.Map(AdventureGroupService.EnterRitual, owner, RouteAdmission.Default, adventureGroups.EnterRitualAsync);
        routes.Map<SelectSaplingReq>(AdventureGroupService.SelectSapling, owner, RouteAdmission.Economic, adventureGroups.SelectSaplingAsync);
        routes.Map<AdventureGroupDeclarationReq>(AdventureGroupService.Declare, owner, RouteAdmission.Economic, adventureGroups.DeclareAsync);
        routes.Map(AdventureGroupService.Convene, owner, RouteAdmission.Economic, adventureGroups.ConveneAsync);
        routes.Map<AdventureGroupConfirmConveneReq>(AdventureGroupService.ConfirmConvene, owner, RouteAdmission.Economic,
            (session, req) => SceneLeaveAdmission.RunAsync(session, "dispatcher/34019", () => adventureGroups.ConfirmConveneAsync(session, req)));
        routes.Map(AdventureGroupService.Commemorate, owner, RouteAdmission.Role, adventureGroups.CommemorateAsync);
        routes.Map<WateringSaplingReq>(AdventureGroupService.Water, owner, RouteAdmission.Economic, adventureGroups.WaterAsync);
        routes.Map<GetSaplingDataReq>(AdventureGroupService.SaplingData, owner, RouteAdmission.Role, adventureGroups.SaplingDataAsync);
        routes.Map<GetAdventureGroupDetailDataReq>(AdventureGroupService.Detail, owner, RouteAdmission.Role, adventureGroups.DetailAsync);
    }
}
