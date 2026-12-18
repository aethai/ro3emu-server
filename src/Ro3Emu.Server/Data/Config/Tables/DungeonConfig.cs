using System.Text.Json;

namespace Ro3Emu.Server.Data.Config;

/// <summary>The client's DungeonConfig (data/config/DungeonConfig.json).</summary>
[ConfigTable("DungeonConfig")]
public readonly partial record struct DungeonConfig(JsonElement Row)
{
    [ConfigField("_iDLoadLv")] public partial long DLoadLv { get; }
    /// <summary>The editor born group players arrive at (0: the scene's ordinary born point).</summary>
    [ConfigField("_iBornGroup")] public partial long BornGroup { get; }
    [ConfigField("_iDecayType")] public partial long DecayType { get; }
    [ConfigField("_iDungeonConditionConfig")] public partial long DungeonConditionConfig { get; }
    [ConfigField("_iDungeonType")] public partial long DungeonType { get; }
    /// <summary>The multi-scene play the dungeon belongs to (its head's id; 0 for none). A move between two scenes of one
    /// group loads without a loading screen (LC_SceneManagerNew.GetTransitionType) and keeps the damage statistics.</summary>
    [ConfigField("_iGamePlayGroup")] public partial long GamePlayGroup { get; }
    [ConfigField("_iGamePlayType")] public partial long GamePlayType { get; }
    [ConfigField("_iID")] public partial long Id { get; }
    [ConfigField("_iLimitTime")] public partial long LimitTime { get; }
    [ConfigField("_iMapResourceID")] public partial long MapResourceId { get; }
    [ConfigField("_iName")] public partial long[] Name { get; }
    [ConfigField("_iPerformanceForbidden")] public partial long PerformanceForbidden { get; }
    [ConfigField("_iPlaneMapID")] public partial long PlaneMapId { get; }
    [ConfigField("_iReviveTrigger")] public partial long ReviveTrigger { get; }
    /// <summary>The revive trigger's parameters; for AutoRevive (1) [[seconds]] (LC_Scene_Sync.LoadReviveConfig).</summary>
    [ConfigField("_kTriggerParm")] public partial long[][] TriggerParm { get; }
    [ConfigField("_iRoleCntLimit")] public partial long RoleCntLimit { get; }
    [ConfigField("_iSameDupLoadingType")] public partial long SameDupLoadingType { get; }
    [ConfigField("_kAdventureGroupWhitelist")] public partial long[] AdventureGroupWhitelist { get; }
    [ConfigField("_kGuildWhitelist")] public partial long[] GuildWhitelist { get; }
    [ConfigField("_kResSceneEditorName")] public partial string ResSceneEditorName { get; }
    [ConfigField("_kSameDupLoadingTypeParam")] public partial long[] SameDupLoadingTypeParam { get; }
}
