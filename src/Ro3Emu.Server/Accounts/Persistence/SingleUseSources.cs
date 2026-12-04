using System.Globalization;
using System.Text.RegularExpressions;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>
/// The receipts <see cref="ReceiptExpiryPlan"/> may delete whole (issue #667): an explicit list of command kinds, each with the
/// exact shape of the source key its builder mints, so a kind that also carries deterministic keys (cd13e/grant's
/// job-exp-catchup/..., a ProgressionEconomy call given its own key) never matches by accident. Every key here is single use:
/// - server GUIDs no later request can produce again: monster kills (RewardSourceId kill/{realm}/{run}/{generation}),
///   field-kill checkpoints (field-checkpoint/{role}/{process run}/{sequence}: a new process run never repeats an old key),
///   gathering (gather/{run}/{node generation}/{guid}, gather/direct/{run}/{guid}), and the per-call keys
///   {kind}/{role}/{guid} of login reconciles, item-consuming casts, EXP grants and bound grants;
/// - quest awards task/{role}/{quest}/{count}/{daily epoch}/{weekly epoch} whose day has closed: deliveries carry the
///   session's current epochs, which only move forward (DailyActivityService.RolloverAsync), and the completion count commits
///   with the award and only resets when an epoch moves on, so a closed day's key does not come back. The week is not
///   waited for: within a week the count still differs, and the walk passes each receipt once, so a week check would keep
///   every award younger than a week forever when the window is shorter.
/// Not here, and so kept compacted: starter kits (the panel reads them), daily resets, mail, escrow, dungeon obligations,
/// and anything else.
/// </summary>
internal static partial class SingleUseSources
{
    private const string Hex = "[0-9a-f]{32}";

    [GeneratedRegex("^kill/" + Hex + "/" + Hex + "/" + Hex + "$", RegexOptions.CultureInvariant)]
    private static partial Regex Kill();

    [GeneratedRegex("^field-checkpoint/[0-9]+/" + Hex + "/[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex FieldCheckpoint();

    [GeneratedRegex("^gather/(" + Hex + "/" + Hex + "|direct/" + Hex + ")/" + Hex + "$", RegexOptions.CultureInvariant)]
    private static partial Regex Gather();

    [GeneratedRegex("^(exp|grant)/[0-9]+/" + Hex + "$", RegexOptions.CultureInvariant)]
    private static partial Regex RoleGuid();

    [GeneratedRegex("^/[0-9]+/" + Hex + "$", RegexOptions.CultureInvariant)]
    private static partial Regex KindRoleGuid();

    [GeneratedRegex("^task/[0-9]+/[0-9]+/[0-9]+/([0-9]+)/([0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex QuestAward();

    /// <summary>Kinds whose key is {kind}/{role}/{guid} (CharacterInventoryService FamilyEconomy / ProgressionEconomy).</summary>
    private static readonly HashSet<string> PerCallKinds = new(StringComparer.Ordinal)
    {
        "cd13c/skill-login-reconcile", "cd13c/life-login-reconcile", "cd13b/emblem-login-reconcile", "cd13c/cast-admit",
    };

    private const long DaySeconds = 86_400;

    /// <summary>Whether a receipt of <paramref name="commandKind"/> under <paramref name="sourceKey"/> may be deleted whole at
    /// <paramref name="nowUtcMs"/> (its age is the caller's check). The expiry walk passes every receipt once, so a key must not
    /// depend on the cutoff: a quest window is judged against now.</summary>
    internal static bool Expirable(string commandKind, string sourceKey, long nowUtcMs) => commandKind switch
    {
        "monster-kill" => Kill().IsMatch(sourceKey),
        Economy.EconomyMutation.FieldCheckpoint => FieldCheckpoint().IsMatch(sourceKey),
        "gather-yield" => Gather().IsMatch(sourceKey),
        "cd13e/character-exp" => sourceKey.StartsWith("exp/", StringComparison.Ordinal) && RoleGuid().IsMatch(sourceKey),
        "cd13e/grant" => sourceKey.StartsWith("grant/", StringComparison.Ordinal) && RoleGuid().IsMatch(sourceKey),
        "cd13e/quest-award" => ClosedQuestWindow(sourceKey, nowUtcMs),
        _ => PerCallKinds.Contains(commandKind) && sourceKey.StartsWith(commandKind, StringComparison.Ordinal)
            && KindRoleGuid().IsMatch(sourceKey.AsSpan(commandKind.Length)),
    };

    /// <summary>A quest award delivered under real epochs (seconds) whose day has ended.</summary>
    private static bool ClosedQuestWindow(string sourceKey, long nowUtcMs)
    {
        var match = QuestAward().Match(sourceKey);
        if (!match.Success || !long.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out long daily)
            || !long.TryParse(match.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out long weekly)) return false;
        long now = nowUtcMs / 1000;
        return daily > 0 && weekly > 0 && daily + DaySeconds <= now;
    }
}
