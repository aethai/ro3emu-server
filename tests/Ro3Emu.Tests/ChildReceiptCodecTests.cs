using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Tests;

/// <summary>A bag's item ids in a receipt (Maximus7134: 4-8 KB a kill at 8 bytes an id): deltas as varints.</summary>
public sealed class ChildReceiptCodecTests
{
    [Fact]
    public void ItemIdsRoundTripInAFewBytesEach()
    {
        long[] bag = [.. Enumerable.Range(0, 538).Select(i => 1_008_358L + i * (i % 7 == 0 ? 12 : 1))];
        long[] odd = [long.MaxValue, 1, long.MinValue, 0, -5, long.MaxValue];
        object?[] values = [bag, 1, odd, Array.Empty<long>(), null, 7L];
        byte[] payload = EconomyTransactionPlan.EncodeChildReceipts(values);
        Assert.True(payload.Length < bag.Length * 2 + 120, $"{payload.Length} bytes");
        var decoded = EconomyTransactionPlan.DecodeChildReceipts(payload);
        Assert.Equal(bag, (long[])decoded[0]!);
        Assert.Equal(1, decoded[1]);
        Assert.Equal(odd, (long[])decoded[2]!);
        Assert.Empty((long[])decoded[3]!);
        Assert.Null(decoded[4]);
        Assert.Equal(7L, decoded[5]);
    }

    [Fact]
    public void ReceiptsWrittenWithFixedWidthIdsStillRead()
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(2);
            writer.Write((byte)3); writer.Write(3); writer.Write(10L); writer.Write(11L); writer.Write(99L);
            writer.Write((byte)1); writer.Write(1);
        }
        var decoded = EconomyTransactionPlan.DecodeChildReceipts(stream.ToArray());
        Assert.Equal([10L, 11L, 99L], (long[])decoded[0]!);
        Assert.Equal(1, decoded[1]);
    }
}
