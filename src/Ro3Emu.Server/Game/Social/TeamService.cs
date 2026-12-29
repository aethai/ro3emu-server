using Google.Protobuf;
using Microsoft.Extensions.Options;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Parties: one group system on the game gate, TeamTypeFive (party, 5) and TeamTypeForty (team,
/// 40). Create 42000 → 42026 (self: what puts the client "in" the party) → 42048 TEAM_ALL; invite 42004 → 42005 to the
/// invitee; accept 42006 → 42026/42048 to the joiner, 42026 to the others; leave 42001 / 42037; kick and leader change
/// 42007 / 42008 / 42050. A 2 s ticker keeps the member cards live: 42050 when a member's map, level, job or online state
/// changes, 42051 when HP, SP, position or life state does. Parties live in memory (a server restart dissolves them).
/// </summary>
public sealed partial class TeamService(SessionRegistry sessions, CharacterService character, ChatService chat, RoleStore roles, FriendStore friends,
    GameData data, SeasonService seasons, IOptions<ServerOptions> options, GameLoop loop, Maps.World world, ILogger<TeamService> log)
    : IShardTicker, ICombatRule
{
    bool ICombatRule.IsSameParty(GameSession a, GameSession b) => a.Role is { } ar && b.Role is { } br
        && TeamOf(ar.Id).TeamId is var team and not 0 && TeamOf(br.Id).TeamId == team;
    /// <summary>DungeonService supplies the authoritative role preference, allowances and Light of Bonds projection. The
    /// third argument is the member's own part from its card (<see cref="OwnDungeonInfo"/>); null reads it live.</summary>
    public Func<GameSession, IReadOnlyList<long>, TeamMultiDungeonInfo?, TeamMultiDungeonInfo>? MultiDungeonInfo { get; set; }
    /// <summary>The member's own part of <see cref="MultiDungeonInfo"/> (its role preference and allowances, no bonds):
    /// taken with its card on its loop, so a card never pairs a new preference with an old class.</summary>
    public Func<GameSession, TeamMultiDungeonInfo>? OwnDungeonInfo { get; set; }
    public const uint TeamCreate = 42000, TeamLeave = 42001, TeamInvite = 42004, TeamNotifyInvitee = 42005, TeamInviteeResp = 42006,
        TeamOperate = 42007, TeamOperateBroadcast = 42008, TeamRallyResp = 42011, TeamInviteList = 42017, TeamApply = 42018,
        TeamNewMember = 42026, TeamChangeMemberState = 42036,
        TeamBroadcastLeave = 42037, TeamAll = 42048, TeamMemberUpdate = 42050, TeamMemberBattleUpdate = 42051;

    /// <summary>PublicParamConfig.NoTargetID: a party without an activity target.</summary>
    private const long NoTarget = 1001;

    /// <summary>PublicParamConfig.TeamInviteLastTime (s): the client drops an invite after this too.</summary>
    private static readonly TimeSpan InviteLife = TimeSpan.FromSeconds(30);

    /// <summary>PublicParamConfig.TeamExpBuffNum (‱) by the number of members on the same map.</summary>
    internal static readonly int[] ExpBuff = [10000, 12500, 15000, 17500, 20000];

    private const int MaxHp = 101, MaxSp = 102;

    private sealed class Team
    {
        public long Id;
        public TeamType Type;
        public long Leader;
        public long Target = NoTarget;
        public long Created;
        public long MinBattlePoint;
        public string Description = "", Name = "", Area = "";
        public bool AutoAgree;
        public long PlayBook;
        public readonly Dictionary<int, TeamFlagInfo> Flags = [];
        public readonly Dictionary<long, long> Applicants = [];
        /// <summary>Guild League elites a quick elite team admits without the leader's approval (TeamService.Elite).</summary>
        public readonly HashSet<long> Elites = [];
        public readonly HashSet<long> ViceLeaders = [];
        public readonly Dictionary<long, TeamMemberOnlineState> OnlineStates = [];
        public readonly Dictionary<long, TeamMemberChatState> ChatStates = [];
        public readonly HashSet<long> Muted = [], Following = [];
        public readonly Dictionary<long, (RallyTeamType Type, DateTimeOffset Expires)> Rallies = [];
        public readonly List<long> Members = []; // slot order = teamIndex
        public readonly Dictionary<long, long> Joined = [];
        // The last card and battle info sent for each member; protobuf value equality detects changes.
        public readonly Dictionary<long, TeamMemberDetailInfo> LastCard = [];
        public readonly Dictionary<long, TeamMemberBattleInfo> LastBattle = [];
        // Offline members' role row, read once instead of on every 2 s refresh; dropped when they come back online.
        public readonly Dictionary<long, Role?> Offline = [];
    }

    private readonly SessionRegistry _sessions = sessions;
    private readonly CharacterService _character = character;
    private readonly ChatService _chat = chat;
    private readonly RoleStore _roles = roles;
    private readonly FriendStore _friends = friends;
    private readonly GameData _data = data;
    private readonly SeasonService _seasons = seasons;
    private readonly IOptions<ServerOptions> _options = options;
    private readonly ILogger<TeamService> _log = log;
    private readonly GameLoop _loop = loop;
    private readonly Dictionary<long, Team> _teams = [];
    private readonly Dictionary<long, Team> _byMember = [];
    private readonly Dictionary<(long Target, long Team), DateTime> _invites = [];
    private long _nextId = 1L << 24;

    /// <summary>Party EXP multiplier for a kill (‱ of TeamExpBuffNum by the killer's group on its map).</summary>
    public int ExpBonus(GameSession killer) => ExpBuff[Math.Clamp(SameMapMembers(killer).Count + 1, 1, ExpBuff.Length) - 1];

    /// <summary>
    /// The killer's party members on the killer's map line, online, alive and not loading a scene: the party bonuses count
    /// them and PartyExpShare shares with them. A 40-member team counts only the killer's group of five slots, the party
    /// the tip speaks of ("2-player Party" to five, Localization 24112-24116): the client groups slots by
    /// LC_TeamHelper.GetGroupTeamId, (1-based index + 4) // 5, which is the 0-based slot / 5 here. (inferred)
    /// </summary>
    internal List<GameSession> SameMapMembers(GameSession killer)
    {
        if (killer.Role is not { } role || !_byMember.TryGetValue(role.Id, out var team)) return [];
        int group = team.Members.IndexOf(role.Id) / GroupSize;
        return [.. team.Members.Where((m, slot) => m != role.Id && (team.Type != TeamType.Forty || slot / GroupSize == group))
            .Select(Session).OfType<GameSession>()
            .Where(s => s.WorldScene == killer.WorldScene && s.Progress != null && !s.Dead && !s.SceneLoading
                && s.Attachment?.Cancelled != true)];
    }

    private const int GroupSize = 5;

    /// <summary>
    /// Party item drop rate for a kill (‱): PublicParamConfig.TeamDropBuffWeights per member beyond the first on the same
    /// map, the drop half of the party tip (Localization 24113-24116 via TeamBuffInfo: "2-player Party: ... Item drop rate
    /// increased by 30%" up to 120% for five). That the rate scales each drop slot's chance is (inferred).
    /// </summary>
    public int DropBonus(GameSession killer)
    {
        int sameMap = SameMapMembers(killer).Count + 1;
        long perMember = Data.Config.PublicParams.Of(_data).TeamDropBuffWeights ?? 0;
        return (int)Math.Clamp(10000 + perMember * (Math.Clamp(sameMap, 1, ExpBuff.Length) - 1), 10000, 100000);
    }

    /// <summary>After a party's roster or a member's card (career, online state) changed, with the roles it concerns: the
    /// members and one who left (PassiveSkills: Union).</summary>
    internal AsyncHook<IReadOnlyList<long>> RosterChanged { get; } = new("TeamService.RosterChanged");

    private async Task NotifyRosterAsync(IReadOnlyList<long> roles)
    {
        foreach (long role in roles)
            if (Session(role) is { } member) await SyncUnitTeamAsync(member);
        foreach (var handler in RosterChanged.Handlers) await handler(roles);
    }

    /// <summary>
    /// 31049 SYNC_ENTITY_BASE_CHANGE with NotifyType TeamInfo puts the party id on the member's unit (EntityBase.teamId,
    /// LC_Scene_Sync._syncEntityBaseViewChange) for itself and everyone who sees it. LC_CampRelationStrategy_Default
    /// .IsSameTeamAndGroupByUnit compares these ids: only then are party members the same group, whose 31049 life status
    /// reaches the party frame at once (UpdateAOIPlayerLifeStatus) instead of with the next 42051.
    /// </summary>
    private async Task SyncUnitTeamAsync(GameSession s)
    {
        if (s.Role is not { } role) return;
        long teamId = TeamOf(role.Id).TeamId;
        if (s.WorldState.UnitTeamId == teamId) return;
        s.WorldState.UnitTeamId = teamId;
        var change = new EntityBase { Uuid = (ulong)role.Id, TeamId = teamId, NotifyType = EntityBase.Types.NotifyType.TeamInfo };
        await s.SendGameAsync(CombatService.EntityBaseChange, change);
        foreach (var viewer in world.Viewers(s)) await viewer.SendGameAsync(CombatService.EntityBaseChange, change);
    }

    /// <summary>
    /// ChatService.TeamChannelAllowed: a party's channel is its members'; an id that is no party (a Survivor team, whose ids are
    /// small, while party ids start at 2^24) stays open.
    /// </summary>
    public bool ChannelAllowed(GameSession s, long teamId) =>
        !_teams.ContainsKey(teamId) || s.Role is { } role && TeamOf(role.Id).TeamId == teamId;

    /// <summary>The party a role is in: (team id, leader), or (0, the role itself) when solo.</summary>
    public (long TeamId, long Leader) TeamOf(long role) =>
        _byMember.TryGetValue(role, out var team) ? (team.Id, team.Leader) : (0, role);

    /// <summary>
    /// The role cache's "Team" (romsg.GlobalCacheTeam): UI_Com_AvatarInformationPanelCtrl shows another player's party,
    /// its kind and head count from it, and offers "Invite to Party" when teamId is 0.
    /// </summary>
    public GlobalCacheTeam CacheTeam(long role) => _byMember.TryGetValue(role, out var team)
        ? new GlobalCacheTeam { TeamId = team.Id, Teamstatus = (int)team.Type, Teamnum = team.Members.Count, TeamName = team.Name }
        : new GlobalCacheTeam();

    /// <summary>Authoritative roster, including offline members; dungeon admission must not silently omit them.</summary>
    public IReadOnlyList<long> MembersOf(long role) =>
        _byMember.TryGetValue(role, out var team) ? team.Members.ToArray() : [role];

    /// <summary>The leader's forbidden-chat restriction on a member (TeamChangeMemberState, team.Muted); used by the
    /// voice relay to silence a muted member's microphone the same way text chat is silenced.</summary>
    public bool IsForbiddenChat(long role) =>
        _byMember.TryGetValue(role, out var team) && team.Muted.Contains(role);

    public Task CreateAsync(GameSession s, TeamCreateReq req) =>
        RunTeamAsync(s, "team/create", () => CreateCoreAsync(s, req));

    private async Task CreateCoreAsync(GameSession s, TeamCreateReq req)
    {
        long self = s.Role!.Id;
        if (_byMember.ContainsKey(self))
        {
            await s.SendGameAsync(TeamCreate, new TeamCreateResp { Result = ErrorCodes.AlreadyInParty });
            return;
        }
        if (req.TeamType is not (TeamType.Five or TeamType.Forty) || !ValidTarget(req.TargetId, req.TeamType))
        {
            await s.SendGameAsync(TeamCreate, new TeamCreateResp { Result = ErrorCodes.Parameter });
            return;
        }
        var team = new Team
        {
            Id = ++_nextId, Type = req.TeamType == TeamType.Forty ? TeamType.Forty : TeamType.Five, Leader = self,
            Target = req.TargetId != 0 ? req.TargetId : NoTarget, Created = _loop.NowSec,
            Description = req.TeamDesc, Area = req.TeamAreaInfo.Length > 0 ? req.TeamAreaInfo : _options.Value.ClusterId.ToString(),
            MinBattlePoint = req.LimitScore, PlayBook = req.PlayBookId != 0 ? req.PlayBookId : _seasons.PlayBook,
        };
        _teams[team.Id] = team;
        await RecordAndJoinAsync(team, self);
        _log.LogInformation("{Name} creates party {Team} ({Type})", s.Role.Name, team.Id, team.Type);
        await s.SendGameAsync(TeamCreate, new TeamCreateResp { Result = 0, TeamId = team.Id, TeamType = team.Type });
        await s.SendGameAsync(TeamNewMember, new BroadCastNewMemberEnter { TeamType = team.Type, DetailInfo = Detail(team, self) });
        await s.SendGameAsync(TeamAll, All(team));
    }

    public Task InviteAsync(GameSession s, InviteIntoTeamReq req) =>
        RunTeamAsync(s, "team/invite", () => InviteCoreAsync(s, req), extraRole: req.Guid);

    private async Task InviteCoreAsync(GameSession s, InviteIntoTeamReq req)
    {
        long self = s.Role!.Id;
        var target = Session(req.Guid);
        // Codes as (inferred from their texts).
        int code = !_byMember.TryGetValue(self, out var team) ? ErrorCodes.NotInParty
            : target == null ? ErrorCodes.PlayerOffline
            : _byMember.ContainsKey(req.Guid) ? ErrorCodes.InviteeInParty
            : team!.Members.Count >= Capacity(team) ? ErrorCodes.PartyFull : 0;
        bool ok = code == 0;
        await s.SendGameAsync(TeamInvite, new InviteIntoTeamResp { Result = code });
        _log.LogInformation("{Name} invites {Target} to party: {Result}", s.Role.Name, req.Guid, ok ? "ok" : "refused");
        if (!ok) return;
        DateTime expires = _loop.Time.GetUtcNow().UtcDateTime + InviteLife;
        _invites[(req.Guid, team!.Id)] = expires;
        long invitedTeam = team.Id;
        _loop.ScheduleRuntime(InviteLife, () => RunTeamAsync("team/invite-expiry", [req.Guid], invitedTeam, () =>
        {
            if (_invites.TryGetValue((req.Guid, invitedTeam), out var current) && current == expires
                && current <= _loop.Time.GetUtcNow().UtcDateTime) _invites.Remove((req.Guid, invitedTeam));
            return Task.CompletedTask;
        }));
        var simple = new TeamTotalSimpleInfo { Info = Simple(team) };
        simple.MemberList.Add(team.Members); // the invite cell finds the inviter's slot by uid
        await target!.SendGameAsync(TeamNotifyInvitee, new NotifyInvitee { InviteGuid = self, TeamTotalSimpleInfo = simple });
    }

    public Task InviteeRespAsync(GameSession s, InviteeResp req) =>
        RunTeamAsync(s, "team/invite-response", () => InviteeRespCoreAsync(s, req), teamId: req.TeamId);

    private async Task InviteeRespCoreAsync(GameSession s, InviteeResp req)
    {
        long self = s.Role!.Id;
        bool invited = _invites.TryGetValue((self, req.TeamId), out var expires) && expires > _loop.Time.GetUtcNow().UtcDateTime;
        if (!req.IsAgree)
        {
            _invites.Remove((self, req.TeamId));
            await s.SendGameAsync(TeamInviteeResp, new InviteeRespResp { Result = 0, TeamId = req.TeamId });
            return;
        }
        // An absent / expired invitation has no recovered code: Parameter.
        Team? team = null;
        int code = !invited ? ErrorCodes.Parameter
            : !_teams.TryGetValue(req.TeamId, out team) ? ErrorCodes.PartyMissing
            : _byMember.ContainsKey(self) ? ErrorCodes.AlreadyInParty
            : team!.Members.Count >= Capacity(team) ? ErrorCodes.PartyFull : 0;
        bool ok = code == 0;
        if (ok) await RecordAndJoinAsync(team!, self);
        _invites.Remove((self, req.TeamId));
        await s.SendGameAsync(TeamInviteeResp, new InviteeRespResp { Result = code, TeamId = req.TeamId });
        if (!ok) return;
        _log.LogInformation("{Name} joins party {Team}", s.Role.Name, team!.Id);
        await PublishAdmissionAsync(team, self);
    }

    public Task LeaveAsync(GameSession s) =>
        RunTeamAsync(s, "team/leave", () => LeaveCoreAsync(s));

    private async Task LeaveCoreAsync(GameSession s)
    {
        long self = s.Role!.Id;
        bool ok = _byMember.ContainsKey(self);
        await s.SendGameAsync(TeamLeave, new LeaveTeamResp { Result = ok ? 0 : ErrorCodes.NotInParty });
        if (ok) await RemoveAsync(_byMember[self], self, leaveType: 0);
    }

    public Task OperateAsync(GameSession s, TeamOperateReq req) =>
        RunTeamAsync(s, "team/operate", () => OperateCoreAsync(s, req), extraRole: req.TargetGuid);

    private async Task OperateCoreAsync(GameSession s, TeamOperateReq req)
    {
        long self = s.Role!.Id;
        int code = !_byMember.TryGetValue(self, out var team) ? ErrorCodes.NotInParty
            : team!.Leader != self ? ErrorCodes.NoPermission
            : req.TargetGuid == self || req.Oper is not (TeamOperationType.TeamOperTypeKick or TeamOperationType.TeamOperTypeChangeLeader
                or TeamOperationType.TeamOperTypeAppointViceLeader or TeamOperationType.TeamOperTypeRemovalViceLeader) ? ErrorCodes.Parameter
            : !team.Members.Contains(req.TargetGuid) ? ErrorCodes.MemberLeft
            : req.Oper == TeamOperationType.TeamOperTypeAppointViceLeader && team.ViceLeaders.Count >= 7 && !team.ViceLeaders.Contains(req.TargetGuid) ? ErrorCodes.PartyFull
            : req.Oper == TeamOperationType.TeamOperTypeRemovalViceLeader && !team.ViceLeaders.Contains(req.TargetGuid) ? ErrorCodes.Parameter : 0;
        bool ok = code == 0;
        await s.SendGameAsync(TeamOperate, new TeamOperateResp { Result = code, Oper = req.Oper, TargetGuid = req.TargetGuid });
        if (!ok) return;
        if (req.Oper == TeamOperationType.TeamOperTypeKick)
        {
            if (Session(req.TargetGuid) is { } kicked)
                await kicked.SendGameAsync(TeamOperateBroadcast, new TeamOperateNotify { Oper = req.Oper, TargetGuid = req.TargetGuid });
            await RemoveAsync(team!, req.TargetGuid, leaveType: 1, notifyLeaver: false);
        }
        else if (req.Oper == TeamOperationType.TeamOperTypeChangeLeader)
        {
            await ChangeLeaderAsync(team!, req.TargetGuid);
        }
        else
        {
            if (req.Oper == TeamOperationType.TeamOperTypeAppointViceLeader) team!.ViceLeaders.Add(req.TargetGuid);
            else team!.ViceLeaders.Remove(req.TargetGuid);
            await ToOthersAsync(team!, 0, TeamOperateBroadcast, new TeamOperateNotify { Oper = req.Oper, TargetGuid = req.TargetGuid });
            var update = new TeamMemberChangeResp { TeamId = team!.Id };
            update.MemberList[req.TargetGuid] = Detail(team, req.TargetGuid);
            await ToOthersAsync(team, 0, TeamMemberUpdate, update);
        }
    }

    /// <summary>Game login of a member: the party comes back (42048), the others see it online again (via the ticker).</summary>
    public async Task OnEnteredAsync(GameSession s)
    {
        if (s.Role is { } role && _byMember.TryGetValue(role.Id, out var team))
        {
            TakeOwnCard(s); // its own card in 42048 is this login's, not one of an earlier session
            await s.SendGameAsync(TeamAll, All(team));
        }
        await SyncUnitTeamAsync(s);
    }

    // ---- membership ----

    private void Join(Team team, long role)
    {
        team.Applicants.Remove(role);
        team.Members.Add(role);
        team.Joined[role] = _loop.NowSec;
        _byMember[role] = team;
        PublishMembers(team);
    }

    private async Task RemoveAsync(Team team, long role, int leaveType, bool notifyLeaver = true)
    {
        string name = Session(role)?.Role?.Name ?? _roles.Get(role)?.Name ?? "";
        team.Members.Remove(role);
        team.Applicants.Remove(role);
        team.ViceLeaders.Remove(role);
        team.OnlineStates.Remove(role);
        team.ChatStates.Remove(role);
        team.Muted.Remove(role);
        team.Following.Remove(role);
        team.Joined.Remove(role);
        team.LastCard.Remove(role);
        team.LastBattle.Remove(role);
        team.Offline.Remove(role);
        _byMember.Remove(role);
        _teamed.TryRemove(role, out _);
        PublishMembers(team);
        _log.LogInformation("{Name} leaves party {Team} ({Left} left)", name, team.Id, team.Members.Count);
        await NotifyRosterAsync([.. team.Members, role]);
        if (team.Members.Count == 0)
        {
            _teams.Remove(team.Id);
            return;
        }
        if (team.Leader == role) await ChangeLeaderAsync(team, team.Members[0]);
        var leave = new BroadCastMemberLeave { TeamId = team.Id, LeaveType = (ELeaveType)leaveType, Guid = role, Name = name };
        for (int i = 0; i < team.Members.Count; i++) leave.MemberIndex[team.Members[i]] = i;
        await ToOthersAsync(team, role, TeamBroadcastLeave, leave);
    }

    /// <summary>42008 to everyone first (its tip reads the current leader's name), then the two changed cards (42050).</summary>
    private async Task ChangeLeaderAsync(Team team, long next)
    {
        long previous = team.Leader;
        team.Leader = next;
        team.ViceLeaders.Remove(next);
        await ToOthersAsync(team, 0, TeamOperateBroadcast, new TeamOperateNotify { Oper = TeamOperationType.TeamOperTypeChangeLeader, TargetGuid = next });
        var update = new TeamMemberChangeResp { TeamId = team.Id };
        foreach (var m in new[] { previous, next }.Where(team.Members.Contains)) update.MemberList[m] = Detail(team, m);
        await ToOthersAsync(team, 0, TeamMemberUpdate, update);
    }

    // ---- live member cards ----

    public TimeSpan Interval { get; } = TimeSpan.FromSeconds(2);

    public void Tick(GameTime time) => _loop.TickShards(this, time);

    /// <summary>
    /// Every loop takes the cards of its sessions in a team (stats, position, life: its own state), and the world's loop
    /// refreshes the teams from those cards after this pass (stage E1.5, Q167).
    /// </summary>
    public void Tick(GameTime time, ShardView shard)
    {
        foreach (var s in shard.Sessions)
            if (s.Role is { } role && _teamed.ContainsKey(role.Id))
            {
                try { TakeCard(s); }
                catch (Exception e) { LogCardFailed(_log, e, role.Id); }
            }
        if (shard.Shard != LoopShards.World) return;
        // A card of a role that went offline and is in no team is dropped: a later login takes a new one.
        foreach (long id in _cards.Keys)
            if (!_teamed.ContainsKey(id) && Session(id) == null) _cards.TryRemove(id, out _);
        // The world's view is stepped first; the refreshes are posted, so they run after every loop took its cards.
        foreach (var team in _teams.Values.ToList())
            _loop.PostRuntimeOnWorld(() => RunTeamAsync("team/refresh", [.. team.Members], team.Id, () => RefreshAsync(team),
                takeCards: false), "team refresh");
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Team card of {Role} failed")]
    private static partial void LogCardFailed(ILogger log, Exception e, long role);

    /// <summary>A member's card fields of its own loop, taken there; the world's team work reads only this.</summary>
    private sealed record MemberCard(int Job, int Level, long Scene, int Line, TeamMemberBattleInfo Battle, TeamMultiDungeonInfo? Dungeon);

    // Role id -> its last card (written by the role's loop, read by the world's); the roles in a team (read by every loop).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, MemberCard> _cards = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, IReadOnlyList<long>> _teamed = new();

    // The world loop owns Team.Members. Map loops need only membership (not slot order)
    // for damage statistics. Publish one shared, read-only snapshot per roster change.
    private void PublishMembers(Team team)
    {
        if (team.Members.Count == 0) return;
        var members = Array.AsReadOnly(team.Members.ToArray());
        foreach (long id in team.Members) _teamed[id] = members;
    }

    internal IReadOnlyList<long> PublishedMembers(long role) => _teamed.TryGetValue(role, out var members) ? members : [];

    /// <summary>Takes <paramref name="s"/>'s card on the loop that owns it.</summary>
    private void TakeCard(GameSession s)
    {
        if (s.Role is not { } role) return;
        var battle = new TeamMemberBattleInfo { Pos = new Vec3(), MaxHpValue = 1, MaxMpValue = 1 };
        var p = s.Progress;
        if (p != null)
        {
            _character.ReuseStatsInThisWork(s);
            var stats = _character.Stats(s);
            battle.MaxHpValue = Math.Max(1, stats[MaxHp]);
            battle.MaxMpValue = Math.Max(1, stats[MaxSp]);
            battle.HpPercent = (int)Math.Min(int.MaxValue, s.CurrentHp ?? battle.MaxHpValue);
            battle.MpPercent = (int)Math.Min(int.MaxValue, s.CurrentSp ?? battle.MaxMpValue);
            battle.Pos = new Vec3 { X = s.Position.X, Y = s.Position.Y, Z = s.Position.Z };
            battle.PlayerLifeStatus = s.Dead ? EPlayerLifeStatus.Dead : EPlayerLifeStatus.Alive;
        }
        _cards[role.Id] = new MemberCard(p?.Career ?? role.Career, p?.Level ?? role.Level, s.SceneEntry,
            s.InstanceId == 0 ? s.LineNumber : 1, battle, OwnDungeonInfo?.Invoke(s));
    }

    /// <summary>A request's own card is fresh: taken on its session's loop before the team work goes to the world's.</summary>
    private void TakeOwnCard(GameSession s)
    {
        if (_loop.Shards is not { } shards || shards.Current == shards.ShardOf(s)) TakeCard(s);
    }

    private async Task RefreshAsync(Team team)
    {
        if (!_teams.TryGetValue(team.Id, out var current) || !ReferenceEquals(team, current)) return;
        bool cardChanged = false;
        foreach (var m in team.Members.ToList())
        {
            var detail = Detail(team, m);
            var battle = detail.BattleInfo;
            var card = detail.Clone();
            card.BattleInfo = null;
            if (!card.Equals(team.LastCard.GetValueOrDefault(m)))
            {
                team.LastCard[m] = card;
                cardChanged = true;
                var update = new TeamMemberChangeResp { TeamId = team.Id };
                update.MemberList[m] = detail;
                // The owner also consumes its card for the dungeon Light of Bonds panel (verified LC_DAL_Team).
                await ToOthersAsync(team, 0, TeamMemberUpdate, update);
            }
            else if (!battle.Equals(team.LastBattle.GetValueOrDefault(m)))
            {
                await ToOthersAsync(team, m, TeamMemberBattleUpdate, new TeamMemberBattleInfoChangeRes { Guid = m, BattleInfo = battle });
            }
            team.LastBattle[m] = battle;
        }
        // A card carries a member's career and online state, which party-counting passives (Union) read.
        if (cardChanged) await NotifyRosterAsync([.. team.Members]);
    }

    // ---- shapes ----

    private TeamTotalDetailInfo All(Team team)
    {
        var all = new TeamTotalDetailInfo { Info = Base(team) };
        foreach (var m in team.Members) all.MemberList[m] = Detail(team, m);
        return all;
    }

    private static TeamDetailInfo Base(Team team)
    {
        var result = new TeamDetailInfo { Info = Simple(team) };
        result.FlagList[0] = new TeamFlagInfo(); // LC_DAL_Team indexes flagList unguarded.
        foreach (var (slot, flag) in team.Flags) result.FlagList[slot] = flag;
        foreach (var (role, expiry) in team.Applicants) result.ApplyerList[role] = expiry;
        return result;
    }

    private static TeamSimpleInfo Simple(Team team) => new()
    {
        TeamType = team.Type, TeamId = team.Id, TargetId = team.Target, TeamName = team.Name, TeamDesc = team.Description,
        MinBattlePoint = team.MinBattlePoint, AreaInfo = team.Area, PlayBookId = team.PlayBook,
        IsAutoAgree = team.AutoAgree, CreatTime = team.Created,
    };

    /// <summary>A member card; battleInfo.hpPercent / mpPercent carry the absolute HP / SP, pos is mandatory (§2.3).</summary>
    private TeamMemberDetailInfo Detail(Team team, long role)
    {
        var s = Session(role);
        if (s != null) team.Offline.Remove(role);
        var r = s?.Role ?? OfflineRole(team, role);
        // An online member's live fields are its loop's: the card it took there (stage E1.5).
        var card = s != null ? _cards.GetValueOrDefault(role) : null;
        var detail = new TeamMemberDetailInfo
        {
            Guid = role, Job = card?.Job ?? r?.Career ?? 1000, Level = card?.Level ?? r?.Level ?? 1, Name = r?.Name ?? "", Gender = r?.Sex ?? 1,
            GuildName = "", MapId = (int)(card?.Scene ?? r?.SceneEntry ?? 0),
            LineId = card?.Line ?? 1,
            Title = team.Leader == role ? TeamTitleType.Leader : team.ViceLeaders.Contains(role) ? TeamTitleType.ViceLeader : TeamTitleType.None,
            TeamIndex = team.Members.IndexOf(role),
            JoinTeamTime = team.Joined.GetValueOrDefault(role),
            OnlineState = s == null ? TeamMemberOnlineState.Offline : team.OnlineStates.GetValueOrDefault(role),
            ChatState = team.ChatStates.GetValueOrDefault(role), IsForbiddenChat = team.Muted.Contains(role), IsFollow = team.Following.Contains(role),
        };
        detail.BattleInfo = card?.Battle.Clone() ?? new TeamMemberBattleInfo { Pos = new Vec3(), MaxHpValue = 1, MaxMpValue = 1 };
        // The member's own fields as its card has them (its loop's state); the party bonds are worked out here.
        if (s != null && MultiDungeonInfo != null) detail.MultiDungeonBytes = MultiDungeonInfo(s, team.Members, card?.Dungeon).ToByteString();
        return detail;
    }

    /// <summary>An offline member's role row, read from the store once per absence.</summary>
    private Role? OfflineRole(Team team, long role)
    {
        if (!team.Offline.TryGetValue(role, out var r)) team.Offline[role] = r = _roles.Get(role);
        return r;
    }

    private static int Capacity(Team team) => team.Type == TeamType.Forty ? 40 : 5;

    private GameSession? Session(long role) => _sessions.ByRole(role);

    private async Task ToOthersAsync(Team team, long except, uint msgId, IMessage body)
    {
        foreach (var m in team.Members)
            if (m != except && Session(m) is { } other) await other.SendGameAsync(msgId, body);
    }
}
