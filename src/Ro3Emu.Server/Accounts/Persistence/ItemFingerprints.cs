namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>
/// The writer's memo of item fingerprints by the row's stored text (EconomyRoleAssetRead). Only a successfully computed
/// fingerprint is kept; an unreadable row throws every time. Bounded: past <see cref="MaxEntries"/> it starts over
/// (inferred; server tuning). Used on the writer thread only.
/// </summary>
internal sealed class ItemFingerprints
{
    internal const int MaxEntries = 20_000;

    internal readonly record struct Key(string? Attrs, string? StringAttrs, string? Enchantments, long Bind, long Expiry, long Locked);

    private readonly Dictionary<Key, string> _known = [];

    internal long Hits { get; private set; }
    internal long Misses { get; private set; }

    internal string Get(Key key, Func<Key, string> compute)
    {
        if (_known.TryGetValue(key, out string? known)) { Hits++; return known; }
        Misses++;
        string fingerprint = compute(key);
        if (_known.Count >= MaxEntries) _known.Clear();
        _known[key] = fingerprint;
        return fingerprint;
    }
}
