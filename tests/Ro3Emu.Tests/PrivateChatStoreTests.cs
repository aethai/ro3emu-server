using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Ro3Emu.Server;
using Ro3Emu.Server.Game;
using Tencent.IM;

namespace Ro3Emu.Tests;

/// <summary>
/// The seven-day private chat history: whispers (a fashion gift's card included) sent to a friend who is offline are kept,
/// pushed once when the friend logs in, answered by the history request, survive a restart and are removed after 7 days.
/// </summary>
public sealed class PrivateChatStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ro3emu-chat-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero));

    public PrivateChatStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private PrivateChatStore Store() =>
        new(Options.Create(new ServerOptions { DataDir = _dir }), _clock, NullLogger<PrivateChatStore>.Instance);

    private TextChatMessage Message(string id, string text) =>
        new() { MessageId = id, Content = text, SendTime = (ulong)_clock.GetUtcNow().ToUnixTimeSeconds() };

    [Fact]
    public void HistoryHoldsBothDirectionsOldestFirstAndNothingOfOtherPairs()
    {
        var store = Store();
        store.Add(Message("1", "hi"), 10, 20, delivered: true);
        store.Add(Message("2", "hello"), 20, 10, delivered: true);
        store.Add(Message("3", "elsewhere"), 10, 30, delivered: true);

        Assert.Equal(["hi", "hello"], store.History(20, 10, 50).Select(m => m.Content));
        Assert.Equal(["hello"], store.History(10, 20, 1).Select(m => m.Content)); // the newest line only
    }

    [Fact]
    public void AMissedWhisperIsHandedOverOnceAndKeptInTheHistory()
    {
        var store = Store();
        store.Add(Message("1", "gift card"), 10, 20, delivered: false);
        store.Add(Message("2", "seen live"), 10, 20, delivered: true);

        Assert.Equal(["gift card"], store.Undelivered(20, 10).Select(m => m.Content));
        Assert.Empty(store.Undelivered(20, 30)); // only that friend's
        store.MarkDelivered(20, "1");
        Assert.Empty(store.Undelivered(20, 10));
        Assert.Equal(2, store.History(10, 20, 50).Count);
    }

    [Fact]
    public void LinesSurviveARestartWithTheirDeliveredState()
    {
        var first = Store();
        first.Add(Message("1", "kept"), 10, 20, delivered: false);
        first.Add(Message("2", "also kept"), 10, 20, delivered: false);
        first.MarkDelivered(20, "1");
        first.Flush(); // the file is written off the game loop

        var second = Store();
        Assert.Equal(["kept", "also kept"], second.History(10, 20, 50).Select(m => m.Content));
        Assert.Equal(["also kept"], second.Undelivered(20, 10).Select(m => m.Content));
    }

    [Fact]
    public void LinesOlderThanSevenDaysAreHiddenAndPruned()
    {
        var store = Store();
        store.Add(Message("1", "old"), 10, 20, delivered: true);
        _clock.Advance(TimeSpan.FromDays(6));
        store.Add(Message("2", "recent"), 10, 20, delivered: true);
        Assert.Equal(2, store.History(10, 20, 50).Count);

        _clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal(["recent"], store.History(10, 20, 50).Select(m => m.Content));
        Assert.Equal(1, store.Prune());
        store.Flush();
        Assert.Equal(["recent"], Store().History(10, 20, 50).Select(m => m.Content));
    }

    [Fact]
    public void ADamagedLineDoesNotLoseTheRest()
    {
        var store = Store();
        store.Add(Message("1", "before"), 10, 20, delivered: true);
        store.Add(Message("2", "after"), 10, 20, delivered: true);
        store.Flush();
        string path = Path.Combine(_dir, "private-chat.jsonl");
        var lines = File.ReadAllLines(path);
        File.WriteAllLines(path, [lines[0], "{not json", lines[1]]);

        Assert.Equal(["before", "after"], Store().History(10, 20, 50).Select(m => m.Content));
    }
}
