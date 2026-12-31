using System.Buffers;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using Google.Protobuf;
using Romsg;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The last version of each AUTO_SYNC dataset the client got (msg id -> DB object), for AutoSync increments. The large
/// datasets a busy role re-sends often are kept serialized: kept as objects, every sync left a whole new graph (a bag of
/// 500 items, the skill wheel, the talents) alive until the next one, seconds to minutes later, so each survived the
/// young GC and the pause grew with it (17.12: those four were half of what survived gen0 with 300 farming players). A
/// byte array has no references for the GC to follow. A read parses it back; the parsed copy is kept for further reads
/// until the dataset is written again, which a sync does right after its reads. The bag is kept per item instead
/// (<see cref="SyncedBag"/>): its sync diffs only the items that changed.
/// </summary>
public sealed class SyncedViews
{
    /// <summary>Keep last-sent trees as bytes. In particular 5013 and 5027 otherwise keep a second copy
    /// of the role's activity and quest maps across collections after login.</summary>
    internal static readonly FrozenSet<uint> Packed = FrozenSet.ToFrozenSet([SeasonTalentService.TalentSync,
        SkillService.SkillDataSync, WildAfkService.Sync, ParagonService.Sync, NewActivityService.ActivitySync,
        TaskService.TaskInfoSync, DailyActivityService.ActivitySync, LotteryService.LotterySync, SeasonRefineService.SeasonRefineSync]);

    private const uint BagId = CharacterService.ItemsSync;

    private readonly Dictionary<uint, IMessage> _objects = [];
    private readonly Dictionary<uint, (byte[] Bytes, MessageParser Parser)> _packed = [];
    private uint _parsedId;
    private IMessage? _parsed;
    private SyncedBag? _bag;
    // The packed 5015 tree stays unchanged between rune edits and level changes.
    // Keep EXP separately so farming does not unpack and rebuild every rune per kill.
    private sealed record ParagonView(ByteString Source, int Level, int ServerDay, long Exp);
    private ParagonView? _paragon;

    internal IMessage? AdvanceItems(DBItemsInfo items, ItemInfoCache projection, long version)
    {
        if (!ReferenceEquals(projection.Basis, _bag)) throw new InvalidOperationException("Stale bag projection");
        if (_parsedId == BagId) _parsed = null;
        if (_bag != null) return _bag.Advance(items, version, projection);
        var full = AutoSync.Full(items, version);
        _bag = SyncedBag.Of(items, projection);
        return full;
    }

    /// <summary>The bag (5009) the client has, or null before its first sync.</summary>
    internal SyncedBag? Bag => _bag;

    public IMessage this[uint id]
    {
        get => GetValueOrDefault(id) ?? throw new KeyNotFoundException($"dataset {id} was not sent");
        set
        {
            if (_parsedId == id) _parsed = null;
            if (id == ParagonService.Sync) _paragon = null;
            if (id == BagId && value is DBItemsInfo bag) _bag = SyncedBag.Of(bag);
            else if (Packed.Contains(id)) _packed[id] = (value.ToByteArray(), value.Descriptor.Parser);
            else _objects[id] = value;
        }
    }

    public bool ContainsKey(uint id) => _objects.ContainsKey(id) || _packed.ContainsKey(id) || id == BagId && _bag != null;

    public IMessage? GetValueOrDefault(uint id)
    {
        if (_objects.TryGetValue(id, out var message)) return message;
        if (_parsed != null && _parsedId == id) return _parsed;
        if (id == BagId && _bag != null) (_parsedId, _parsed) = (id, _bag.ToMessage());
        else if (_packed.TryGetValue(id, out var packed)) (_parsedId, _parsed) = (id, packed.Parser.ParseFrom(packed.Bytes));
        else return null;
        if (id == ParagonService.Sync && _paragon != null) ((DBParagonLevel)_parsed).Exp = _paragon.Exp;
        return _parsed;
    }

    public bool TryGetValue(uint id, [NotNullWhen(true)] out IMessage? message) => (message = GetValueOrDefault(id)) != null;

