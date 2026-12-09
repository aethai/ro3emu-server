using System.Text.Json;
using System.Globalization;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Game;

public sealed partial class StallsService
{
    /// <summary>
    /// The extracted system-item conditions are empty or [1,1,day]. Interpreting the latter as server day is
    /// (inferred); use SeasonService.Start, never the obsolete multiverse schedule. Unknown forms fail closed.
    /// </summary>
    private bool SystemItemAvailable(JsonElement row)
    {
        if (!InSeason(row)) return false;
        if (!row.TryGetProperty("_kCond", out var cond) || cond.ValueKind != JsonValueKind.Array) return true;
        int day = _seasons.OpenContent.ServerDayFree ? int.MaxValue : (_clock.GetLocalNow().Date - _seasons.Start.Date).Days + 1;
        return cond.EnumerateArray().All(c => Numbers(c) is { Length: 3 } p && p[0] == 1 && p[1] == 1 && day >= p[2]);
    }

    /// <summary>
    /// Trigger positions and sale row IDs come from StallSystemTrigger. Initial population on scene use,
    /// minimum stock in _iTakeFirst/_iTakeCycle, lifetime and restock cadence are (inferred) scheduling choices;
    /// the hidden dynamic trigger/target selection algorithm is not reconstructed.
    /// </summary>
    private void PopulateSystems(MarketTransaction tx, IReadOnlySet<long> scenes, List<StallRow> changed)
    {
        if (scenes.Count == 0) return;
        foreach (var trigger in _data.Table("StallSystemTrigger").Values)
        {
            if (!trigger.TryGetProperty("_kCond", out var cond) || cond.ValueKind != JsonValueKind.Array) continue;
            var location = cond.EnumerateArray().Select(Numbers).FirstOrDefault(p => p.Length == 5 && p[0] == 3 && p[1] == 2 && scenes.Contains(p[2]));
            var goods = Field(trigger, "_kSaleGoods");
            if (location == null || goods.Length == 0) continue;
            long id = GameData.Int(trigger, "_iID");
            var row = tx.Get<StallRow>(Kind, SystemKey(id));
            bool fresh = row == null || row.Timeout <= Now;
            if (fresh)
            {
                // Replacing an expired system stall retires its still-persisted stock exactly once.
                if (row != null)
                    foreach (var old in row.Stock.Where(stock => stock.Item.Stack > 0))
                        tx.Economy.Sink(new(EconomyAssetKind.Item, old.Item.Entry), old.Item.Stack, EconomyReason.SystemRetire,
                            EconomyCompartment.Stall, new(EconomyOwnerKind.System, id.ToString(CultureInfo.InvariantCulture)));
                row = new StallRow
                {
                    Key = SystemKey(id), SystemId = id, Scene = location[2], Title = _data.Text((Data.Config.PublicParams.Of(_data).StallsSystemDefaultName ?? 181000)),
                    OwnerName = _data.Text((Data.Config.PublicParams.Of(_data).StallsSystemDefaultRoleName ?? 182000)), Career = (int)Field(trigger, "_kJob").FirstOrDefault(1000),
                    Level = (int)Field(trigger, "_kLevel").FirstOrDefault(1), Sex = 1,
                    X = location[3], Z = location[4], OpenTime = Now, Timeout = Now + (Data.Config.PublicParams.Of(_data).StallsSystemTime ?? 259200),
                    MaxGrid = goods.Length, RestockTime = Now + (Data.Config.PublicParams.Of(_data).StallsSystemRestockCD ?? 600),
                };
            }
            bool restock = fresh || row!.RestockTime <= Now;
            bool touched = fresh;
            foreach (long entry in goods)
            {
                if (_data.Row("StallSystemItem", entry) is not { } config || !SystemItemAvailable(config)) continue;
                var stock = row!.Stock.FirstOrDefault(i => i.SystemConfig == entry);
                var price = Field(config, "_kPrice");
                var first = Field(config, "_iTakeFirst");
                if (price.Length != 2 || first.Length < 2 || first[0] <= 0 || price[1] <= 0 || price[1] > int.MaxValue) continue;
                if (stock == null)
                {
                    int itemId = (int)GameData.Int(config, "_iItemID");
                    if (_data.Row("ItemConfig", itemId) is not { } item) continue;
                    var bind = Field(config, "_kIsBindGive");
                    // These 54 catalogue rows are consumables/materials. Real per-instance metadata is persisted.
                    stock = new StallItem
                    {
                        Id = entry, SystemConfig = (int)entry, Price = (int)price[1], Currency = (int)price[0],
                        Item = new InvItem
                        {
                            Entry = itemId, Pack = CharacterService.ConfigPack(_data, item), Stack = (int)first[0],
                            BindType = bind.Length > 0 ? (int)bind[0] : 0, BindExpire = bind.Length > 1 ? Now + bind[1] : 0
                        },
                    };
                    row.Stock.Add(stock); touched = true;
                    tx.Economy.Source(new(EconomyAssetKind.Item, itemId), stock.Item.Stack, EconomyReason.SystemRestock,
                        EconomyCompartment.Stall, new(EconomyOwnerKind.System, id.ToString(CultureInfo.InvariantCulture)));
                }
                else if (restock)
                {
                    var cycle = Field(config, "_iTakeCycle");
                    int amount = cycle.Length > 0 ? (int)cycle[0] : 0;
                    int before = stock.Item.Stack;
                    stock.Item.Stack = (int)Math.Min(first[1], (long)stock.Item.Stack + amount);
                    int delta = stock.Item.Stack - before;
                    if (delta > 0) tx.Economy.Source(new(EconomyAssetKind.Item, stock.Item.Entry), delta, EconomyReason.SystemRestock,
                        EconomyCompartment.Stall, new(EconomyOwnerKind.System, id.ToString(CultureInfo.InvariantCulture)));
                    else if (delta < 0) tx.Economy.Sink(new(EconomyAssetKind.Item, stock.Item.Entry), -delta, EconomyReason.SystemRetire,
                        EconomyCompartment.Stall, new(EconomyOwnerKind.System, id.ToString(CultureInfo.InvariantCulture)));
                    touched = true;
                }
            }
            if (!touched) continue;
            row!.RestockTime = Now + (Data.Config.PublicParams.Of(_data).StallsSystemRestockCD ?? 600);
            Save(tx, row); changed.Add(row);
        }
    }

