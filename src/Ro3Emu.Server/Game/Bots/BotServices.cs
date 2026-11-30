using Ro3Emu.Server.Data;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>The game services a bot's brain acts through (emotes, the AOI, its attack, combat, its casts' checks), handed
/// over as one.</summary>
public sealed record BotServices(EmojiService Emoji, World Aoi, SkillService Skills, CombatService Combat, GameData Data,
    SkillCastingService Casting);
