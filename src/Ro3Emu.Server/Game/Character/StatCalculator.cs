using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.ObjectPool;
using Ro3Emu.Server.Data;

namespace Ro3Emu.Server.Game;

/// <summary>Final attribute values (property data) and the pre-percentage part the client previews from (baseData).</summary>
public sealed class StatSheet
{
    public StatSheet() : this([], new Dictionary<int, long>()) { }

    internal StatSheet(Dictionary<int, long> data, IReadOnlyDictionary<int, long> @base)
    {
        _data = data;
        Base = @base;
    }

    /// <summary>The values: this sheet's own, or (a <see cref="Share"/>) the memoized sheet's, which nothing writes.</summary>
    private Dictionary<int, long> _data;

    /// <summary>What a shared sheet set on top of <see cref="_data"/> (HP, SP, level, the dynamic properties).</summary>
    private Dictionary<int, long>? _own;

    private bool _shared;

    /// <summary>The values as this sheet's own dictionary. A shared sheet copies the memoized values on first use (the
    /// GM panel, a property list); the combat paths read and write through the indexer, which copies nothing.</summary>
    public Dictionary<int, long> Data
    {
        get
        {
            if (!_shared) return _data;
            var data = new Dictionary<int, long>(_data.Count + (_own?.Count ?? 0));
            foreach (var (id, value) in _data) data[id] = value;
            if (_own != null) foreach (var (id, value) in _own) data[id] = value;
            (_data, _own, _shared) = (data, null, false);
            return data;
        }
    }

    /// <summary>The ids of the values, without copying a shared sheet's.</summary>
    internal IEnumerable<int> Ids => _own == null ? _data.Keys : _data.Keys.Concat(_own.Keys.Where(id => !_data.ContainsKey(id)));

    /// <summary>The pre-percentage parts, fixed by <see cref="StatCalculator.Compute"/> and shared by every copy of the sheet.</summary>
    public IReadOnlyDictionary<int, long> Base { get; }

    public long this[int id]
    {
        get => _own != null && _own.TryGetValue(id, out long own) ? own : _data.GetValueOrDefault(id);
        set
        {
            if (_shared) (_own ??= new Dictionary<int, long>(OwnCapacity))[id] = value;
            else _data[id] = value;
        }
    }

    /// <summary>A copy with its own <see cref="Data"/>: callers may change what <see cref="CharacterService.Stats"/> hands them.</summary>
    public StatSheet Clone()
    {
        var data = new Dictionary<int, long>(Data.Count + Headroom);
        foreach (var (id, value) in Data) data.Add(id, value);
        return new(data, Base);
    }

    /// <summary>
    /// A sheet that reads this one's values and keeps what is set on it to itself, for the stats memo: a combat read sets
    /// HP, SP, the level and the dynamic properties on a memoized sheet, so a full copy per read (17.12 profile: a tenth of
    /// what survived a gen0 collection) is a handful of entries. Nothing may write this sheet afterwards; the memo holds
    /// it and hands out only shares.
    /// </summary>
    internal StatSheet Share() => _shared ? Clone() : new(_data, Base) { _shared = true }; // a share of a share keeps its writes

    /// <summary>What a read sets on a share: HP, SP and the level, plus room for a dynamic property (inferred from the
    /// handlers; a dictionary sized for 16 cost 608 B where one for 3 cost 216 B).</summary>
    private const int OwnCapacity = 4;

    /// <summary>Properties set on a sheet after <see cref="StatCalculator.Compute"/> (inferred; HP, SP, level and the
    /// dynamic properties are well under this).</summary>
    internal const int Headroom = 16;
}

/// <summary>
/// The client's attribute pipeline (LC_DAL_PlayerInfo._refreshFinalLocalVal): every attribute
/// belongs to the group of its AttributeConfig._iPreAttri root and has a _iCalculateType (1 Base, 2 BasePerAdd,
/// 3 BuffValueAdd, 4 BuffPerAdd, 6 OtherPerAdd). Values are scaled by _iDataType (1: /10000, 2: /100) and summed per
/// type, then <c>final = B1 * (1 + B2 + B6) * (1 + B4) + B3</c> without intermediate rounding; integer attributes are
/// rounded up like the client's display (Mathf.Ceil).
/// </summary>
public static class StatCalculator
{
    // AttributeConfig calculation types are numbered 1..6. Keep the sums in the dictionary entry instead
    // of allocating a double[7] per root on every buff refresh.
    [InlineArray(7)]
    private struct Sums
    {
        private double _first;
    }

