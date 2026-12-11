using Romsg;
using Ro3Emu.Server.Accounts;

namespace Ro3Emu.Server.Game;

/// <summary>A guild's views built from its state alone: a member's personal view (DBRoleGuildInfo) and the rank rights.</summary>
internal static class GuildViews
{
    internal static DBRoleGuildInfo RoleInfo(GuildStore.State guild, GuildStore.Member member, DBRoleGuildInfo? prior = null)
    {
        var leader = guild.Members.Values.Single(m => m.Official == GuildOfficial.Leader);
        return new DBRoleGuildInfo
        {
            GuildId = guild.Id, GuildName = guild.Name, Official = member.Official, Status = guild.Status,
            GuildIcon = GuildService.Icon(guild), GuildLeaderId = leader.RoleId, GuildLeaderName = leader.Name,
            GuildLeaderJob = leader.Career, HistoryContribute = Math.Max(member.HistoryContribute, prior?.HistoryContribute ?? 0),
            Right = Rights(guild),
            LastGuildId = prior?.LastGuildId ?? 0, CantBeInvited = prior?.CantBeInvited ?? false,
            PunishTime = prior?.PunishTime ?? 0, MultiApplicationTime = prior?.MultiApplicationTime ?? 0,
            CatShopInfo = prior?.GuildId == guild.Id ? prior.CatShopInfo?.Clone() ?? new DBGuildCatShopInfo()
                : new DBGuildCatShopInfo(),
            IsCatShopAllSubmit = prior?.GuildId == guild.Id && prior.IsCatShopAllSubmit,
            ActiveRewardReceived = { prior?.GuildId == guild.Id ? prior.ActiveRewardReceived : [] },
        };
    }

    internal static GuildOfficalRight Rights(GuildStore.State g)
    {
        var result = new GuildOfficalRight();
        foreach (var (right, officials) in g.Rights.OrderBy(r => r.Key))
        {
            var row = new OfficalRight { RightType = right };
            row.AbledOfficial.AddRange(officials.Select(i => (long)i));
            result.Data.Add(row);
        }
        return result;
    }
}
