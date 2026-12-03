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
    private byte[]? _frame;
    private int _bodyLength;

    public uint MsgId { get; } = msgId;
    public Google.Protobuf.Reflection.MessageDescriptor Type { get; } = message.Descriptor;
    /// <summary>The serialized message body (a copy out of the frame, for the traffic log).</summary>
    public byte[] Body { get { Serialize(); return EntityFrame.Body(_frame!, _bodyLength).ToArray(); } }
    public int BodyLength { get { Serialize(); return _bodyLength; } }
    /// <summary>The whole wire frame (<see cref="EntityFrame"/>), shared by every recipient (avoiding one copy per viewer
    /// on every walk).</summary>
    public byte[] Frame { get { Serialize(); return _frame!; } }

    internal bool IsSerialized => Volatile.Read(ref _frame) != null;

    /// <summary>Fixes the bytes now: a recipient that defers its send must not see later changes to the source message.</summary>
    internal void Serialize()
    {
        if (Volatile.Read(ref _frame) != null) return;
        lock (_gate)
        {
            if (_frame != null) return;
            Volatile.Write(ref _frame, EntityFrame.Build(MsgId, _message!, out _bodyLength));
            _message = null;
        }
    }
}
