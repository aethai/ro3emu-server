using System.Globalization;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Game;

/// <summary>What <see cref="AdventureActivityService.PayEveWishAsync(long)"/> did for a role.</summary>
public enum EveWishPayment { NoWish, Paid, AlreadyPaid }

public sealed partial class AdventureActivityService
{
    /// <summary>
    /// The original mails the wish reward (MailConfig 11450) when activity 117 ends. OpenContent's perpetual windows never end
    /// it (2099), so there (not original, inferred) the letter goes out as soon as the wish is chosen, once per role: the
    /// settlement never runs and the choice (SelectWish) is never cleared, also across a season turn. A realm on its calendar
    /// keeps the original letter at the end, and none of this (choice, login, operator route, the settlement's skip) applies.
    /// </summary>
    private bool EveWishPaysAtChoice => EveWishPaysAtChoiceForTest ?? (_seasons.OpenContent.Enabled && _seasons.OpenContent.PerpetualWindows);

    /// <summary>Tests: the OpenContent rule on a dated window.</summary>
    internal bool? EveWishPaysAtChoiceForTest { get; set; }

    private const string EveWishKey = "activity/eve-wish";

    /// <summary>The once-only letter went out: under <see cref="EveWishKey"/>, or under the key FRO's build of this rule used
    /// (with the season start, which a season turn changes) for the season that is running.</summary>
    private async Task<bool> EveWishPaidAsync(long roleId) => await _mail.WasDeliveredAsync(roleId, EveWishKey)
        || await _mail.WasDeliveredAsync(roleId, EveWishKey + "/" + _activities.ActivityServerOpen.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// Pays the role's chosen wish unless it was paid: on the choice, at login for a wish made before this rule (or a
    /// delivery that failed), and from the operator's POST /ro3emu/eve-wish. The delivery key makes it happen once.
    /// </summary>
    private async Task<EveWishPayment> PayEveWishAsync(long roleId, long wishId, RoleProgress progress, int playbook)
    {
        if (!EveWishPaysAtChoice || wishId <= 0 || _data.Row("SeasonEveWishConfig", wishId) is not { } wish) return EveWishPayment.NoWish;
        if (await EveWishPaidAsync(roleId)) return EveWishPayment.AlreadyPaid;
        int template = (int)(Data.Config.ActivityConstants.Of(_data).SeasonEveWishMailId ?? 0);
        var grants = _awards.ResolveForProgress(progress, new Data.Config.SeasonEveWishConfig(wish).RewardId, playbook).Grants;
        var attachments = EveMailAttachments(grants);
        if (attachments.Count == 0) throw new InvalidOperationException("Invalid Season Eve wish award.");
        try { await _mail.SendTemplateKeyedAsync(roleId, template, attachments, EveWishKey); }
        // Two payments at once: the other one committed first (wish 3 rolls its card, so the letters may differ).
        catch (EconomyOperationConflictException) { return EveWishPayment.AlreadyPaid; }
        LogEveWishPaid(_log, roleId, wishId);
        return EveWishPayment.Paid;
    }

    /// <summary>The session's own wish, after its choice is saved. A failure leaves it to the next login.</summary>
    internal async Task PayEveWishAsync(GameSession session)
    {
        if (!EveWishPaysAtChoice || session.Role is not { } role || session.Progress is not { } progress
            || SelectedEveWish(session.Activities.NewActivities) is not (> 0 and var wish)) return;
        try { await PayEveWishAsync(role.Id, wish, progress, Playbook(session)); }
        catch (Exception e) when (e is not OperationCanceledException) { LogEveWishFailed(_log, e, role.Id); }
    }

    /// <summary>A stored role, online or not (the operator's catch-up).</summary>
    public async Task<EveWishPayment> PayEveWishAsync(long roleId)
    {
        if (await _roles.GetAsync(roleId) == null || _roles.LoadNewActivities(roleId) is not { } saved) return EveWishPayment.NoWish;
        return await PayEveWishAsync(roleId, SelectedEveWish(DBNewActivityInfo.Parser.ParseFrom(saved)),
            _roles.LoadProgress(roleId), _seasons.PlayBook);
    }

    private static long SelectedEveWish(DBNewActivityInfo? state) =>
        state != null && state.ActivityInfo.TryGetValue(EveActivity, out var info)
            ? info.ActivityParam?.SeasonEve?.SelectWish ?? 0 : 0;

    private const long EveActivity = 117;

    [LoggerMessage(Level = LogLevel.Information, Message = "Season Eve wish {Wish} paid to role {Role}")]
    private static partial void LogEveWishPaid(ILogger logger, long role, long wish);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Season Eve wish of role {Role} not paid; the next login tries again")]
    private static partial void LogEveWishFailed(ILogger logger, Exception error, long role);
}
