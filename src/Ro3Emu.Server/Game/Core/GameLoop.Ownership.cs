using System.Runtime.CompilerServices;
using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Server.Game;

public sealed partial class GameLoop
{
    /// <summary>
    /// Unconverted multi-owner timer families take the explicit conservative realm scope. Only the world's loop may
    /// hold Realm after the split (E-design §3), so legacy work runs there whichever loop queues it (stage E1.5, Q167).
    /// </summary>
    public void PostLegacy(Func<Task> work, [CallerMemberName] string origin = "legacy", [CallerFilePath] string file = "")
    {
        origin = LegacyOrigin(file, origin);
        PostCore(() => RunLegacyAsync(origin, work), bind: false, origin);
    }

    public void ScheduleLegacy(TimeSpan delay, Func<Task> work, [CallerMemberName] string origin = "legacy", [CallerFilePath] string file = "")
    {
        origin = LegacyOrigin(file, origin);
        ScheduleCore(delay, () => RunLegacyAsync(origin, work), bind: false);
    }

    /// <summary>The caller's file with its member or name ("DungeonMatchService.Tick"): many services have a Tick, and the
    /// realm hold metrics ("timer/...") must tell them apart.</summary>
    internal static string LegacyOrigin(string file, string origin) =>
        file.Length == 0 ? origin : Path.GetFileNameWithoutExtension(file.Replace('\\', '/').Split('/')[^1]) + "." + origin;

    public void TrackLegacyDetached(string name, Func<Task> work)
        => TrackDetached(name, Shards is { } shards
            ? () => shards.RunAsync(LoopShards.World, () => RunLegacyAsync(name, work))
            : () => RunLegacyAsync(name, work));

    public void ScheduleRuntime(TimeSpan delay, Func<Task> work, [CallerMemberName] string origin = "runtime")
        => Schedule(delay, () => RunRuntimeIntentAsync(origin, work));

    public void PostRuntime(Func<Task> work, [CallerMemberName] string origin = "runtime")
        => Post(() => RunRuntimeIntentAsync(origin, work));

    /// <summary>
    /// <see cref="ScheduleRuntime(TimeSpan, Func{Task}, string)"/> for the world's own work (an event spanning maps, its
    /// shared actors): it runs on the world loop even when a map's work queued it (<see cref="LoopShards.World"/>).
    /// </summary>
    public void ScheduleRuntimeOnWorld(TimeSpan delay, Func<Task> work, [CallerMemberName] string origin = "runtime")
        => ScheduleCore(delay, () => RunRuntimeIntentAsync(origin, work), bind: false);

    /// <summary><see cref="PostRuntime"/> for the world's own work (realm-wide maintenance) whichever loop queues it.</summary>
    public void PostRuntimeOnWorld(Func<Task> work, [CallerMemberName] string origin = "runtime")
        => PostCore(() => RunRuntimeIntentAsync(origin, work), bind: false, origin);

    /// <summary><see cref="PostRuntime"/> for one map's work (a room's tick): it runs on the map's loop whichever loop
    /// queues it. No map (0) is the world's.</summary>
    public void PostRuntime(long worldScene, Func<Task> work, [CallerMemberName] string origin = "runtime")
    {
        var (run, lane) = OnMapLane(worldScene, () => RunRuntimeIntentAsync(origin, work));
        PostCore(run, bind: false, origin, lane);
    }

    /// <summary><see cref="ScheduleRuntime(TimeSpan, Func{Task}, string)"/> for one map's work (a cast's later hit).</summary>
    public void ScheduleRuntime(long worldScene, TimeSpan delay, Func<Task> work, [CallerMemberName] string origin = "runtime")
    {
        var (run, lane) = OnMapLane(worldScene, () => RunRuntimeIntentAsync(origin, work));
        ScheduleCore(delay, run, bind: false, lane);
    }

    public void TrackRuntimeDetached(string name, Func<Task> work)
        => TrackDetached(name, () => RunRuntimeIntentAsync(name, work));

    /// <summary>Runtime work of one session (a ticker's swing or regeneration) on the loop that would own the session.</summary>
    public void TrackRuntimeDetached(GameSession session, string name, Func<Task> work)
        => TrackDetached(name, OnSession(session, () => RunRuntimeIntentAsync(name, work)));

