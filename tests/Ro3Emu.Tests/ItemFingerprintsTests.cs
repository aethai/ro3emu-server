using System.Text.Json;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Tests;

/// <summary>The writer's memo of item fingerprints returns what the fingerprint function returns, and keeps no failure.</summary>
public sealed class ItemFingerprintsTests
{
    [Fact]
    public void AMemoizedFingerprintIsTheComputedOneAndAFailureIsNotKept()
    {
        var memo = new ItemFingerprints();
        var key = new ItemFingerprints.Key("{\"b\":1,\"a\":2}", null, "{}", 1, 0, 0);
        string direct = EconomyRoleAssetRead.Fingerprint(key);
        Assert.Equal(direct, memo.Get(key, EconomyRoleAssetRead.Fingerprint));
        Assert.Equal(direct, memo.Get(key, _ => throw new InvalidOperationException("Test-only: must not recompute.")));
        Assert.Equal((1, 1), (memo.Hits, memo.Misses));
        // Key order is canonical: the same attributes written in another order are the same fingerprint.
        Assert.Equal(direct, EconomyRoleAssetRead.Fingerprint(key with { Attrs = "{\"a\":2,\"b\":1}" }));

        var broken = key with { Attrs = "[1]" };
        Assert.Throws<InvalidDataException>(() => memo.Get(broken, EconomyRoleAssetRead.Fingerprint));
        Assert.Throws<InvalidDataException>(() => memo.Get(broken, EconomyRoleAssetRead.Fingerprint));
    }

    [Fact]
    public void AFullGenerationKeepsTheRowsStillInUse()
    {
        var memo = new ItemFingerprints();
        static ItemFingerprints.Key Row(int i) => new(null, null, null, i, 0, 0);
        static string Compute(ItemFingerprints.Key k) => "fp" + k.Bind;
        for (int i = 0; i < ItemFingerprints.GenerationEntries; i++) memo.Get(Row(i), Compute);
        memo.Get(Row(-1), Compute); // the first generation turns old
        long misses = memo.Misses;
        for (int i = 0; i < ItemFingerprints.GenerationEntries; i++)
            Assert.Equal("fp" + i, memo.Get(Row(i), _ => throw new InvalidOperationException("Test-only: must not recompute.")));
        Assert.Equal(misses, memo.Misses);
    }

    [Fact]
    public async Task TheWriterReportsItsTimeByPlanLabel()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ro3-labels-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var metrics = new DbAccessMetrics();
            using (var writer = new DbWriter($"Data Source={Path.Combine(dir, "w.db")}", metrics))
                for (int i = 0; i < 3; i++) await writer.ExecuteAsync<int>(new Labelled());
            var row = JsonSerializer.SerializeToElement(metrics.Snapshot()).GetProperty("writerByLabel").EnumerateArray()
                .Single(w => w.GetProperty("label").GetString() == "test/labelled");
            Assert.Equal(3, row.GetProperty("count").GetInt64());
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    private sealed class Labelled : DbPlan
    {
        internal override int Bytes => 1;
        internal override string Label => "test/labelled";
        internal override object Execute(Microsoft.Data.Sqlite.SqliteConnection db, Microsoft.Data.Sqlite.SqliteTransaction tx) => 1;
    }
}
