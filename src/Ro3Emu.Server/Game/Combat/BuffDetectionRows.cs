using System.Collections.Concurrent;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

/// <summary>What <see cref="CombatEffectsService.DetectionRadiusCm"/> reads of a BuffConfig row, kept per buff id (the
/// tables never change after loading): whether it is in the detection category, its group (_iBuffID) and the first
/// _kLogicData value.</summary>
internal sealed class BuffDetectionRows(GameData data)
{
    internal sealed record Row(bool Detection, long BuffId, long Logic);

    private readonly ConcurrentDictionary<int, Row?> _rows = new();

    internal Row? Of(int buffConfigId) => _rows.TryGetValue(buffConfigId, out var known) ? known
        : _rows.GetOrAdd(buffConfigId, BuffConfig.Get(data, buffConfigId) is { } row
            ? new Row(row.BuffCategory.Contains(CombatEffectsService.DetectionCategory), row.BuffId, row.LogicData.FirstOrDefault())
            : null);
}
