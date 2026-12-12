using Ro3Emu.Server.Data;

namespace Ro3Emu.Server.Game;

public sealed partial class NewActivityService
{
    private const string DeadlineKey = "new-activity";

    /// <summary>Keep one replaceable wake-up at the earliest calendar or saved-state boundary.</summary>
    private void ScheduleDeadline(GameSession session)
    {
        // A bot keeps no calendar wake-ups: each would refresh and save its activity state.
        if (session.Role == null || session.IsBot || session.Activities.NewActivities == null || session.Activities.ActivityRuntime == null)
        {
            _deadlines.Cancel(session, DeadlineKey);
            return;
        }

        long now = Now;
        long next = long.MaxValue;
        bool hasLocalDay = false;
        bool needsRefresh = session.Activities.ActivityServerDay != (long)Math.Floor((now - _activityClock.ServerOpen) / 86400d) + 1;
        int book = Playbook(session);
        if (session.Activities.NewActivities.ActivityInfo.ContainsKey(ExplorationActivity)) next = NoteDrops.Day().End;
        void Consider(long seconds)
        {
            if (seconds > now && seconds < next) next = seconds;
        }

        foreach (var row in Definitions)
        {
            long id = GameData.Int(row, "_iID");
            long type = GameData.Int(row, "_iActivityType");
            if (!InBook(row, book) && !(TerritoryWarState != null && book == 101 && id == 2000 && type == 22))
                continue;
            var window = _activityClock.ResolveActivity(row, now, session.Role.CreateTime, book);
            Consider(window.Start);
            Consider(window.End);
            if (Applies(session, row))
            {
                if (!session.Activities.NewActivities.ActivityInfo.TryGetValue(id, out var info)) needsRefresh = true;
                else
                {
                    bool active = window.Contains(now) && Gate(session, row);
                    if (info.CycleStartTime != window.Start || info.CycleEndTime != window.End
                        || info.State != (active ? window.State : "_close")) needsRefresh = true;
                    if (type == 8 && active && info.ActivityParam?.SevenDay is { } seven
                        && _activityClock.Day(seven.LastLoginTime) < _activityClock.Day(now)) needsRefresh = true;
                    if (type == 20 && info.ActivityParam?.PronteraDefense?.GlobalInfo is { } defenseState)
                    {
                        var phase = _defense.ProjectionPhase(now);
                        if (defenseState.CurRound != phase.Round || defenseState.CurIntensity != phase.Intensity)
                            needsRefresh = true;
                    }
                }
            }
            if (id == ExplorationActivity && !(_seasons.OpenContent.Enabled && _seasons.OpenContent.PerpetualWindows))
                foreach (var phase in Data.Config.ExplorePhaseConfig.All(_data))
                    if (phase.Activityid == id && WorldPhaseWindow(session, phase.Row, out long start, out long end))
                    {
                        Consider(start);
                        Consider(end + 1);
                    }
            if (type is 5 or 8 or 21 && window.End > now) hasLocalDay = true;
            long timeLimit = GameData.Int(row, "_iTimeLimitId");
            if (timeLimit > 0)
                foreach (var segment in _activityClock.Segments(timeLimit, now, book))
                {
                    Consider(segment.Start);
                    Consider(segment.End);
                }
        }

        // The seven-day count is per civil login day, month cards and fragment counters also use that day.
        if (hasLocalDay) Consider(StartOfLocalDay(_activityClock.Day(now) + 1));

        // ServerBasicInfo day follows realm-open elapsed 86400-second days, distinct from local midnight.
        long serverDay = (long)Math.Floor((now - _activityClock.ServerOpen) / 86400d) + 1;
        Consider(_activityClock.ServerOpen + serverDay * 86400);

        if (session.Activities.NewActivities.ActivityInfo.TryGetValue(117, out var eve)
            && eve.CycleStartTime > 0 && session.Activities.ActivityRuntime.EveSettledCycleStart != eve.CycleStartTime)
        {
            Consider(eve.CycleEndTime);
            if (eve.CycleEndTime <= now) needsRefresh = true;
        }

        foreach (var card in session.Activities.NewActivities.ActivityInfo.Values
            .Select(info => info.ActivityParam?.MonthCard).OfType<Romsg.DBMonthCardInfo>()
            .SelectMany(cards => cards.Infos.Values))
        {
            Consider(card.ExpireTs);
            if (card.ExpireTs <= now && (card.LastDays != 0 || !card.DayAward)
                && ActivityError(session, 199, 21, allowInitializing: true) == 0) needsRefresh = true;
        }

        var treasure = session.Activities.ActivityRuntime.AdventureTreasure;
        if (treasure.PointId != 0)
        {
            Consider(treasure.Began + 10800);
            if (treasure.Began + 10800 <= now) needsRefresh = true;
        }

        if (session.Activities.NewActivities.ActivityInfo.ContainsKey(118)) Consider(_defense.NextProjectionBoundary(now));

        if (needsRefresh) next = now;
        if (next == long.MaxValue) _deadlines.Cancel(session, DeadlineKey);
        else _deadlines.Set(session, DeadlineKey, DateTimeOffset.FromUnixTimeSeconds(next), OnDeadlineAsync,
            callbackOwnsScope: true);
    }

    private void InvalidateAllSchedules()
    {
        if (!_loop.IsOnLoop)
        {
            _loop.PostRuntime(() => { InvalidateAllSchedules(); return Task.CompletedTask; });
            return;
        }
        var now = _clock.GetUtcNow();
        foreach (var session in _sessions.Players()) // bots have no deadlines (ScheduleDeadline)
        {
            if (!session.Activities.ActivitiesReady || session.Role == null) continue;
            // A session's deadlines are its own (stage E1.5): set on its loop, for the role it has then.
            if (!_loop.OffOwnerLoop(session)) { _deadlines.Set(session, DeadlineKey, now, OnDeadlineAsync, callbackOwnsScope: true); continue; }
            long role = session.Role.Id;
            _loop.PostRuntimeOn(session, () =>
            {
                if (session.Role?.Id == role && session.Activities.ActivitiesReady)
                    _deadlines.Set(session, DeadlineKey, now, OnDeadlineAsync, callbackOwnsScope: true);
                return Task.CompletedTask;
            }, "activity schedules");
        }
    }

    private async Task OnDeadlineAsync(GameSession session, DateTimeOffset _, DeadlineLease lease, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested || !_deadlines.IsCurrent(session, lease)) return;
        try { await ReconcileAsync(session, lease); }
        catch (OperationCanceledException error) when (error.CancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            // ReconcilePass may commit and replace this service schedule before a later step fails.
            // Recovery follows the attachment, while the entry callback itself still needs the exact schedule.
            var attachment = lease with { ScheduleGeneration = 0, Key = null };
            if (_deadlines.IsCurrent(session, attachment))
            {
                _log.LogError(error, "Activity deadline failed for role {Role}; retrying", session.Role?.Id);
                _deadlines.Set(session, DeadlineKey, _clock.GetUtcNow().AddSeconds(1), OnDeadlineAsync,
                    callbackOwnsScope: true);
            }
        }
    }
}
