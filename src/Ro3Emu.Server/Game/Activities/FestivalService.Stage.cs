using Romsg;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The quiz stage of Festival Invitation: the answer circles' head counters, the question draw and Bobo's lines.
/// </summary>
public sealed partial class FestivalService
{
    /// <summary>NPCConfig 101000 and 101002 (UnitConfig 35081 / 35083 "correct" / "wrong white circle"): _iNPCSubType 24 RainbowKoiCount,
    /// whose head widget (UI_Sys_ActivityEvening_RainbowKoiCountWidgetCtrl) shows var 1101 / 1109 when its first value is
    /// the circle's own unit id.</summary>
    private const int TrueCircleNpc = 101000, FalseCircleNpc = 101002;
    /// <summary>sc_prontera_001_dg01 regions 25 "正确区域人数检测" / 26 "错误区域人数检测": the player count zones, the same
    /// circles as the answer zones 27/28.</summary>
    private const int CountTrue = 25, CountFalse = 26;
    /// <summary>DungeonVariableConfig CPlayersNumberInCircle / CPlayersNumberInFalseCircle: [circle unit id, count, cap].</summary>
    private const int InTrueCircleVar = 1101, InFalseCircleVar = 1109;
    private const uint SystemBroadcast = 1022;
    /// <summary>ChatConfig: 5409 "That's correct!", 5410 "Sorry, that's the wrong answer~" (Bobo), 5412 "Congratulations to
    /// ${1} for winning First Place", 5413 "no one took first place".</summary>
    private const int CorrectChat = 5409, WrongChat = 5410, QuestionChat = 5411, WinnerChat = 5412, NoWinnerChat = 5413;
    /// <summary>Below 2^53: the client's interaction scan holds unit ids as doubles (see DungeonService.SceneActorUidBase).</summary>
    private const long CircleUidBase = (1L << 52) | (1L << 45);
    private long _circleSerial;
    private (long True, long False)? _circles;
    /// <summary>The stage floor: the scene's born point height (the quiz ground is flat).</summary>
    private float _floorY;

    /// <summary>LuckyMaxQuestionNum questions of RainbowKoiQuestionConfig, drawn at random per occurrence (inferred: the
    /// client only reads the drawn list, var 1107 and InitData.QuestionIds).</summary>
    private long[] DrawQuestions()
    {
        long[] ids = [.. RainbowKoiQuestionConfig.All(_data).Select(q => q.Id).Where(id => id > 0)];
        Random.Shared.Shuffle(ids);
        return ids[..(int)Math.Clamp(PublicParams.Of(_data).LuckyMaxQuestionNum ?? 15, 1, ids.Length)];
    }

    /// <summary>The two counting circles at the count zones' centres (inferred placement: the scene editor holds no NPC
    /// for them), shown as NPCs (entity type 2) like the guild league's capture circles.</summary>
    private async Task ShowCirclesAsync(InstanceService.Room room)
    {
        if (!_zones.TryGetValue(CountTrue, out var yes) || !_zones.TryGetValue(CountFalse, out var no)) return;
        long trueUid = await CircleAsync(room, TrueCircleNpc, yes), falseUid = await CircleAsync(room, FalseCircleNpc, no);
        _circles = (trueUid, falseUid); // once per room, whatever was added
    }

    /// <summary>The festival map's head count: DungeonConfig _iRoleCntLimit (20 without the row).</summary>
    private long RoomCap() => DungeonConfig.Get(_data, Dungeon) is { } config ? Math.Max(1, config.RoleCntLimit) : 20;

    private async Task<long> CircleAsync(InstanceService.Room room, int npc, Zone zone)
    {
        var unit = new SceneActorUnit
        {
            Uid = CircleUidBase | Interlocked.Increment(ref _circleSerial), SceneEntry = room.SceneEntry, InstanceId = room.Id,
            X = zone.Region.X, Y = _floorY, Z = zone.Region.Z, NpcId = npc, Point = 0, EntityType = 2, Camp = 0, Name = "",
        };
        return await _instances.AddPropAsync(room, unit) ? unit.Uid : 0;
    }

