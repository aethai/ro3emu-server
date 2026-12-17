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
    /// <summary>Datasets kept serialized: the talents (5 plans x ~280 nodes), the skill wheel (5025, after every buff
    /// that shows or hides a follow-up), Bonus Time (5035) and Paragon (5015, after every kill reward).</summary>
    internal static readonly FrozenSet<uint> Packed = FrozenSet.ToFrozenSet([SeasonTalentService.TalentSync,
        SkillService.SkillDataSync, WildAfkService.Sync, ParagonService.Sync]);

    private const uint BagId = CharacterService.ItemsSync;

    private readonly Dictionary<uint, IMessage> _objects = [];
    private readonly Dictionary<uint, (byte[] Bytes, MessageParser Parser)> _packed = [];
    private uint _parsedId;
    private IMessage? _parsed;
    private SyncedBag? _bag;

    /// <summary>The bag (5009) the client has, or null before its first sync.</summary>
    internal SyncedBag? Bag => _bag;

    public IMessage this[uint id]
    {
        get => GetValueOrDefault(id) ?? throw new KeyNotFoundException($"dataset {id} was not sent");
        set
        {
            if (_parsedId == id) _parsed = null;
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
        return _parsed;
    }

    public bool TryGetValue(uint id, [NotNullWhen(true)] out IMessage? message) => (message = GetValueOrDefault(id)) != null;

    public bool Remove(uint id)
    {
        if (_parsedId == id) _parsed = null;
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
    }

    /// <summary>
    /// The increment from what the client has of dataset <paramref name="id"/> to <paramref name="now"/> (the whole
    /// dataset with syncAllMark when it has none; null when nothing changed), which becomes what the client has.
    /// </summary>
    internal IMessage? Advance(uint id, IMessage now, long version)
    {
        if (id == BagId && _bag != null && now is DBItemsInfo bag)
        {
            if (_parsedId == id) _parsed = null;
            return _bag.Advance(bag, version);
        }
        var increment = GetValueOrDefault(id) is { } before ? AutoSync.Changes(before, now, version) : AutoSync.Full(now, version);
        this[id] = now;
        return increment;
    }

    /// <summary>Whether <paramref name="live"/> equals what the client was last sent, without parsing a packed copy.</summary>
    internal bool Same(uint id, IMessage live) =>
        id == BagId && _bag != null ? live.Equals(GetValueOrDefault(id))
        : _packed.TryGetValue(id, out var packed) ? live.ToByteString().Span.SequenceEqual(packed.Bytes)
            : _objects.TryGetValue(id, out var before) && before.Equals(live);
}
