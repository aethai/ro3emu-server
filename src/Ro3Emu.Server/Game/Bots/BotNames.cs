namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// Role names for in-process players, in the mix of styles real players pick: fantasy names, short handles, two-word
/// compounds, lowercase handles, a handle with a number, RO-flavoured puns. A bot's name follows from its number, so it
/// keeps it across restarts. Only what the client's create box accepts: 3 to 14 characters of [A-Za-z0-9_]
/// (PublicParamConfig.NickNameLengthDefault, AllBlacklistCharacters with InputTextFilters[1] letting only '_' through;
/// UI_Sys_ChooseRolePanelCtrl). The styles, word lists and their shares are ours (inferred).
/// </summary>
internal static class BotNames
{
    internal const int MinLength = 3, MaxLength = 14;

    private static readonly string[] Starts =
    [
        "Ael", "Bran", "Cael", "Dar", "Eli", "Fen", "Gal", "Hal", "Iri", "Jor", "Kai", "Lun", "Mar", "Nor", "Ory", "Pel",
        "Quin", "Ros", "Sel", "Tor", "Ulf", "Val", "Wyn", "Xan", "Yor", "Zel", "Ari", "Bel", "Cor", "Dru", "Ely", "Fae",
        "Gwen", "Hel", "Isa", "Jas", "Kel", "Lia", "Mor", "Nia", "Oro", "Ren", "Sae", "Tal", "Vex", "Ash", "Bri", "Cyr",
        "Dae", "Eir", "Fyr", "Gor", "Ith", "Kae", "Lor", "Mae", "Nyx", "Ryn", "Syl", "Thal",
    ];

    private static readonly string[] Ends =
    [
        "a", "an", "ar", "en", "eth", "ia", "in", "is", "on", "or", "os", "ra", "ric", "ros", "th", "us", "wen", "ya",
        "dor", "lin", "mir", "nis", "rik", "sa", "tan", "vel", "wyn", "iel", "ara", "elle", "ion", "ius", "ka", "lyn",
        "mae", "nor", "ren", "ssa", "thas", "via", "wick", "zor", "dris", "goth", "has", "kin", "ley", "mon", "nae", "rith",
    ];

    private static readonly string[] Handles =
    [
        "Kuro", "Shiro", "Akai", "Yuki", "Hana", "Sora", "Kaze", "Ryu", "Rin", "Ren", "Kai", "Yuna", "Mika", "Nami", "Hiro",
        "Zen", "Haze", "Ash", "Vex", "Nova", "Luna", "Echo", "Raven", "Frost", "Blaze", "Storm", "Ember", "Onyx", "Jinx",
        "Pixel", "Mochi", "Tofu", "Boba", "Kiwi", "Mango", "Peach", "Cookie", "Muffin", "Biscuit", "Pudding", "Sushi",
        "Ramen", "Noodle", "Waffle", "Pepper", "Ginger", "Clover", "Willow", "Maple", "Hazel", "Juniper", "Sage", "Basil",
        "Lyra", "Vega", "Orion", "Atlas", "Zephyr", "Kestrel", "Falcon", "Wren", "Finch", "Lark", "Robin", "Sparrow",
        "Kitsune", "Tanuki", "Neko", "Inu", "Usagi", "Kuma", "Tora", "Kage", "Yami", "Hikari", "Akira", "Kenji", "Taro",
        "Lumi", "Aiko", "Emi", "Saki", "Rei", "Momo", "Nana", "Lulu", "Coco", "Fifi", "Bibi", "Didi", "Kiki", "Mimi",
        "Zeke", "Jax", "Rex", "Max", "Leo", "Kit", "Dax", "Fox", "Ace", "Rook", "Knox", "Colt", "Jett", "Kane", "Rhys",
    ];

    private static readonly string[] Firsts =
    [
        "Silent", "Dark", "Shadow", "Crimson", "Silver", "Golden", "Frozen", "Burning", "Wild", "Lone", "Lost", "Night",
        "Moon", "Sun", "Star", "Storm", "Iron", "Steel", "Swift", "Lucky", "Sleepy", "Happy", "Little", "Big", "Mad", "Cool",
        "Holy", "Angry", "Lazy", "Brave", "Tiny", "Sweet", "Salty", "Spicy", "Pink", "Blue", "Red", "Black", "White", "Grey",
        "Ghost", "Blood", "Soul", "Dream", "Sky", "Sea", "Fire", "Ice", "Wind", "Thunder", "Mystic", "Royal", "Rogue",
    ];

