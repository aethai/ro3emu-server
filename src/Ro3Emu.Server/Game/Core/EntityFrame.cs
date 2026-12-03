using System.Buffers.Binary;
using Google.Protobuf;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The wire frame of a game message (Phonest index <see cref="GameGateServer.EntityMessageOut"/>): an EntityMessage
/// (phonest/common.proto) whose only field is parameters = the message id (4 bytes, little-endian) followed by the
/// body. Written into one buffer: the body, the parameters, the envelope and the frame were four copies before.
/// </summary>
internal static class EntityFrame
{
    /// <summary>EntityMessage field 4 (parameters), length-delimited.</summary>
    private const byte ParametersTag = (4 << 3) | 2;

    internal static byte[] Build(uint msgId, IMessage body, out int bodyLength)
    {
        bodyLength = body.CalculateSize();
        var frame = Allocate(msgId, bodyLength, out int at);
        body.WriteTo(frame.AsSpan(at, bodyLength));
        return frame;
    }

    internal static byte[] Build(uint msgId, ReadOnlySpan<byte> body)
    {
        var frame = Allocate(msgId, body.Length, out int at);
        body.CopyTo(frame.AsSpan(at));
        return frame;
    }

    /// <summary>The body inside a frame built here (for the traffic log).</summary>
    internal static ReadOnlyMemory<byte> Body(byte[] frame, int bodyLength) => frame.AsMemory(frame.Length - bodyLength);

    private static byte[] Allocate(uint msgId, int bodySize, out int bodyOffset)
    {
        int parameters = 4 + bodySize;
        int envelope = 1 + CodedOutputStream.ComputeLengthSize(parameters) + parameters;
        var frame = new byte[6 + envelope];
        BinaryPrimitives.WriteInt32LittleEndian(frame, envelope + 2); // Net.PhonestChannel.Frame: index + body
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), GameGateServer.EntityMessageOut);
        int at = 6;
        frame[at++] = ParametersTag;
        for (uint v = (uint)parameters; ; v >>= 7)
        {
            if (v < 0x80) { frame[at++] = (byte)v; break; }
            frame[at++] = (byte)(v | 0x80);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(at), msgId);
        bodyOffset = at + 4;
        return frame;
    }
}
