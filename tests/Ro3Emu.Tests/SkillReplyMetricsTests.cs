using System.Diagnostics;
using System.Text.Json;
using Ro3Emu.Server.Diagnostics;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed class SkillReplyMetricsTests
{
    private const uint Skill = CombatService.UseSkill;
    private static JsonElement Profile(ServerMetrics metrics) =>
        JsonSerializer.SerializeToElement(metrics.Snapshot(), JsonSerializerOptions.Web)
            .GetProperty("loop").GetProperty("skillReplies");

    private static void Frame(ConnectionMetrics c, uint id)
    {
        using var tag = c.Outgoing(id, 10);
        c.Enqueued(16);
    }

    [Fact]
    public void OneSkillPerRequestEvenWhenTheBatchIncludesOtherFramesAndRecipients()
    {
        using var metrics = new ServerMetrics(false) { SkillReplyThresholdMs = 1 };
        var channel = metrics.Connect();
        var observer = metrics.Connect();
        long start = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
        using (var request = metrics.BeginRequest(channel, Skill, start))
        {
            request.Skill!.Mark(SkillStep.Decode, start + Stopwatch.Frequency / 10);
            request.Skill.Mark(SkillStep.WorldQueue, start + Stopwatch.Frequency / 2);
            Frame(observer, Skill);
            Frame(channel, Skill + 1);
            Frame(channel, Skill);
            Frame(channel, Skill);
            request.Complete();
        }
        observer.SentBatch(1, 16, 1, 0);
        channel.SentBatch(1, 16, 1, 0);
        Assert.Equal(0, Profile(metrics).GetProperty("count").GetInt64());
        // A batch which started before this reply was enqueued must never produce a negative queue time.
        channel.SentBatch(2, 32, 2, 1, start, Stopwatch.GetTimestamp());
        var profile = Profile(metrics);
        Assert.Equal(1, profile.GetProperty("count").GetInt64());
        var sample = Assert.Single(profile.GetProperty("recent").EnumerateArray());
        var times = sample.GetProperty("ms").EnumerateArray().Select(x => x.GetDouble()).ToArray();
        Assert.Equal(100, times[(int)SkillStep.Decode], 3);
        Assert.Equal(400, times[(int)SkillStep.WorldQueue], 3);
        Assert.Equal(0, times[(int)SkillStep.WriterQueue]);
        Assert.All(times, ms => Assert.True(ms >= 0));
        Assert.Equal(sample.GetProperty("totalMs").GetDouble(), times.Sum(), 4);
        var text = new System.Text.StringBuilder();
        LoopProfileLog.AppendSkillStages(text, default, profile);
        Assert.Contains("WorldQueue=", text.ToString());
        text.Clear();
        LoopProfileLog.AppendSkillStages(text, profile, profile);
        Assert.Empty(text.ToString());
    }

    [Fact]
    public void StageDurationsSumToTotalEvenWithSubTimeSpanTickRemainders()
    {
        var metrics = new SkillReplyMetrics();
        long start = Stopwatch.GetTimestamp() - Stopwatch.Frequency * 2;
        long step = Math.Max(1L, Stopwatch.Frequency / 6_000_000);
        var ends = Enumerable.Range(1, (int)SkillStep.Socket + 1).Select(i => start + i * step).ToArray();
        ends[^1] = start + Stopwatch.Frequency;
        metrics.Record(start, ends, 1);
        var profile = JsonSerializer.SerializeToElement(metrics.Snapshot(1), JsonSerializerOptions.Web);
        var sample = Assert.Single(profile.GetProperty("recent").EnumerateArray());
        var times = sample.GetProperty("ms").EnumerateArray().Select(x => x.GetDouble()).ToArray();
        Assert.Equal(1000, sample.GetProperty("totalMs").GetDouble(), 4);
        Assert.Equal(1000, times.Sum(), 4);
    }

    [Fact]
    public void TracingIsOptionalAndOldRepliesCannotFillANewEpoch()
    {
        using var off = new ServerMetrics(false);
        using var metrics = new ServerMetrics(false) { SkillReplyThresholdMs = 1 };
        var channel = metrics.Connect();
        long now = Stopwatch.GetTimestamp();
        using (var disabled = off.BeginRequest(off.Connect(), Skill, now)) Assert.Null(disabled.Skill);
        using (var unrelated = metrics.BeginRequest(channel, Skill + 1, now)) Assert.Null(unrelated.Skill);
        using (metrics.BeginRequest(channel, Skill, now)) Frame(channel, Skill);
        metrics.Reset();
        channel.SentBatch(1, 16, 1, 0);
        Assert.Equal(JsonValueKind.Null, Profile(metrics).ValueKind);
    }

    [Fact]
    public void SlowHistoryIsBoundedAndTheLargestStageBelongsToTheSameReply()
    {
        using var metrics = new ServerMetrics(false) { SkillReplyThresholdMs = 1 };
        var channel = metrics.Connect();
        for (int i = 0; i < 140; i++)
        {
            long start = Stopwatch.GetTimestamp() - Stopwatch.Frequency * 2;
            using var request = metrics.BeginRequest(channel, Skill, start);
            request.Skill!.Mark(SkillStep.CastGate, start + Stopwatch.Frequency * 19 / 10);
            Frame(channel, Skill);
            channel.SentBatch(1, 16, 1, 0, Stopwatch.GetTimestamp(), Stopwatch.GetTimestamp());
            request.Complete();
        }
        var profile = Profile(metrics);
        Assert.Equal(140, profile.GetProperty("slow").GetInt64());
        var ring = profile.GetProperty("recent").EnumerateArray().ToArray();
        Assert.Equal(128, ring.Length);
        Assert.Equal(13, ring[0].GetProperty("sequence").GetInt64());
        Assert.Equal("CastGate", ring[^1].GetProperty("longest").GetString());
    }
}
