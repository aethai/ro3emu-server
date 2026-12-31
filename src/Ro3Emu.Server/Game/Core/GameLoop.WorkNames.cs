using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Ro3Emu.Server.Game;

public sealed partial class GameLoop
{
    // Names for loop.itemWork, loop.slowItems and queue bursts. An item is charged to the async method it resumes (an await
    // continuation), else to the work its permit was admitted for: the caller's delegate, followed through the loop's own
    // wrappers (InvokeAsync, PostOwned, PostRuntime...) once per permit. Per item that is one dictionary lookup by type,
    // with no reflection and no allocation. The caches are shared by the loop's lanes (Loops:Threads), so concurrent.
    private readonly ConcurrentDictionary<Type, string?> _resumes = [];
    private readonly ConcurrentDictionary<Type, FieldInfo[]> _delegateFields = [];
    private readonly ConcurrentDictionary<MethodInfo, string> _methodNames = [];
    private readonly ConcurrentDictionary<(Type? Target, nint Method, nint Aux), (bool Loop, string Name)> _delegateNames = [];
    private bool _noMethodPointers;

    private string WorkName((SendOrPostCallback Callback, object? State, long EnqueuedAt, WorkPermit Permit) item)
    {
        object? target = item.State ?? item.Callback.Target;
        if (target is Delegate posted) target = posted.Target;
        if (target != null)
        {
            var type = target.GetType();
            var resumed = _resumes.GetOrAdd(type, ResumedMethod);
            if (resumed != null) return resumed;
        }
        return PermitWork(item.Permit);
    }

    // Combat's line pin wraps several distinct operations. Identify the timer before calling the actual work.
    // As with every timer, only the synchronous prefix is timed here. Resumptions are separate queue items.
    internal void IdentifyCombatTimer(long scene, Func<Task> callback, string? operation)
    {
        // A logical hop may have yielded already. RunTimer has cleared Work by then, so leave that item alone.
        if (_metrics == null || CurrentLane is not { } lane || CurrentWork is not { Name: "timer", Work: not null } permit) return;
        lane.CombatScene = scene;
        permit.Work = operation == null ? callback : null;
        permit.WorkName = operation;
    }

    // Work is dropped once named so a long-lived permit does not
    // keep the caller's closure (its session, request, buffers) alive.
    internal string PermitWork(WorkPermit permit)
    {
        if (permit.WorkName != null) return permit.WorkName;
        permit.WorkName = permit.Work is { } work ? DelegateName(work) : permit.Name;
        permit.Work = null;
        return permit.WorkName;
    }

    /// <summary>The async method a state machine box resumes; null for anything else and for the loop's own wrappers,
    /// whose continuation runs the caller's work and is charged to the permit.</summary>
    private static string? ResumedMethod(Type type)
    {
        if (!IsStateMachine(type)) return null;
        var machine = type.GetGenericArguments()[^1];
        return IsLoopType(machine) ? null : Friendly(machine, "");
    }

    /// <summary>The caller's method behind a delegate, through the loop's wrapper closures (their "work" field first).</summary>
    private string DelegateName(Delegate work)
    {
        var (loop, name) = Named(work);
        for (int depth = 0; depth < 6 && loop && work.Target is { } closure; depth++)
        {
            Delegate? next = null;
            foreach (var field in CachedDelegateFields(closure.GetType()))
                if (field.GetValue(closure) is Delegate carried && (next == null || field.Name == "work")) next = carried;
            if (next == null) break;
            work = next;
            (loop, name) = Named(work);
        }
        return name;
    }

    /// <summary>
    /// Whether a delegate is one of the loop's own wrappers, and its method's name. Delegate.Method builds a reflection
    /// stub for every new delegate, and every permit carries a new one: 200 MB a minute with 300 players (local S10,
    /// 17.12), the largest single allocation site. So the name is cached by the delegate's code pointers (the runtime's
    /// _methodPtr/_methodPtrAux, stable per method) and its target's type (shared generic code serves several closed
    /// types). A multicast delegate (whose pointers are its type's invoke stub) and a runtime without those fields fall back
    /// to Delegate.Method. Collectible code (a compiled expression) could reuse an address after a GC and keep a stale
    /// name; the loop posts none.
    /// </summary>
    private (bool Loop, string Name) Named(Delegate work)
    {
        if (!_noMethodPointers && work.HasSingleTarget)
        {
            try
            {
                var key = (work.Target?.GetType(), MethodPointer(work), MethodPointerAux(work));
                if (_delegateNames.TryGetValue(key, out var known)) return known;
                if (_delegateNames.Count > 4096) _delegateNames.Clear();
                return _delegateNames[key] = NameOf(work.Method);
            }
            catch (MissingFieldException) { _noMethodPointers = true; }
        }
        var method = work.Method;
        if (_methodNames.TryGetValue(method, out var name)) return (IsLoopType(method.DeclaringType), name);
        if (_methodNames.Count > 4096) _methodNames.Clear();
        var named = NameOf(method);
        _methodNames[method] = named.Name;
        return named;
    }

