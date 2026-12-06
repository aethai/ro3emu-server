using Ro3Emu.Server.Data;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>Public-map admission. MapConfig supplies creation permission and both thresholds;
/// least-loaded selection, FIFO fallback and retirement are inferred server policies.</summary>
public sealed class PublicLineManager(GameData data, World world)
{
    public sealed record Reservation(long Token, RuntimeMapKey Map);
    public sealed record LineInfo(RuntimeMapKey Map, int Players, int Reservations, int SoftLimit, int HardLimit)
    {
        public int Load => Players + Reservations;
    }
    private sealed class Line(RuntimeMapKey map) { public RuntimeMapKey Map = map; public bool Closing; }
    private readonly object _gate = new();
    private readonly Dictionary<RuntimeMapKey, Line> _lines = [];
    private readonly Dictionary<long, int> _lastLine = [];
    private readonly Dictionary<GameSession, Reservation> _reservations = [];
    private long _token;
    private bool _sweeping;
    public const int RetireOrderGathering = -300;
    public const int RetireOrderStalls = -200;
    public const int RetireOrderMvp = -100;

    public OrderedHook<Func<RuntimeMapKey, bool>> HasPendingWork { get; } = new("PublicLineManager.HasPendingWork");
    public AsyncHook<RuntimeMapKey> Retiring { get; } = new("PublicLineManager.Retiring");

    public (int Soft, int Hard, bool Create) Limits(long scene)
    {
        var row = data.Row("MapConfig", scene);
        // Lua_CFG_MapConfigBase.GetRoleCntLimit: absent/zero => 1000.
        int hard = row is { } r ? (int)Math.Clamp(GameData.Int(r, "_iRoleCntLimit"), 0, int.MaxValue) : 0;
        if (hard == 0) hard = 1000;
        int soft = row is { } r2 ? (int)Math.Clamp(GameData.Int(r2, "_iRoleAlert"), 0, hard) : 0;
        return (soft > 0 ? soft : hard, hard, row is { } r3 && GameData.Int(r3, "_iAllowCreateLine") == 1);
    }

    private Line AddLine(long scene)
    {
        int number = checked(_lastLine.GetValueOrDefault(scene) + 1);
        _lastLine[scene] = number;
        var line = new Line(RuntimeMapKey.Public(scene, number));
        _lines.Add(line.Map, line);
        return line;
    }

    /// <summary>Restore an active offline stall's opening line after restart (inferred).
    /// This is an economic owner pin, never a player's saved login location.</summary>
    public bool RestorePinnedLine(long scene, int number)
    {
        lock (_gate)
        {
            if (number < 1 || number > 1 && !Limits(scene).Create) return false;
            if (!_lastLine.ContainsKey(scene)) AddLine(scene);
            var key = RuntimeMapKey.Public(scene, number);
            if (_lines.TryGetValue(key, out var existing)) return !existing.Closing;
            _lines.Add(key, new Line(key));
            _lastLine[scene] = Math.Max(_lastLine[scene], number);
            return true;
        }
    }

    private int Load(Line line, GameSession? except = null) => world.PlayersIn(line.Map.WorldScene)
        .Concat(_reservations.Where(p => p.Value.Map == line.Map).Select(p => p.Key)).Distinct().Count(s => s != except);

    /// <summary>Synchronous capacity claim before any awaited leave. A session can hold only one destination.</summary>
    public Reservation? TryReserve(GameSession session, long scene, int requested = 0, int follow = 0, bool createNew = false)
    {
        lock (_gate)
        {
            if (_reservations.TryGetValue(session, out var existing))
                return existing.Map.SceneEntry == scene && !createNew && (requested == 0 || requested == existing.Map.Id) ? existing : null;
            var limits = Limits(scene);
            if (!_lastLine.ContainsKey(scene)) AddLine(scene);
            var available = _lines.Values.Where(l => l.Map.SceneEntry == scene && !l.Closing).ToArray();
            Line? chosen;
            if (createNew) chosen = limits.Create ? AddLine(scene) : null;
            else if (requested > 0) chosen = available.FirstOrDefault(l => l.Map.Id == requested && Load(l, session) < limits.Hard);
            else
            {
                chosen = follow > 0 ? available.FirstOrDefault(l => l.Map.Id == follow && Load(l, session) < limits.Hard) : null;
                chosen ??= available.Where(l => Load(l, session) < limits.Soft).OrderBy(l => Load(l, session)).ThenBy(l => l.Map.Id).FirstOrDefault();
                if (chosen == null && limits.Create) chosen = AddLine(scene);
                chosen ??= available.Where(l => Load(l, session) < limits.Hard).OrderBy(l => Load(l, session)).ThenBy(l => l.Map.Id).FirstOrDefault();
            }
            if (chosen == null) return null;
            var reservation = new Reservation(++_token, chosen.Map);
            _reservations.Add(session, reservation);
            return reservation;
        }
    }

