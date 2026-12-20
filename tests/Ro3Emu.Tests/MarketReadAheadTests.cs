using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>A market capture on the loop reads what it lacks off the loop (MarketReadNeeded) instead of waiting for SQL.</summary>
[Collection("Market server")]
public sealed class MarketReadAheadTests
{
    private const string Kind = "trade_history"; // a market kind that holds no economy

    private sealed record Probe(int Value);

    [Fact]
    public async Task AMarketCaptureOnTheLoopReadsNothingSynchronously()
    {
        await using var server = await TestServer.StartSyntheticAsync();
        var loop = server.Service<GameLoop>();
        var market = server.Service<MarketStore>();
        var accounts = server.Service<AccountStore>();
        var onLoop = new System.Collections.Concurrent.ConcurrentQueue<string>();
        // Only the market's reads: the loop's other ticks (territory, MVP) read on their own.
        accounts.ReadSyncObserved = (label, loop) =>
        {
            if (loop && Environment.StackTrace.Contains(nameof(MarketTransaction), StringComparison.Ordinal)) onLoop.Enqueue(label);
        };
        string? fresh = null;
        try
        {
            for (int value = 1; value <= 3; value++) // each write ends a market generation: the next capture misses again
            {
                int written = value;
                Assert.Equal(0, await loop.InvokeAsync(() => market.RunMaintenanceAsync(tx =>
                {
                    Assert.Equal(written - 1, tx.All<Probe>(Kind).Count);
                    tx.Put(Kind, "p" + written, new Probe(written));
                    Assert.Empty(tx.QueryDueListings(tx.Now.ToUnixTimeMilliseconds()).Matured);
                    return 0;
                })));
            }
            Assert.Equal(0, await loop.InvokeAsync(() => market.RunMaintenanceAsync(tx =>
                tx.Get<Probe>(Kind, "p3") is { Value: 3 } && tx.All<Probe>(Kind).Count == 3 ? 0 : 1)));
            // A row under a new id (a listing, a sale): read ahead once, then found under the same id. A capture can also
            // run again after waiting for the market's reservation (the 1 s maintenance tick holding it), so count the
            // captures a read stopped, not all of them.
            int captures = 0, read = 0;
            var ids = new HashSet<string>();
            Assert.Equal(0, await loop.InvokeAsync(() => market.RunMaintenanceAsync(tx =>
            {
                captures++;
                fresh = tx.NewId();
                ids.Add(fresh);
                Assert.Null(tx.Get<Probe>(Kind, fresh));
                read++;
                tx.Put(Kind, fresh, new Probe(4));
                return 0;
            })));
            Assert.Equal(1, captures - read); // the row and its revision come in one round
            Assert.Single(ids);
            Assert.Empty(onLoop);
        }
        finally { accounts.ReadSyncObserved = null; }
        Assert.Equal(2, market.ReadCurrent<Probe>(Kind, "p2")!.Value);
        Assert.Equal(4, market.ReadCurrent<Probe>(Kind, fresh!)!.Value);
    }
}