    /// <summary>
    /// <see cref="TrackRuntimeDetached(GameSession, string, Func{Task})"/> for work that changes nothing before it takes the
    /// session's character gate (CharacterService.LockAsync), such as regeneration. When the session moved to another loop
    /// while the work waited at the gate (a map change held it: stage E1.4, the Moving step), the gate refuses it
    /// (<see cref="SessionMovedException"/>) and the work starts over on the session's new loop instead of touching the
    /// session from the old one.
    /// </summary>
    public void TrackRuntimeDetachedFollowing(GameSession session, string name, Func<Task> work)
    {
        if (Shards is not { } shards) { TrackRuntimeDetached(session, name, work); return; }
        TrackDetached(name, async () =>
        {
            for (int attempt = 1; ; attempt++)
                try
                {
                    await shards.RunOnSessionAsync(session, () => RunRuntimeIntentAsync(name, () => FollowingAsync(session, work)));
                    return;
                }
                // A session that kept moving: this run is dropped (the next period serves it on its loop).
                catch (SessionMovedException) when (attempt < MaxFollows) { }
                catch (SessionMovedException) { return; }
        });
    }

    private const int MaxFollows = 3;
    private static readonly AsyncLocal<GameSession?> FollowedSession = new();

    /// <summary>Whether this flow is <paramref name="session"/>'s following work (<see cref="TrackRuntimeDetachedFollowing"/>).</summary>
    internal static bool Follows(GameSession session) => ReferenceEquals(FollowedSession.Value, session);

    private static async Task FollowingAsync(GameSession session, Func<Task> work)
    {
        FollowedSession.Value = session;
        await work();
    }

    /// <summary>
    /// <see cref="PostRuntime(Func{Task}, string)"/> on the loop that would own <paramref name="session"/>. Unlike
    /// <see cref="PostRuntimeFor"/> it runs even after the session's role changed: for work that checks that itself.
    /// </summary>
    public void PostRuntimeOn(GameSession session, Func<Task> work, [CallerMemberName] string origin = "runtime")
        => PostCore(OnSession(session, () => RunRuntimeIntentAsync(origin, work)), bind: false);

    /// <summary><see cref="PostRuntimeOn"/> after a delay: runs on the session's loop whatever its role is then.</summary>
    public void ScheduleRuntimeOn(GameSession session, TimeSpan delay, Func<Task> work, [CallerMemberName] string origin = "runtime")
        => ScheduleCore(delay, OnSession(session, () => RunRuntimeIntentAsync(origin, work)), bind: false, SessionLane(session));

    /// <summary>Queued work on the loop that would own <paramref name="session"/>, entering no scope (it admits its own
    /// keys): <see cref="Post"/> for a session's work. With the loop split off this is just <see cref="Post"/>.</summary>
    internal void PostOn(GameSession session, Func<Task> work) => PostCore(OnSession(session, work), bind: false);

    /// <summary>Queued work on the world loop whichever loop queues it, entering no scope (a global deadline).</summary>
    internal void PostOnWorld(Func<Task> work) => PostCore(work, bind: false);

    /// <summary><see cref="TrackDetached"/> on the loop that would own <paramref name="session"/> (its lazy writes).</summary>
    public bool TrackDetachedOn(GameSession session, string name, Func<Task> work) => TrackDetached(name, OnSession(session, work));

    /// <summary>Runtime work of one map (its monsters' timers, its units' buffs) on the loop that would own the map.</summary>
    public void TrackRuntimeDetached(long worldScene, string name, Func<Task> work)
        => TrackDetached(name, OnMap(worldScene, () => RunRuntimeIntentAsync(name, work)));

    /// <summary>
    /// One session's step of a ticker that walks every session (stage E1, <see cref="LoopShards"/>): it runs on the
    /// loop that would own the session. With the loop split off this is just <paramref name="work"/>.
    /// </summary>
    /// <summary>
    /// Work of a world family (a team, a guild) entered from a session's request (stage E1.5, Q167): it runs on the world's
    /// loop, which reserves the family's keys and its members' roles there. Nothing may be held across the hop: a key
    /// held on a map loop would be borrowed by the world's scope and hide a cross-loop wait (Q167 1).
    /// </summary>
    public Task OnWorldAsync(Func<Task> work)
    {
        if (Shards is not { } shards || shards.Current == LoopShards.World) return work();
        if (Owners?.Current is { RuntimeOnly: false } held)
            throw new InvalidOperationException($"World work entered under {held.Origin}: release the map loop's keys first.");
        return shards.RunAsync(LoopShards.World, work);
    }

