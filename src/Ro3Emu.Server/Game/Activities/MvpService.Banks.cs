using Romsg;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The MVP reward banks of weekly client data. A client whose PublicParamConfig has MvpJoinBankCap and MvpSideBankCap
/// (the Genesis client, 2026-12) reads MVPPlayerInfo join_remain, team_remain, first_remain and last_remain once
/// mvp_bank_initialized is set (NaWeeklyDisplay.MvpBanks, MvpRemaining; an uninitialized bank leaves the attempts
/// blank) and says "All MVPs share reward attempts. Attempts replenish daily at 05:00 (server time), up to the limit."
/// Each game day adds the original daily count (PartAwardNum 5 participation, TeamAwardNum / FirstDamageAward /
/// LastDamage 3) up to MvpJoinBankCap for participation and MvpSideBankCap for the rest, and a reward spends one.
/// (inferred) A new bank starts with what is left of today's daily count: the client shows the bank, not how it fills.
/// Without the caps the original daily counts apply.
/// </summary>
public sealed partial class MvpService
{
    private bool Banked => PublicParams.Of(_data) is { MvpJoinBankCap: > 0, MvpSideBankCap: > 0 };

    private long BankCap(MVP_AWARD_TYPE tp) => (tp == MVP_AWARD_TYPE.Join
        ? PublicParams.Of(_data).MvpJoinBankCap : PublicParams.Of(_data).MvpSideBankCap) ?? 0;

    private static int DailyCount(MVP_AWARD_TYPE tp) => tp switch
    {
        MVP_AWARD_TYPE.First => FirstCap,
        MVP_AWARD_TYPE.End => EndCap,
        MVP_AWARD_TYPE.Team => TeamCap,
        MVP_AWARD_TYPE.Join => JoinCap,
        _ => int.MaxValue,
    };

    private static readonly MVP_AWARD_TYPE[] BankTypes =
        [MVP_AWARD_TYPE.Join, MVP_AWARD_TYPE.Team, MVP_AWARD_TYPE.First, MVP_AWARD_TYPE.End];

    /// <summary>The rewards of <paramref name="tp"/> the player can still take: the bank, or what is left of today's count.</summary>
    private static long Remaining(MVPPlayerInfo info, MVP_AWARD_TYPE tp) => info.MvpBankInitialized
        ? Bank(info, tp) : DailyCount(tp) - Used(info, tp);

    private static long Used(MVPPlayerInfo info, MVP_AWARD_TYPE tp) => tp switch
    {
        MVP_AWARD_TYPE.First => info.FirstNum,
        MVP_AWARD_TYPE.End => info.EndNum,
        MVP_AWARD_TYPE.Team => info.TeamNum,
        MVP_AWARD_TYPE.Join => info.JoinNum,
        _ => 0,
    };

    private static long Bank(MVPPlayerInfo info, MVP_AWARD_TYPE tp) => tp switch
    {
        MVP_AWARD_TYPE.First => info.FirstRemain,
        MVP_AWARD_TYPE.End => info.LastRemain,
        MVP_AWARD_TYPE.Team => info.TeamRemain,
        MVP_AWARD_TYPE.Join => info.JoinRemain,
        _ => long.MaxValue,
    };

    private static void SetBank(MVPPlayerInfo info, MVP_AWARD_TYPE tp, long value)
    {
        switch (tp)
        {
            case MVP_AWARD_TYPE.First: info.FirstRemain = value; break;
            case MVP_AWARD_TYPE.End: info.LastRemain = value; break;
            case MVP_AWARD_TYPE.Team: info.TeamRemain = value; break;
            case MVP_AWARD_TYPE.Join: info.JoinRemain = value; break;
        }
    }

    /// <summary>
    /// Starts or refills the banks for the game days since the last projection (<paramref name="days"/>, counted before
    /// today's used counts reset); true when they changed. Without weekly data a stored bank is kept but not shown.
    /// </summary>
    private bool ProjectBanks(MVPPlayerInfo info, MvpBankRow? bank, long days)
    {
        if (!Banked) return false;
        bool started = bank == null;
        if (started)
        {
            foreach (var tp in BankTypes)
                SetBank(info, tp, Math.Max(0, DailyCount(tp) - (days > 0 ? 0 : Used(info, tp))));
        }
        else
        {
            (info.JoinRemain, info.TeamRemain, info.FirstRemain, info.LastRemain) = (bank!.Join, bank.Team, bank.First, bank.Last);
            if (days > 0)
                foreach (var tp in BankTypes)
                    SetBank(info, tp, Math.Max(Bank(info, tp), Math.Min(BankCap(tp), Bank(info, tp) + days * DailyCount(tp))));
        }
        info.MvpBankInitialized = true;
        return started || days > 0;
    }

    /// <summary>Spends one reward of <paramref name="tp"/>: from the bank, and in today's used count.</summary>
    private static void Spend(MVPPlayerInfo info, MVP_AWARD_TYPE tp)
    {
        if (info.MvpBankInitialized) SetBank(info, tp, Math.Max(0, Bank(info, tp) - 1));
        switch (tp)
        {
            case MVP_AWARD_TYPE.First: info.FirstNum++; break;
            case MVP_AWARD_TYPE.End: info.EndNum++; break;
            case MVP_AWARD_TYPE.Team: info.TeamNum++; break;
            case MVP_AWARD_TYPE.Join: info.JoinNum++; break;
        }
    }

    /// <summary>Adds the counters' write and, once the banks have started, the banks' write after it.</summary>
    private static void AddCounterWrites(RoleItemPlanBuilder builder, MVPPlayerInfo info)
    {
        builder.Add(new MvpWritePlan(info.PlayerId, new MvpCounterRow(info.FirstNum, info.EndNum, info.JoinNum, info.TeamNum, info.LastTime)));
        if (info.MvpBankInitialized)
            builder.Add(new MvpBankWritePlan(info.PlayerId, new MvpBankRow(info.JoinRemain, info.TeamRemain, info.FirstRemain, info.LastRemain)));
    }

    /// <summary>Testing UnlimitedRewards (TEST AID, not original): nothing is counted and every bank shows full.</summary>
    private MVPPlayerInfo UnlimitedView(MVPPlayerInfo info)
    {
        var view = new MVPPlayerInfo { PlayerId = info.PlayerId, LastTime = info.LastTime };
        if (Banked)
        {
            foreach (var tp in BankTypes) SetBank(view, tp, BankCap(tp));
            view.MvpBankInitialized = true;
        }
        return view;
    }
}
