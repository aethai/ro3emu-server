using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// HaloConfig auras: a player carrying a buff whose id has a HaloConfig row (Battle Chant 1150501/1150502 from its
/// skill's _kBuff1, King's Grace 1161401/1162001, Shield Defense 1161602, Holy Light 2328101, the adventure-card orbits
/// 15302101-15303901) puts the aura buff's target buffs (BuffRuleTables.HaloRule.Applied) on up to _iTargetMax units
/// within _iRadius, re-evaluated every _iTickTime. Only carried auras with target buffs are registered; an idle server
/// ticks nothing. The candidates come from the AOI grids (World.CollectPlayers, MapInstance.CollectNear) into reused
/// lists, and a tick sends nothing unless a target entered, left or lost its aura buff.
/// (inferred) A target keeps the aura buff while it stays in range, with the carrier buff's remaining time (an hour
/// for a permanent carrier, refreshed before it ends); leaving range or the carrier losing the aura removes it.
/// _ilsSuperposition 0 everywhere: one instance per target whoever's aura it is (the first carrier's stays). Nearest
/// targets first when more than the cap stand in range. Monster-carried auras (Madogear protection, siege orbits)
/// have no target buff in their rows and are not simulated.
/// </summary>
public sealed partial class BuffService
{
    private sealed class HaloInstance
    {
        public required GameSession Carrier { get; init; }
        public required long CarrierId { get; init; }
        /// <summary>The carrier's scene and its entry into it when the aura was registered: the aura lives on that map's
        /// loop, and a carrier that leaves or re-enters ends it there (<see cref="CarrierBuff"/>).</summary>
        public required long WorldScene { get; init; }
        public required long SceneGeneration { get; init; }
        public required long Guid { get; init; }
        public required BuffRuleTables.HaloRule Rule { get; init; }
        public long NextMs { get; set; }
        public bool Busy { get; set; }
        /// <summary>A target buff ending before this is given again (two ticks ahead, never past the carrier's own end).</summary>
        public long RefreshBefore { get; set; }
        /// <summary>Targets that hold this aura's buffs (GameSession or WorldUnit).</summary>
        public HashSet<object> Affected { get; } = new(ReferenceEqualityComparer.Instance);
        public HashSet<object> Desired { get; } = new(ReferenceEqualityComparer.Instance);
    }

    private sealed class NearestFirst : IComparer<(float D2, object Target)>
    {
        public static readonly NearestFirst Instance = new();
        public int Compare((float D2, object Target) a, (float D2, object Target) b) => a.D2.CompareTo(b.D2);
    }

    /// <summary>A loop's lists for collecting an aura's targets, reused every tick.</summary>
    private sealed class HaloScratch
    {
        public List<GameSession> Players { get; } = [];
        public List<WorldUnit> Units { get; } = [];
        public List<(float D2, object Target)> Candidates { get; } = [];
    }

    /// <summary>The carried auras by the loop of the carrier's map when each was registered. A carrier that leaves the map
    /// ends its aura there (<see cref="CarrierBuff"/>) and registers it again once the new scene is loaded
    /// (<see cref="ResendAsync"/>), so an entry never outlives its carrier's stay on the map.</summary>
    private readonly ShardLocal<List<HaloInstance>> _halos;
    private readonly ShardLocal<HaloScratch> _haloScratch;

    /// <summary>CombatService: may this player's aura treat that player as an enemy (territory/event PvP).</summary>
    internal Func<GameSession, GameSession, bool>? HaloHostilePlayer { get; set; }
    /// <summary>CombatService: may this player's aura reach that monster (same rule as its hits).</summary>
    internal Func<GameSession, MonsterUnit, bool>? HaloEnemyMonster { get; set; }

    internal int HaloCount => _halos.All.Sum(list => list.Count);

    private void TrackHalo(GameSession carrier, ActiveBuff buff)
    {
        // A carrier still loading registers it when the scene is loaded (ResendAsync): its first tick would end it.
        if (carrier.Role == null || carrier.SceneLoading || !Rules.Halos.TryGetValue(buff.ConfigId, out var rule) || rule.Applied.Length == 0) return;
        var halos = _halos.For(carrier);
        foreach (var halo in halos)
            if (halo.Guid == buff.Guid && ReferenceEquals(halo.Carrier, carrier) && halo.SceneGeneration == carrier.SceneGeneration) return;
        halos.Add(new HaloInstance
        {
            Carrier = carrier, CarrierId = carrier.Role.Id, Guid = buff.Guid, Rule = rule, NextMs = _loop.NowMs,
            WorldScene = carrier.WorldScene, SceneGeneration = carrier.SceneGeneration,
        });
    }

