using System.Globalization;
using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// A bot's history in a world that has been running for a while: on its first login a level-1 Novice becomes the player
/// its <see cref="BotProfiles.Profile"/> says, through the server's own services under the bot's role (never the GM wire
/// command): level and job, the main story as far as they reach (TaskService.ResumeForLevelAsync, so quest-gated functions
/// open as for a player), the school's recommended stats and skills, the bar and queue of the client's preset for that
/// job and school (GMCombinationConfig), level-appropriate gear, the class mount or companion, and its power for the
/// rankings. It runs during the login, before the bot counts as steady, so nothing here is a sleeping bot's write.
/// A world's starting history is ours (inferred); every rule applied on the way is the client's.
/// </summary>
public sealed partial class BotSeeder(GameData data, CharacterService character, SkillService skills, TaskService tasks,
    CareerSpecialService careers, PowerService power, ILogger<BotSeeder> log)
{
    private const int NoviceCareer = 1000;
    /// <summary>The highest quality a seeded piece gets (inferred): 2-3 below level 20, 3-4 above; quality 5 and 6 pieces
    /// come unappraised (EquipConfig _iIfAppraise) and are a player's later finds.</summary>
    private const long MaxEarlyQuality = 3, MaxQuality = 4;
    /// <summary>Real equipment: below the GM and tournament ids, one id per item family (the variants end in 1-9).</summary>
    private const long GmItems = 90000000, FutureLevel = 999;
    private const int Accessory = 7, MainHand = 2, OffHand = 3, TwoHanded = 1;
    private static readonly int[] Armour = [4, 5, 6];

    /// <summary>Whether a bot with this profile, now at <paramref name="level"/> in <paramref name="career"/>, still needs its history.</summary>
    internal static bool Needs(BotProfiles.Profile profile, int level, int career) => profile.Level > 1 && level <= 1 && career == NoviceCareer;

    internal async Task SeedAsync(GameSession bot, BotProfiles.Profile profile)
    {
        await character.SetLevelAsync(bot, profile.Level, profile.JobLevel);
        if (profile.Career != NoviceCareer)
        {
            await character.SetJobAsync(bot, profile.Career);
            await character.SetLevelAsync(bot, profile.Level, profile.JobLevel); // the job level as the new career allows it
        }
        await tasks.ResumeForLevelAsync(bot);
        var preset = Preset(profile.Career, profile.School);
        if (JobProfessConfig.Get(data, profile.School) is { } school)
        {
            await character.SetProfessionStatsAsync(bot, school.ProfessionId);
            await skills.SeedProfessionSkillsAsync(bot, school.ProfessionId);
        }
        if (preset.Bar.Count > 0) await skills.GmSkillBarAsync(bot, preset.Bar);
        if (preset.Queue.Count > 0) await skills.GmSkillQueueAsync(bot, preset.Queue);
        await WearGearAsync(bot, profile, preset);
        foreach (var (id, mount) in preset.Companions) await careers.GmLeaseAsync(bot, id, mount, ride: mount);
        await power.PublishAsync(bot, always: true);
        LogSeeded(log, bot.Role?.Name ?? "", profile.Level, profile.Career, profile.JobLevel);
    }

    // ---- gear ----

    private async Task WearGearAsync(GameSession bot, BotProfiles.Profile profile, PresetSteps preset)
    {
        int sex = bot.Role?.Sex ?? 1;
        var wearable = Wearable(profile, sex);
        var weapon = preset.Weapon is { } w && ItemConfig.Get(data, w) is { } shown ? (Part: (int)shown.EquipPart, shown.SubType) : (Part: 0, SubType: 0L);
        // The preset's weapon kind, in the best real piece the bot may wear; without a preset its best weapon of any kind.
        var hand = Best(wearable.Where(i => weapon.Part == 0 ? i.EquipPart is TwoHanded or MainHand
            : i.EquipPart == weapon.Part && i.SubType == weapon.SubType), profile.Level);
        var pieces = new List<int>();
        if (hand is { } main)
        {
            pieces.Add((int)main.Id);
            if (preset.DualWield) pieces.Add((int)main.Id);
            else if (main.EquipPart == MainHand && Best(wearable.Where(i => i.EquipPart == OffHand), profile.Level) is { } shield) pieces.Add((int)shield.Id);
        }
        foreach (int part in Armour)
            if (Best(wearable.Where(i => i.EquipPart == part), profile.Level) is { } piece) pieces.Add((int)piece.Id);
        if (Best(wearable.Where(i => i.EquipPart == Accessory), profile.Level) is { } ring) pieces.AddRange([(int)ring.Id, (int)ring.Id]);
        foreach (int entry in pieces) await WearAsync(bot, entry);
    }

    private List<ItemConfig> Wearable(BotProfiles.Profile profile, int sex)
    {
        long quality = profile.Level < 20 ? MaxEarlyQuality : MaxQuality;
        return
        [
            .. ItemConfig.All(data).Where(i => i.Type == CharacterService.ItemTypeEquip && i.Id < GmItems && i.Id % 10 == 0
                && i.LevelNeed <= profile.Level && i.LevelNeed != FutureLevel && i.Quality <= quality
                && (i.SexNeed == 0 || i.SexNeed == sex) && (i.JobNeed.Length == 0 || i.JobNeed.Contains(0) || i.JobNeed.Contains(profile.Career))
                && EquipConfig.Get(data, i.EquipId) is not { IfAppraise: 1 }),
        ];
    }

    /// <summary>The piece of the highest level need, then quality, then id (a fixed choice per bot level).</summary>
    private static ItemConfig? Best(IEnumerable<ItemConfig> items, int level) => items
        .OrderByDescending(i => i.LevelNeed).ThenByDescending(i => i.Quality).ThenBy(i => (i.Id * 31 + level) % 97)
        .Cast<ItemConfig?>().FirstOrDefault();

    /// <summary>One piece granted and worn through 31400's own rules (as GmCommands' equip step does).</summary>
    private async Task WearAsync(GameSession bot, int entry)
    {
        if (!bot.Items.Any(i => i.Entry == entry && i.Grid == 0)) await character.AddItemAsync(bot, entry, 1);
        if (bot.Items.Where(i => i.Entry == entry && i.Grid == 0).MaxBy(i => i.Guid) is not { } item) return;
        await character.EquipAsync(bot, new EquipItemOprReq { ItemGUID = item.Guid, Opr = EquipItemOprType.EquipOprTypeEquip });
    }

    // ---- the client's job presets ----

    /// <summary>What a GMCombinationConfig preset for the career (and school) holds that a seeded bot takes over.</summary>
    private sealed record PresetSteps(List<long> Bar, List<int> Queue, int? Weapon, bool DualWield, List<(long Id, bool Mount)> Companions);

    private static readonly PresetSteps NoPreset = new([], [], null, false, []);

    /// <summary>The preset that sets this job and school (GmSetJob, GmjobProfessSkill), else one that sets the job.</summary>
    private PresetSteps Preset(int career, long school)
    {
        string job = career.ToString(CultureInfo.InvariantCulture), build = school.ToString(CultureInfo.InvariantCulture);
        string[][]? best = null;
        foreach (var row in GMCombinationConfig.All(data))
        {
            if (Steps(row) is not { } steps || !steps.Any(s => s is ["GmSetJob", var j, ..] && j == job)) continue;
            bool ofSchool = steps.Any(s => s is ["GmjobProfessSkill", var b, ..] && b == build);
            if (ofSchool) { best = steps; break; }
            best ??= steps;
        }
        return best == null ? NoPreset : Read(best);
    }

    private static PresetSteps Read(string[][] steps)
    {
        long[] Numbers(string[] step) => [.. step.Skip(1).Select(x => long.TryParse(x, CultureInfo.InvariantCulture, out long n) ? n : 0).Where(n => n > 0)];
        var bar = steps.Where(s => s is ["GmsetSkillWheel", ..]).SelectMany(Numbers).ToList();
        var queue = steps.Where(s => s is ["GmskillQueue", ..]).SelectMany(Numbers).Select(n => (int)n).ToList();
        var weapons = steps.Where(s => s is ["GmequipWeapon", _, ..]).Select(s => Numbers(s).FirstOrDefault()).Where(n => n > 0).ToList();
        var companions = steps.Where(s => s is ["GmequipMount", _, ..] or ["GmequipPendant", _, ..])
            .Select(s => (Id: Numbers(s).FirstOrDefault(), Mount: s[0] == "GmequipMount")).Where(c => c.Id > 0).ToList();
        return new(bar, queue, weapons.Count > 0 ? (int)weapons[0] : null, weapons.Count > 1 && weapons[0] == weapons[1], companions);
    }

    private static string[][]? Steps(GMCombinationConfig row) => row.CombinationScript is { ValueKind: JsonValueKind.Array } script
        ? [.. script.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Array)
            .Select(s => s.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.ToString()).ToArray())]
        : null;

    [LoggerMessage(Level = LogLevel.Information, Message = "Solo world: bot {Name} given its history: level {Level}, job {Career}, job level {JobLevel}")]
    private static partial void LogSeeded(ILogger logger, string name, int level, int career, int jobLevel);
}
