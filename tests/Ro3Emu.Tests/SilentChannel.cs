using Google.Protobuf;
using Ro3Emu.Server.Net;

namespace Ro3Emu.Tests;

/// <summary>An in-process game channel with no client: any attempt to send through it fails the test.</summary>
internal sealed class SilentChannel : IGameChannel
{
    public bool AcceptsOutbound => false;
    public string Remote => "in-process";
    public System.Net.IPAddress? LocalAddress => null;
    public Ro3Emu.Server.Diagnostics.ConnectionMetrics? Metrics => null;
    public bool PeerClosed => false;
    public bool Encrypted => true;
    public object? Session { get; set; }
    public Task SendAsync(ushort index, IMessage message) => throw new InvalidOperationException("sent to a silent channel");
    public Task SendFrameAsync(byte[] frame) => throw new InvalidOperationException("sent to a silent channel");
    public void Abort() { }
    public void AbortAfterFlush() { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