    private static (bool Loop, string Name) NameOf(MethodInfo method) =>
        (IsLoopType(method.DeclaringType), Friendly(method.DeclaringType, method.Name));

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_methodPtr")]
    private static extern ref nint MethodPointer(Delegate work);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_methodPtrAux")]
    private static extern ref nint MethodPointerAux(Delegate work);

    private FieldInfo[] CachedDelegateFields(Type type)
    {
        return _delegateFields.GetOrAdd(type, static type => [.. type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(x => typeof(Delegate).IsAssignableFrom(x.FieldType))]);
    }

    /// <summary>A name for a queued item off the loop thread (orphan continuations, lost permits): no caches.</summary>
    private static string Describe(SendOrPostCallback callback, object? state)
    {
        object? target = state ?? callback.Target;
        if (target is Delegate posted) target = posted.Target ?? target;
        if (target != null && ResumedMethod(target.GetType()) is { } resumed) return resumed;
        // A loop wrapper's own state machine: name the wrapper rather than the runtime's continuation plumbing.
        if (target != null && IsStateMachine(target.GetType())) return Friendly(target.GetType().GetGenericArguments()[^1], "");
        var method = (state as Delegate ?? callback).Method;
        return Friendly(method.DeclaringType, method.Name);
    }

    private static bool IsLoopType(Type? type)
    {
        for (; type != null; type = type.DeclaringType)
            if (type == typeof(GameLoop) || type == typeof(LoopShards)) return true;
        return false;
    }

    /// <summary>"CombatService.CommitMonsterDeathAsync", "CombatService.State.Tick", "LazyRolePart[WildAfk].SaveAsync" for a
    /// method, its lambdas, its closures or its async state machine.</summary>
    internal static string Friendly(Type? type, string method)
    {
        // Closed type arguments live only on the leaf type: DeclaringType of a nested type is the open definition.
        Type[] arguments = type is { IsGenericType: true } ? type.GetGenericArguments() : [];
        // Compiler types (<Method>d__12, <<Method>b__0>d, <>c__DisplayClass5_0, <>c) nest in the type that declared the method.
        for (; type != null && type.Name.StartsWith('<'); type = type.DeclaringType)
            if (method.Length == 0) method = type.Name;
        method = Unmangle(method);
        string owner = type == null ? "?" : Owner(type, arguments);
        return method.Length == 0 ? owner : owner + "." + method;
    }

    /// <summary>The owner chain outermost first, each type with its own share of the leaf's type arguments (its arity).</summary>
    private static string Owner(Type type, Type[] arguments)
    {
        var chain = new List<Type>();
        for (var t = type; t != null; t = t.DeclaringType) chain.Insert(0, t);
        var text = new System.Text.StringBuilder();
        int used = 0;
        foreach (var t in chain)
        {
            string name = t.Name;
            int tick = name.IndexOf('`', StringComparison.Ordinal);
            int arity = tick > 0 && int.TryParse(name.AsSpan(tick + 1), out int n) ? n : 0;
            if (tick > 0) name = name[..tick];
            if (text.Length > 0) text.Append('.');
            text.Append(name);
            if (arity > 0 && used + arity <= arguments.Length)
            {
                text.Append('[').AppendJoin(",", arguments[used..(used + arity)].Select(x => x.IsGenericParameter ? x.Name : Owner(x, x.IsGenericType ? x.GetGenericArguments() : []))).Append(']');
                used += arity;
            }
        }
        return text.ToString();
    }

    // "<Kill>b__12_0", "<Kill>d__3", "<<Kill>b__0>d", "<Kill>g__Local|4_0" -> "Kill".
    private static string Unmangle(string method)
    {
        if (!method.StartsWith('<')) return method;
        string inner = method.TrimStart('<');
        int close = inner.IndexOf('>', StringComparison.Ordinal);
        return close > 0 ? inner[..close] : "";
    }

    private static bool IsStateMachine(Type? type) =>
        type is { IsGenericType: true } && type.Name.StartsWith("AsyncStateMachineBox", StringComparison.Ordinal);
}
