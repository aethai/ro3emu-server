namespace Ro3Emu.Server.Game.Ownership;

/// <summary>Frozen presentation work belonging to one checked operation. Helpers finish their
/// authoritative effects without awaiting transport; callers release owners before flushing.</summary>
internal sealed class OwnerNotices : IDisposable
{
    private readonly OwnerContext _context;
    private readonly List<Func<Task>> _notices = [];
    /// <summary>A world request's batch (<see cref="GameLoop.OnWorldRequestAsync"/>): every scope entered under it
    /// captures its own sends and hands them here when released, so nothing it sets off is sent from the world's loop.</summary>
    internal bool CaptureNested { get; init; }
    internal OwnerNotices(OwnerContext context)
    {
        context.Registry.AssertCurrent(context);
        if (context.Notices != null) throw new InvalidOperationException("Owner notices already captured.");
        this._context = context;
        context.Notices = this;
    }
    internal void Add(GameSession session, Func<Task> send)
    {
        _context.Registry.AssertCurrent(_context);
        var role = session.Role;
        var lease = session.Attachment;
        Task Deliver() => !ReferenceEquals(session.Role, role) || !ReferenceEquals(session.Attachment, lease)
            || lease?.Cancelled == true ? Task.CompletedTask : send();
        // A notice is published on its session's loop (E-design §3 phase 3): an operation of another loop, the
        // world's included, never sends to a session it does not own.
        _notices.Add(() => session.Shards is { } shards ? shards.RunOnSessionAsync(session, Deliver) : Deliver());
    }
    public void Dispose()
    {
        _context.Registry.AssertCurrent(_context);
        if (ReferenceEquals(_context.Notices, this)) _context.Notices = null;
    }
    /// <summary>Ends the capture whatever is current (a request whose work leaked a scope): its batch still goes out.</summary>
    internal void Detach()
    {
        if (ReferenceEquals(_context.Notices, this)) _context.Notices = null;
    }
    /// <summary>Hands this released batch to <paramref name="target"/>, after what it already holds: a nested scope's
    /// notices go out with its request's, in the order they were made.</summary>
    internal void MoveTo(OwnerNotices target)
    {
        if (ReferenceEquals(_context.Notices, this)) throw new InvalidOperationException("Release notice capture before transport.");
        // A batch handed on goes where it went (a scope released out of order after its outer one).
        while (target._movedTo is { } next) target = next;
        // A batch already sent (a scope outliving its request) delivers on its own, never into a cleared list.
        if (target._flushing)
        {
            _ = FlushAsync().ContinueWith(static failed => _ = failed.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return;
        }
        target._notices.AddRange(_notices);
        _notices.Clear();
        _movedTo = target;
    }
    /// <summary>
    /// Sends what an open request batch holds so far and keeps capturing: committed notices of a request that is about
    /// to wait for other operations, which must not be overtaken by a newer notice of theirs.
    /// </summary>
    internal Task FlushSoFarAsync(Func<Func<Task>, Task>? dispatch = null)
    {
        if (_notices.Count == 0) return Task.CompletedTask;
        if (_notices.Count == 1)
        {
            var only = _notices[0];
            _notices.Clear();
            return dispatch == null ? only() : dispatch(only);
        }
        var pending = _notices.ToArray();
        _notices.Clear();
        var tasks = new Task[pending.Length];
        for (int i = 0; i < tasks.Length; i++)
            tasks[i] = dispatch == null ? pending[i]() : dispatch(pending[i]);
        return Task.WhenAll(tasks);
    }

    private bool _flushing;
    private OwnerNotices? _movedTo;
    internal async Task FlushAsync(Func<Func<Task>, Task>? dispatch = null)
    {
        if (ReferenceEquals(_context.Notices, this)) throw new InvalidOperationException("Release notice capture before transport.");
        _flushing = true;
        // Submit this committed batch in one loop turn so another operation cannot enqueue a
        // newer delta between two frozen packets merely because the first socket is backpressured.
        if (_notices.Count == 0) return;
        if (_notices.Count == 1)
        {
            var only = _notices[0];
            await (dispatch == null ? only() : dispatch(only));
        }
        else
        {
            var pending = new Task[_notices.Count];
            int i = 0;
            foreach (var notice in _notices) pending[i++] = dispatch == null ? notice() : dispatch(notice);
            await Task.WhenAll(pending);
        }
        _notices.Clear();
    }
}
