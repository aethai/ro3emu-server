using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Tests;

/// <summary>The coordinator finds blocking holds through its per-domain index; every answer must equal a scan of every
/// held key (the rule it replaced), whatever mix of role, lifecycle, account, entity and realm keys is held.</summary>
public sealed class ReservationIndexTests
{
    [Fact]
    public void KeylessWorkStillHasItsOwnLifetimeUnderARealmHold()
    {
        var reservations = new ReservationCoordinator(new FrozenClock());
        Assert.True(reservations.TryReserve(1, [ReservationKey.Realm]));
        Assert.True(reservations.TryReserve(2, []));
        Assert.Equal(2, reservations.Active);
        Assert.Throws<InvalidOperationException>(() => reservations.TryReserve(2, []));
        var waiting = reservations.TryReserveOrWait(3, [ReservationKey.Role(7)]);
        Assert.NotNull(waiting);
        reservations.Release(2);
        Assert.False(waiting.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => reservations.Release(2));
        reservations.Release(1);
        Assert.True(waiting.IsCompleted);
        Assert.Equal(0, reservations.Active);
    }

    private sealed class FrozenClock : TimeProvider
    {
        public override long GetTimestamp() => 1_000_000; // no realm priority ever comes due
    }

    /// <summary>Stage E2.3: the loop's lanes reserve from their own threads. One key contended by eight threads is held
    /// by one operation at a time, and every waiter is woken by a release, even one that lands between its refused try
    /// and its wait (<see cref="ReservationCoordinator.TryReserveOrWait"/>).</summary>
    [Fact]
    public async Task OneKeyContendedFromSeveralThreadsIsHeldByOneAtATimeAndWakesEveryWaiter()
    {
        var reservations = new ReservationCoordinator(new FrozenClock());
        ReservationKey[] key = [ReservationKey.Role(7)];
        long next = 0;
        int inside = 0, overlaps = 0;
        var workers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < 2_000; i++)
            {
                long operation = Interlocked.Increment(ref next);
                while (reservations.TryReserveOrWait(operation, key) is { } released) await released;
                if (Interlocked.Increment(ref inside) != 1) Interlocked.Increment(ref overlaps);
                Interlocked.Decrement(ref inside);
                reservations.Release(operation);
            }
        })).ToArray();
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(0, overlaps);
        Assert.Equal(0, reservations.Active);
    }

    /// <summary>A one-shot writer refused only by a reader marks the entity, and the refusal drops the mark with a
    /// signal. The wake-up it gets must come after that signal: an already completed one made a caller retry inline
    /// on the loop forever while the reader it waited for could never run to release.</summary>
    [Fact]
    public void AOneShotWriterRefusedByAReaderWaitsForTheReadersRelease()
    {
        var reservations = new ReservationCoordinator(new FrozenClock());
        Assert.True(reservations.TryReserve(1, [ReservationKey.SharedEntity("market", "9")]));
        for (long attempt = 2; attempt < 5; attempt++)
        {
            var released = reservations.TryReserveOrAbandon(attempt, [ReservationKey.Entity("market", "9")]);
            Assert.NotNull(released);
            Assert.False(released.IsCompleted);
            if (attempt == 4)
            {
                reservations.Release(1);
                Assert.True(released.IsCompleted);
            }
        }
        Assert.Equal(0, reservations.WaitingWriters);
    }

    /// <summary>Stage E2.3: operations finish on one role owner from several loop threads while its handover waits for
    /// them on another (<see cref="RoleOwner.OperationsPending"/>). Every finish lands, and the waiter wakes once the last
    /// one finishes. A stress test of finishing and waking only; it does not drive Pin.</summary>
    [Fact]
    public async Task OperationsFinishingOnSeveralThreadsWakeTheHandoverWaitingForThem()
    {
        var owner = new RoleOwner(7, 1);
        lock (owner.Sync) owner.Operations.Add(0); // held until the workers are done
        var handover = Task.Run(async () => { while (owner.OperationsPending() is { } changed) await changed; });
        var workers = Enumerable.Range(1, 8).Select(worker => Task.Run(() =>
        {
            for (long i = 0; i < 50_000; i++)
            {
                long operation = worker * 1_000_000L + i;
                lock (owner.Sync) owner.Operations.Add(operation);
                owner.OperationFinished(operation);
            }
        })).ToArray();
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.False(handover.IsCompleted);
        owner.OperationFinished(0);
        await handover.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Null(owner.OperationsPending());
    }

    [Fact]
    public void IndexedAdmissionMatchesAScanOfEveryHeldKey()
    {
        var random = new Random(484);
        var reservations = new ReservationCoordinator(new FrozenClock());
        string[] parts = ["WholeRole", "Bag", "Skills"];
        ReservationKey RandomKey() => random.Next(20) switch
        {
            0 => ReservationKey.Realm,
            < 8 => ReservationKey.Role(random.Next(6), parts[random.Next(parts.Length)]),
            < 11 => ReservationKey.Lifecycle(random.Next(6)),
            < 15 => ReservationKey.Account("a" + random.Next(4)),
            _ => ReservationKey.Entity("guild", random.Next(4).ToString(System.Globalization.CultureInfo.InvariantCulture)),
        };
        var held = new List<long>();
        long next = 1;
        for (int step = 0; step < 20_000; step++)
        {
            if (held.Count > 0 && random.Next(10) < 4)
            {
                int i = random.Next(held.Count);
                reservations.Release(held[i]);
                held.RemoveAt(i);
                continue;
            }
            // Zero keys: keyless runtime work, which no hold may block.
            var request = Enumerable.Range(0, random.Next(0, 4)).Select(_ => RandomKey()).Distinct().ToArray();
            bool blocked = reservations.Held.Values.Any(keys => keys.Any(key => request.Any(key.Overlaps)));
            long operation = next++;
            Assert.Equal(!blocked, reservations.TryReserve(operation, request));
            if (!blocked) held.Add(operation);
            else reservations.Abandon(operation);
        }
    }

    /// <summary>A map entity's scene only says which loop's it is (Q167 item 6): reserved with or without it, the entity is
    /// the same key and its holds exclude each other.</summary>
    [Fact]
    public void AMapEntitysSceneIsNotPartOfTheKey()
    {
        var onMap = ReservationKey.MapEntity("timed_match", "42", worldScene: 7);
        var plain = ReservationKey.Entity("timed_match", "42");
        Assert.Equal(plain, onMap);
        Assert.Equal(plain.GetHashCode(), onMap.GetHashCode());
        Assert.True(onMap.Covers(plain));
        var reservations = new ReservationCoordinator(new FrozenClock());
        Assert.True(reservations.TryReserve(1, [onMap]));
        Assert.False(reservations.TryReserve(2, [plain]));
        reservations.Abandon(2);
        reservations.Release(1);
        Assert.True(reservations.TryReserve(3, [plain]));
    }
}