    /// <summary>Vars 1101 / 1109: how many candidates still answering stand in each circle; the cap is the room's
    /// _iRoleCntLimit (inferred), the number turns red at it.</summary>
    private void AddCircleCounts(DungeonBaseInfoNotify result, Round r)
    {
        if (_circles is not { } circles || _room == null) return;
        long cap = RoomCap();
        var standing = _room.ActiveMembers.Select(m => m.Session)
            .Where(s => s.Role != null && s.InstanceId == _room.Id && !s.SceneLoading && !s.Dead
                && r.Candidates.TryGetValue(s.Role.Id, out var c) && c.Entered && !c.Eliminated && !c.GiveUp)
            .Select(s => s.Position).ToArray();
        if (circles.True != 0) result.Vars.Add(Var(InTrueCircleVar, circles.True, standing.Count(_zones[CountTrue].Contains), cap));
        if (circles.False != 0) result.Vars.Add(Var(InFalseCircleVar, circles.False, standing.Count(_zones[CountFalse].Contains), cap));
    }

    /// <summary>Bobo's 5411 "Here comes the question" to each candidate still answering, when a question opens.</summary>
    private async Task QuestionOpenedAsync(Round before, Round now)
    {
        if (_room is not { Closed: false } room || now.Cycle != before.Cycle || now is not { Phase: 1, Complete: false }
            || before.Phase == 1 && before.Question == now.Question) return;
        foreach (var s in room.ActiveMembers.Select(m => m.Session).Where(s => s.InstanceId == room.Id && !s.SceneLoading).ToArray())
            if (s.Role is { } role && now.Candidates.TryGetValue(role.Id, out var c) && c.Entered && !c.Eliminated && !c.GiveUp)
                await s.SendGameAsync(SystemBroadcast, new SystemBoardCastMsgNtf { Source = MsgSource.System, ChatId = QuestionChat });
    }

    /// <summary>Bobo's verdict to each candidate judged this question.</summary>
    private async Task AnswerFeedbackAsync(Round r, Dictionary<long, GameSession> online, List<Candidate> wrong)
    {
        foreach (var (id, c) in r.Candidates.Where(c => c.Value.Entered && !c.Value.GiveUp && (wrong.Contains(c.Value) || !c.Value.Eliminated)))
            if (online.TryGetValue(id, out var s) && _room != null && s.InstanceId == _room.Id)
                await s.SendGameAsync(SystemBroadcast, new SystemBoardCastMsgNtf
                { Source = MsgSource.System, ChatId = wrong.Contains(c) ? WrongChat : CorrectChat });
    }

    /// <summary>5412 with the winner's name, or 5413, to everyone online (ChatConfig _kSceneID [2, ...]: a blacklist, the
    /// client hides them only on the Eat-Chicken maps). With several first places the lowest role id is named, and an
    /// occurrence nobody entered announces nothing (both inferred).</summary>
    private Task AnnounceWinnerAsync(Round r)
    {
        if (!r.Candidates.Values.Any(c => c.Entered)) return Task.CompletedTask;
        long winner = r.Candidates.FirstOrDefault(c => c.Value.Rank == 1 && !c.Value.GiveUp).Key;
        var ntf = new SystemBoardCastMsgNtf { Source = MsgSource.System, ChatId = winner == 0 ? NoWinnerChat : WinnerChat };
        if (winner != 0)
            ntf.ParamList[1] = new ChatParameter { Params = { _sessions.Players().FirstOrDefault(s => s.Role?.Id == winner)?.Role?.Name ?? "" }, Type = ChatParamType.ChatParamString };
        return RoleFanout.EachOnSessionAsync(_sessions.Players().Where(s => s.Role != null), s => s.SendGameAsync(SystemBroadcast, ntf));
    }
}
