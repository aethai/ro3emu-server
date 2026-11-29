using Google.Protobuf;

namespace Ro3Emu.Server.Net;

/// <summary>
/// The game transport of one session: a client's <see cref="PhonestChannel"/>, or an in-process channel that has no
/// client behind it. Only what the game side uses of a connection.
/// </summary>
public interface IGameChannel : IAsyncDisposable
{
    /// <summary>False for a channel with no client to read what the server sends: a session on it is shown to players
    /// but never sent anything, so nothing is serialized for it.</summary>
    bool AcceptsOutbound { get; }
    string Remote { get; }
    System.Net.IPAddress? LocalAddress { get; }
    Diagnostics.ConnectionMetrics? Metrics { get; }
    bool PeerClosed { get; }
    bool Encrypted { get; }
    object? Session { get; set; }
    Task SendAsync(ushort index, IMessage message);
    Task SendFrameAsync(byte[] frame);
    void Abort();
    void AbortAfterFlush();
}
