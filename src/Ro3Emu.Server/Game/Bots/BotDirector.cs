using Google.Protobuf;
using Microsoft.Extensions.Options;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// Logs the realm's in-process players in at start (Ro3Emu:SoloWorld:Bots) and out at a stop. A bot is a GameSession on a
/// <see cref="BotChannel"/> that goes through the same handlers as a client: LOGIN_ROLE_SELECT, then SCENE_LOADED with a
/// view of 0 players. Registered after the core services, so it stops before the loop quiesces (the gates' drain never
/// sees bots).
/// </summary>
public sealed partial class BotDirector(IOptions<ServerOptions> options, AccountStore accounts, RoleStore roles, WorldData world,
    PublicLineManager lines, SessionRegistry sessions, GameMessageHandler messages, RoleSessionService roleSessions, GameLoop loop,
    BotServices services, SceneService scenes, ILogger<BotDirector> log) : IHostedService, IDisposable
{
    private BotBrain? _brain;

    /// <summary>A stop began: the brain takes no new decisions and pending path results are dropped.</summary>
    internal bool Stopping => _stopping.IsCancellationRequested;

    /// <summary>Bots logging in at once: the loop and the writer stay free for players while a realm fills.</summary>
    private const int LoginBatch = 20;
    /// <summary>Bots logging out at once at a stop.</summary>
    private const int LogoutBatch = 256;
    private static readonly TimeSpan StepWait = TimeSpan.FromSeconds(15), Poll = TimeSpan.FromMilliseconds(50);

    private readonly CancellationTokenSource _stopping = new();
    private readonly List<GameSession> _online = [];
    private Task _run = Task.CompletedTask;
    private BotTowns? _townsCache;
    private BotTowns _towns => _townsCache ??= new BotTowns(world, services.Data);

    /// <summary>Bots in the world now (read on the loop).</summary>
    internal IReadOnlyList<GameSession> Online => _online;

    /// <summary>Completes when every bot of this start tried its login.</summary>
    internal Task Started => _run;

    /// <summary>The farming fields of this realm (Ro3Emu:SoloWorld:Fields, else every hunting map of <see cref="BotFields"/>),
    /// known once the start has read them (on the loop, before the first bot logs in).</summary>
    internal IReadOnlySet<long> Fields => _fields;
    private readonly HashSet<long> _fields = [];

    /// <summary>The highest level that hunts and the highest monster level hunted (Ro3Emu:SoloWorld:FarmMaxLevel).</summary>
    internal int FarmMaxLevel => options.Value.SoloWorld.FarmMaxLevel;

    /// <summary>The idle brain while bots run (tests read its states).</summary>
    internal BotBrain? Brain => _brain;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.Value.SoloWorld.Bots <= 0) return Task.CompletedTask;
        _brain = new BotBrain(this, roleSessions, world, loop, accounts, messages, services, Fields, _towns);
        var brain = _brain;
        scenes.PlayerEntering.Subscribe(destination => WakeAsync(brain, destination.WorldScene));
        loop.Add(_brain);
        _run = Task.Run(() => RunAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task RunAsync(CancellationToken stop)
    {
        var solo = options.Value.SoloWorld;
        var roster = new BotRoster(accounts, roles, world, services.Data, log);
        // The hunting maps, the towns' places and their walks are read once, off the loop, before the bots log in.
        var catalogue = new BotFields(world, lines, services.Data);
        var fields = (solo.Fields is { } chosen ? catalogue.Of(chosen) : catalogue.All()).ToDictionary(f => f.Scene);
        await loop.InvokeAsync(() => { _fields.UnionWith(fields.Keys); return Task.CompletedTask; });
        var profiles = Enumerable.Range(0, solo.Bots).Select(index => BotProfiles.For(services.Data, index))
            .Select(p => (p.Level, Line: p.Career / BotPopulation.LineDivisor)).ToArray();
        var homes = new BotPopulation(world, lines).Homes(profiles, solo.Towns ?? SoloWorldOptions.DefaultTowns, [.. fields.Values],
            anyLevel: solo.Fields != null, solo.FieldShare, solo.FarmMaxLevel);
        int[] placed = [.. Enumerable.Range(0, homes.Length).Where(index => homes[index] != BotPopulation.Offline)];
        if (placed.Length == 0) { LogNoTowns(log); return; }
        foreach (long town in placed.Select(index => homes[index]).Distinct().Where(home => !fields.ContainsKey(home))) _towns.Build(town);
        int ready = 0;
        for (int first = 0; first < placed.Length && !stop.IsCancellationRequested; first += LoginBatch)
        {
            var batch = placed.Skip(first).Take(LoginBatch)
                .Select(index => JoinAsync(roster, index, homes[index], fields.GetValueOrDefault(homes[index]), stop));
            ready += (await Task.WhenAll(batch)).Count(joined => joined);
        }
        LogStarted(log, ready, placed.Length, solo.Bots - placed.Length);
    }

    private async Task<bool> JoinAsync(BotRoster roster, int index, long home, BotFields.Field? field, CancellationToken stop)
    {
        try
        {
            if (await roster.EnsureAsync(index, home, field) is not { } member) return false;
            return await LoginAsync(member, stop);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogJoinFailed(log, BotRoster.Account(index), e);
            return false;
        }
    }

    /// <summary>One bot through the client's own login: sign in, select the role, report its scene loaded.</summary>
    private async Task<bool> LoginAsync(BotRoster.Member member, CancellationToken stop)
    {
        var session = new GameSession(new BotChannel(), null!, loop.Time) { ViewLimit = 0 };
        bool joined = false;
        try
        {
            joined = await EnterAsync(session, member, stop);
            return joined;
        }
        finally
        {
            // A login cut short (a stop, a scene that never loaded, an error) must not leave a registered half-bot.
            if (!joined) await DiscardAsync(session);
        }
    }

    private async Task<bool> EnterAsync(GameSession session, BotRoster.Member member, CancellationToken stop)
    {
        var select = new AccountLoginSelectRoleReq { Account = member.Account, AreaId = 1, Id = member.RoleId };
        session.SetSlot(BotSeeder.Request, new BotSeeder.SeedRequest { Profile = member.Profile });
        // A bot logs in as a client does (GameGateServer): its messages go to the loop of its session, the other loops run on.
        await loop.InvokeSharedAsync(async () =>
        {
            await sessions.SignInAsync(session, member.Account, register: true);
            session.ClientAccount = member.Account;
            await messages.HandleAsync(session, MsgId.LoginRoleSelect, select.ToByteArray());
        });
        if (!await WaitAsync(session, () => session.Role != null && session.SceneLoading && session.Handoff != null, stop)) return false;
        await loop.InvokeSharedAsync(() =>
        {
            var loaded = new SceneLoadedReq { SceneId = session.SceneEntry, ViewMaxCount = 0, NameBoardMaxCount = 0 };
            return messages.HandleAsync(session, MsgId.SceneLoaded, loaded.ToByteArray());
        });
        // Handoff clears last, after the Loaded hooks (the wardrobe among them): the login has written all it writes.
        if (!await WaitAsync(session, () => session.Role != null && !session.SceneLoading && session.Handoff == null, stop)) return false;
        await loop.InvokeSharedAsync(() => loop.OnSessionAsync(session, _ => WearAsync(session, member.Hair)));
        // Exclusive: the roster every loop's bot pass reads changes here.
        await loop.InvokeAsync(() =>
        {
            _online.Add(session);
            accounts.MarkBotSteady(member.RoleId); // steady first: a bot rousing on an awake map is marked awake
            using (loop.EnterSession(session)) _brain?.Joined(session); // the bot's mind is its map loop's
            return Task.CompletedTask;
        });
        return true;
    }

    /// <summary>
    /// A bot made before it got its own hair still wears the server's first default: it changes it once, through the
    /// client's own wardrobe request (31183 with everything it wears), during its login, so the write is not a
    /// sleeping bot's. Later starts find the hair worn and send nothing.
    /// </summary>
    private Task WearAsync(GameSession session, int hair)
    {
        if (hair == 0 || session.Profile.Wardrobe is not { } wardrobe || session.Role is not { } role) return Task.CompletedTask;
        int[] defaults = BotLooks.DefaultHairs(services.Data, role.Sex);
        if (defaults.Length == 0 || !wardrobe.CurUseAppearances.TryGetValue(RoleProto.HairSlot, out int worn)
            || worn != defaults[0] || worn == hair) return Task.CompletedTask;
        var wear = new WardRobeUseAppearanceReq();
        wear.AppearanceIds.Add(wardrobe.CurUseAppearances.Where(slot => slot.Key != RoleProto.HairSlot && slot.Value != 0).Select(slot => slot.Value));
        wear.AppearanceIds.Add(hair);
        return messages.HandleAsync(session, WardrobeService.Use, wear.ToByteArray());
    }

    private async Task DiscardAsync(GameSession session)
    {
        try { await LogoutAsync(session); }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException) { } // the loop already stopped
    }

    /// <summary>Waits until <paramref name="done"/> holds, reading it on the loop where the session changes.</summary>
    private async Task<bool> WaitAsync(GameSession session, Func<bool> done, CancellationToken stop)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (System.Diagnostics.Stopwatch.GetElapsedTime(started) < StepWait && !stop.IsCancellationRequested)
        {
            bool holds = false;
            await loop.InvokeSharedAsync(() => loop.OnSessionAsync(session, _ => { holds = done(); return Task.CompletedTask; }));
            if (holds) return true;
            await Task.Delay(Poll, stop);
        }
        return false;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        if (_brain != null) loop.Remove(_brain);
        try { await _run.WaitAsync(cancellationToken); } catch (OperationCanceledException) { }
        GameSession[] online = await loop.InvokeAsync(() => Task.FromResult(_online.ToArray()));
        for (int first = 0; first < online.Length; first += LogoutBatch)
            await Task.WhenAll(online.Skip(first).Take(LogoutBatch).Select(LogoutAsync));
        LogStopped(log, online.Length);
    }

    public void Dispose() => _stopping.Dispose();

    /// <summary>A failed wake must not fail the player's entry: the bots then wake on their next decision. The wake runs
    /// on the map's loop (the entering player may still be on another): its awake state and bots are that loop's.</summary>
    private async Task WakeAsync(BotBrain brain, long worldScene)
    {
        try { await loop.OnMapAsync(worldScene, () => brain.WakeAsync(worldScene)); }
        catch (Exception e) when (e is not OperationCanceledException) { LogWakeFailed(log, worldScene, e); }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Solo world: waking the bots of scene {Scene} failed")]
    private static partial void LogWakeFailed(ILogger logger, long scene, Exception error);

    /// <summary>The same leave as a client's disconnect (world, line, friends, chat...); bots persist nothing in it.</summary>
    private Task LogoutAsync(GameSession session) => loop.InvokeAsync(async () =>
    {
        long? role = session.Role?.Id; // the handover clears session.Role
        try { await roleSessions.OnDisconnectedAsync(session); }
        catch (Exception e) { LogLeaveFailed(log, session.Account ?? "", e); }
        finally
        {
            sessions.Unregister(session);
            _online.Remove(session);
            if (role is { } id) accounts.ForgetBot(id);
        }
    });

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Solo world: {Ready} of {Placed} placed bots in the world ({Offline} offline: every map that suits them is full)")]
    private static partial void LogStarted(ILogger logger, int ready, int placed, int offline);
    [LoggerMessage(Level = LogLevel.Information, Message = "Solo world: {Count} bots logged out")]
    private static partial void LogStopped(ILogger logger, int count);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Solo world: none of Ro3Emu:SoloWorld:Towns has a born point; no bots")]
    private static partial void LogNoTowns(ILogger logger);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Solo world: bot {Account} could not join")]
    private static partial void LogJoinFailed(ILogger logger, string account, Exception error);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Solo world: bot {Account} did not leave cleanly")]
    private static partial void LogLeaveFailed(ILogger logger, string account, Exception error);
}
