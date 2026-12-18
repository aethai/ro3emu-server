namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>
/// The writer's memo of item fingerprints by the row's stored text (EconomyRoleAssetRead). Only a successfully computed
/// fingerprint is kept; an unreadable row throws every time. Bounded by two generations of <see cref="GenerationEntries"/>
/// (inferred; server tuning): when the young one is full it becomes the old one, and a hit in the old one moves back into
/// the young one. A realm's working set beyond one generation (an aged S10 soak has 31k distinct rows) then keeps its rows
/// instead of clearing them all and computing every fingerprint again, which also kept the fresh entries alive past gen0.
/// Used on the writer thread only.
/// </summary>
internal sealed class ItemFingerprints
{
    internal const int GenerationEntries = 32_768;

    internal readonly record struct Key(string? Attrs, string? StringAttrs, string? Enchantments, long Bind, long Expiry, long Locked);

    private Dictionary<Key, string> _young = [];
    private Dictionary<Key, string> _old = [];

    internal long Hits { get; private set; }
    internal long Misses { get; private set; }

    internal string Get(Key key, Func<Key, string> compute)
    {
        if (_young.TryGetValue(key, out string? known)) { Hits++; return known; }
        if (_old.Remove(key, out known)) { Hits++; Keep(key, known); return known; }
        Misses++;
        string fingerprint = compute(key);
        Keep(key, fingerprint);
        return fingerprint;
    }

    private void Keep(Key key, string fingerprint)
    {
        if (_young.Count >= GenerationEntries) { _old = _young; _young = new Dictionary<Key, string>(GenerationEntries); }
        _young[key] = fingerprint;
    }
}
