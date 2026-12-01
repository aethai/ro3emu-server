using System.Text.Json;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;
using Romsg;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The Bonfire Party's Live Coals and fruit waves (issue #785). From the client data:
/// <list type="bullet">
/// <item>A picked-up seed gives its CampFireSeed._iBuffid (7020001-3: BuffConfig _iBuffID 70200, _iTime -1, so it lasts
/// until spent), not EXP. The fire's interaction 41002101 (NPCInteractConfig) asks for condition 7000076 and runs
/// action 308; with the coal in hand the coal is spent and its CampFireSeed._iExp goes to the guild's fire, as the
/// Prologue's stage text says ("gather them and add them to the Bonfire"). CampFirePlayerInfo.addSeedCount counts the
/// coals a player delivered.</item>
/// <item>CampFireAffixNewConfig action 25 (the fruit cohort of phases 2-4) repeats every _iInterval (30000) for
/// _iTriggerTime (8) waves: each wave tops the cohort up to PublicParamConfig.CampfireMonsterLimit alive, as the stage
/// text says ("Every 30 seconds, Monsters will cause trouble"). A kill no longer brings its successor at once.</item>
/// </list>
/// Inferred: condition 7000076 is the carry buff (it is not in the exported condition tables; the buff group is the only
/// state a seed leaves); a player carries one coal at a time; a wave the server misses (a stall) is not run later.
/// </summary>
public sealed partial class GuildCampfireService
{
    /// <summary>BuffConfig _iBuffID of the carried Live Coals (CampFireSeed._iBuffid 7020001-3).</summary>
    internal const int CarryGroup = 70200;
    private const long FruitAction = 25;

    /// <summary>The last fruit wave run per room and phase (RunFruitWaves).</summary>
    private readonly Dictionary<(long Room, int Stage), int> _fruitWave = [];

    /// <summary>41002101 at the fire: in reach and with a Live Coal in hand.</summary>
    private int FireError(GameSession session, NpcInteractionReq req)
    {
        if (req.InteractionId != FireInteraction || FirePoint() is not { } fire) return ErrorCodes.NpcParameter;
        if (!Near(session, fire, 10)) return ErrorCodes.NpcTooFar;
        return _buffs.HoldsBuffGroup(session, CarryGroup) ? 0 : ErrorCodes.NpcParameter;
    }

    /// <summary>Spends the carried coal and adds its CampFireSeed._iExp to the guild's fire.</summary>
    private async Task<int> DeliverCoalAsync(GameSession session, long roomId, Ownership.AttachmentLease? attachment)
    {
        if (GuildId(session) is not { } guild || session.Role is not { Id: var role }) return ErrorCodes.NotInGuild;
        using var scope = await EnterWithGuildGateAsync("campfire/coal", guild, [role]);
        try
        {
            if (!ReferenceEquals(session.Attachment, attachment) || session.Role?.Id != role || GuildId(session) != guild
                || RoomFor(session)?.Id != roomId)
                return ErrorCodes.NotInGuild;
            if (!Open(session) || !Running(CurrentStage())) return ErrorCodes.FeatureUnavailable;
            var coal = session.Buffs.FirstOrDefault(b => b.ExpireMs > _loop.NowMs
                && BuffConfig.Get(_data, b.ConfigId)?.BuffId == CarryGroup);
            if (coal == null) return ErrorCodes.NpcParameter;
            long exp = CampFireSeed.All(_data).FirstOrDefault(r => r.BuffId == coal.ConfigId) is { Row.ValueKind: JsonValueKind.Object } seed
                ? seed.Exp : 0;
            var next = Read(guild);
            if (exp > 0) next.Exp = Math.Min(MaxExp(), checked(next.Exp + exp));
            next.Delivered[role] = next.Delivered.GetValueOrDefault(role) + 1;
            await SaveAsync(guild, next, session);
            await _buffs.RemoveAsync(session, coal);
            await PlayerInfoAsync(session);
            return 0;
        }
        finally { Gate(guild).Release(); }
    }

    /// <summary>Action 25's repetition in <paramref name="stage"/>: its _iInterval and _iTriggerTime.</summary>
    private (long IntervalMs, int Waves)? FruitSchedule(int stage) =>
        CampFireAffixNewConfig.All(_data).FirstOrDefault(r => r.Phase == stage && r.ActionType == FruitAction)
            is { Row.ValueKind: JsonValueKind.Object, Interval: > 0 } row
            ? (row.Interval, (int)Math.Clamp(row.TriggerTime, 1, int.MaxValue)) : null;

    /// <summary>The fruit wave of <paramref name="stage"/> due at <paramref name="second"/> (0 at the phase start), or -1.</summary>
    private int FruitWaveDue(int stage, long second)
    {
        if (FruitSchedule(stage) is not var (interval, waves)) return -1;
        long elapsed = (second - StartTime()) * 1000 - PhaseStart(stage);
        if (elapsed < 0) return -1;
        long wave = elapsed / interval;
        return wave < waves ? (int)wave : -1;
    }

    /// <summary>Tick: each live room's due fruit wave, once per room, phase and wave.</summary>
    private void RunFruitWaves(IEnumerable<(long Guild, InstanceService.Room Room)> rooms, int stage, long day, long second)
    {
        if (stage is < 2 or > 4) return;
        int wave = FruitWaveDue(stage, second);
        if (wave <= 0) return;
        foreach (var (guild, room) in rooms)
        {
            if (room.Closed || _eventDay.GetValueOrDefault(room.Id) != day || !_fruitCreated.ContainsKey((room.Id, stage))
                || _fruitWave.GetValueOrDefault((room.Id, stage), -1) >= wave) continue;
            _fruitWave[(room.Id, stage)] = wave;
            _loop.TrackLegacyDetached("campfire fruit wave", () => TopUpFruitAsync(guild, room, stage));
        }
    }

    /// <summary>One wave: the cohort topped up to CampfireMonsterLimit alive, within the phase's total.</summary>
    private async Task TopUpFruitAsync(long guild, InstanceService.Room room, int stage)
    {
        if (room.Closed || CurrentStage() != stage || FruitPlan(stage) is not { } plan) return;
        int cap = Math.Clamp((int)(PublicParams.Of(_data).CampfireMonsterLimit ?? 10), 1, plan.Count);
        int alive = _fruitActors.Count(a => a.Value.Room == room.Id && a.Value.Stage == stage);
        for (int i = alive; i < cap; i++)
            if (await SpawnOneFruitAsync(guild, room, stage, plan) == null) break;
    }
}