    public static StatSheet Compute(IReadOnlyDictionary<int, double> raw, GameData data)
    {
        var values = new Dictionary<int, long>(raw.Count + StatSheet.Headroom);
        var bases = new Dictionary<int, long>(raw.Count + 8);
        Fill(raw, data, values, bases);
        return new StatSheet(values, bases);
    }

    // Conversions read the preceding stage in full before updating the sheet. Until Finish, neither
    // dictionary escapes this calculation. A published sheet (including its shared Base) is never reused.
    internal sealed class Calculation(IReadOnlyDictionary<int, double> raw, GameData data)
    {
        private readonly Dictionary<int, long> _values = new(raw.Count + StatSheet.Headroom);
        private readonly Dictionary<int, long> _bases = new(raw.Count + 8);
        private bool _finished;

        internal long this[int id] => _values.GetValueOrDefault(id);

        internal void Refresh()
        {
            if (_finished) throw new InvalidOperationException("The stat sheet has already been published.");
            _values.Clear();
            _bases.Clear();
            Fill(raw, data, _values, _bases);
        }

        internal StatSheet Finish()
        {
            _finished = true;
            return new StatSheet(_values, _bases);
        }
    }

    private static void Fill(IReadOnlyDictionary<int, double> raw, GameData data,
        Dictionary<int, long> values, Dictionary<int, long> bases)
    {
        var metas = Metas(data);
        var pool = data.Derived("StatCalculator.Groups", static _ =>
            new DefaultObjectPool<Dictionary<int, Sums>>(new ScratchPolicy<Sums>(), maximumRetained: 16));
        var groups = pool.Get();
        try { Fill(raw, metas, groups, values, bases); }
        finally { pool.Return(groups); }
    }

    internal sealed class ScratchPolicy<T> : PooledObjectPolicy<Dictionary<int, T>>
    {
        public override Dictionary<int, T> Create() => [];

        public override bool Return(Dictionary<int, T> obj)
        {
            if (obj.EnsureCapacity(0) > 1024) return false;
            obj.Clear();
            return true;
        }
    }

    private static void Fill(IReadOnlyDictionary<int, double> raw, FrozenDictionary<int, Meta> metas,
        Dictionary<int, Sums> groups, Dictionary<int, long> values, Dictionary<int, long> bases)
    {
        foreach (var (id, value) in raw)
        {
            int root = metas.TryGetValue(id, out var meta) ? meta.Root : 0;
            if (root == 0)
            {
                // Not part of a group (client-derived values such as 117-119): sent as is.
                values[id] = (long)Math.Round(value);
                bases[id] = (long)Math.Floor(value);
                continue;
            }
            ref var b = ref CollectionsMarshal.GetValueRefOrAddDefault(groups, root, out _);
            b[meta.Calc] += Scale(meta.DataType, value);
            if (id != root)
            {
                // Members (per_atk 1031 ...) travel as their own properties so the client's preview can redo the group.
                values[id] = (long)Math.Floor(value);
                bases[id] = (long)Math.Floor(value);
            }
        }
        foreach (var (root, b) in groups)
        {
            double final = b[1] * (1 + b[2] + b[6]) * (1 + b[4]) + b[3];
            int dt = metas.TryGetValue(root, out var rootMeta) ? rootMeta.DataType : 0;
            values[root] = dt == 0 ? (long)Math.Ceiling(final - 1e-6) : (long)Math.Round(Unscale(dt, final));
            bases[root] = (long)Math.Floor(raw.GetValueOrDefault(root));
        }
    }

    /// <summary>One AttributeConfig row as the pipeline reads it: _iPreAttri, _iCalculateType (anything but 1-4 and 6
    /// counts as 1) and _iDataType.</summary>
    private readonly record struct Meta(int Root, int Calc, int DataType);

    // A stat build computes several sheets and read three fields of every attribute's row each time.
    private static FrozenDictionary<int, Meta> Metas(GameData data) => data.Derived("StatCalculator.Metas", static data =>
    {
        var metas = new Dictionary<int, Meta>();
        foreach (var (key, row) in data.Table("AttributeConfig"))
        {
            if (!int.TryParse(key, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int id)
                || data.Row("AttributeConfig", id) is not { } own || !own.Equals(row)) continue;
            int calc = (int)GameData.Int(row, "_iCalculateType");
            if (calc is < 1 or > 6 or 5) calc = 1;
            metas[id] = new Meta((int)GameData.Int(row, "_iPreAttri"), calc, (int)GameData.Int(row, "_iDataType"));
        }
        return metas.ToFrozenDictionary();
    });

    private static double Scale(int dt, double v) => dt switch { 1 => v / 10000, 2 => v / 100, _ => v };

    private static double Unscale(int dt, double v) => dt switch { 1 => v * 10000, 2 => v * 100, _ => v };
}
