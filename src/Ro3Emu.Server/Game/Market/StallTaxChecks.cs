namespace Ro3Emu.Server.Game;

/// <summary>
/// Remembers, for each open player stall, the week in which the one-second maintenance last compared the stall's tax
/// tier with the owner's saved weekly sales. A sale updates both together (StallsService.Player.cs), so they only
/// differ after a week change, a restart or a newly opened stall. The saved data is therefore read once per stall and
/// week, not once per stall every second on the game loop.
/// </summary>
internal sealed class StallTaxChecks
{
    private readonly Dictionary<string, long> _weeks = [];

    internal int Count => _weeks.Count;

    /// <summary>True when the stall has not been compared in this week (or never).</summary>
    internal bool Due(string key, long week) => !_weeks.TryGetValue(key, out long checkedWeek) || checkedWeek != week;

    internal void Done(string key, long week) => _weeks[key] = week;

    /// <summary>The stall's tier is compared again at the next maintenance (after a sale it changed).</summary>
    internal void Forget(string key) => _weeks.Remove(key);

    /// <summary>Forgets every stall that is not in <paramref name="open"/> (ended, closed or removed).</summary>
    internal void Retain(IEnumerable<string> open)
    {
        var keep = new HashSet<string>(open);
        foreach (string key in _weeks.Keys.Where(k => !keep.Contains(k)).ToList()) _weeks.Remove(key);
    }
}
