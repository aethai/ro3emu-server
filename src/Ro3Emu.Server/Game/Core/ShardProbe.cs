using System.Runtime.CompilerServices;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The probe pattern of the persistence tickers (achievements, First Heart, power): roles a hook marked plus a rolling
/// slice of all players, probed read-only, with a refresh posted to the role's own loop when something changed. Kept
/// once per loop (<see cref="IShardTicker"/>): a mark goes to the loop that owns the session now, and a loop that drains
/// a mark for a session another loop owns by then hands it over without reading the session.
/// </summary>
public sealed class ShardProbe(GameLoop loop, int sweepSlices)
{
    private sealed class State
    {
        public readonly HashSet<GameSession> Dirty = [], Probe = [];
        public int Cursor;
    }

    private readonly ShardLocal<State> _state = new(loop, () => new State());

    /// <summary>A hook saw the role's state change: probe it at the next step of its loop. A hook on another loop (a world
    /// service's commit) marks it there (stage E1.5).</summary>
    public void Mark(GameSession s)
    {
        if (loop.OffOwnerLoop(s))
        {
            loop.PostRuntimeOn(s, () => { Mark(s); return Task.CompletedTask; }, "probe mark");
            return;
        }
        loop.Shards?.Touch(s, "dirty");
        _state.For(s).Dirty.Add(s);
    }

    /// <summary>Probe the role again at this loop's next step (a map switch in flight, a throttle).</summary>
    public void Again(ShardView shard, GameSession s) => _state[shard.Shard].Dirty.Add(s);

    /// <summary>
    /// This loop's step: its marked roles and its share of the rolling sweep (every player once per
    /// <c>sweepSlices</c> steps). The set is reused by the next step of the same loop.
    /// </summary>
    public IReadOnlyCollection<GameSession> Take(ShardView shard)
    {
        var state = _state[shard.Shard];
        var probe = state.Probe;
        probe.Clear();
        foreach (var s in state.Dirty)
        {
            int owner = loop.Shards?.ShardOf(s) ?? LoopShards.World;
            if (owner == shard.Shard) probe.Add(s);
            else Mark(s); // moved to another loop since the mark: marked there, by that loop (stage E1.5)
        }
        state.Dirty.Clear();
        var all = shard.Players;
        if (all.Count > 0)
        {
            int slice = (all.Count + sweepSlices - 1) / sweepSlices;
            for (int i = 0; i < slice; i++) probe.Add(all[(state.Cursor + i) % all.Count]);
            state.Cursor = (state.Cursor + slice) % all.Count;
        }
        return probe;
    }
}

/// <summary>
/// "A refresh of this role is already posted": the dedupe mark of a posted refresh. It lives on the session, so it
/// follows the posted work to whichever loop owns the session, and a new role starts unmarked.
/// </summary>
public sealed class PostedMark
{
    private readonly SessionSlot<StrongBox<bool>> _slot = new();

    public bool IsSet(GameSession s) => s.GetSlot(_slot)?.Value == true;

    /// <summary>
    /// Sets the mark and returns it (null when it was already set). The posted work and its discard clear the returned
    /// box, so a refresh posted for a role that was switched away never clears the new role's mark.
    /// </summary>
    public StrongBox<bool>? TrySet(GameSession s)
    {
        var mark = s.GetOrCreateSlot(_slot);
        if (mark.Value) return null;
        mark.Value = true;
        return mark;
    }
}