    private static ActiveBuff? CarrierBuff(HaloInstance halo, long now)
    {
        var carrier = halo.Carrier;
        if (carrier.Role?.Id != halo.CarrierId || carrier.Dead || carrier.SceneLoading
            || carrier.WorldScene != halo.WorldScene || carrier.SceneGeneration != halo.SceneGeneration) return null;
        foreach (var buff in carrier.Buffs) if (buff.Guid == halo.Guid) return buff.ExpireMs > now ? buff : null;
        return null;
    }

    private void TickHalos(int shard, long now)
    {
        var halos = _halos[shard];
        for (int i = halos.Count - 1; i >= 0; i--)
        {
            var halo = halos[i];
            if (halo.Busy || now < halo.NextMs) continue;
            halo.NextMs = now + halo.Rule.TickMs;
            // A sleeping solo-world bot's aura reaches nobody new until its map wakes.
            if (Bots.BotBrain.Sleeps(halo.Carrier)) continue;
            var carried = CarrierBuff(halo, now);
            if (carried == null)
            {
                halos[i] = halos[^1];
                halos.RemoveAt(halos.Count - 1);
                halo.Desired.Clear();
                if (halo.Affected.Count == 0) continue;
                halo.Busy = true;
                // On the aura's map, where its targets are: the carrier may already be on another.
                _loop.TrackRuntimeDetached(halo.WorldScene, "aura end", () => ReconcileHaloAsync(halo, 0));
                continue;
            }
            CollectHaloTargets(halo, _haloScratch[shard]);
            halo.RefreshBefore = Math.Min(now + 2L * halo.Rule.TickMs, carried.ExpireMs - 1);
            bool changed = !halo.Desired.SetEquals(halo.Affected);
            // A target that lost the buff (dispelled, cleared by death) or whose buff ends within two ticks gets it again.
            if (!changed)
                foreach (var target in halo.Affected)
                    if (!HoldsAura(target, halo, halo.RefreshBefore)) { changed = true; break; }
            if (!changed) continue;
            long remaining = carried.ExpireMs == long.MaxValue ? 3_600_000 : carried.ExpireMs - now;
            int duration = (int)Math.Clamp(remaining, halo.Rule.TickMs * 3L, int.MaxValue);
            halo.Busy = true;
            _loop.TrackRuntimeDetached(halo.WorldScene, "aura tick", () => ReconcileHaloAsync(halo, duration));
        }
    }

    /// <summary>The aura's current targets into <c>Desired</c>, nearest first up to the cap.</summary>
    private void CollectHaloTargets(HaloInstance halo, HaloScratch scratch)
    {
        var (players, units, candidates) = (scratch.Players, scratch.Units, scratch.Candidates);
        var carrier = halo.Carrier;
        var rule = halo.Rule;
        float x = carrier.Position.X, z = carrier.Position.Z;
        long scene = carrier.WorldScene;
        candidates.Clear();
        players.Clear();
        _world.CollectPlayers(scene, x, z, rule.Radius, players);
        foreach (var p in players)
        {
            if (p.Role == null || p.Dead || p.SceneLoading) continue;
            if (ReferenceEquals(p, carrier))
            {
                if (rule.IncludeSelf) candidates.Add((-1, p)); // the carrier first, inside the cap
                continue;
            }
            if ((HaloHostilePlayer?.Invoke(carrier, p) == true) != rule.Hostile) continue;
            float dx = p.Position.X - x, dz = p.Position.Z - z;
            candidates.Add((dx * dx + dz * dz, p));
        }
        if (rule.Hostile)
        {
            units.Clear();
            _world.TryMap(scene)?.CollectNear(x, z, rule.Radius, units);
            foreach (var unit in units)
            {
                if (unit is not MonsterUnit m || m.Dead || m.Hp <= 0 || HaloEnemyMonster?.Invoke(carrier, m) == false) continue;
                float dx = m.X - x, dz = m.Z - z;
                candidates.Add((dx * dx + dz * dz, m));
            }
        }
        if (candidates.Count > rule.TargetMax) candidates.Sort(NearestFirst.Instance);
        halo.Desired.Clear();
        for (int k = 0; k < candidates.Count && k < rule.TargetMax; k++) halo.Desired.Add(candidates[k].Target);
    }

