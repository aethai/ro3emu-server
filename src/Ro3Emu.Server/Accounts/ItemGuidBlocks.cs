using System.Diagnostics;

namespace Ro3Emu.Server.Accounts;

/// <summary>
/// Stage C2: item guids handed out on the game loop for rows that a later checkpoint inserts
/// (<see cref="Persistence.FieldCheckpointItemPlan"/>). Guids come from blocks the writer reserved
/// (<see cref="Persistence.ItemGuidBlockPlan"/>); the next block is fetched in the background once the current one is
/// three quarters used (a quarter or less left). Taking never waits: with no guid left the caller writes that gain the ordinary way.
/// </summary>
internal sealed class ItemGuidBlocks(Func<int, Task<long>> reserve, int blockSize = ItemGuidBlocks.DefaultBlockSize)
{
    internal const int DefaultBlockSize = 8192;
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(1);
    private readonly Lock _gate = new();
    private long _next = 1, _end; // the current block is [_next, _end]; empty while _next > _end
    private long _spareFirst = 1, _spareEnd;
    private bool _refilling;
    private volatile Task _pendingRefill = Task.CompletedTask;
    private long _failedAt;

    internal int BlockSize { get; } = blockSize > 0 ? blockSize : throw new ArgumentOutOfRangeException(nameof(blockSize));

    private Exception? _lastFailure;
    /// <summary>The last reservation's failure, until a later one succeeds.</summary>
    internal Exception? LastFailure { get { lock (_gate) return _lastFailure; } }

    /// <summary>Completes when the latest reservation has been settled (its block in hand, or its failure recorded).</summary>
    internal Task PendingRefill => _pendingRefill;

    /// <summary>Guids left in hand, the current block and the spare.</summary>
    internal long Available { get { lock (_gate) return Left(); } }

    internal bool TryTake(out long guid)
    {
        bool refill;
        lock (_gate)
        {
            if (_next > _end && _spareFirst <= _spareEnd)
            {
                (_next, _end) = (_spareFirst, _spareEnd);
                (_spareFirst, _spareEnd) = (1, 0);
            }
            guid = 0;
            if (_next <= _end)
            {
                guid = _next;
                // Empty the block at its last guid instead of stepping past it (a block may end at long.MaxValue).
                if (guid == _end) (_next, _end) = (1, 0); else _next++;
            }
            refill = NeedsRefill();
        }
        if (refill) Refill();
        return guid != 0;
    }

    /// <summary>Fetch a block now if one is due (at startup, so the first kills find guids in hand).</summary>
    internal void Prime()
    {
        bool refill;
        lock (_gate) refill = NeedsRefill();
        if (refill) Refill();
    }

    private long Left() => Math.Max(0, _end - _next + 1) + Math.Max(0, _spareEnd - _spareFirst + 1);

    /// <summary>Under the lock: a block is due and none is on its way; claims the refill.</summary>
    private bool NeedsRefill()
    {
        if (_refilling || _spareFirst <= _spareEnd || Left() > BlockSize / 4) return false;
        if (_failedAt != 0 && Stopwatch.GetElapsedTime(_failedAt) < RetryAfterFailure) return false;
        _refilling = true;
        return true;
    }

    private void Refill()
    {
        Task<long> pending;
        try { pending = reserve(BlockSize); }
        catch (Exception e) { pending = Task.FromException<long>(e); }
        _pendingRefill = pending.ContinueWith(Settle, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void Settle(Task<long> done)
    {
        lock (_gate)
        {
            _refilling = false;
            if (done.IsCompletedSuccessfully && done.Result >= BlockSize)
            {
                (_spareFirst, _spareEnd) = (done.Result - BlockSize + 1, done.Result);
                (_failedAt, _lastFailure) = (0, null);
            }
            else
            {
                _failedAt = Stopwatch.GetTimestamp();
                _lastFailure = done.IsCompletedSuccessfully
                    ? new InvalidOperationException($"A reserved block cannot end at guid {done.Result}.")
                    : done.Exception?.GetBaseException() ?? new TaskCanceledException();
            }
        }
    }
}
