using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>A session on a channel without a client is shown to players but never serializes or sends anything.</summary>
public class SilentChannelTests
{
    /// <summary>A message whose serialization fails the test.</summary>
    private static ThrowingMessage Probe() => new();

    [Fact]
    public async Task SendsToASilentSessionNeverSerializeOrReachTheChannel()
    {
        var silent = new GameSession(new SilentChannel(), null!);
        Assert.False(silent.ReceivesMessages);
        await silent.SendGameAsync(1, Probe());
        await silent.SendRpcAsync("Method", 1, "two");
        await silent.SendGameRawAsync(2, [1, 2, 3]);
        await silent.CreateChannelEntityAsync("ClientAvatar", "ava-1", 1);
        var prepared = new PreparedMessage(3, Probe());
        await silent.SendPreparedAsync(prepared);
        Assert.False(prepared.IsSerialized);
    }

    [Fact]
    public void PreparedMessageSerializesOnceWhenFirstAsked()
    {
        var body = new SceneLoadedReq { SceneId = 10100 };
        var prepared = new PreparedMessage(30005, body);
        Assert.False(prepared.IsSerialized);
        byte[] frame = prepared.Frame;
        Assert.True(prepared.IsSerialized);
        Assert.Same(frame, prepared.Frame);
        Assert.Equal(body.ToByteArray(), prepared.Body);
    }

    [Fact]
    public async Task ABroadcastSerializesOnceAtTheFirstRecipientThatReceives()
    {
        var silent = new GameSession(new SilentChannel(), null!);
        var recording = new RecordingChannel();
        var real = new GameSession(recording, null!);
        var prepared = new PreparedMessage(30005, new SceneLoadedReq { SceneId = 10100 });
        await silent.SendPreparedAsync(prepared);
        Assert.False(prepared.IsSerialized);
        await real.SendPreparedAsync(prepared);
        await real.SendPreparedAsync(prepared);
        Assert.True(prepared.IsSerialized);
        Assert.Equal(2, recording.Frames.Count);
        Assert.All(recording.Frames, frame => Assert.Same(prepared.Frame, frame));
    }

    [Fact]
    public void SessionsWithoutAChannelKeepTheirOldBehavior() =>
        // Offline tools build sessions with a null channel; they still count as receiving, as before.
        Assert.True(new GameSession(null!, null!).ReceivesMessages);

    private sealed class RecordingChannel : Ro3Emu.Server.Net.IGameChannel
    {
        public List<byte[]> Frames { get; } = [];
        public bool AcceptsOutbound => true;
        public string Remote => "test";
        public System.Net.IPAddress? LocalAddress => null;
        public Ro3Emu.Server.Diagnostics.ConnectionMetrics? Metrics => null;
        public bool PeerClosed => false;
        public bool Encrypted => true;
        public object? Session { get; set; }
        public Task SendAsync(ushort index, IMessage message) => Task.CompletedTask;
        public Task SendFrameAsync(byte[] frame) { Frames.Add(frame); return Task.CompletedTask; }
        public void Abort() { }
        public void AbortAfterFlush() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ThrowingMessage : Google.Protobuf.IMessage
    {
        public Google.Protobuf.Reflection.MessageDescriptor Descriptor => SceneLoadedReq.Descriptor;
        public void MergeFrom(Google.Protobuf.CodedInputStream input) => throw new InvalidOperationException();
        public void WriteTo(Google.Protobuf.CodedOutputStream output) => throw new InvalidOperationException("serialized");
        public int CalculateSize() => throw new InvalidOperationException("serialized");
    }
}
