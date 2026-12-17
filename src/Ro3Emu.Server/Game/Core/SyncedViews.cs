using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using Google.Protobuf;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The last version of each AUTO_SYNC dataset the client got (msg id -> DB object), for AutoSync increments. The large
/// datasets a busy role re-sends often are kept serialized: kept as objects, every sync left a whole new graph (a bag of
/// 500 items, the skill wheel, the talents) alive until the next one, seconds to minutes later, so each survived the
/// young GC and the pause grew with it (17.12: those four were half of what survived gen0 with 300 farming players). A
/// byte array has no references for the GC to follow. A read parses it back; the parsed copy is kept for further reads
/// until the dataset is written again, which a sync does right after its reads.
/// </summary>
public sealed class SyncedViews
{
    /// <summary>Datasets kept serialized: the talents (5 plans x ~280 nodes), the bag (5009, after every kill that drops),
    /// the skill wheel (5025, after every buff that shows or hides a follow-up), Bonus Time (5035) and Paragon (5015,
    /// after every kill reward).</summary>
    internal static readonly FrozenSet<uint> Packed = FrozenSet.ToFrozenSet([SeasonTalentService.TalentSync,
        CharacterService.ItemsSync, SkillService.SkillDataSync, WildAfkService.Sync, ParagonService.Sync]);

    private readonly Dictionary<uint, IMessage> _objects = [];
    private readonly Dictionary<uint, (byte[] Bytes, MessageParser Parser)> _packed = [];
    private uint _parsedId;
    private IMessage? _parsed;

    public IMessage this[uint id]
    {
        get => GetValueOrDefault(id) ?? throw new KeyNotFoundException($"dataset {id} was not sent");
        set
        {
            if (_parsedId == id) _parsed = null;
            if (Packed.Contains(id)) _packed[id] = (value.ToByteArray(), value.Descriptor.Parser);
            else _objects[id] = value;
        }
    }

    public bool ContainsKey(uint id) => _objects.ContainsKey(id) || _packed.ContainsKey(id);

    public IMessage? GetValueOrDefault(uint id)
    {
        if (_objects.TryGetValue(id, out var message)) return message;
        if (!_packed.TryGetValue(id, out var packed)) return null;
        if (_parsed != null && _parsedId == id) return _parsed;
        (_parsedId, _parsed) = (id, packed.Parser.ParseFrom(packed.Bytes));
        return _parsed;
    }

    public bool TryGetValue(uint id, [NotNullWhen(true)] out IMessage? message) => (message = GetValueOrDefault(id)) != null;

    public bool Remove(uint id)
    {
        if (_parsedId == id) _parsed = null;
        return _objects.Remove(id) | _packed.Remove(id);
    }

    public void Clear()
    {
        _objects.Clear();
        _packed.Clear();
        _parsed = null;
    }

    /// <summary>Whether <paramref name="live"/> equals what the client was last sent, without parsing a packed copy.</summary>
    internal bool Same(uint id, IMessage live) =>
        _packed.TryGetValue(id, out var packed) ? live.ToByteString().Span.SequenceEqual(packed.Bytes)
            : _objects.TryGetValue(id, out var before) && before.Equals(live);
}
