using Google.Protobuf;
using Phonest.Proto;

namespace Ro3Emu.Server.Game;

/// <summary>
/// A game message serialized once for many recipients: the body and its EntityMessage envelope are immutable bytes
/// shared by every send. Compression and RC4 stay per connection (stateful streams); only the frame copy is per viewer.
/// The bytes are made when the first recipient that receives messages asks for them, so a broadcast whose viewers are all
/// in-process sessions without a client (<see cref="GameSession.ReceivesMessages"/>) never serializes. The source message
/// must not be changed after it is prepared.
/// </summary>
public sealed class PreparedMessage(uint msgId, IMessage message)
{
    private readonly object _gate = new();
    private IMessage? _message = message;
    private byte[]? _body, _envelope, _frame;

    public uint MsgId { get; } = msgId;
    public Google.Protobuf.Reflection.MessageDescriptor Type { get; } = message.Descriptor;
    public byte[] Body { get { Serialize(); return _body!; } }
    /// <summary>The serialized EntityMessage frame body (Phonest index <see cref="GameGateServer.EntityMessageOut"/>).</summary>
    public byte[] Envelope { get { Serialize(); return _envelope!; } }
    /// <summary>The whole wire frame, shared by every recipient (avoiding one copy per viewer on every walk).</summary>
    public byte[] Frame { get { Serialize(); return _frame!; } }

    internal bool IsSerialized => Volatile.Read(ref _frame) != null;

    /// <summary>Fixes the bytes now: a recipient that defers its send must not see later changes to the source message.</summary>
    internal void Serialize()
    {
        if (Volatile.Read(ref _frame) != null) return;
        lock (_gate)
        {
            if (_frame != null) return;
            var body = _message!.ToByteArray();
            var parameters = new byte[4 + body.Length];
            BitConverter.TryWriteBytes(parameters, MsgId);
            body.CopyTo(parameters, 4);
            _body = body;
            _envelope = new EntityMessage { Parameters = ByteString.CopyFrom(parameters) }.ToByteArray();
            Volatile.Write(ref _frame, Net.PhonestChannel.Frame(GameGateServer.EntityMessageOut, _envelope));
            _message = null;
        }
    }
}
