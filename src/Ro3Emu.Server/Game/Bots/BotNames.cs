namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// Role names for in-process players: two syllables from fixed lists, chosen by the bot's number, so a bot keeps its name
/// across restarts and names rarely repeat. Not the original game's (it had no such players outside RobotConfig's 30
/// dungeon fillers); a taken name gets a number (inferred, our own rule).
/// </summary>
internal static class BotNames
{
    private static readonly string[] Starts =
    [
        "Ael", "Bran", "Cael", "Dar", "Eli", "Fen", "Gal", "Hal", "Iri", "Jor", "Kai", "Lun", "Mar", "Nor", "Ory",
        "Pel", "Quin", "Ros", "Sel", "Tor", "Ulf", "Val", "Wyn", "Xan", "Yor", "Zel", "Ari", "Bel", "Cor", "Dru",
    ];

    private static readonly string[] Ends =
    [
        "a", "an", "ar", "en", "eth", "ia", "in", "is", "on", "or", "os", "ra", "ric", "ros", "th", "us", "wen", "ya",
        "dor", "lin", "mir", "nis", "rik", "sa", "tan", "vel", "wyn", "ziel",
    ];

    /// <summary>The name of bot <paramref name="index"/> (0-based); <paramref name="attempt"/> &gt; 0 when it was taken.</summary>
    internal static string For(int index, int attempt = 0)
    {
        int combinations = Starts.Length * Ends.Length;
        int slot = (int)((index * 7919L) % combinations); // spread neighbours over the table
        string name = Starts[slot / Ends.Length] + Ends[slot % Ends.Length];
        int round = index / combinations + attempt;
        return round == 0 ? name : name + round;
    }
}
