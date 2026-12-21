using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Server.Game;

public sealed partial class NewActivityService
{
    /// <summary>Multi-role activity requests enter with their complete participant set, outside the dispatcher bridge.</summary>
    internal bool IsOfflineOwnerRequest(uint message, ReadOnlyMemory<byte> body)
    {
        if (message is 82964 or 82967) return true;
        if (message != Common) return false;
        var request = CommonActivityReq.Parser.ParseFrom(body.Span);
        return request.FragmentGatherSend != null || request.FragmentGatherAskFinished != null
            || request.BattlePassGift != null;
    }

    /// <summary>Only requests whose service path reserves the role and its possible Eve settlement source.</summary>
    internal bool IsEventOwnerRequest(uint message, ReadOnlyMemory<byte> body)
    {
        if (message is GetList or GetReward or LevelAward or FunctionPreviewAward) return true;
        if (message != Common) return false;
        var request = CommonActivityReq.Parser.ParseFrom(body.Span);
        if (request.ActivityId == 118)
            return request.PronteraDefenseDonate != null || request.PronteraDefenseGuildDefense != null
                || request.ActivityCase == CommonActivityReq.ActivityOneofCase.None;
        return request.LevelAwardGetReward != null || request.FunctionPreviewGetReward != null
            || request.GetRewardCommon != null && _data.Row("NewActivityConfig", request.ActivityId) is { } row
                && Ro3Emu.Server.Data.GameData.Int(row, "_iActivityType") == 8
            || IsSeasonEvePoll(request)
            || request.BattlePassClaimReward != null || request.BattlePassMarkUnlockViewed != null
            || request.BattlePassBuyLevel != null || request.GainMonthCardDailyAward != null;
    }

    /// <summary>Every client's red dot asks for the shared progress once a minute (LC_SeasonEveRedDotComponent.Update, 60 s).</summary>
    private static bool IsSeasonEvePoll(CommonActivityReq request) =>
        request.ActivityId == SeasonEveActivity && request.SeasonEveGetInfo != null;

    /// <summary>The Eve cycle entity the login's activity admission needs, from the same saved blob the login
    /// loads, reserved up front by the role select.</summary>
    internal ReservationKey[] LoginKeys(long roleId)
    {
        var saved = _roles.LoadNewActivities(roleId);
        var loaded = saved == null ? new DBNewActivityInfo() : DBNewActivityInfo.Parser.ParseFrom(saved);
        return loaded.ActivityInfo.TryGetValue(117, out var eve) && eve.CycleStartTime > 0
            && EveSettlementNear(eve) ? [EveKey(eve.CycleStartTime)] : [];
    }

    // The Season Eve global row is read and written only by its settlement (after the role's cycle ended) and by
    // Eve adventure requests (117); no other activity path reads it, so they take no Eve key (as an exclusive key on
    // every activity operation it serialized all logins and activity requests of a cycle, S4: up to 3 s; held shared
    // it put a realm-wide key on every map loop's activity refresh, stage E1.5).
    // Every activity path settles an ended cycle before RefreshCalendar replaces its timestamps, and it reads the
    // clock for that after admission and after awaits. So the key is taken from EveWriteLeadSeconds before the
    // cycle end: an operation admitted without it cannot reach a due settlement (the settlement checks it holds it).
    internal const long EveWriteLeadSeconds = 300;
    private bool EveSettlementNear(PlayerActivityInfo eve) => eve.CycleEndTime > 0 && Now >= eve.CycleEndTime - EveWriteLeadSeconds;
    internal static ReservationKey EveKey(long cycle) => ReservationKey.Entity("activity_eve_global", $"117:{cycle}");
    private bool EveWrites(GameSession session, CommonActivityReq? request, bool? loadedEnded) =>
        request?.ActivityId == 117 || (loadedEnded ?? (session.Activities.NewActivities?.ActivityInfo.TryGetValue(117, out var eve) == true
            && EveSettlementNear(eve) && session.Activities.ActivityRuntime?.EveSettledCycleStart != eve.CycleStartTime));
    /// <summary>The Eve key an activity operation of this session needs now; null without a saved cycle or when it reads no Eve row.</summary>
    internal ReservationKey? EveKeyFor(GameSession session, CommonActivityReq? request = null, long? loadedCycle = null,
        bool? loadedEnded = null)
    {
        long cycle = loadedCycle ?? (session.Activities.NewActivities?.ActivityInfo.TryGetValue(117, out var eve) == true ? eve.CycleStartTime : 0);
        return cycle > 0 && EveWrites(session, request, loadedEnded) ? EveKey(cycle) : null;
    }