    /// <summary>Run the maintenance now, including this session's scene (stall commands act on fresh state).</summary>
    public Task RefreshWorldAsync(GameSession s)
    {
        RequestScene(s);
        return RefreshWorldMaintenanceAsync();
    }

    /// <summary>Ask the realm maintenance to keep this session's scene populated (login and scene load). Visited
    /// scenes stay in the set: the maintenance also replaces their expired system stalls and restocks them.</summary>
    internal bool RequestScene(GameSession s) => s.InstanceId == 0 && s.SceneEntry > 0 && _maintenanceScenes.Add(s.SceneEntry);

    /// <summary>Whether the maintenance keeps this scene's stalls (tests).</summary>
    internal bool KeepsScene(long sceneEntry) => _maintenanceScenes.Contains(sceneEntry);

    /// <summary>A scene's first visit populates its stalls on the world's loop, which owns the market (E1.5, Q167): the
    /// scene load on the map's loop only reads whether the scene is already kept.</summary>
    private void PopulateFirstVisit(GameSession s)
    {
        long scene = s.SceneEntry;
        if (s.InstanceId != 0 || scene <= 0 || _maintenanceScenes.Contains(scene)) return;
        _loop.PostRuntimeOnWorld(() => _maintenanceScenes.Add(scene) ? RefreshWorldMaintenanceAsync() : Task.CompletedTask,
            "stall first visit");
    }

    /// <summary>Use captured scene values only; timed settlement belongs to its own owner plan.</summary>
    internal Task RefreshWorldMaintenanceAsync() => RefreshWorldCoreAsync(new HashSet<long>(_maintenanceScenes));

