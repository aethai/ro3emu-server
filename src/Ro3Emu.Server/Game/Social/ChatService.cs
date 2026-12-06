using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using Romsg;
using Tencent.IM;
using Microsoft.Extensions.Options;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Player chat. The client's chat is Tencent IM only; the patched client (Ro3Emu.ClientHooks
/// ServerImAdapter) tunnels the Tencent.IM protobuf commands through game messages 77010 (up) / 77011 (down),
/// frame = uint32 LE cmd ‖ int32 LE errorCode ‖ body. Groups are the client's opaque conversation ids
/// ("4_&lt;sceneId&gt;" map chat, "@TGS#_1_&lt;cluster&gt;" world, ...), joined through romsg 77002; whispers address
/// a role id.
/// </summary>
public sealed partial class ChatService
{
    private readonly GmCommands _gm;
    private readonly FeedbackService _feedback;
    private readonly GuildStore _guilds;
    private readonly FriendStore _friends;
    private readonly CharacterService _character;
    private readonly GameData _data;
    private readonly SessionRegistry _sessions;
    private readonly IOptions<ServerOptions> _options;
    private readonly ChatFloodGuard _flood;
    private readonly ILogger<ChatService> _log;
    private readonly CheatMonitor _cheats;
    private readonly TimeProvider _clock;

    public ChatService(GmCommands gm, FeedbackService feedback, GuildStore guilds, FriendStore friends, CharacterService character,
        GameData data, SessionRegistry sessions, IOptions<ServerOptions> options, ChatFloodGuard flood, ILogger<ChatService> log,
        CheatMonitor cheats, TimeProvider clock)
    {
        this._cheats = cheats;
        this._clock = clock;
        this._nextMessageId = clock.GetUtcNow().ToUnixTimeMilliseconds();
        this._gm = gm; this._feedback = feedback; this._guilds = guilds; this._friends = friends; this._character = character; this._data = data;
        this._sessions = sessions; this._options = options; this._flood = flood; this._log = log;
        character.RegisterItemAction(SoundTransmissionAction, UseHornAsync, takesParam: true);
        _cooldownCommand = CooldownCommand(data, options.Value.ChatCooldowns);
    }

    private readonly string? _cooldownCommand;