    /// <summary>
    /// A session's request to a world family (a guild's caravan, the territories, an auction; stage E1.5, Q167): it runs
    /// on the world's loop as that family's work, and what it sends, under the scopes it enters or after them, is held in
    /// one batch that goes out on each session's loop, in order, once the request is done (also when it threw after a
    /// commit). Under an inherited scope (a role select's login) it runs in place.
    /// </summary>
    public async Task<T> OnWorldRequestAsync<T>(Func<Task<T>> work)
    {
        T result = default!;
        await OnWorldRequestAsync(async () => { result = await work(); });
        return result;
    }

    /// <inheritdoc cref="OnWorldRequestAsync{T}"/>
    public Task OnWorldRequestAsync(Func<Task> work)
    {
        if (Owners is not { } owners || owners.Current is not { RuntimeOnly: true, Notices: null } request
            || Shards is not { } shards) return work();
        return OnWorldAsync(() => shards.RunWorldFamilyAsync(async () =>
        {
            var notices = new OwnerNotices(request) { CaptureNested = true };
            try { await work(); }
            finally
            {
                // Also when the work threw after its commit, or leaked a scope: what it captured has happened.
                notices.Detach();
                try { await notices.FlushAsync(); }
                catch (Exception e) { LogWorldRequestNoticesFailed(_log, e, request.Origin); }
            }
        }));
    }

    /// <summary>
    /// Sends the notices a world request captured so far (each on its session's loop), as its own flush would: for a
    /// request that commits, then waits for other operations before it goes on. Outside a request it does nothing.
    /// </summary>
    internal Task FlushRequestNoticesAsync(Func<Func<Task>, Task>? dispatch = null) =>
        Owners?.Current is { Notices: { CaptureNested: true } batch } ? batch.FlushSoFarAsync(dispatch) : Task.CompletedTask;

    /// <summary>
    /// Sends on the session's loop now, past a world request's batch: a notice whose increment was captured against
    /// the session's synced view (an economic items notice) must leave before anything its loop computes after it.
    /// </summary>
    internal Task SendNowOnSessionAsync(GameSession session, Func<Task> send) => OnSessionAsync(session, async () =>
    {
        if (Owners?.Current is not { Notices: { CaptureNested: true } batch } request) { await send(); return; }
        request.Notices = null;
        try { await send(); }
        finally { request.Notices = batch; }
    });