    private async Task RefreshWorldCoreAsync(IReadOnlySet<long> sceneEntries)
    {
        var changed = new List<StallRow>();
        var restore = new List<StallRow>();
        var pins = new List<StallRow>();
        var verified = new List<string>();
        long week = 0;
        int code = await _market.RunMaintenanceAsync(tx =>
        {
            changed.Clear();
            restore.Clear();
            pins.Clear();
            verified.Clear();
            week = WeekStart(); // per attempt: a retried capture may run in the next week
            foreach (var row in tx.All<StallRow>(Kind).Where(r => r.Owner > 0 && !r.Ended))
            {
                bool timeout = row.Timeout <= Now;
                // Localization 37825 explicitly protects the first six minutes. Choosing that over the
                // unexplained StallsSafeFirstTime=3 is (inferred); its original unit remains unresolved.
                if (timeout || (row.Stock.Count == 0 && Now - row.OpenTime >= 360))
                {
                    var p = Data.Config.PublicParams.Of(_data);
                    Close(tx, row, (int)(timeout ? p.StallsCloseTimeMailId ?? 1031 : p.StallsCloseNullMailId ?? 1032));
                    changed.Add(row);
                }
                else
                {
                    // Restore the numbered line before exposing the durable offline stall after restart.
                    pins.Add(row);
                    bool taxChanged = false;
                    // A sale updates the stall's tax tier and the owner's saved weekly sales together, so the two only
                    // differ after a week change, a restart or a new stall. Read the saved data once per stall and
                    // week; it was one database read on the game loop per open stall every second.
                    if (_taxChecks.Due(row.Key, week))
                    {
                        var meta = Metadata(tx, row.Owner, week);
                        if (row.TaxRate != meta.CurTax.Key)
                        {
                            row.TaxRate = meta.CurTax.Key;
                            Save(tx, row, meta); changed.Add(row); taxChanged = true;
                        }
                        verified.Add(row.Key);
                    }
                    if (!taxChanged && _activeLines.Contains(Ro3Emu.Server.Maps.RuntimeMapKey.Public(row.Scene, row.LineNumber))
                        && !_actors.ContainsKey((row.Key, row.LineNumber))) restore.Add(row);
                }
            }
            PopulateSystems(tx, sceneEntries, changed);
            foreach (var row in tx.All<StallRow>(Kind).Where(r => r.SystemId > 0 && r.Timeout > Now))
                if (_activeLines.Any(line => line.SceneEntry == row.Scene && !_actors.ContainsKey((row.Key, line.LineNumber)))
                    && changed.All(r => r.Key != row.Key)) restore.Add(row);
            return 0;
        });
        if (code != 0) return;
        // Only after the transaction committed: a rolled back run must check again.
        foreach (string key in verified) _taxChecks.Done(key, week);
        if (_taxChecks.Count > pins.Count) _taxChecks.Retain(pins.Select(r => r.Key));
        foreach (var row in pins)
        {
            if (!_lines.RestorePinnedLine(row.Scene, row.LineNumber))
                throw new InvalidOperationException($"Cannot restore active player stall {row.Key} on line {row.LineNumber} of {row.Scene}.");
            ActivateLine(Ro3Emu.Server.Maps.RuntimeMapKey.Public(row.Scene, row.LineNumber));
            Pin(row);
            if (!_actors.ContainsKey((row.Key, row.LineNumber)) && restore.All(x => x.Key != row.Key)) restore.Add(row);
        }
        foreach (var row in restore) await PublishAsync(row, notify: false);
        foreach (var row in changed) await PublishAsync(row);
        foreach (var actor in _actors.Values.Where(a => a.Row.SystemId > 0 && a.Row.Timeout <= Now).ToList())
        {
            _actors.Remove((actor.Row.Key, actor.RuntimeMap.LineNumber));
            await _loop.OnMapAsync(actor.WorldScene, () => _world.RemoveUnitAsync(actor));
        }
    }

    private async Task MaintainAsync()
    {
        try
        {
            await RefreshWorldMaintenanceAsync();
            await _trade.TickMaintenanceAsync();
        }
        finally { _loop.ScheduleRuntimeOnWorld(TimeSpan.FromSeconds(1), MaintainAsync); }
    }
}
