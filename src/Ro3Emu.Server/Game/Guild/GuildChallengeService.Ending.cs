using Romsg;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

public sealed partial class GuildChallengeService
{
    /// <summary>
    /// Ilmata's stories, PlotInterpretation 3005-3007: the videos Gve_S1_Ylmatar01-03.mp4 (VideoConfig), each skippable
    /// (_kSkip [1]). No client script says when they play. (inferred) The timing comes from what each shows:
    /// - 3005: the airship reaches the temple in the clouds and Ilmata wakes, so it plays as stage 1 is entered.
    /// - 3006: the whale shatters the temple, so it plays at stage 1's win.
    /// - 3007: the airship sails among the whales up to the court's sphere, so it plays at stage 2's win.
    /// </summary>
    private const long OpeningStory = 3005;
    private static long WinStory(int stage) => stage switch { 1 => 3006, 2 => 3007, _ => 0 };

    /// <summary>
    /// (inferred) The longest wait for a win's story: the longest video (Ylmatar01) runs 38 s, and a member who never
    /// reports its end (84011) must not hold the result back.
    /// </summary>
    private static readonly TimeSpan StoryWaitCap = TimeSpan.FromSeconds(60);

    /// <summary>A settled stage whose result is still to be shown: it waits for the win's story.</summary>
    private sealed class Ending(DungeonService.Attempt a, Run run, GameSession[] present, bool success, Clear? clear)
    {
        public DungeonService.Attempt Attempt { get; } = a;
        public Run Run { get; } = run;
        /// <summary>The members present at the settlement, each with the role that played.</summary>
        public (GameSession Session, long Role)[] Present { get; } = [.. present.Select(s => (s, s.Role?.Id ?? 0))];
        public bool Success { get; } = success;
        public Clear? Clear { get; } = clear;
        public long Story { get; set; }
        public HashSet<GameSession> Watching { get; } = [.. present];
        public bool Done { get; set; }
    }

    private readonly Dictionary<DungeonService.Attempt, Ending> _endings = [];

    /// <summary>
    /// A won stage with a story plays it first. LC_DunGeon_Whale opens a stage-1 room's settlement panel as the result
    /// arrives (LC_WhaleHelper.ShowSettlementPanel for 3011107/3011120/3011130), and a story playing hides it, so the
    /// result, and a multi-scene stage's move to its flats, wait. (inferred) They wait until every member still in the
    /// room has ended the story (84011, also on Skip) or <see cref="StoryWaitCap"/> has passed; the room's Kafra and the
    /// guild's sync wait with them. To each member, as the result: a broadcast would hop to the room's loop under the
    /// realm.
    /// </summary>
    private async Task PlayEndingStoryAsync(Ending e, long story)
    {
        e.Story = story;
        _endings[e.Attempt] = e;
        _loop.ScheduleRuntimeOnWorld(StoryWaitCap, () => EndStoryAsync(e), "guild challenge story wait");
        foreach (var (s, _) in e.Present)
            try { await _dungeons.PlayStoryAsync(e.Attempt, story, s); }
            catch (Exception ex) { LogStoryFailed(_log, ex, s.Role?.Id); }
    }

    /// <summary>84011 from a member: once the last one watching has ended the story, the result follows.</summary>
    private void StoryEnded(DungeonService.Attempt a, GameSession s, long plot)
    {
        if (_endings.TryGetValue(a, out var e) && e.Story == plot) StopWatching(e, s);
    }

    /// <summary>A member who left the room (gone, disconnected) no longer holds the others' result back.</summary>
    private void StoryLeft(DungeonService.Attempt a, GameSession s)
    {
        if (_endings.TryGetValue(a, out var e)) StopWatching(e, s);
    }

    private void StopWatching(Ending e, GameSession s)
    {
        if (!e.Watching.Remove(s) || e.Watching.Count > 0) return;
        _loop.PostRuntimeOnWorld(() => EndStoryAsync(e), "guild challenge story ended");
    }

    private async Task EndStoryAsync(Ending e)
    {
        using var ownerScope = _loop.Owners is { } owners
            ? await owners.EnterAsync("guild challenge story end", Ownership.ReservationKey.Realm) : null;
        await _gate.WaitAsync();
        try
        {
            if (e.Done) return;
            await FinishAsync(e);
        }
        finally { _gate.Release(); }
    }