    /// <summary>
    /// A session's operation under the scope <paramref name="enter"/> admits. When that scope holds a world family's
    /// keys (<paramref name="family"/>), it is the family's request (<see cref="OnWorldRequestAsync"/>): the scope is
    /// entered on the world's loop and <paramref name="work"/>, the session's own state, runs on the session's loop.
    /// </summary>
    internal async Task<T> InScopeAsync<T>(GameSession session, bool family, Func<Task<IDisposable?>> enter, Func<Task<T>> work)
    {
        if (!family || Shards == null)
        {
            using var scope = await enter();
            return await work();
        }
        return await OnWorldRequestAsync(async () =>
        {
            using var scope = await enter();
            T result = default!;
            await OnSessionAsync(session, async () => result = await work());
            return result;
        });
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Committed world request notices failed for {Origin}")]
    private static partial void LogWorldRequestNoticesFailed(ILogger logger, Exception error, string origin);

    public Task OnSessionAsync(GameSession session, Func<Task> work)
    {
        if (Shards is not { } shards) return work();
        int target = shards.ShardOf(session);
        // A hop that keeps another loop's keys (the world's request on its member, MarketStore's participant): its
        // nested scopes borrow that context. E2 must carry it across or enter there on its own (heldHops).
        if (target != shards.Current && Owners?.Current is { RuntimeOnly: false }) shards.CountHeldHop(target);
        return shards.RunOnSessionAsync(session, work);
    }

    /// <summary><see cref="OnSessionAsync(GameSession, Func{Task})"/> with a result.</summary>
    public Task<T> OnSessionAsync<T>(GameSession session, Func<Task<T>> work)
    {
        if (Shards is not { } shards) return work();
        int target = shards.ShardOf(session);
        if (target != shards.Current && Owners?.Current is { RuntimeOnly: false }) shards.CountHeldHop(target);
        return shards.RunOnSessionAsync(session, work);
    }

    /// <summary>
    /// A ticker's synchronous step for one session (its slot state, the posts it queues) on the loop that would own the
    /// session, until the scope is disposed. With the split off it does nothing.
    /// </summary>
    internal LoopShards.Scope EnterSession(GameSession session) =>
        Shards is { } shards ? shards.Enter(shards.ShardOf(session)) : default;

    /// <summary>
    /// Whether the running work is off the loop that would own <paramref name="session"/> (off the loop thread, or on
    /// another shard): state the session's loop owns (its slots, a service's per-loop sets) is then reached by posting
    /// to that loop first.
    /// </summary>
    public bool OffOwnerLoop(GameSession session) =>
        !IsOnLoop || Shards is { } shards && shards.Current != shards.ShardOf(session);

    /// <summary><see cref="OnSessionAsync(GameSession, Func{Task})"/> without a closure while the split is off (every tick).</summary>
    public Task OnSessionAsync(GameSession session, Func<GameSession, Task> work) =>
        Shards is { } shards ? shards.RunOnSessionAsync(session, () => work(session)) : work(session);

    /// <summary>
    /// Stage E1 (<see cref="LoopShards"/>): role work runs on the loop of the session's map when it starts, forwarded
    /// after a session that moved to another loop while it was queued (<see cref="LoopShards.RunOnSessionAsync(GameSession, Func{Task}, int)"/>).
    /// </summary>
    private Func<Task> OnSession(GameSession session, Func<Task> work) =>
        Shards is { } shards ? () => shards.RunOnSessionAsync(session, work) : work;

    /// <summary>Work on one map's state from another loop (the world's line sweep), awaited: it runs on the map's loop.
    /// With the split off this is just <paramref name="work"/>. Held keys go along as in <see cref="OnSessionAsync(GameSession, Func{Task})"/>.</summary>
    public Task OnMapAsync(long worldScene, Func<Task> work)
    {
        if (Shards is not { } shards || worldScene == 0) return work();
        int target = shards.ShardOf(worldScene);
        if (target != shards.Current && Owners?.Current is { RuntimeOnly: false }) shards.CountHeldHop(target);
        return shards.RunAsync(target, work);
    }

    /// <summary>
    /// With Loops:Threads a session's timers wait on the lane that runs the session now, not the world's (which would fire
    /// and hop each one): one that moved meanwhile is forwarded when it fires, and timers keep their order by due time.
    /// A session's queued work still goes through the world's queue: it keeps the order it was queued in across a move.
    /// </summary>
    private Lane? SessionLane(GameSession session) => Threaded && Shards is { } shards ? LaneOf(shards.ShardOf(session)) : null;

    /// <summary><see cref="OnMap"/> with the lane its loop runs on (Loops:Threads), from one placement read.</summary>
    private (Func<Task> Work, Lane? Lane) OnMapLane(long worldScene, Func<Task> work)
    {
        if (Shards is not { } shards || worldScene == 0) return (work, null);
        int shard = shards.ShardOf(worldScene);
        return (() => shards.RunAsync(shard, work), Threaded ? LaneOf(shard) : null);
    }

    /// <summary>Map work runs on the loop the map has when the work is queued: a timer that fires after its map closed
    /// (and was unplaced) must not place it again.</summary>
    private Func<Task> OnMap(long worldScene, Func<Task> work)
    {
        if (Shards is not { } shards || worldScene == 0) return work;
        int shard = shards.ShardOf(worldScene);
        return () => shards.RunAsync(shard, work);
    }

    private Task RunRuntimeIntentAsync(string origin, Func<Task> work) => Owners is { } owners
        ? owners.RunRuntimeAsync("runtime/" + origin, work) : work();

    private Task RunLegacyAsync(string origin, Func<Task> work) => Owners is { } owners
        ? owners.RunAsync("timer/" + origin, [ReservationKey.Realm], work) : work();

    /// <summary>
    /// A role's later combat work (a delayed hit, a counter) under a runtime intent rather than the role's scope: a hit that
    /// kills commits its reward under every contributor's role, which a role scope cannot widen to. It runs only while the
    /// role is still current exactly as <see cref="PostOwned(GameSession, Func{Task}, string, Action?)"/> requires.
    /// </summary>
    public void PostRuntimeFor(GameSession session, Func<Task> work, [CallerMemberName] string origin = "role runtime")
    {
        var current = CurrentFor(session);
        PostCore(OnSession(session, () => RunRuntimeIntentAsync(origin, () => current() ? work() : Task.CompletedTask)), bind: false);
    }

    /// <summary><see cref="PostRuntimeFor"/> after a delay.</summary>
    public void ScheduleRuntimeFor(GameSession session, TimeSpan delay, Func<Task> work, [CallerMemberName] string origin = "role runtime")
    {
        var current = CurrentFor(session);
        ScheduleCore(delay, OnSession(session, () => RunRuntimeIntentAsync(origin, () => current() ? work() : Task.CompletedTask)),
            bind: false, SessionLane(session));
    }

    private static Func<bool> CurrentFor(GameSession session)
    {
        var role = session.Role;
        var lease = session.Attachment;
        var owner = session.Owner;
        return () => role != null && ReferenceEquals(session.Role, role) && ReferenceEquals(session.Owner, owner) &&
            ReferenceEquals(session.Attachment, lease) && lease?.Cancelled != true &&
            (owner == null ? lease == null : lease != null && ReferenceEquals(owner.Attachment, lease) &&
                owner.State is RoleOwnerState.Loading or RoleOwnerState.Attached);
    }

    /// <summary>A detached role timer captures its attachment before queueing; a role switch cancels its intent. Either
    /// <paramref name="work"/> starts or <paramref name="discarded"/> runs (unless the loop stops first).</summary>
    public void PostOwned(GameSession session, Func<Task> work, [CallerMemberName] string origin = "role timer", Action? discarded = null)
        => PostOwned(session, [], work, origin, discarded);

    /// <summary>Event delivery declares its role and natural-source keys together before entering any service gate.</summary>
    public void PostOwned(GameSession session, ReservationKey[] additionalKeys, Func<Task> work,
        [CallerMemberName] string origin = "role timer", Action? discarded = null)
    {
        var role = session.Role;
        var lease = session.Attachment;
        var owner = session.Owner;
        bool Current() => session.Role?.Id == role?.Id && ReferenceEquals(session.Owner, owner) &&
            ReferenceEquals(session.Attachment, lease) && lease?.Cancelled != true &&
            (owner == null ? lease == null : lease != null && ReferenceEquals(owner.Attachment, lease) &&
                owner.State is RoleOwnerState.Loading or RoleOwnerState.Attached);
        async Task RunAsync()
        {
            bool started = false;
            try
            {
                if (!Current()) return;
                if (Owners is not { } owners || role == null) { started = true; await work(); return; }
                using var scope = await owners.EnterAsync("timer/" + origin,
                    [.. additionalKeys.Append(ReservationKey.Role(role.Id)).Distinct()]);
                if (!Current()) return;
                if (owner != null) scope.Context.Pin(owner);
                started = true;
                // Queued while the role loaded (on the world's loop), admitted once it is attached: the work is the
                // role's and continues on the loop that owns it now (stage E1.4).
                await OnSessionAsync(session, work);
            }
            finally
            {
                if (!started) discarded?.Invoke();
            }
        }
        try { PostCore(OnSession(session, RunAsync), bind: false); }
        catch
        {
            discarded?.Invoke();
            throw;
        }
    }

    private void TickOwned(IGameTicker ticker, GameTime time, string origin)
    {
        if (Shards != null && ticker is Maps.MapInstance map)
        {
            // With a lane per loop a map ticks on its loop's lane, by where it was placed when added: placing it again
            // here would put a map removed meanwhile back (World.TryRemoveInstance unplaces it as the removal is queued).
            using var shard = Shards.Enter(Threaded ? CurrentLane!.Index : Shards.ShardOf(map.SceneEntry));
            TickOwnedCore(ticker, time, origin);
            return;
        }
        TickOwnedCore(ticker, time, origin);
    }

    private void TickOwnedCore(IGameTicker ticker, GameTime time, string origin)
    {
        if (Owners is not { } owners || ticker is Deadlines) { ticker.Tick(time); return; }
        // These families only enqueue intents here; their durable phases declare complete role/event/source keys.
        if (ticker is FestivalService or MvpService or TrainingService or PronteraDefenseService
            or TimedEventService or TimedBattleService or TerritoryWarsService or TerritoryEscortService)
        { ticker.Tick(time); return; }
        // Every other ticker runs under a runtime scope. Ticks enqueue or simulate in memory and durable
        // work admits its own keys. As Realm a tick was deferred behind every reservation (map ticks up to 2.8 s,
        // service ticks up to 16 s). A runtime scope cannot authorize a persistence write, so a write made synchronously
        // inside Tick throws: the owner audit over the full suite with every ticker under runtime found none. Work a tick
        // starts with TrackDetached/Post runs later on its own permit without an owner context; it must admit its own
        // keys (the lazy role parts write through their revision CAS instead).
        var tick = owners.RunRuntimeAsync(origin, (ticker, time), static step =>
        {
            step.ticker.Tick(step.time);
            return Task.CompletedTask;
        });
        // Waiting here for work that has not finished would block the lane (stage E2.3: maybe on another lane's work).
        if (!tick.IsCompleted) throw new InvalidOperationException($"Ticker {ticker.GetType().Name} did not finish synchronously.");
        tick.GetAwaiter().GetResult();
    }
}
