namespace Ro3Emu.Server.Game;

/// <summary>
/// A player's reserved death publication, revive claim and the scene-return wait for both. It lives on the session
/// (across role select, as the realm-wide sets of <see cref="CombatService"/> did) and each player has their own lock,
/// so a lethal hit no longer takes one lock shared by every player.
/// </summary>
internal sealed class PlayerRevival
{
    private static readonly SessionSlot<PlayerRevival> Slot = new(clearOnRoleReset: false);
    private static readonly Lock Creating = new();

    private readonly Lock _gate = new();
    private bool _publishing, _claimed;
    private TaskCompletionSource? _waiter;

    internal static PlayerRevival Of(GameSession p)
    {
        if (p.GetSlot(Slot) is { } revival) return revival;
        lock (Creating)
        {
            if (p.GetSlot(Slot) is { } raced) return raced;
            revival = new PlayerRevival();
            p.SetSlot(Slot, revival);
            return revival;
        }
    }

    /// <summary>Mark the player dead under a fresh death source and reserve the death publication.</summary>
    internal void Die(GameSession p, string processRun)
    {
        lock (_gate)
        {
            p.ReviveDeathSource = processRun + "/" + Guid.NewGuid().ToString("N");
            p.Dead = true;
            _publishing = true;
        }
    }

    /// <summary>Reserve the death publication; false when a lethal hit already reserved it.</summary>
    internal bool ClaimPublication()
    {
        lock (_gate)
        {
            bool owns = !_publishing;
            _publishing = true;
            return owns;
        }
    }

    internal void ReleasePublication()
    {
        TaskCompletionSource? completed;
        lock (_gate)
        {
            _publishing = false;
            completed = TakeWaiter();
        }
        completed?.TrySetResult();
    }

    internal Task WaitAvailableAsync()
    {
        lock (_gate)
        {
            if (!_publishing && !_claimed) return Task.CompletedTask;
            _waiter ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _waiter.Task;
        }
    }

    internal bool TryClaim(GameSession p)
    {
        lock (_gate)
        {
            if (!p.Dead || _publishing || _claimed) return false;
            _claimed = true;
            return true;
        }
    }

    internal void ReleaseClaim()
    {
        TaskCompletionSource? completed;
        lock (_gate)
        {
            _claimed = false;
            completed = TakeWaiter();
        }
        completed?.TrySetResult();
    }

    /// <summary>Run the single dead-to-alive transition while the claim is held.</summary>
    internal bool Commit(GameSession p, Action revive)
    {
        lock (_gate)
        {
            if (!_claimed || !p.Dead) return false;
            revive();
            return true;
        }
    }

    // Called only under the lock: publication and a previous revival must both be finished.
    private TaskCompletionSource? TakeWaiter()
    {
        if (_publishing || _claimed || _waiter is not { } completed) return null;
        _waiter = null;
        return completed;
    }
}