    /// <summary>
    /// An activity operation under the activity gate and its scope (stage E1.5). A world key in the scope (the Eve
    /// settlement row near a cycle's end, the defense's event, a social ask or another role) makes it that family's
    /// request: the scope is entered on the world's loop and <paramref name="work"/>, the session's activity state, runs
    /// on the session's loop. A scope that does not capture its sends for a request keeps its own notices
    /// (<paramref name="ownNotices"/>), flushed after its release.
    /// </summary>
    internal async Task<T> AdmittedAsync<T>(GameSession session, bool world, Func<Task<LegacyOwnerScope?>> enter,
        Func<Task<T>> work, bool ownNotices = false, CancellationToken cancellation = default)
    {
        OwnerNotices? notices = null;
        try
        {
            return await _loop.InScopeAsync(session, world && _loop.Owners != null, async () =>
            {
                var scope = await enter();
                if (scope == null) await session.ActivityGate.WaitAsync(cancellation);
                if (ownNotices && scope is { Context.Notices: null }) notices = new OwnerNotices(scope.Context);
                return new Admission(session, scope, notices);
            }, work);
        }
        finally
        {
            if (notices != null)
                try { await notices.FlushAsync(); }
                catch (Exception e) { LogActivityNoticeFailed(_log, e, session.Role?.Id); }
        }
    }

    internal Task AdmittedAsync(GameSession session, bool world, Func<Task<LegacyOwnerScope?>> enter, Func<Task> work,
        bool ownNotices = false, CancellationToken cancellation = default) =>
        AdmittedAsync(session, world, enter, async () => { await work(); return true; }, ownNotices, cancellation);

    /// <summary>
    /// <see cref="AdmittedAsync{T}"/> under the role's own keys (<see cref="EnterLocalWithGateAsync"/>). The Eve key
    /// can appear while the admission waits (its lead window opens): admitted on a map's loop, the operation then goes
    /// to the world's instead of reserving it there.
    /// </summary>
    internal async Task AdmittedLocalAsync(GameSession session, string origin, Func<Task> work, CommonActivityReq? request = null,
        CancellationToken cancellation = default)
    {
        bool world = WorldKeyed(session, request);
        try
        {
            await AdmittedAsync(session, world, async () => _loop.Owners != null
                ? await EnterLocalWithGateAsync(session, origin, request, worldOnly: !world) : null, work, cancellation: cancellation);
        }
        catch (WorldKeyAppeared)
        {
            await AdmittedAsync(session, true, async () => await EnterLocalWithGateAsync(session, origin, request), work,
                cancellation: cancellation);
        }
    }

    /// <summary>A world key joined a local admission's set during its wait, on a map's loop.</summary>
    private sealed class WorldKeyAppeared() : OperationCanceledException("A world key appeared during a local activity admission.");

    /// <summary>Whether a local activity scope holds a world key: the Eve settlement row, the defense's event.</summary>
    internal bool WorldKeyed(GameSession session, CommonActivityReq? request = null) =>
        EveKeyFor(session, request) != null || request?.ActivityId == 118;

    private sealed class Admission(GameSession session, LegacyOwnerScope? scope, OwnerNotices? notices) : IDisposable
    {
        public void Dispose() { notices?.Dispose(); session.ActivityGate.Release(); scope?.Dispose(); }
    }

