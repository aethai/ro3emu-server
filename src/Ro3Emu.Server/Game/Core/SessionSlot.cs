namespace Ro3Emu.Server.Game;

/// <summary>
/// Typed per-session state key owned by a service. Indexed by an integer slot for O(1) array lookup on
/// <see cref="GameSession"/>, with optional automatic clearing in <see cref="GameSession.ClearRoleLoadState"/>.
/// </summary>
public sealed class SessionSlot<T>(bool clearOnRoleReset = true) where T : class
{
    internal int Index { get; } = SessionSlotRegistry.Register(clearOnRoleReset);
    internal bool ClearOnRoleReset { get; } = clearOnRoleReset;
}

internal static class SessionSlotRegistry
{
    private static readonly object Sync = new();
    private static bool[] _clearOnRoleReset = [];
    private static int _count;

    internal static int Register(bool clearOnRoleReset)
    {
        lock (Sync)
        {
            int index = _count++;
            if (index >= _clearOnRoleReset.Length)
                Array.Resize(ref _clearOnRoleReset, Math.Max(index + 1, _clearOnRoleReset.Length == 0 ? 16 : _clearOnRoleReset.Length * 2));
            _clearOnRoleReset[index] = clearOnRoleReset;
            return index;
        }
    }

    internal static void ClearRoleSlots(object?[] slots)
    {
        if (slots.Length == 0) return;
        bool[] flags;
        int count;
        lock (Sync)
        {
            flags = _clearOnRoleReset;
            count = Math.Min(_count, slots.Length);
        }
        for (int i = 0; i < count; i++)
            if (flags[i]) slots[i] = null;
    }
}

/// <summary>
/// A service's "session -> value" table kept on the sessions in a <see cref="SessionSlot{T}"/>, whose
/// <c>clearOnRoleReset</c> decides whether entries survive role select. The dictionary calls a hot path reads (a PvP
/// hit's match lookup) become slot reads on the session, counted by <see cref="LoopShards"/> when another loop reads or
/// writes them. The service adds and removes entries itself. It also has the calls of a
/// <c>ConditionalWeakTable</c> (<c>GetValue</c>, <c>AddOrUpdate</c>, <c>Add</c>, <c>GetOrCreateValue</c>), for the
/// per-session tables that were one.
/// </summary>
public sealed class SessionMap<T>(SessionSlot<T> slot) where T : class
{
    public bool TryGetValue(GameSession s, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T value)
    {
        value = s.GetSlot(slot);
        return value != null;
    }

    public T this[GameSession s]
    {
        get => s.GetSlot(slot) ?? throw new KeyNotFoundException("The session has no entry.");
        set => s.SetSlot(slot, value);
    }

    public T? GetValueOrDefault(GameSession s) => s.GetSlot(slot);

    public bool ContainsKey(GameSession s) => s.GetSlot(slot) != null;

    public bool Remove(GameSession s) => Remove(s, out _);

    public bool Remove(GameSession s, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T value)
    {
        value = s.GetSlot(slot);
        if (value == null) return false;
        s.SetSlot(slot, null);
        return true;
    }

    public T GetValue(GameSession s, Func<GameSession, T> create)
    {
        if (s.GetSlot(slot) is { } value) return value;
        value = create(s);
        s.SetSlot(slot, value);
        return value;
    }

    public void AddOrUpdate(GameSession s, T value) => s.SetSlot(slot, value);

    public void Add(GameSession s, T value)
    {
        if (s.GetSlot(slot) != null) throw new ArgumentException("The session already has an entry.", nameof(s));
        s.SetSlot(slot, value);
    }
}

/// <summary>
/// A service's set of sessions kept on the sessions in a <see cref="SessionSlot{T}"/>: the <c>HashSet</c> calls
/// (<c>Add</c>, <c>Remove</c>, <c>Contains</c>) for a per-session flag that is never enumerated.
/// </summary>
public sealed class SessionSet(SessionSlot<object> slot)
{
    private static readonly object Member = new();

    public bool Contains(GameSession s) => s.GetSlot(slot) != null;

    public bool Add(GameSession s)
    {
        if (s.GetSlot(slot) != null) return false;
        s.SetSlot(slot, Member);
        return true;
    }

    public bool Remove(GameSession s)
    {
        if (s.GetSlot(slot) == null) return false;
        s.SetSlot(slot, null);
        return true;
    }
}

public static class SessionMapExtensions
{
    public static T GetOrCreateValue<T>(this SessionMap<T> map, GameSession s) where T : class, new() =>
        map.GetValue(s, static _ => new T());
}
