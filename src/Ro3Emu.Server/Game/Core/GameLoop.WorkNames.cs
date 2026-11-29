using System.Reflection;

namespace Ro3Emu.Server.Game;

public sealed partial class GameLoop
{
    // The work a queued item runs, by name (loop.itemWork, loop.slowItems, queue bursts, orphan sites). A delegate field
    // list is looked up once per closure type and a name formatted once per kind of work, so naming every item stays cheap.
    private readonly Dictionary<Type, FieldInfo[]> _delegateFields = [];
    private readonly Dictionary<(Type?, string), string> _workNames = [];

    private string WorkName(SendOrPostCallback callback, object? state)
    {
        var work = WorkOf(callback, state, CachedDelegateFields);
        if (_workNames.TryGetValue(work, out var name)) return name;
        if (_workNames.Count > 4096) _workNames.Clear();
        return _workNames[work] = Friendly(work.Type, work.Method);
    }

    private FieldInfo[] CachedDelegateFields(Type type)
    {
        if (!_delegateFields.TryGetValue(type, out var fields)) _delegateFields[type] = fields = DelegateFields(type);
        return fields;
    }

    private static FieldInfo[] DelegateFields(Type type) =>
        [.. type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Where(x => typeof(Delegate).IsAssignableFrom(x.FieldType))];

    private static string Describe(SendOrPostCallback callback, object? state)
    {
        var work = WorkOf(callback, state, DelegateFields);
        return Friendly(work.Type, work.Method);
    }

    /// <summary>
    /// What an item runs: the async method an await continuation resumes, or the caller's delegate that the loop's own
    /// wrappers (Post, InvokeAsync, PostOwned, PostRuntime closures) carry, followed through those wrappers.
    /// </summary>
    private static (Type? Type, string Method) WorkOf(SendOrPostCallback callback, object? state, Func<Type, FieldInfo[]> fields)
    {
        object? target = state ?? callback.Target;
        if (target == null) return (callback.Method.DeclaringType, callback.Method.Name);
        for (int depth = 0; depth < 6; depth++)
        {
            var type = target.GetType();
            if (IsStateMachine(type)) return (type.GetGenericArguments()[^1], "");
            if (target is Delegate posted)
            {
                if (posted.Target is { } held && (IsStateMachine(held.GetType()) || IsLoopType(posted.Method.DeclaringType))) { target = held; continue; }
                return (posted.Method.DeclaringType, posted.Method.Name);
            }
            Delegate? wrapper = null;
            foreach (var field in fields(type))
            {
                if (field.GetValue(target) is not Delegate carried) continue;
                if (!IsLoopType(carried.Method.DeclaringType)) return (carried.Method.DeclaringType, carried.Method.Name);
                wrapper ??= carried;
            }
            if (wrapper?.Target == null) return (type, "");
            target = wrapper.Target;
        }
        return (target.GetType(), "");
    }

    private static bool IsLoopType(Type? type)
    {
        for (; type != null; type = type.DeclaringType)
            if (type == typeof(GameLoop)) return true;
        return false;
    }

    /// <summary>"CombatService.CommitMonsterDeathAsync" for a state machine, a lambda or a closure of that method.</summary>
    internal static string Friendly(Type? type, string method)
    {
        // Compiler types (<Method>d__12, <>c__DisplayClass5_0, <>c) are nested in the type that declared the method.
        for (; type != null && type.Name.StartsWith('<'); type = type.DeclaringType)
            if (method.Length == 0) method = type.Name;
        string owner = type == null ? "?" : StripArity(type.Name);
        method = Unmangle(method);
        return method.Length == 0 ? owner : owner + "." + method;
    }

    // "<Kill>b__12_0", "<Kill>d__3", "<Kill>g__Local|4_0" -> "Kill".
    private static string Unmangle(string method)
    {
        if (!method.StartsWith('<')) return StripArity(method);
        int close = method.IndexOf('>', StringComparison.Ordinal);
        return close > 1 ? method[1..close] : "";
    }

    private static string StripArity(string name) => name.IndexOf('`', StringComparison.Ordinal) is int tick and > 0 ? name[..tick] : name;

    private static bool IsStateMachine(Type? type) =>
        type is { IsGenericType: true } && type.Name.StartsWith("AsyncStateMachineBox", StringComparison.Ordinal);
}