    public bool Remove(uint id)
    {
        if (_parsedId == id) _parsed = null;
        if (id == ParagonService.Sync) _paragon = null;
        bool bag = id == BagId && _bag != null;
        if (bag) _bag = null;
        return _objects.Remove(id) | _packed.Remove(id) | bag;
    }

    public void Clear()
    {
        _objects.Clear();
        _packed.Clear();
        _parsed = null;
        _bag = null;
        _paragon = null;
    }

    /// <summary>
    /// The increment from what the client has of dataset <paramref name="id"/> to <paramref name="now"/> (the whole
    /// dataset with syncAllMark when it has none; null when nothing changed), which becomes what the client has.
    /// </summary>
    internal IMessage? Advance(uint id, IMessage now, long version, IMessage? previousHint = null)
    {
        if (id == BagId && _bag != null && now is DBItemsInfo bag)
        {
            if (_parsedId == id) _parsed = null;
            return _bag.Advance(bag, version);
        }
        // A refresh often projects the same activity or quest data. Serialize once and avoid reconstructing
        // the entire previous tree on a byte match. Map ordering can differ, so a mismatch still uses AutoSync.
        if (id != ParagonService.Sync && _packed.TryGetValue(id, out var previous))
        {
            var bytes = now.ToByteArray();
            if (bytes.AsSpan().SequenceEqual(previous.Bytes))
            {
                if (_parsedId == id) _parsed = null;
                return null;
            }
            // A hint only saves a parse. The bytes last sent are still authoritative.
            var old = _parsedId == id && _parsed != null ? _parsed
                : previousHint != null && previousHint.Descriptor == now.Descriptor &&
                    MatchesPrevious(previousHint, previous.Bytes) ? previousHint
                : previous.Parser.ParseFrom(previous.Bytes);
            var delta = AutoSync.Changes(old, now, version);
            _packed[id] = (bytes, now.Descriptor.Parser);
            if (_parsedId == id) _parsed = null;
            return delta;
        }
        var increment = GetValueOrDefault(id) is { } before ? AutoSync.Changes(before, now, version) : AutoSync.Full(now, version);
        this[id] = now;
        return increment;
    }

    // The hint is never retained. Only the exact bytes stored for the client can validate it.
    private static bool MatchesPrevious(IMessage hint, byte[] previous)
    {
        if (hint.CalculateSize() != previous.Length) return false;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(previous.Length);
        try
        {
            var bytes = buffer.AsSpan(0, previous.Length);
            hint.WriteTo(bytes);
            return bytes.SequenceEqual(previous);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    /// <summary>5015 depends on the persisted nodes, level, EXP and server day (the catch-up bonus).
    /// Compare the sparse source by value, including any edit made in place. Use the normal diff for resets to zero.</summary>
    internal IMessage? AdvanceParagon(DBParagonLevel stored, int level, int day, long exp, long version, Func<DBParagonLevel> build)
    {
        const uint id = ParagonService.Sync;
        var source = stored.ToByteString();
        if (_paragon is { } last && last.Level == level && last.ServerDay == day && last.Source.Equals(source))
        {
            if (last.Exp == exp) return null;
            var delta = AutoSync.Changes(new DBParagonLevel { Exp = last.Exp }, new DBParagonLevel { Exp = exp }, version);
            _paragon = last with { Exp = exp };
            if (_parsedId == id) _parsed = null;
            return delta;
        }
        var increment = Advance(id, build(), version);
        _paragon = new(source, level, day, exp);
        return increment;
    }

    internal bool SamePacked(uint id, ByteString snapshot) =>
        _packed.TryGetValue(id, out var packed) && snapshot.Span.SequenceEqual(packed.Bytes);

    /// <summary>Whether <paramref name="live"/> equals what the client was last sent.</summary>
    internal bool Same(uint id, IMessage live) =>
        (id == BagId && _bag != null || id == ParagonService.Sync && _paragon != null) ? live.Equals(GetValueOrDefault(id))
        : _packed.TryGetValue(id, out var packed) ? live.ToByteString().Span.SequenceEqual(packed.Bytes)
            : _objects.TryGetValue(id, out var before) && before.Equals(live);
}