    /// <summary>The result to each member, the won room's Kafra or the move to the stage's flats, the guild's sync.</summary>
    private async Task FinishAsync(Ending e)
    {
        e.Done = true;
        _endings.Remove(e.Attempt);
        var a = e.Attempt;
        long lobby = e.Success ? _catalog.WhaleLobby(DungeonConfig.Get(_data, a.Plan.SceneEntry)?.GamePlayGroup ?? 0) : 0;
        if (e.Success && lobby == 0 && !a.Room.Closed) await _dungeons.ShowGuildChallengeNpcsAsync(a);
        // Only to a member still in the stage with the role that played: one who left during the story may be in the next.
        foreach (var (s, role) in e.Present)
            if (ReferenceEquals(s.DungeonAttempt, a) && s.Role?.Id == role) await SendResultAsync(e, s);
        if (e.Success && lobby == 0 && !a.Room.Closed) await LandBesideStageKafraAsync(a, e.Present.Select(p => p.Session));
        // A stage played over several scenes: its result is shown in the group's flats, after it (WhaleLobby). Whoever
        // could not go (loading, gone) keeps the won room's Kafra.
        if (lobby != 0 && !a.Room.Closed)
        {
            try { await _dungeons.MoveGuildChallengeToLobbyAsync(a, lobby, [.. e.Present.Select(p => p.Session).Where(s => ReferenceEquals(s.DungeonAttempt, a))]); }
            catch (Exception ex) { LogLobbyMoveFailed(_log, ex, e.Run.Guild); }
            if (!a.Room.Closed && DungeonService.Present(a).Any(s => ReferenceEquals(s.DungeonAttempt, a)))
                await _dungeons.ShowGuildChallengeNpcsAsync(a);
        }
        await BroadcastAsync(e.Run.Guild);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Guild Challenge story delivery failed for {Role}")]
    private static partial void LogStoryFailed(ILogger logger, Exception e, long? role);

    private async Task SendResultAsync(Ending e, GameSession s)
    {
        s.Attack = null;
        var result = new DungeonResNotify
        {
            DungeonEntry = e.Attempt.Plan.SceneEntry, Res = (DungeonRes)(e.Success ? 1 : 2),
            Data = new DungeonResData
            {
                GuildChallengeData = new GuildChallengeResData
                { PassDifficultTime = e.Clear?.PassTimeMs ?? 0, IsNew = e.Clear?.NewRecord ?? false }
            }
        };
        if (e.Clear is { } clear && s.Role is { } role)
        {
            if (clear.Delivered.Contains(role.Id))
                foreach (var g in clear.Personal.GetValueOrDefault(role.Id, []).GroupBy(g => g.Entry)) result.Rewards[g.Key] = g.Sum(g => (long)g.Count);
            result.AuctionRewards.Add(clear.AuctionEntries);
        }
        try { await s.SendGameAsync(DungeonService.Result, result); }
        catch (Exception ex) { _log.LogWarning(ex, "Guild Challenge result delivery failed for {Role}", s.Role?.Id); }
    }

    /// <summary>The participation hooks fire at the settlement, for the roles that played, not when the result shows.</summary>
    private void CreditParticipants(GameSession[] present)
    {
        foreach (var s in present)
            foreach (var handler in Participated.Handlers)
                try { handler(s); }
                catch (Exception ex) { _log.LogError(ex, "Guild Challenge participation hook failed for {Role}", s.Role?.Id); }
    }

    /// <summary>NPCConfig 4115001, the Kafra a won Whale stage shows (interaction 411500101).</summary>
    private const int StageKafraNpc = 4115001;

    /// <summary>
    /// (inferred) Where the members of a won one-scene stage land. The temple scene (sc_pm_monsterwhale_01_dg01) places its
    /// Kafra at point 75, on the airship's deck some 400 m from the temple and 20 m below it, with the effect point 93
    /// fx_ylmarta_npc on the same spot and point 76 15 m beside her; the win's story (3006) shatters the temple. Nothing
    /// in the client walks the members there, and left on the temple they have no way to her (in-game 19.12).
    /// </summary>
    private const long KafraLandingPoint = 76;

    /// <summary>A won one-scene stage whose Kafra stands in the room: its members still in that room land beside her.</summary>
    private async Task LandBesideStageKafraAsync(DungeonService.Attempt a, IEnumerable<GameSession> members)
    {
        if (!a.SceneActors.Any(u => u.NpcId == StageKafraNpc)
            || _catalog.ScenePoint(a.Plan.SceneEntry, KafraLandingPoint) is not { } point) return;
        // the members still in the room and ready: one detached or loading in is left where its client puts it
        var landing = members.Where(s => ReferenceEquals(s.DungeonAttempt, a) && s.InstanceId == a.Room.Id && s.Role != null && !s.SceneLoading);
        foreach (var s in landing.ToArray())
            await _dungeons.TeleportInRoomAsync(s, point);
    }
}
