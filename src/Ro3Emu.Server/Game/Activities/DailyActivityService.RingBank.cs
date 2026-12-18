namespace Ro3Emu.Server.Game;

/// <summary>
/// Dodo's saved requests. A client whose PublicParamConfig has DodoBankCap (the Genesis client, 2026-12) shows the
/// ring option as "Saved requests x/DodoBankCap" (NaWeeklyLocale.DodoOption, UI_Sys_NpcDialogListWidgetCtrl reading
/// RemainRingCount) and says "Unused requests carry over" (NaWeeklyLocale ActivityDescription 3302); its
/// DailyActivityConfig 3302 counts seven chains a week (_iResetTimeType 105, _iCount 7). Each daily reset adds the
/// day's one request (RingRuns) up to the cap, and an accepted chain spends one. (inferred) The daily amount and that a
/// new bank starts with one: the client shows the bank, not how it fills. Without the cap the allowance stays the
/// original one chain a day.
/// </summary>
public sealed partial class DailyActivityService
{
    /// <summary>PublicParamConfig DodoBankCap, or null when the client data has no bank.</summary>
    private int? RingBankCap => Data.Config.PublicParams.Of(_data).DodoBankCap is > 0 and var cap ? (int)cap : null;

    /// <summary>A new bank holds the day's request unless a chain is running; a daily reset adds one for each game day it
    /// covers, up to the cap.</summary>
    private void RefillRingBank(DailyState state, int days)
    {
        if (RingBankCap is not { } cap) { state.RingBank = null; return; }
        if (state.RingBank == null) state.RingBank = state.ActiveRingStart != 0 ? 0 : RingRuns;
        else if (days > 0) state.RingBank = (int)Math.Min(cap, state.RingBank.Value + (long)days * RingRuns);
    }

    /// <summary>
    /// A weekly row whose quest reads a counter of the game day (the Genesis client's 106 Bonus Time hour and 107 vigor,
    /// DailyActivityConfig _iCount 7 with _iResetTimeType 105) completes once per game day: re-issued at once, the quest
    /// would find the day's counter already past its target and complete the week's count in one day. (inferred) Seven a
    /// week is one a day, as the daily data had it.
    /// </summary>
    private bool OncePerDay(ActivityDef def, long taskId) => def.Reset == WeeklyReset && _tasks.CountsTheDay(taskId);

    /// <summary>With a bank, a period reset keeps the running chain's nodes, so the chain can still end.</summary>
    private bool KeepsRingNode(DailyState state, int activity, long taskId) => activity == RingActivity
        && RingBankCap != null && state.ActiveRingStart > 0 && taskId >= state.ActiveRingStart && taskId < state.ActiveRingStart + 10;

    /// <summary>An accepted chain spends a saved request (not under the UnlimitedRewards test switch).</summary>
    private void SpendRingBank(DailyState state)
    {
        if (RingBankCap == null) return;
        state.RingSerial++;
        if (!_testing.UnlimitedRewards) state.RingBank = Math.Max(0, (state.RingBank ?? 0) - 1);
    }

    /// <summary>
    /// The suffix of a Dodo node's quest award source: with a bank several chains share one day's epoch, and each
    /// AssignRing restarts the nodes' completion counts, so the chain's serial tells them apart. Empty without a bank.
    /// </summary>
    internal static string RingAwardSuffix(GameSession session, long taskId) =>
        session.Activities.Daily is { RingSerial: > 0, ActiveRingStart: > 0 and var start } daily
            && taskId >= start && taskId < start + 10 ? $"/ring{daily.RingSerial}" : "";
}