    public Reservation? Reserved(GameSession session) { lock (_gate) return _reservations.GetValueOrDefault(session); }
    public void Release(GameSession session, Reservation? expected = null)
    {
        lock (_gate)
            if (_reservations.TryGetValue(session, out var current) && (expected == null || current == expected)) _reservations.Remove(session);
    }

    /// <summary>The public line still takes players: not retired, not closing. Line 1 always does.</summary>
    internal bool IsOpen(RuntimeMapKey map)
    {
        if (map.Kind != RuntimeMapKind.PublicLine) return false;
        if (map.Id == 1) return true;
        lock (_gate) return _lines.TryGetValue(map, out var line) && !line.Closing;
    }

    public IReadOnlyList<LineInfo> Snapshot(long scene)
    {
        lock (_gate)
        {
            var limits = Limits(scene);
            return [.. _lines.Values.Where(l => l.Map.SceneEntry == scene && !l.Closing).OrderBy(l => l.Map.Id).Select(l =>
            {
                int players = world.PlayersIn(l.Map.WorldScene).Count;
                return new LineInfo(l.Map, players, Load(l) - players, limits.Soft, limits.Hard);
            })];
        }
    }

    /// <summary>Base line stays available. Extra line numbers are never reused during this process.
    /// Closing fences admissions before asynchronous owner cleanup; owners must account for timers and settlements.</summary>
    public async Task RetireEmptyAsync()
    {
        lock (_gate) { if (_sweeping) return; _sweeping = true; }
        try
        {
            Line[] candidates;
            lock (_gate) candidates = [.. _lines.Values.Where(l => l.Map.Id > 1 && !l.Closing && Load(l) == 0)];
            foreach (var line in candidates)
            {
                // The owners' state of the line (pending work, spawns, nodes, stalls) is read and retired on the loop of
                // the line's map (stage E1.3); only the map's removal is the world's.
                // One hop for the check and the retirement: nothing of the map's runs between them.
                bool closing = false;
                try
                {
                    await world.OnMapAsync(line.Map.WorldScene, async () =>
                    {
                        lock (_gate)
                            if (!line.Closing && Load(line) == 0 && !HasPendingWork.Handlers.Any(p => p(line.Map)))
                                closing = line.Closing = true;
                        if (closing) await Retiring.InvokeAsync(line.Map);
                    });
                    if (!closing) continue;
                    if (!world.TryRemoveInstance(line.Map.WorldScene))
                    {
                        lock (_gate) line.Closing = false;
                        continue; // an unaccounted owner keeps a reachable line; never orphan its map/ticker
                    }
                    lock (_gate) _lines.Remove(line.Map);
                }
                catch
                {
                    if (closing) lock (_gate) line.Closing = false;
                    throw;
                }
            }
        }
        finally { lock (_gate) _sweeping = false; }
    }
}

/// <summary>The acknowledgment carries configuration only, so there is one outstanding generation per attachment.</summary>
public sealed record SceneHandoff(long Generation, RuntimeMapKey Destination, DateTimeOffset Deadline,
    PublicLineManager.Reservation? Reservation)
{
    public bool Completing { get; set; }
    public Func<GameSession, bool>? AdmissionValid { get; init; }

    /// <summary>The scene the player is leaving; a reconnect's 1011 sceneId equal to it does not move the client.</summary>
    public long SourceScene { get; init; }

    /// <summary>This handoff's 70010 once it is sent: a reconnect sends it again when the client cannot tell the move from
    /// its sceneId (ReconnectService, #812).</summary>
    public Romsg.SwitchSceneLineResp? Switch { get; set; }

    /// <summary>The sceneId a reconnect's 1011 gave the client while this handoff ran (0: none). A different one than
    /// <see cref="SourceScene"/> makes the client switch to it by itself.</summary>
    public long AnnouncedScene { get; set; }

    /// <summary>Completed when the destination is ready and the 70010 is due, or the handoff ends without it. A 30005 that
    /// a reconnect's 1011 brought before then waits for it (SceneService.SceneLoadedAsync).</summary>
    public TaskCompletionSource Prepared { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
