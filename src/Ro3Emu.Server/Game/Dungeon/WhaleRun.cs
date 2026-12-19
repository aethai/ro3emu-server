namespace Ro3Emu.Server.Game;

/// <summary>
/// The state of an Ilmata stage played over several scenes (DungeonConfig _iGamePlayGroup, ScriptedDungeonService.Whale)
/// that outlives each scene's room: the seven phases of DungeonPhaseConfig 1-7 the GVE stage widget draws from dungeon var
/// 142 CDungeonCurStage (UI_Sys_GVE_StageWidgetCtrl), Almagia's Weak value (task target 200003, ProgressConfig "Almagia Weak
/// Value"), the head scene's tracker steps passed, and the boss's health while the run is in another scene.
/// </summary>
internal sealed class WhaleRun(long head, long boneyard, long chute)
{
    /// <summary>The stage's head scene (the airship and the whale's back: 3011108, 3011121).</summary>
    public long Head { get; } = head;

    /// <summary>The Giantbone Wastes, phase III's chase (3011112, 3011124).</summary>
    public long Boneyard { get; } = boneyard;

    /// <summary>The Whaleback Chute, phase V's slide (3011111, 3011123).</summary>
    public long Chute { get; } = chute;

    /// <summary>Var 142: <see cref="WhalePhase"/>.</summary>
    public int Phase { get; set; }

    /// <summary>Almagia's Weak value of the running cannon phase, 0-100.</summary>
    public int Weak { get; set; }

    /// <summary>How many steps of the head scene's task chain (9000002-9000019, 9000022-9000029) are passed.</summary>
    public int Passed { get; set; }

    /// <summary>The boss's health when the run left the head scene; 0 for full.</summary>
    public long BossHp { get; set; }

    /// <summary>The grappling line is up in the running cannon phase.</summary>
    public bool Hooked { get; set; }

    /// <summary>Someone reached the whale's back in the running cannon phase.</summary>
    public bool Boarded { get; set; }

    /// <summary>The run is moving to another scene; nothing else starts a move meanwhile.</summary>
    public bool Moving { get; set; }

    /// <summary>The manager gave up (or the window closed) while the run was moving: the run ends where it arrives.</summary>
    public bool StopPending { get; set; }

    /// <summary>Bumped by every move and reset: a scene's watch of an older one stops.</summary>
    public int Generation { get; set; }

    /// <summary>The members already set up in the current scene (the slide started for them).</summary>
    public HashSet<GameSession> Ready { get; } = [];
}

/// <summary>The values of var 142 CDungeonCurStage: 0 the preparation, then DungeonPhaseConfig 1-7:
/// <list type="number">
/// <item>Sky Hunt: the airship's cannons. The HeavyGun (6100012) builds Almagia's Weak value to 100 (task 9000002, target
/// 200003); then the HookGun (6100011) fires the grappling line (9000013), whose marker 6100016 takes a player to the
/// whale's back (interaction 6000017, 9000014; UITips 62003-62006, ChatConfig 6100001-6100003, 6100005).</item>
/// <item>Ilmata is found on the back and fought (9000015), the airship holding off the sky (WhaleBackService).</item>
/// <item>The Giant chase: the run is dragged into Ilmata's dream, the Giantbone Wastes, and escapes to its finish line with
/// the guardian behind (9000020; UITips 62011).</item>
/// <item>Back on the whale, the fight goes on.</item>
/// <item>The Whaleback slide: down the Whaleback Chute on Lope, dodging what it shoots (9000021; UITips 62010).</item>
/// <item>Sky Hunt again (9000016-9000018).</item>
/// <item>The final battle (9000019, the boss's kill): the stage's ordinary win.</item>
/// </list>
/// </summary>
internal static class WhalePhase
{
    public const int Preparation = 0, Cannons = 1, Fight = 2, Wastes = 3, Rally = 4, Chute = 5, CannonsAgain = 6, Final = 7;
}

/// <summary>Steps of the head scene's task chain (9000002, 9000013-19; 9000022-29) passed at the run's milestones.</summary>
internal static class WhaleStep
{
    /// <summary>Back from the Wastes: 9000015 Defeat Ilmata is next.</summary>
    public const int AfterWastes = 3;
    /// <summary>Back from the Chute: 9000016, the cannon again, is next.</summary>
    public const int AfterChute = 4;
}

/// <summary>The airship's guns and the grappling line's marker in an Ilmata stage 2 head scene (ScriptedDungeonService.Whale).</summary>
internal static class WhaleGuns
{
    // NPCConfig 6100011 "GVE炮台1" (interaction 6000014, GameplayStatusConfig 14 GVG_Whale_HookGun, fire 6109101) and
    // 6100012 "GVE炮台2" (6000015, status 15 GVG_Whale_HeavyGun, fire 6109201): GamePlayStatusExtraConfig 14/15 buttons 35/36.
    internal const int HookGunNpc = 6100011, HeavyGunNpc = 6100012;
    internal const long HookGunInteraction = 6000014, HeavyGunInteraction = 6000015;
    internal const int HookGunFire = 6109101, HeavyGunFire = 6109201;

    /// <summary>The guns' gates, LC_ConditionList 7100032 (HookGun) and 7100033 (HeavyGun): CheckBuffLayer of these buffs on
    /// the gun, and not already in a status. 6101301 is also the line marker's born buff (NPCConfig 6100016).</summary>
    internal const int HookGunGate = 6101301, HeavyGunGate = 6101501;

    /// <summary>NPCConfig 6100016 "Teleport to Target Area" (unit 91039), interaction 6000017 (skill 6109901 S01_gve01_Stat2_chuansong).</summary>
    internal const int LineMarkerNpc = 6100016;
    internal const long LineMarkerInteraction = 6000017;

    /// <summary>A gun answers only while its gate buff is on it; the line's marker only once it is up.</summary>
    internal static int InteractionError(DungeonService.Attempt a, SceneActorUnit actor, long interaction)
    {
        if (a.Mode?.Whale is not { } whale) return 0;
        bool open = interaction switch
        {
            HeavyGunInteraction => actor.Buffs.Any(b => b.ConfigId == HeavyGunGate),
            HookGunInteraction => actor.Buffs.Any(b => b.ConfigId == HookGunGate),
            WhaleBackService.RapidGunInteraction => !whale.Moving && actor.Buffs.Any(b => b.ConfigId == WhaleBackService.RapidGunGate),
            LineMarkerInteraction => whale.Hooked, // until the next cannon phase: everyone may follow the line
            _ => true,
        };
        return open ? 0 : ErrorCodes.NpcParameter;
    }
}
