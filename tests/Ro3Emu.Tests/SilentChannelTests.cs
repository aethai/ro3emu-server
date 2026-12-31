using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using Romsg;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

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
    public async Task CombatAudienceSharesOneFrameAndSkipsSilentViewers()
    {
        var silent = new GameSession(new SilentChannel(), null!);
        await GameSession.BroadcastGameAsync([silent], 31120, Probe());
        var left = new RecordingChannel();
        var right = new RecordingChannel();
        var expected = new RecordingChannel();
        var bullet = new SkillFixTimeBulletNotify { SourceId = 17, TargetId = 42 };
        await new GameSession(expected, null!).SendGameAsync(31120, bullet);
        await GameSession.BroadcastGameAsync([new(left, null!), silent, new(right, null!)], 31120, bullet);
        var frame = Assert.Single(left.Frames);
        Assert.Same(frame, Assert.Single(right.Frames));
        Assert.Equal(Assert.Single(expected.Frames), frame);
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

    private sealed class TestUnit : WorldUnit
    {
        public override EntityBase Entity() => new();
    }

    [Fact]
    public async Task UnitBroadcastSharesTheFrameAndContinuesAfterAFailedViewer()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var world = new World(null!, loop, NullLogger<World>.Instance);
        var unit = new TestUnit();
        var closed = new RecordingChannel { Failure = new IOException("closed") };
        var first = new RecordingChannel();
        var second = new RecordingChannel();
        foreach (var channel in new[] { closed, first, second }) unit.Viewers.Add(new GameSession(channel, null!));

        await world.ToUnitViewersAsync(unit, CharacterService.AoiAttrChange, new AOIAttrChange());

        Assert.Same(Assert.Single(first.Frames), Assert.Single(second.Frames));
        Assert.Same(Assert.Single(first.Frames), Assert.Single(closed.Frames));
        closed.Failure = new InvalidOperationException("unexpected");
        await Assert.ThrowsAsync<InvalidOperationException>(() => world.ToUnitViewersAsync(unit, CharacterService.AoiAttrChange, new AOIAttrChange()));
    }

    private sealed class RecordingChannel : Ro3Emu.Server.Net.IGameChannel
    {
        public List<byte[]> Frames { get; } = [];
        public Exception? Failure { get; set; }
        public bool AcceptsOutbound => true;
        public string Remote => "test";
        public System.Net.IPAddress? LocalAddress => null;
        public Ro3Emu.Server.Diagnostics.ConnectionMetrics? Metrics => null;
        public bool PeerClosed => false;
        public bool Encrypted => true;
        public object? Session { get; set; }
        public Task SendAsync(ushort index, IMessage message) => Task.CompletedTask;
        public Task SendFrameAsync(byte[] frame)
        {
            Frames.Add(frame);
            return Failure is { } error ? Task.FromException(error) : Task.CompletedTask;
        }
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
