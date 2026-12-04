using Google.Protobuf;
using Phonest.Proto;
using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed class PreparedMessageTests
{
    [Fact]
    public void EnvelopeIsByteForByteWhatAPerViewerSendBuilds()
    {
        var movement = new MovementChangeNtf
        {
            Uid = 100004, TransType = MovementTransitionType.MoveTransNormal,
            MovementInfo = new MovementInfo { Pos = new Vec3 { X = 1.5f, Y = 2, Z = 3 }, Face = 90, ServerTime = 1791500000000 },
        };
        var prepared = new PreparedMessage(31081, movement);

        // GameSession.SendGameBytesAsync: uint32 LE message id + body inside EntityMessage.Parameters.
        var body = movement.ToByteArray();
        var parameters = new byte[4 + body.Length];
        BitConverter.TryWriteBytes(parameters, 31081u);
        body.CopyTo(parameters, 4);
        var expected = new EntityMessage { Parameters = ByteString.CopyFrom(parameters) }.ToByteArray();

        Assert.Equal(Ro3Emu.Server.Net.PhonestChannel.Frame(GameGateServer.EntityMessageOut, expected), prepared.Frame);
        Assert.Equal(body, prepared.Body);
        Assert.Equal(body.Length, prepared.BodyLength);
        Assert.Equal(MovementChangeNtf.Descriptor, prepared.Type);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(123)] // parameters 127: one length byte
    [InlineData(124)] // 128: two
    [InlineData(16379)] // 16383: two
    [InlineData(16380)] // 16384: three
    [InlineData(70000)]
    public void AFrameIsWhatTheEnvelopeAndFrameBuildersMade(int size)
    {
        var body = new byte[size];
        new Random(size).NextBytes(body);
        var parameters = new byte[4 + size];
        BitConverter.TryWriteBytes(parameters, 31048u);
        body.CopyTo(parameters, 4);
        var envelope = new EntityMessage { Parameters = ByteString.CopyFrom(parameters) }.ToByteArray();
        var expected = Ro3Emu.Server.Net.PhonestChannel.Frame(GameGateServer.EntityMessageOut, envelope);

        Assert.Equal(expected, EntityFrame.Build(31048, body));
        var message = new EntityMessage { Parameters = ByteString.CopyFrom(body) }; // any message: its own bytes go in
        var messageEnvelope = BuildOld(31048, message.ToByteArray());
        Assert.Equal(messageEnvelope, EntityFrame.Build(31048, message, out int bodyLength));
        Assert.Equal(message.CalculateSize(), bodyLength);
    }

    [Fact]
    public void AMessageWithoutTheSpanWriterIsFramedAsBefore()
    {
        var inner = new EntityMessage { Parameters = ByteString.CopyFrom([1, 2, 3, 200]) };
        var plain = new StreamOnlyMessage(inner);

        Assert.Equal(BuildOld(31048, inner.ToByteArray()), EntityFrame.Build(31048, plain, out int bodyLength));
        Assert.Equal(inner.CalculateSize(), bodyLength);
    }

    /// <summary>An IMessage that only writes to a CodedOutputStream (no IBufferMessage).</summary>
    private sealed class StreamOnlyMessage(EntityMessage inner) : IMessage
    {
        public Google.Protobuf.Reflection.MessageDescriptor Descriptor => EntityMessage.Descriptor;
        public int CalculateSize() => inner.CalculateSize();
        public void MergeFrom(CodedInputStream input) => throw new NotSupportedException();
        public void WriteTo(CodedOutputStream output) => inner.WriteTo(output);
    }

    private static byte[] BuildOld(uint msgId, byte[] body)
    {
        var parameters = new byte[4 + body.Length];
        BitConverter.TryWriteBytes(parameters, msgId);
        body.CopyTo(parameters, 4);
        return Ro3Emu.Server.Net.PhonestChannel.Frame(GameGateServer.EntityMessageOut,
            new EntityMessage { Parameters = ByteString.CopyFrom(parameters) }.ToByteArray());
    }
}
