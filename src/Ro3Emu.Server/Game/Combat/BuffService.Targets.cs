using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Stage E1.3 of the loop split: what the service keeps for one target lives on that target (a session slot for a
/// player, a unit slot for a monster or NPC), so it follows a player to another loop and dies with a unit. Each loop
/// steps the targets it owns: its own sessions, and the units with buff state on its maps (<c>_buffedUnits</c>). The
/// auras are kept per loop of their carrier.
/// </summary>
public sealed partial class BuffService
{
    /// <summary>One target's buff bookkeeping; every collection is made on first use.</summary>
    private sealed class TargetBuffs
    {
        /// <summary>A unit's live buffs (a player's are <see cref="GameSession.Buffs"/>).</summary>
        public List<ActiveBuff>? Buffs;
        /// <summary>The target's buffs that tick (BuffService.Periodic), one per buff GUID.</summary>
        public List<PeriodicEffect>? Periodic;
        /// <summary>Crowd-control decay histories by SpecialStatusDecay row.</summary>
        public Dictionary<int, BuffRuleTables.DecayTrack>? Decay;
        public long NextDecaySweepMs;
        /// <summary>Praefatio charges left by buff GUID (a player's).</summary>
        public Dictionary<long, int>? ImmunityCharges;
        /// <summary>Expiries queued and not yet finished, by buff GUID, with the time each was queued.</summary>
        public Dictionary<long, long>? Expiring;
        /// <summary>Time a stale-control reconciliation was queued for this player (0 when idle).</summary>
        public long ControlReconcileMs;
        /// <summary>A control-state change was recomputed in memory without its 31048 broadcast succeeding yet.</summary>
        public bool ControlSyncPending;
        /// <summary>Monotonic stamp of the latest 31048 control broadcast queued for this player.</summary>
        public long ControlSyncStamp;
        /// <summary>A unit's loop when its state was made: the <c>_buffedUnits</c> set it is in.</summary>
        public int Shard;

        public bool Empty => (Buffs?.Count ?? 0) == 0 && (Periodic?.Count ?? 0) == 0 && (Decay?.Count ?? 0) == 0
            && (ImmunityCharges?.Count ?? 0) == 0 && (Expiring?.Count ?? 0) == 0;
    }

    private static readonly SessionSlot<TargetBuffs> PlayerTargetSlot = new();
    private static readonly UnitSlot<TargetBuffs> UnitTargetSlot = new();
    private readonly SessionMap<TargetBuffs> _playerTargets = new(PlayerTargetSlot);
    private readonly UnitMap<TargetBuffs> _unitTargets = new(UnitTargetSlot);

    /// <summary>The units with buff state, by the loop of the map each was on when its state was made.</summary>
    private readonly ShardLocal<HashSet<WorldUnit>> _buffedUnits;
    private readonly ShardLocal<List<WorldUnit>> _unitPass;

    private TargetBuffs TargetOf(GameSession p) => _playerTargets.GetOrCreateValue(p);

    private TargetBuffs TargetOf(WorldUnit unit)
    {
        if (_unitTargets.TryGetValue(unit, out var target)) return target;
        target = new TargetBuffs { Shard = _loop.Shards?.ShardOf(unit.WorldScene) ?? LoopShards.World };
        _unitTargets.AddOrUpdate(unit, target);
        _buffedUnits[target.Shard].Add(unit);
        return target;
    }

    /// <summary>The unit's buff list (empty lists included), as the uid-keyed table gave it.</summary>
    private bool TryUnitBuffs(WorldUnit unit, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out List<ActiveBuff>? buffs)
    {
        buffs = _unitTargets.TryGetValue(unit, out var target) ? target.Buffs : null;
        return buffs != null;
    }

    /// <summary>The unit's buff list, created with its state on first use.</summary>
    private List<ActiveBuff> UnitBuffList(WorldUnit unit) => TargetOf(unit).Buffs ??= [];

    /// <summary>A unit left its map: its buff state goes with it (the buffs end without a word, as the uid table's did).
    /// The set is the one the state was filed in: the map may be closed (and unplaced) by now.</summary>
    private void ForgetUnit(WorldUnit unit)
    {
        if (_unitTargets.Remove(unit, out var target)) _buffedUnits[target.Shard].Remove(unit);
    }

    /// <summary>One loop's step of its units: their ticking buffs first (a tick due at the expiry moment still lands),
    /// then their expiries and decay histories. A unit whose state emptied leaves the set.</summary>
    private void TickUnits(int shard, long now)
    {
        var units = _buffedUnits[shard];
        if (units.Count == 0) return;
        var pass = _unitPass[shard];
        pass.Clear();
        pass.AddRange(units);
        foreach (var unit in pass)
        {
            if (!_unitTargets.TryGetValue(unit, out var target)) { units.Remove(unit); continue; }
            TickPeriodic(target, now);
            ExpireUnitBuffs(unit, target, now);
            SweepDecay(target, now);
            if (target.Empty && _unitTargets.Remove(unit)) units.Remove(unit);
        }
        pass.Clear();
    }

    private void ExpireUnitBuffs(WorldUnit unit, TargetBuffs target, long now)
    {
        if (target.Buffs is { } list && AnyExpired(list, now)) ExpireUnitBuffs(unit, target, list, now);
    }

    // Apart from the check above: its lambdas capture unit and now, and C# allocates that closure on entry to the method
    // that declares them, so every buffed unit paid for one on every tick (89 MB a minute with 300 players, 17.12).
    private void ExpireUnitBuffs(WorldUnit unit, TargetBuffs target, List<ActiveBuff> list, long now)
    {
        // A unit's buff lives only in memory (RemoveUnitBuffAsync writes nothing): no role or realm reservation.
        foreach (var buff in list.Where(b => b.ExpireMs <= now).ToList())
            ExpireOnce(target, buff, "unit buff expiration", () => RemoveUnitBuffAsync(unit, buff), runtime: true, map: unit.WorldScene);
    }
}