    /// <summary>
    /// The 77012 line that gives the client hook (Ro3Emu.ClientHooks.ChatCooldown) the server's channel cooldowns:
    /// "chatcd 2=0,3=1", or null when Ro3Emu:ChatCooldowns is empty (the client's own). A channel that is not a
    /// ChatChannelConfig _iID stops the start.
    /// </summary>
    internal static string? CooldownCommand(GameData data, IReadOnlyDictionary<int, int> cooldowns)
    {
        if (cooldowns.Count == 0) return null;
        foreach (int channel in cooldowns.Keys)
        {
            if (Data.Config.ChatChannelConfig.Get(data, channel) == null)
                throw new InvalidOperationException($"Ro3Emu:ChatCooldowns: {channel} is not a ChatChannelConfig channel (_iID).");
        }
        return "chatcd " + string.Join(",", cooldowns.OrderBy(c => c.Key)
            .Select(c => c.Key.ToString(CultureInfo.InvariantCulture) + "=" + c.Value.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>Bug reports: "/bug" lines here and the client hook's message (GameMessageHandler routes it through this).</summary>
    public FeedbackService Feedback => _feedback;

    /// <summary>Player chat commands ("/pass week"): the first word, any case, and the rest of the line. Never shown to others.</summary>
    public Dictionary<string, Func<GameSession, string, Task>> PlayerCommands { get; } = new(StringComparer.OrdinalIgnoreCase);

    public const uint ImUserSig = 77001;
    public const uint JoinChannel = 77002;
    public const uint TunnelUp = 77010;
    public const uint TunnelDown = 77011;
    public const uint FunctionOpenSync = 5056;

    /// <summary>LauncherConfig im_app_id of this build (the client-side check is patched out anyway).</summary>
    private const int SdkAppId = 20047690;

    /// <summary>FunctionConfig ids of the chat channels 1..11 (ChatChannelConfig _iType = 2400 + channel).</summary>
    private static readonly long[] ChatFunctions = [.. Enumerable.Range(2401, 11).Select(i => (long)i)];

    /// <summary>
    /// Character UI (enum_FunctionType): 26 Bag with 2601-2603 (2603 EquipInfo = the equipment window), 15 Card with
    /// 1501-1504, 28 Emblem, 29 Totem, 22 PlayerInfo with 2201-2203 (attributes, add points), 11 SetMenu, 14 Title,
    /// 21 Achievements, 32 Wardrobe with 3201-3210, 45 Friend with 4501-4505, 57 Map, 97 Menu.
    /// </summary>
    private static readonly long[] BagFunctions =
    [
        26, 2601, 2602, 2603, 15, 1501, 1502, 1503, 1504, 28, 29, 22, 2201, 2202, 2203, 11, 14, 21,
        32, .. Enumerable.Range(3201, 10).Select(i => (long)i), 45, 4501, 4502, 4503, 4504, 4505, 57, 97,
    ];

    private enum Cmd : uint
    {
        JoinChannel = 0, QuitChannel = 1, GetJoinedChannel = 2, SendText = 3, NotifyNewText = 4,
        StartRecordAudio = 5, StopRecordAndSendAudio = 6, CancelRecordAudio = 7, PlayAudio = 8, StopAudio = 9, NotifyNewAudio = 10,
        GetHistory = 11, DeleteHistory = 12,
    }

    private const uint ChatTypePrivate = 1;

    private readonly object _sync = new();
    private readonly Dictionary<string, HashSet<GameSession>> _groups = [];
    private readonly Dictionary<long, GameSession> _online = [];
    private long _nextMessageId;

    /// <summary>
    /// Server-origin recruitment uses the client's channel-8 Tencent text push. The special
    /// extra-param template 100/101 and nested JSON data are parsed by LC_ChatMessageHandler.lua:802-849;
    /// channel ids are P + "8_" + cluster_id. No IM SendText ACK is emitted.
    /// </summary>
    public async Task PublishRecruitmentAsync(GameSession sender, string content, long guildId = 0,
        bool preCreate = false, int helperCount = 0)
    {
        List<(string Id, GameSession[] Recipients)> channels;
        lock (_sync)
            channels = [.. _groups.Where(x => x.Key.StartsWith("8_", StringComparison.Ordinal)
                    || x.Key.StartsWith("@TGS#_8_", StringComparison.Ordinal))
                .Select(x => (x.Key, x.Value.ToArray()))];
        string extra = guildId == 0 ? "" : JsonSerializer.Serialize(new
        {
            templateId = preCreate ? 100 : 101,
            commonData = preCreate
                ? JsonSerializer.Serialize(new { guildId, helperCount })
                : JsonSerializer.Serialize(new { guildId, playerId = sender.Role!.Id.ToString() }),
        });
        foreach (var (id, recipients) in channels)
        {
            var message = new TextChatMessage
            {
                MessageId = Interlocked.Increment(ref _nextMessageId).ToString(),
                SenderId = sender.Role!.Id.ToString(), ReceiveId = id,
                SendTime = (ulong)_clock.GetUtcNow().ToUnixTimeSeconds(),
                Content = content, ExtraParam = extra,
            };
            Remember(message);
            var push = new NotifyNewTextChatMessage { Msg = message };
            foreach (var to in recipients)
            {
                try { await DownAsync(to, Cmd.NotifyNewText, push); }
                catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or ObjectDisposedException) { }
            }
        }
    }

    /// <summary>After role select: open the chat functions (else every channel is inactive) and register for whispers.</summary>
    public async Task OnRoleEnteredAsync(GameSession session)
    {
        lock (_sync) _online[session.Role!.Id] = session;
        // Functions (chat channels included) are opened by FunctionService; the server's channel cooldowns, if any, go here.
        if (_cooldownCommand != null)
            await session.SendGameRawAsync(GmCommands.ClientDiagnosticsMsg, System.Text.Encoding.UTF8.GetBytes(_cooldownCommand));
    }

    /// <summary>Seven-day private chat lines (<see cref="PrivateChatStore"/>); set at startup, null in bare test hosts.</summary>
    public PrivateChatStore? PrivateChats { get; set; }

    private async Task HandOverMissedAsync(GameSession session, long friendId)
    {
        if (PrivateChats == null || session.Role is not { } role) return;
        foreach (var message in PrivateChats.Undelivered(role.Id, friendId))
        {
            // Marked before the push: a second history request while this one awaits must not hand it over again.
            PrivateChats.MarkDelivered(role.Id, message.MessageId);
            await DownAsync(session, Cmd.NotifyNewText, new NotifyNewTextChatMessage { Msg = message });
        }
    }

    public void OnRoleLeft(GameSession session)
    {
        lock (_sync)
        {
            if (session.Role != null && _online.TryGetValue(session.Role.Id, out var s) && s == session) _online.Remove(session.Role.Id);
            foreach (var group in session.Social.ChatGroups) if (_groups.TryGetValue(group, out var members)) members.Remove(session);
            session.Social.ChatGroups.Clear();
        }
    }

    public Task UserSigAsync(GameSession session) =>
        session.SendGameAsync(ImUserSig, new IMSDKUserSigRsp
        {
            Result = 0,
            UserSig = "ro3emu",
            SdkAppID = SdkAppId,
            ExpireTime = _clock.GetUtcNow().AddDays(1).ToUnixTimeSeconds(),
        });

    /// <summary>
    /// Join, then replay the group's recent lines as ordinary pushes (the client's history request must stay empty:
    /// a non-empty text list without an audio list breaks its Lua).
    /// </summary>
    public async Task JoinAsync(GameSession session, JoinChatChannelReq req)
    {
        if (!GuildAllowed(session, req.GroupId))
        {
            int refusal = req.GroupId.StartsWith(TavernPrefix, StringComparison.Ordinal) ? ErrorCodes.TavernNotInRoom : ErrorCodes.NotInGuild;
            await session.SendGameAsync(JoinChannel, new JoinChatChannelRsp { Result = refusal, Req = req });
            return;
        }
        bool newlyJoined = Join(session, req.GroupId);
        await session.SendGameAsync(JoinChannel, new JoinChatChannelRsp { Result = 0, Req = req });
        // Repeated subscriptions still need their ACK, but replaying history would duplicate
        // lines already delivered to this session. Leaving/rejoining starts a fresh subscription.
        if (!newlyJoined) return;
        List<TextChatMessage> recent;
        lock (_sync) recent = _recent.TryGetValue(HistoryKey(req.GroupId, session), out var lines) ? [.. lines] : [];
        long runtime = session.WorldScene, generation = session.SceneGeneration;
        foreach (var line in recent)
        {
            if (MapChannel(req.GroupId) && (session.SceneLoading || session.Handoff != null
                || session.WorldScene != runtime || session.SceneGeneration != generation)) break;
            await DownAsync(session, Cmd.NotifyNewText, new NotifyNewTextChatMessage { Msg = line });
        }
    }

    private const int RecentLines = 20;
    private static bool GuildChannel(string group) => group.StartsWith("2_", StringComparison.Ordinal);

    private bool GuildAllowed(GameSession session, string group)
    {
        if (group.StartsWith(TavernPrefix, StringComparison.Ordinal))
            return long.TryParse(group.AsSpan(TavernPrefix.Length), out long room) && room > 0 && group == TavernPrefix + room
                && session.Role != null && TavernMember?.Invoke(session.Role.Id, room) == true;
        if (group.StartsWith("5_", StringComparison.Ordinal))
            return long.TryParse(group.AsSpan(2), out long groupId) && groupId > 0 && group == $"5_{groupId}"
                && session.Role != null && _friends.Group(groupId.ToString()) is { } chatGroup
                && chatGroup.Members.Any(m => m.Role == session.Role.Id);
        if (TeamChannelId(group) is { } teamId) return session.Role != null && TeamChannelAllowed?.Invoke(session, teamId) != false;
        if (!GuildChannel(group)) return true;
        // Canonical spelling is required so leaving 2_<id> always removes the exact joined group.
        return long.TryParse(group.AsSpan(2), out long guildId) && guildId > 0
            && group == $"2_{guildId}" && session.Role != null && _guilds.ForRole(session.Role.Id)?.Id == guildId;
    }

    /// <summary>
    /// Why a chat line is refused before it is looked at, or null: longer than AntiCheatOptions.ChatMaxLength (its text or
    /// extra parameter), or over the session's AntiCheatOptions.ChatLines budget (a GM's commands excepted). The client's own
    /// input field is far shorter and nobody types that fast (inferred). It is the hard per-session cap, checked first and
    /// counted by CheatMonitor; a line it refuses never reaches the operator's flood policy (FloodRefusedAsync, Ro3Emu:ChatFlood,
    /// with its mute), which is stricter when on and so decides first for ordinary spam.
    /// </summary>
    private string? ChatRefusal(GameSession sender, SendTextChatMessageRequest req)
    {
        var limits = _options.Value.AntiCheat;
        if (req.Content.Length > limits.ChatMaxLength || req.ExtraParam.Length > limits.ChatMaxLength * 8)
            return $"line of {req.Content.Length} characters (extra {req.ExtraParam.Length}) to {req.ReceiveId}";
        if (_gm.IsCommand(req.Content) && _gm.Allowed(sender)) return null; // a GM's command lines are not chat
        sender.ChatLines ??= RateBucket.Parse(limits.ChatLines) ?? new RateBucket(1, 10);
        long now = (long)(_clock.GetTimestamp() / (_clock.TimestampFrequency / 1000.0));
        return sender.ChatLines.TryTake(now) ? null : $"line to {req.ReceiveId} over the chat rate";
    }

    /// <summary>
    /// Set by TeamService: whether the session may use team channel <c>3_&lt;teamId&gt;</c> (LC_ChatHelper builds it from the
    /// prefix, "3_" and the party's or the Survivor team's id). Unset, every team channel is open as before.
    /// </summary>
    public Func<GameSession, long, bool>? TeamChannelAllowed { get; set; }

    private static long? TeamChannelId(string group)
    {
        string rest = group.StartsWith("@TGS#_3_", StringComparison.Ordinal) ? group[8..]
            : group.StartsWith("3_", StringComparison.Ordinal) ? group[2..] : "";
        return long.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id.ToString(CultureInfo.InvariantCulture) == rest
            ? id : null;
    }

    public void GuildMembershipChanged(GameSession session, long formerGuildId) => Leave(session, $"2_{formerGuildId}");

    /// <summary>A Tavern room's chat is public channel 10, group "10_&lt;guid&gt;" (LC_ChatHelper, ChatChannelType
    /// EChannelBarRoom); only the room's members may join it or write there (TavernService).</summary>
    public const string TavernPrefix = "10_";

    /// <summary>Whether role may use Tavern room guid's channel; set by TavernService.</summary>
    public Func<long, long, bool>? TavernMember { get; set; }

    /// <summary>A member left (or was removed from) a Tavern room: its subscription goes before the next line.</summary>
    public void TavernLeft(GameSession session, long room) => Leave(session, TavernPrefix + room);

    /// <summary>A Tavern room closed: its channel and the lines kept for late joiners go with it.</summary>
    public void TavernClosed(long room)
    {
        string group = TavernPrefix + room;
        lock (_sync)
        {
            _recent.Remove((group, 0));
            if (_groups.Remove(group, out var members))
                foreach (var member in members) member.Social.ChatGroups.Remove(group);
        }
    }

    /// <summary>Friend group removal revokes an already joined IM channel before the next message.</summary>
    public void FriendMembershipChanged(GameSession session, string formerGroupId) => Leave(session, $"5_{formerGroupId}");
    private readonly Dictionary<(string Group, long Runtime), Queue<TextChatMessage>> _recent = [];

    // LC_ChatHelper:5194-5225 uses runtime scene id, optionally with Tencent's prefix.
    // Scope legacy/shared channel spellings too; membership is never permission to listen across lines.
    private static bool MapChannel(string group) => group.StartsWith("4_", StringComparison.Ordinal)
        || group.StartsWith("@TGS#_4_", StringComparison.Ordinal);
    private static (string Group, long Runtime) HistoryKey(string group, GameSession session) =>
        (group, MapChannel(group) ? session.WorldScene : 0);

    public Task RetireLineAsync(Maps.RuntimeMapKey map)
    {
        ForgetMap(map.WorldScene);
        return Task.CompletedTask;
    }

    /// <summary>A map's channel and its history go with the map (a retired line, a closed private room: a dungeon's map
    /// chat stayed for good before).</summary>
    public void ForgetMap(long worldScene)
    {
        lock (_sync)
        {
            foreach (var key in _recent.Keys.Where(k => k.Runtime == worldScene).ToArray()) _recent.Remove(key);
            foreach (string group in new[] { $"4_{worldScene}", $"@TGS#_4_{worldScene}" })
                if (_groups.Remove(group, out var members))
                    foreach (var member in members) member.Social.ChatGroups.Remove(group);
        }
    }

    private void Remember(TextChatMessage message, GameSession? sender = null)
    {
        lock (_sync)
        {
            var key = sender == null ? (message.ReceiveId, 0L) : HistoryKey(message.ReceiveId, sender);
            if (!_recent.TryGetValue(key, out var lines)) _recent[key] = lines = new();
            lines.Enqueue(message);
            while (lines.Count > RecentLines) lines.Dequeue();
        }
    }

    internal static bool IsEventOwnerRequest(uint message, ReadOnlyMemory<byte> frame)
    {
        if (message != TunnelUp || frame.Length < 8 ||
            BinaryPrimitives.ReadUInt32LittleEndian(frame.Span) != (uint)Cmd.SendText) return false;
        try { return GmCommands.IsEventOwnerCommand(SendTextChatMessageRequest.Parser.ParseFrom(frame.Span[8..]).Content.Trim()); }
        catch (InvalidProtocolBufferException) { return false; }
    }

    public async Task TunnelAsync(GameSession session, ReadOnlyMemory<byte> frame)
    {
        if (frame.Length < 8 || session.Role == null) return;
        var cmd = (Cmd)BinaryPrimitives.ReadUInt32LittleEndian(frame.Span);
        var body = frame[8..];
        switch (cmd)
        {
            case Cmd.QuitChannel:
                var quit = QuitChannelRequest.Parser.ParseFrom(body.Span);
                Leave(session, quit.ChannelId);
                await DownAsync(session, cmd, new QuitChannelResponse { ChatResult = true, ChannelId = quit.ChannelId });
                break;

            case Cmd.GetJoinedChannel:
                var joined = new GetJoinedChannelResponse { ChatResult = true };
                lock (_sync) joined.ChannelList.AddRange(session.Social.ChatGroups);
                await DownAsync(session, cmd, joined);
                break;

            case Cmd.SendText:
                await SendTextAsync(session, SendTextChatMessageRequest.Parser.ParseFrom(body.Span));
                break;

            case Cmd.GetHistory:
                // Answered with both lists absent: NW_GameServerHandler decodes with no_decode_default_array, so a reply
                // with text lines and no audio list makes LC_DAL_Chat.OnGetHistoryMessageResponse index pairs(nil).
                var history = GetHistoryMessageRequest.Parser.ParseFrom(body.Span);
                await DownAsync(session, cmd, new GetHistoryMessageResponse { ChatResult = true, TargetId = history.TargetId, ChatType = history.ChatType });
                // LC_FriendHelper.GetAllFriendChatHistory asks this for every friend once the friends load: whispers that
                // friend sent while this role was offline (a gift card included) arrive now as new private lines, once.
                if (history.ChatType == ChatTypePrivate && long.TryParse(history.TargetId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long friendId))
                    await HandOverMissedAsync(session, friendId);
                break;

            case Cmd.DeleteHistory:
                var delete = DeleteHistoryMessageRequest.Parser.ParseFrom(body.Span);
                await DownAsync(session, cmd, new DeleteHistoryMessageResponse { ChatResult = true, ChatType = delete.ChatType });
                break;

            case Cmd.StartRecordAudio or Cmd.StopRecordAndSendAudio or Cmd.CancelRecordAudio or Cmd.PlayAudio or Cmd.StopAudio:
                await LegacyVoiceAsync(session, cmd);
                break;

            default:
                // Join via IM (unused), translation...: chat_result false (field absent = false).
                _log.LogDebug("chat cmd {Cmd} from {Name} refused", (uint)cmd, session.Role.Name);
                await DownRawAsync(session, (uint)cmd, 0, []);
                break;
        }
    }

    /// <summary>
    /// Who a line (text or voice) to this channel or whisper reaches, the sender included; null when the sender may not
    /// use the channel. A whisper reaches its online target, a map channel the members in the sender's scene, a friend
    /// group (5_) and a team channel only their members.
    /// </summary>
    private List<GameSession>? Recipients(GameSession sender, string receiveId, uint chatType)
    {
        List<GameSession> recipients;
        lock (_sync)
        {
            if (chatType == ChatTypePrivate)
            {
                recipients = [sender];
                if (long.TryParse(receiveId, out long target) && _online.TryGetValue(target, out var to) && to != sender) recipients.Add(to);
                return recipients;
            }
            recipients = _groups.TryGetValue(receiveId, out var members) ? [.. members] : [];
            if (MapChannel(receiveId))
                recipients = [.. recipients.Where(p => !p.SceneLoading && p.WorldScene == sender.WorldScene)];
            if (!recipients.Contains(sender)) recipients.Add(sender);
        }
        if (receiveId.StartsWith("5_", StringComparison.Ordinal))
        {
            if (!GuildAllowed(sender, receiveId)) return null;
            recipients = [.. recipients.Where(p => GuildAllowed(p, receiveId))];
        }
        if (TeamChannelId(receiveId) != null)
            recipients = [.. recipients.Where(p => p == sender || GuildAllowed(p, receiveId))];
        return recipients;
    }

    /// <summary>A line delivered on a group channel, with the ChatChannelType its id starts with ("2_guild"; quest
    /// target 103020, TaskService.MiscTargets.cs).</summary>
    public SyncHook<GameSession, int> TextSent { get; } = new("ChatService.TextSent");

    private async Task SendTextAsync(GameSession sender, SendTextChatMessageRequest req)
    {
        if (ChatRefusal(sender, req) is { } refusal)
        {
            _cheats.Refused(sender, CheatMonitor.Chat, refusal);
            await DownAsync(sender, Cmd.SendText, new SendTextChatMessageResponse { ChatResult = false });
            return;
        }
        if (!GuildAllowed(sender, req.ReceiveId))
        {
            await DownAsync(sender, Cmd.SendText, new SendTextChatMessageResponse { ChatResult = false });
            return;
        }
        var message = new TextChatMessage
        {
            MessageId = Interlocked.Increment(ref _nextMessageId).ToString(),
            SenderId = sender.Role!.Id.ToString(),
            ReceiveId = req.ReceiveId,
            SendTime = (ulong)_clock.GetUtcNow().ToUnixTimeSeconds(),
            Content = req.Content,
            ExtraParam = req.ExtraParam,
        };

        if (FeedbackService.TryParseChatCommand(req.Content, out var report))
        {
            // Bug report: acknowledged like a GM line and shown to nobody; the answer comes on the marquee.
            await DownAsync(sender, Cmd.SendText, new SendTextChatMessageResponse { ChatResult = true, Msg = message });
            await _feedback.SubmitAsync(sender, report, "chat");
            return;
        }

        if (PlayerCommand(req.Content) is var (command, args))
        {
            await DownAsync(sender, Cmd.SendText, new SendTextChatMessageResponse { ChatResult = true, Msg = message });
            await command(sender, args);
            return;
        }

        if (_gm.IsCommand(req.Content))
        {
            // GM command: acknowledge the send (the client waits for it) but show the line to nobody.
            await DownAsync(sender, Cmd.SendText, new SendTextChatMessageResponse { ChatResult = true, Msg = message });
            await _gm.RunAsync(sender, req.Content.Trim());
            return;
        }

        if (await FloodRefusedAsync(sender, req)) return;

        bool local = req.ChatType != ChatTypePrivate && MapChannel(req.ReceiveId);
        long runtime = sender.WorldScene, generation = sender.SceneGeneration;
        if (local && (sender.SceneLoading || sender.Handoff != null) || Recipients(sender, req.ReceiveId, req.ChatType) is not { } recipients)
        {
            await DownAsync(sender, Cmd.SendText, new SendTextChatMessageResponse { ChatResult = false });
            return;
        }
        if (req.ChatType != ChatTypePrivate) Remember(message, sender);
        else if (long.TryParse(req.ReceiveId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long whisperTarget) && whisperTarget != sender.Role.Id)
            PrivateChats?.Add(message, sender.Role.Id, whisperTarget, delivered: recipients.Count > 1);
        _log.LogInformation("Chat {Name} -> {Target} ({Count} recipient(s)): {Text}", sender.Role.Name, req.ReceiveId, recipients.Count, req.Content);

        await DownAsync(sender, Cmd.SendText, new SendTextChatMessageResponse { ChatResult = true, Msg = message });
        if (req.ChatType != ChatTypePrivate && int.TryParse(req.ReceiveId.AsSpan(0, Math.Max(0, req.ReceiveId.IndexOf('_'))),
            NumberStyles.None, CultureInfo.InvariantCulture, out int channel))
            foreach (var handler in TextSent.Handlers) handler(sender, channel);
        // Every recipient gets the push, the sender included: the send response alone does not add the line.
        var push = new NotifyNewTextChatMessage { Msg = message };
        foreach (var to in recipients)
        {
            // Sends yield; neither a moved recipient nor a superseded sender may leak an old line's push.
            if (local && (sender.SceneGeneration != generation || sender.Handoff != null
                || to.SceneLoading || to.Handoff != null || to.WorldScene != runtime)) continue;
            try { await DownAsync(to, Cmd.NotifyNewText, push); }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// 42034 recruitment: publish the client's special chat element on every joined recruit channel.
    /// LC_ChatMessageHandler.lua:780-803 decodes extra_param.templateId=1 and commonData with teamId/senderRoleId;
    /// LC_DAL_Team.lua:3191-3282 subsequently resolves the link through PartyService.getParty.
    /// </summary>
    private (Func<GameSession, string, Task> Run, string Args)? PlayerCommand(string? content)
    {
        var line = (content ?? "").TrimStart();
        if (!line.StartsWith('/')) return null;
        int space = line.IndexOfAny([' ', '	']);
        string word = space < 0 ? line : line[..space];
        return PlayerCommands.TryGetValue(word, out var run) ? (run, space < 0 ? "" : line[(space + 1)..].Trim()) : null;
    }

    public async Task PublishTeamRecruitmentAsync(GameSession sender, string content, long teamId, int current,
        int capacity, IReadOnlyList<int> jobs)
    {
        var extra = JsonSerializer.Serialize(new
        {
            templateId = 1,
            commonData = JsonSerializer.Serialize(new
            {
                teamId = teamId.ToString(), senderRoleId = sender.Role!.Id.ToString(), descriptions = content,
                currNum = current, maxNum = capacity, teamMember = jobs,
            }),
        });
        List<(string Id, GameSession[] Members)> channels;
        lock (_sync)
            channels = [.. _groups
                .Where(p => p.Key.StartsWith("@TGS#_8_", StringComparison.Ordinal) || p.Key.StartsWith("8_", StringComparison.Ordinal))
                .Select(p => (p.Key, p.Value.ToArray()))];
        foreach (var (id, recipients) in channels)
        {
            var message = new TextChatMessage
            {
                MessageId = Interlocked.Increment(ref _nextMessageId).ToString(), SenderId = sender.Role.Id.ToString(),
                ReceiveId = id, SendTime = (ulong)_clock.GetUtcNow().ToUnixTimeSeconds(),
                Content = content, ExtraParam = extra,
            };
            Remember(message);
            foreach (var target in recipients)
                try { await DownAsync(target, Cmd.NotifyNewText, new NotifyNewTextChatMessage { Msg = message }); }
                catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// The Guild League elite team card in the guild channel "2_&lt;guild&gt;": extra_param templateId 102 GuildTeam with
    /// commonData guildId/teamId/playerId (LC_ChatMessageHandler.lua:850-870; the client shows text 170138 and the
    /// LC_LinkHelper GuildTeam link, whose tap sends 42014 for teamId).
    /// </summary>
    public async Task PublishGuildTeamAsync(GameSession sender, long guildId, long teamId, string content)
    {
        string group = $"2_{guildId}";
        GameSession[] recipients;
        lock (_sync) recipients = _groups.TryGetValue(group, out var members) ? [.. members] : [];
        var message = new TextChatMessage
        {
            MessageId = Interlocked.Increment(ref _nextMessageId).ToString(), SenderId = sender.Role!.Id.ToString(),
            ReceiveId = group, SendTime = (ulong)_clock.GetUtcNow().ToUnixTimeSeconds(), Content = content,
            ExtraParam = JsonSerializer.Serialize(new
            {
                templateId = 102,
                commonData = JsonSerializer.Serialize(new { guildId, teamId = teamId.ToString(), playerId = sender.Role.Id.ToString() }),
            }),
        };
        Remember(message);
        foreach (var to in recipients.Where(r => GuildAllowed(r, group)))
            try { await DownAsync(to, Cmd.NotifyNewText, new NotifyNewTextChatMessage { Msg = message }); }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or ObjectDisposedException) { }
    }

    private bool Join(GameSession session, string group)
    {
        lock (_sync)
        {
            if (!_groups.TryGetValue(group, out var members)) _groups[group] = members = [];
            bool added = members.Add(session);
            session.Social.ChatGroups.Add(group);
            return added;
        }
    }

    private void Leave(GameSession session, string group)
    {
        lock (_sync)
        {
            if (_groups.TryGetValue(group, out var members)) members.Remove(session);
            session.Social.ChatGroups.Remove(group);
        }
    }

    private Task DownAsync(GameSession session, Cmd cmd, IMessage body) => DownRawAsync(session, (uint)cmd, 0, body.ToByteArray());

    private static Task DownRawAsync(GameSession session, uint cmd, int error, byte[] body)
    {
        var frame = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, cmd);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), error);
        body.CopyTo(frame, 8);
        return session.SendGameRawAsync(TunnelDown, frame);
    }
}
