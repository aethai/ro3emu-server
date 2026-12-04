using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Stage C3: a staged kill is handed to <see cref="FieldCheckpointWriter"/> (installed by composition; null keeps every kill
/// on its own write) when only items and progress are staged, with no cost, card sight, life use, plan pruning or conversion.
/// </summary>
public sealed partial class CharacterInventoryService
{
    internal FieldCheckpointWriter? FieldCheckpoints { get; set; }
    private bool TryDeferKill(ExchangeStaging s) => FieldCheckpoints?.Defers(s.Request) == true &&
        s.Builder.StagedParts is [ItemDeltaWritePlan, RoleProgressWritePlan] && s.Need.Count == 0 && s.Picked.Count == 0 &&
        s.LifeUse == null && s.CardSight == null && s.PrunedPlans == null && s.Decomposed.DecomposeItemInfo.Count == 0 &&
        s.Builder.Economy is { } mutation && FieldCheckpoints.TryDefer(s.Session, s.Request, s.BeforeItems, s.StagedItems,
            s.BeforeProgress, s.StagedProgress, mutation, ids => PublishExchangeSnapshot(s, [.. Enumerable.Repeat<object?>(null, s.ItemReceipt), ids]));
}
