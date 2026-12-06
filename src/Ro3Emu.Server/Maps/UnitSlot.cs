namespace Ro3Emu.Server.Maps;

/// <summary>
/// Typed per-unit state key owned by a service (stage E1.3): an integer index into the unit's slot array, so state that
/// lives as long as a monster or NPC sits on the unit instead of in a service's table. A slot dies with its unit, like
/// a <c>ConditionalWeakTable</c> entry; removing the unit from its map does not clear it (a kill's reward may still read
/// it). Declare it <c>static readonly</c>: the index is fixed for the process.
/// </summary>
public sealed class UnitSlot<T> where T : class
{
    internal int Index { get; } = UnitSlotRegistry.Register();
}

internal static class UnitSlotRegistry
{
    private static int _count;

    internal static int Register() => Interlocked.Increment(ref _count) - 1;
}

/// <summary>
/// A service's "unit -> value" table kept on the units in a <see cref="UnitSlot{T}"/>: the calls of a dictionary and of a
/// <c>ConditionalWeakTable</c> for a per-unit table that is never enumerated. Every access counts as a touch of the
/// unit's map (LoopShards.TouchMap).
/// </summary>
public sealed class UnitMap<T>(UnitSlot<T> slot) where T : class
{
    public bool TryGetValue(WorldUnit unit, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T value)
    {
        value = unit.GetSlot(slot);
        return value != null;
    }

    public T this[WorldUnit unit]
    {
        get => unit.GetSlot(slot) ?? throw new KeyNotFoundException("The unit has no entry.");
        set => unit.SetSlot(slot, value);
    }

    public bool ContainsKey(WorldUnit unit) => unit.GetSlot(slot) != null;

    public bool Remove(WorldUnit unit) => Remove(unit, out _);

    public bool Remove(WorldUnit unit, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T value)
    {
        value = unit.GetSlot(slot);
        if (value == null) return false;
        unit.SetSlot(slot, null);
        return true;
    }

    public void AddOrUpdate(WorldUnit unit, T value) => unit.SetSlot(slot, value);

    public void Add(WorldUnit unit, T value)
    {
        if (unit.GetSlot(slot) != null) throw new ArgumentException("The unit already has an entry.", nameof(unit));
        unit.SetSlot(slot, value);
    }

    public T GetOrCreateValue(WorldUnit unit, Func<T> create)
    {
        if (unit.GetSlot(slot) is { } value) return value;
        value = create();
        unit.SetSlot(slot, value);
        return value;
    }
}
