using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;

namespace Ro3Emu.Server.Game;

/// <summary>One synchronous projection of 5009. Only packs verified against the sent bag can omit SortedIndex.</summary>
internal sealed class ItemInfoCache(SyncedBag? basis, int season, Func<InvItem, int, ItemBaseInfo>? project = null, int capacity = 0)
{
    internal SyncedBag? Basis => basis;
    private readonly Dictionary<(int Pack, long Guid), InvItem> _changed = new(capacity);
    private HashSet<int>? _sameLayout;

    internal bool ReusesLayout(int id) => _sameLayout?.Contains(id) == true;

    internal bool CheckLayout(int id, IEnumerable<InvItem> items)
    {
        if (basis?.SameLayout(id, items) != true) return false;
        (_sameLayout ??= []).Add(id);
        return true;
    }

    internal bool NeedsInfo(InvItem item)
    {
        if (item.Guid != 0 && basis?.Matches(item, season) == true) return false;
        _changed[(item.Pack, item.Guid)] = item;
        return true;
    }

    internal Entry Freeze(int pack, long guid, ItemBaseInfo info)
    {
        var item = _changed[(pack, guid)];
        if (project == null || item.Grid != 0 || item.StringAttrs is { Count: > 0 } || item.EnchantmentCount != 0)
            return new Entry(info.ToByteArray(), item.Clone(), season);
        return new Entry(item, season, project);
    }

    /// <summary>
    /// A plain item's wire view depends only on these scalars, the ordered numeric attributes,
    /// the captured season and the host's immutable config. Store one detached value, not both
    /// a serialized message and a deep clone. The pack, guid and sort are already in SentPack.
    /// For arbitrary wire views or richer items retain the exact bytes as before.
    /// </summary>
    internal readonly struct Entry
    {
        private readonly Func<InvItem, int, ItemBaseInfo>? _project;
        private readonly KeyValuePair<int, long>[]? _attrs;
        private readonly long _expire;
        private readonly int _entry, _stack, _bind, _season;
        private readonly bool _locked;
        private readonly Saved? _saved;
        private sealed record Saved(byte[] Bytes, InvItem? Seen);

        internal Entry(byte[] bytes, InvItem? seen, int season)
        {
            _saved = new(bytes, seen);
            _season = season;
        }

        internal Entry(InvItem item, int season, Func<InvItem, int, ItemBaseInfo> project)
        {
            _project = project;
            _season = season;
            _entry = item.Entry;
            _stack = item.Stack;
            _locked = item.IsLocked;
            _bind = item.BindType;
            _expire = item.BindExpire;
            if (item.Attrs is { Count: > 0 } attrs) _attrs = [.. attrs];
        }

        internal bool Matches(InvItem item, int season)
        {
            if (_season != season) return false;
            if (_saved != null) return _saved.Seen is { } seen && InvItem.SamePersistedValue(seen, item);
            if (item.Grid != 0 || item.Entry != _entry || item.Stack != _stack || item.IsLocked != _locked
                || item.BindType != _bind || item.BindExpire != _expire || item.StringAttrs is { Count: > 0 }
                || item.EnchantmentCount != 0 || (item.Attrs?.Count ?? 0) != (_attrs?.Length ?? 0)) return false;
            if (_attrs != null && item.Attrs is { } current)
                foreach (var (key, value) in _attrs)
                    if (!current.TryGetValue(key, out long now) || now != value) return false;
            return true;
        }

        internal ItemBaseInfo Read(long guid)
        {
            if (_saved != null) return ItemBaseInfo.Parser.ParseFrom(_saved.Bytes);
            var project = _project ?? throw new InvalidOperationException("Missing item projection");
            return project(new InvItem
            {
                Guid = guid, Entry = _entry, Stack = _stack, BindExpire = _expire, BindType = _bind, IsLocked = _locked,
                Attrs = _attrs == null ? null : new Dictionary<int, long>(_attrs),
            }, _season);
        }
    }
}