    [Microsoft.Extensions.Logging.LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Committed activity notice failed for {Role}")]
    private static partial void LogActivityNoticeFailed(Microsoft.Extensions.Logging.ILogger logger, Exception error, long? role);

    internal async Task<LegacyOwnerScope> EnterLocalWithGateAsync(GameSession session, string origin,
        CommonActivityReq? request = null, long? loadedEveCycle = null, bool? loadedEveEnded = null, bool worldOnly = false)
    {
        var owners = _loop.Owners ?? throw new InvalidOperationException("Activity owner registry is unavailable.");
        var role = session.Role ?? throw new OperationCanceledException("Activity role disappeared before admission.");
        var owner = session.Owner ?? throw new OperationCanceledException("Activity owner disappeared before admission.");
        var attachment = session.Attachment;
        while (true)
        {
            var keys = new List<ReservationKey> { ReservationKey.Role(role.Id), ReservationKey.Lifecycle(role.Id) };
            if (EveKeyFor(session, request, loadedEveCycle, loadedEveEnded) is { } eveKey) keys.Add(eveKey);
            if (request?.ActivityId == 118) keys.AddRange(_defense.OwnerKeys(session, request));
            var scope = await owners.EnterWithGateAsync(origin, session.ActivityGate, [.. keys]);
            try
            {
                if (!ReferenceEquals(session.Role, role) || !ReferenceEquals(session.Owner, owner)
                    || !ReferenceEquals(session.Attachment, attachment) || attachment?.Cancelled == true)
                    throw new OperationCanceledException("Activity attachment changed before admission.");
                var currentKeys = new List<ReservationKey> { ReservationKey.Role(role.Id), ReservationKey.Lifecycle(role.Id) };
                if (EveKeyFor(session, request, loadedEveCycle, loadedEveEnded) is { } currentEveKey) currentKeys.Add(currentEveKey);
                if (request?.ActivityId == 118) currentKeys.AddRange(_defense.OwnerKeys(session, request));
                if (!keys.SequenceEqual(currentKeys))
                {
                    session.ActivityGate.Release();
                    scope.Dispose();
                    // Admitted on a map's loop without a world key (stage E1.5): one now needed goes to the world's.
                    if (worldOnly && _loop.Shards is { } shards && shards.Current != LoopShards.World
                        && currentKeys.Count > keys.Count && WorldKeyed(session, request)) throw new WorldKeyAppeared();
                    continue;
                }
                scope.Context.Pin(owner);
                return scope;
            }
            catch
            {
                session.ActivityGate.Release();
                scope.Dispose();
                throw;
            }
        }
    }

    internal async Task<LegacyOwnerScope> EnterSocialWithGateAsync(GameSession sender, long recipient,
        string origin, long ask = 0)
    {
        var owners = _loop.Owners ?? throw new InvalidOperationException("Activity owner registry is unavailable.");
        var role = sender.Role ?? throw new OperationCanceledException("Activity sender has no role.");
        var owner = sender.Owner ?? throw new OperationCanceledException("Activity sender has no owner.");
        var attachment = sender.Attachment;
        while (true)
        {
            var keys = new List<ReservationKey> { ReservationKey.Role(role.Id), ReservationKey.Lifecycle(role.Id) };
            if (recipient > 0 && recipient != role.Id)
            {
                keys.Add(ReservationKey.Role(recipient));
                keys.Add(ReservationKey.Lifecycle(recipient));
            }
            if (ask > 0) keys.Add(ReservationKey.Entity("activity_fragment_ask",
                ask.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            // The social paths run the same settlement pre-step as every Common request, so they need the same key.
            var eveKey = EveKeyFor(sender);
            if (eveKey is { } key) keys.Add(key);
            var scope = await owners.EnterWithGateAsync(origin, sender.ActivityGate, [.. keys.Distinct()]);
            try
            {
                if (!ReferenceEquals(sender.Role, role) || !ReferenceEquals(sender.Owner, owner)
                    || !ReferenceEquals(sender.Attachment, attachment) || attachment?.Cancelled == true)
                    throw new OperationCanceledException("Activity sender attachment changed before admission.");
                if (EveKeyFor(sender) != eveKey)
                {
                    sender.ActivityGate.Release();
                    scope.Dispose();
                    continue;
                }
                scope.Context.Pin(owner);
                return scope;
            }
            catch
            {
                sender.ActivityGate.Release();
                scope.Dispose();
                throw;
            }
        }
    }

    /// <summary>SessionRegistry supplies only a presentation endpoint; RoleOwner remains the durable identity.</summary>
    internal GameSession? AttachedSocialSession(RoleOwner owner) =>
        owner.State == RoleOwnerState.Attached && owner.Attachment is { } attachment
            && _sessions.ByRole(owner.RoleId) is { } session
            && ReferenceEquals(session.Owner, owner) && ReferenceEquals(session.Attachment, attachment)
            ? session
            : null;

    internal async Task<RoleOwner?> PinSocialRecipientAsync(long roleId)
    {
        var owners = _loop.Owners ?? throw new InvalidOperationException("Activity owner registry is unavailable.");
        var context = owners.Current ?? throw new InvalidOperationException("Activity gift needs an owner reservation.");
        if (await _roles.GetAsync(roleId) == null) return null;
        var vector = await _roles.ReadRevisionVectorAsync(roleId);
        if (vector.Deleted) return null;
        var owner = owners.GetOrRegister(vector);
        if (!context.CanPin(owner) || owner.State == RoleOwnerState.Loading) return null;
        context.Pin(owner);
        return owner;
    }
}