    /// <summary>Does the target hold a live buff of every one the aura applies, from any carrier (superposition 0).</summary>
    private bool HoldsAura(object target, HaloInstance halo, long until)
    {
        foreach (int id in halo.Rule.Applied)
        {
            bool found = false;
            if (target is GameSession p)
            {
                foreach (var b in p.Buffs) if (b.ConfigId == id && b.ExpireMs > until) { found = true; break; }
            }
            else if (target is WorldUnit u && TryUnitBuffs(u, out var list))
                foreach (var b in list) if (b.ConfigId == id && b.ExpireMs > until) { found = true; break; }
            if (!found) return false;
        }
        return true;
    }

    private async Task ReconcileHaloAsync(HaloInstance halo, int durationMs)
    {
        try
        {
            foreach (var target in halo.Affected)
                if (!halo.Desired.Contains(target)) await TakeAuraAsync(target, halo);
            foreach (var target in halo.Desired)
                if (!halo.Affected.Contains(target) || StacksEveryTick(halo) || !HoldsAura(target, halo, halo.RefreshBefore))
                    await GiveAuraAsync(target, halo, durationMs);
            halo.Affected.Clear();
            halo.Affected.UnionWith(halo.Desired);
        }
        finally { halo.Busy = false; }
    }

    /// <summary>King's Grace: "Up to ${10} enemies within range gain ${5}% [Slow] every ${9} seconds, stacking up to ${10} times. At ${10} stacks" it becomes a Stun of ${6} s.</summary>
    private const int KingsGraceAuraGroup = 11620, KingsGraceSlowGroup = 11621, KingsGraceStacks = 5, Stun = 901601, KingsGraceStunMs = 1000;

    private static bool StacksEveryTick(HaloInstance halo) => halo.Rule.Id / 100 == KingsGraceAuraGroup;

    private async Task GiveAuraAsync(object target, HaloInstance halo, int durationMs)
    {
        if (durationMs <= 0) return;
        if (StacksEveryTick(halo) && target is WorldUnit slowed && _world.TryMap(slowed.WorldScene)?.Contains(slowed) == true)
        {
            foreach (int id in halo.Rule.Applied) await AddSupportAsync(slowed, id, durationMs, halo.CarrierId);
            if (UnitPiles(slowed, KingsGraceSlowGroup) >= KingsGraceStacks)
            {
                await TakeAuraAsync(slowed, halo);
                await AddSupportAsync(slowed, Stun, KingsGraceStunMs, halo.CarrierId);
            }
            return;
        }
        foreach (int id in halo.Rule.Applied)
        {
            if (target is GameSession p)
            {
                // A target that left the aura's map meanwhile is not given it there.
                if (p.Role == null || p.SceneLoading || p.WorldScene != halo.WorldScene
                    || p.Buffs.Any(b => b.ConfigId == id && b.ExpireMs > halo.RefreshBefore)) continue;
                await AddAsync(p, id, durationMs, halo.CarrierId);
            }
            else if (target is WorldUnit unit && _world.TryMap(unit.WorldScene)?.Contains(unit) == true)
            {
                if (TryUnitBuffs(unit, out var list) && list.Any(b => b.ConfigId == id && b.ExpireMs > halo.RefreshBefore)) continue;
                await AddSupportAsync(unit, id, durationMs, halo.CarrierId);
            }
        }
    }

    /// <summary>Remove this carrier's aura buffs from a target (another carrier's instance stays).</summary>
    private async Task TakeAuraAsync(object target, HaloInstance halo)
    {
        foreach (int id in halo.Rule.Applied)
        {
            if (target is GameSession p)
            {
                // A target that left the map lost the aura buffs with the scene (_iSceneClear 1 on every applied row).
                if (p.WorldScene == halo.WorldScene
                    && p.Buffs.FirstOrDefault(b => b.ConfigId == id && b.SourceId == halo.CarrierId) is { } buff) await RemoveAsync(p, buff);
            }
            else if (target is WorldUnit unit && TryUnitBuffs(unit, out var list)
                     && list.FirstOrDefault(b => b.ConfigId == id && b.SourceId == halo.CarrierId) is { } unitBuff)
                await RemoveUnitBuffAsync(unit, unitBuff);
        }
    }
}
