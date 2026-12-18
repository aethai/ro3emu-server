using System.Text.Json;

namespace Ro3Emu.Server.Data.Config;

/// <summary>The client's TransformConfig (data/config/TransformConfig.json).</summary>
[ConfigTable("TransformConfig")]
public readonly partial record struct TransformConfig(JsonElement Row)
{
    [ConfigField("_iID")] public partial long Id { get; }
    [ConfigField("_kTransformBaseSkill")] public partial long[][] TransformBaseSkill { get; }
}
