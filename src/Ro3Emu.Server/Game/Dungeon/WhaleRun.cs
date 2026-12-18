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

/// <summary>The values of var 142 CDungeonCurStage: 0 the preparation, then DungeonPhaseConfig 1-7.</summary>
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
