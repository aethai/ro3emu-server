using System.Security.Cryptography;
using System.Text;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Server.Game;

/// <summary>Staged reward death identity. Restart creates a new run and every new actor a new generation
/// (inferred spawn policy); neither a recycled UID nor a reattached player can reopen the old source.</summary>
public sealed record RewardSourceId(string Realm, string Run, string Generation)
{
    internal static readonly string ProcessRun = Guid.NewGuid().ToString("N");
    public string Key => $"kill/{Realm}/{Run}/{Generation}";

    /// <summary>The natural source of a role's field-kill checkpoint (EconomyMutation.FieldCheckpoint): the process run makes a
    /// key no later run can repeat, so ReceiptExpiry may delete it whole.</summary>
    internal static string FieldCheckpointKey(long role, long sequence) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Economy.EconomyMutation.FieldCheckpoint}/{role}/{ProcessRun}/{sequence}");
}

/// <summary>One frozen natural reward source. Completion belongs to the economic receipt, not its packets.</summary>
public sealed class RewardSettlement(string sourceKey, string commandKind, bool autoDecompose = false, long? effectiveUtcMs = null)
{
    public string SourceKey { get; } = sourceKey;
    public string CommandKind { get; } = commandKind;
    public string OperationId { get; } = "reward-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceKey)));
    public long EffectiveUtcMs { get; } = effectiveUtcMs ?? TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds();
    public bool AutoDecompose { get; } = autoDecompose;
    public bool Committed { get; internal set; }
    internal bool OutcomeUnknown { get; set; }
    internal bool DeferPresentation { get; set; }
    /// <summary>Stage C3: an ordinary field kill (no boss, dig, war machine, instance or dungeon), which may be applied
    /// in memory and written with the role's field checkpoint when its staged result is plain gains.</summary>
    internal bool Deferrable { get; set; }
    /// <summary>Set while a deferred kill publishes: its stages install their state in memory and register it with the
    /// role's field journal instead of marking it persisted (stage C3).</summary>
    internal bool Deferred { get; set; }
    internal Func<Task>? Presentation { get; set; }
    internal List<(int Entry, int Count)> AdditionalGoods { get; } = [];
    internal Action? BeforeAdditionalGoods { get; set; }
    internal Action<RoleItemPlanBuilder>? Enlist { get; set; }
    internal Action<RoleItemPlanBuilder>? EnlistAfterCards { get; set; }
    internal bool TaskObligationsStaged { get; set; }
    internal long[]? TaskParticipantIds { get; set; }
    /// <summary>The participants whose running tasks this kill advanced: only they settle after the commit.</summary>
    internal long[] TaskAdvancedIds { get; set; } = [];
    internal Action? ResetTaskStage { get; set; }
    internal bool AfkRecordStaged { get; set; }
    internal Action? ResetAfkStage { get; set; }
    internal bool HuntStaged { get; set; }
    internal Action? ResetHuntStage { get; set; }
    /// <summary>The slain monster's NPC id for its Codex kill count (CardService, with the kill's first card sight).</summary>
    internal int LibraryMonster { get; set; }
    internal Action? Applied { get; set; }

    // A committed kill no longer needs write or rollback closures. Keep presentation and the
    // task/AFK markers: later hooks still consume those, even after the reward hook returns.
    internal void ReleaseCommittedStages()
    {
        if (!Committed) return;
        Enlist = EnlistAfterCards = null;
        BeforeAdditionalGoods = Applied = ResetTaskStage = ResetAfkStage = ResetHuntStage = null;
    }

    internal async Task PresentAsync()
    {
        var present = Presentation;
        Presentation = null; // a failed packet/hook never reopens a settled economic source
        if (present != null) await present();
    }
}
