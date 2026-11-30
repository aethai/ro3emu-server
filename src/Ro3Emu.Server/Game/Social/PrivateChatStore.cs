using System.Text.Json;
using Microsoft.Extensions.Options;
using Tencent.IM;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Private (friend) chat lines, kept for <see cref="Retention"/> (7 days) and then removed by the server. Whispers used
/// to reach only a character that was online at that moment, so a friend who logged in later never saw one, the gift
/// card the client sends as a whisper after a gift (ShopService gifting, FriendExtraService) included. A whisper the
/// recipient missed is handed over once (ChatService, on its history request for that friend). The lines live in memory;
/// <c>DataDir/private-chat.jsonl</c> (one JSON object per line) is read at startup and rewritten off the game loop a
/// few seconds after a change (a crash loses at most those seconds: inferred, server tuning).
/// </summary>
public sealed partial class PrivateChatStore : BackgroundService
{
    /// <summary>Lines older than this are deleted by the hourly cleanup.</summary>
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(1), FlushInterval = TimeSpan.FromSeconds(5);

    internal sealed class Line
    {
        public string Id { get; set; } = "";
        public long From { get; set; }
        public long To { get; set; }
        public long Time { get; set; }
        public string Content { get; set; } = "";
        public string Extra { get; set; } = "";
        public bool Delivered { get; set; }
    }

    private readonly IOptions<ServerOptions> _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<PrivateChatStore> _log;
    private readonly object _sync = new();
    private readonly List<Line> _lines = [];
    private bool _dirty;

    public PrivateChatStore(IOptions<ServerOptions> options, TimeProvider clock, ILogger<PrivateChatStore> log)
    {
        (_options, _clock, _log) = (options, clock, log);
        Load();
    }

    private string FilePath => Path.Combine(_options.Value.DataDir, "private-chat.jsonl");

    private long Cutoff => _clock.GetUtcNow().Add(-Retention).ToUnixTimeSeconds();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextCleanup = _clock.GetUtcNow() + CleanupInterval;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(FlushInterval, _clock, stoppingToken); } catch (OperationCanceledException) { break; }
            if (_clock.GetUtcNow() >= nextCleanup) { Prune(); nextCleanup = _clock.GetUtcNow() + CleanupInterval; }
            Flush();
        }
        Flush(); // shutdown
    }

    /// <summary>Stores one whisper; <paramref name="delivered"/> is true when the recipient was online and got the push.</summary>
    public void Add(TextChatMessage message, long from, long to, bool delivered)
    {
        var line = new Line
        {
            Id = message.MessageId, From = from, To = to, Time = (long)message.SendTime,
            Content = message.Content, Extra = message.ExtraParam, Delivered = delivered,
        };
        lock (_sync) { _lines.Add(line); _dirty = true; }
    }

    /// <summary>The newest <paramref name="count"/> lines between two roles, oldest first.</summary>
    public List<TextChatMessage> History(long a, long b, int count)
    {
        long cutoff = Cutoff;
        lock (_sync)
            return [.. _lines.Where(l => l.Time >= cutoff && (l.From == a && l.To == b || l.From == b && l.To == a))
                .TakeLast(Math.Max(1, count)).Select(ToMessage)];
    }

    /// <summary>Whispers <paramref name="from"/> sent to <paramref name="to"/> while it was offline, oldest first; not yet
    /// marked: <see cref="MarkDelivered"/> once they are pushed.</summary>
    public List<TextChatMessage> Undelivered(long to, long from)
    {
        long cutoff = Cutoff;
        lock (_sync)
            return [.. _lines.Where(l => l.To == to && l.From == from && !l.Delivered && l.Time >= cutoff).Select(ToMessage)];
    }

    public void MarkDelivered(long to, string messageId)
    {
        lock (_sync)
            foreach (var line in _lines.Where(l => l.To == to && l.Id == messageId && !l.Delivered))
            {
                line.Delivered = true;
                _dirty = true;
            }
    }

    /// <summary>Removes every line older than the retention; returns how many were removed.</summary>
    internal int Prune()
    {
        long cutoff = Cutoff;
        int removed;
        lock (_sync)
        {
            removed = _lines.RemoveAll(l => l.Time < cutoff);
            if (removed > 0) _dirty = true;
        }
        if (removed > 0) LogPruned(_log, removed);
        return removed;
    }

    /// <summary>Writes the lines to the file when they changed: a snapshot under the lock, the file outside it, the whole
    /// file replaced through a temporary copy.</summary>
    internal void Flush()
    {
        string[] snapshot;
        lock (_sync)
        {
            if (!_dirty) return;
            snapshot = [.. _lines.Select(l => JsonSerializer.Serialize(l))];
            _dirty = false;
        }
        try
        {
            string path = FilePath, temp = path + ".tmp";
            File.WriteAllLines(temp, snapshot);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            lock (_sync) _dirty = true; // tried again at the next flush
            LogWriteFailed(_log, e);
        }
    }

    private static TextChatMessage ToMessage(Line line) => new()
    {
        MessageId = line.Id, SenderId = line.From.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ReceiveId = line.To.ToString(System.Globalization.CultureInfo.InvariantCulture),
        SendTime = (ulong)line.Time, Content = line.Content, ExtraParam = line.Extra,
    };

    private void Load()
    {
        string path = FilePath;
        if (!File.Exists(path)) return;
        try
        {
            foreach (string text in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(text)) continue;
                try { if (JsonSerializer.Deserialize<Line>(text) is { } line) _lines.Add(line); }
                catch (JsonException) { /* one damaged line must not lose the rest of the history */ }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { LogWriteFailed(_log, e); }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed {Count} private chat line(s) older than 7 days")]
    private static partial void LogPruned(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Private chat history could not be read or written; chat keeps working without it")]
    private static partial void LogWriteFailed(ILogger logger, Exception exception);
}
