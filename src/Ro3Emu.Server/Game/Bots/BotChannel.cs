using Google.Protobuf;
using Ro3Emu.Server.Net;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// The game transport of an in-process player (Ro3Emu:SoloWorld:Bots): no socket and no client, so the session is shown
/// to players but nothing is ever serialized or sent to it (<see cref="GameSession.ReceivesMessages"/>).
/// </summary>
public sealed class BotChannel : IGameChannel
{
    public bool AcceptsOutbound => false;
    public string Remote => "bot";
    public System.Net.IPAddress? LocalAddress => null;
    public Diagnostics.ConnectionMetrics? Metrics => null;
    public bool PeerClosed => false;
    public bool Encrypted => true;
    public object? Session { get; set; }
    public Task SendAsync(ushort index, IMessage message) => Task.CompletedTask;
    public Task SendFrameAsync(byte[] frame) => Task.CompletedTask;
    public void Abort() { }
    public void AbortAfterFlush() { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