    private static readonly string[] Seconds =
    [
        "Arrow", "Blade", "Fang", "Claw", "Wolf", "Fox", "Cat", "Bear", "Hawk", "Raven", "Knight", "Mage", "Priest", "Rider",
        "Hunter", "Archer", "Rogue", "Smith", "Sage", "Monk", "Heart", "Soul", "Shadow", "Storm", "Flame", "Frost", "Rose",
        "Lily", "Bunny", "Panda", "Kitty", "Pup", "Dragon", "Tiger", "Lion", "Viper", "Spear", "Shield", "Star", "Moon",
        "Bean", "Potato", "Toast", "Pie", "Cake", "Bun", "Noob", "Pro", "King", "Queen", "Prince", "Lord", "Lady", "Boy", "Girl",
    ];

    // Words of the game world players play on in their names (RO monsters and things), spelt their own way.
    private static readonly string[] Puns =
    [
        "Poringo", "PoringLuv", "PoporingX", "Lunatica", "LunaticBun", "FabreFan", "Drops", "Dropsy", "Zenyy", "ZenyHunter",
        "PecoRider", "Pecopeco", "Yoyo", "Chonchon", "Picky", "SuperPicky", "Willowy", "Mandra", "Rocker", "Hornet", "Creamy",
        "Smokie", "Baphy", "BaphoJr", "Osiris", "Eddga", "Mistress", "Moonlight", "Phreeoni", "Maya", "Orcish", "OrcLord",
        "Deviruchi", "Isis", "Marin", "Kafrina", "Prontera", "Izlude", "Payon", "Geffen", "Morroc", "Alberta", "Ygg",
        "Yggdrasil", "Mvp", "MvpHunter", "Refine", "Plus10", "CardHunter", "Elunium", "Oridecon", "Emperium",
    ];

    private static readonly string[] Blocked = ["gm", "admin", "system", "mod", "kafra", "bot", "staff", "official"];

    /// <summary>The name of bot <paramref name="index"/> (0-based); <paramref name="attempt"/> &gt; 0 when it was taken.</summary>
    internal static string For(int index, int attempt = 0)
    {
        var random = new Random(Seed(index, attempt));
        for (int draw = 0; ; draw++)
        {
            string name = Draw(random);
            if (Valid(name) || draw > 32) return Valid(name) ? name : "Adventurer" + random.Next(1000, 9999);
        }
    }

    private static string Draw(Random r) => r.Next(100) switch
    {
        < 28 => Pick(r, Starts) + Pick(r, Ends),
        < 42 => Pick(r, Handles),
        < 60 => Pick(r, Firsts) + Pick(r, Seconds),
        < 70 => Lower(r),
        < 84 => Pick(r, Handles) + Number(r),
        < 93 => Pick(r, Puns),
        _ => Flourish(r),
    };

    /// <summary>Lowercase handles, sometimes joined by an underscore: "mochi", "dark_fang".</summary>
    private static string Lower(Random r) => r.Next(3) == 0
        ? (Pick(r, Firsts) + "_" + Pick(r, Seconds)).ToLowerInvariant()
        : (Pick(r, Handles) + (r.Next(2) == 0 ? "" : Pick(r, Ends))).ToLowerInvariant();

    /// <summary>A number the way people add one: a year, a birthday, a lucky pair (not the bot's own number).</summary>
    private static string Number(Random r) => r.Next(5) switch
    {
        0 => r.Next(1985, 2011).ToString(System.Globalization.CultureInfo.InvariantCulture),
        1 => r.Next(1, 10).ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => r.Next(10, 100).ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>Decorated handles: a doubled last letter, an x on both ends, a trailing underscore.</summary>
    private static string Flourish(Random r)
    {
        string word = Pick(r, Handles);
        return r.Next(3) switch
        {
            0 => word + word[^1] + word[^1],
            1 => "x" + word + "x",
            _ => word + "_",
        };
    }

    internal static bool Valid(string name) =>
        name.Length is >= MinLength and <= MaxLength && name.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_')
        && !Blocked.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase));

    private static string Pick(Random r, string[] words) => words[r.Next(words.Length)];

    /// <summary>A fixed seed per bot and attempt (System.HashCode differs between processes).</summary>
    private static int Seed(int index, int attempt) => unchecked((index * 0x2545F491) ^ (attempt * 0x5BD1E995) ^ 0x3C6EF372);
}
