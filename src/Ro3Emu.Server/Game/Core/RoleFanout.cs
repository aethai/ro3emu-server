namespace Ro3Emu.Server.Game;

/// <summary>
/// A realm pass that runs one role's owned work per online session (projection, settlement, kill credit). A role
/// that switched or is logging out refuses new mutations with <see cref="OperationCanceledException"/> (owner pin,
/// TaskLock attachment check). That must skip only that role, whose next login reconciles it, instead of aborting
/// the pass for every later session in the same order.
/// </summary>
internal static class RoleFanout
{
    internal static async Task EachAsync(IEnumerable<GameSession> sessions, Func<GameSession, Task> work)
    {
        foreach (var session in sessions.ToArray())
        {
            try { await work(session); }
            catch (OperationCanceledException) { } // that role reconciles on its next login
        }
    }

    /// <summary>
    /// <see cref="EachAsync"/> for a step that only reaches its own session: a message to it, its slots, its stats. The
    /// step runs on the loop that owns the session (stage E1, <see cref="LoopShards"/>), wherever the pass started; it may
    /// reserve and write the session's own role. A step that reserves or writes shared state, or changes the caller's
    /// collections, stays on <see cref="EachAsync"/>.
    /// </summary>
    internal static Task EachOnSessionAsync(IEnumerable<GameSession> sessions, Func<GameSession, Task> work) =>
        EachAsync(sessions, session => session.Shards is { } shards
            ? shards.RunAsync(shards.ShardOf(session), () => work(session)) : work(session));
}
