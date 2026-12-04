using System.Text.Json;
using Microsoft.Extensions.Logging;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Stage C3 (Ro3Emu:FieldKillCheckpoint, inferred server tuning): an ordinary field kill whose staged result only grows
/// stacks, adds plain stackable rows and currencies and moves EXP within the level is applied in memory without a write
/// and summed into the role's <see cref="FieldGainsJournal"/>. The journal is written as one field-checkpoint receipt
/// (EconomyMutation.FieldCheckpoint) when due, and before any other write of the role (the character lock's barrier).
/// CharacterInventoryService stages the kill as always and asks <see cref="TryDefer"/> instead of committing it.
/// </summary>
public sealed partial class FieldCheckpointWriter(RoleStore roles, GameData data, CharacterService character, FieldGainsService gains,
    ILogger<FieldCheckpointWriter> log)
{
    /// <summary>The most distinct goods one receipt may carry (EconomyMutation: costs + goods).</summary>
    private const int CheckpointAssets = 32;
    private const int ItemTypeEquip = CharacterService.ItemTypeEquip;
    /// <summary>A bag this large is written kill by kill: a checkpoint holds every changed row, and the writer admits a
    /// plan of a few MiB at most (DbWriter).</summary>
    private const int MaxCheckpointRows = 2000;

    internal bool Defers(ExchangeRequest request) => gains.Options.Enabled &&
        request.Goods.All(g => g.Entry is not (CharacterService.BaseExpItem or CharacterService.JobExpItem)) &&
        request.RewardSettlement is { CommandKind: "monster-kill", Deferrable: true } && request.Cost.Count == 0 &&
        request.Instances is not { Count: > 0 } && request.AttributedGoods is not { Count: > 0 } &&
        request.BoundGoods is not { Count: > 0 } && request.ExactGoods is not { Count: > 0 } && request.CurrencyGoods is not { Count: > 0 };

    /// <summary>Before staging: an exchange that will be written on its own (not a plain kill) writes a dirty journal first,
    /// so the item instances it generates (equipment rolls) are generated once.</summary>
    internal Task FlushBeforeAsync(GameSession session, ExchangeRequest request)
    {
        if (session.FieldGains is not { Dirty: true } journal) return Task.CompletedTask;
        if (Defers(request) && request.Goods.All(g => IsPlainGood(g.Entry))) return Task.CompletedTask;
        return journal.FlushLockedAsync();
    }

    /// <summary>Before a kill stages anything: whether it may be deferred at all (else a dirty journal is written first,
    /// so the kill's own stages guard the durable state the journal leaves).</summary>
    internal bool MayDefer(RewardSettlement settlement, IEnumerable<(int Entry, int Count)> drops) => gains.Options.Enabled &&
        settlement is { CommandKind: "monster-kill", Deferrable: true } &&
        drops.All(g => g.Entry is not (CharacterService.BaseExpItem or CharacterService.JobExpItem) && IsPlainGood(g.Entry));

    /// <summary>A good that never has an instance of its own: a currency, or a stackable that is not equipment, a card, an
    /// emblem or a totem and carries no time bound.</summary>
    private bool IsPlainGood(int entry)
    {
        if (character.IsCurrency(entry)) return true;
        if (ItemConfig.Get(data, entry) is not { } row || row.Type == ItemTypeEquip || row.StackLimit <= 1 || row.TimeBoundEnum != 0)
            return false;
        return !character.IsCard(entry) && !EmblemService.IsEmblem(data, entry) && !TotemService.IsTotem(data, entry);
    }

    private bool IsPlainRow(InvItem item) => IsPlainGood(item.Entry) && item.Grid == 0 && !item.IsLocked &&
        item.Attrs is not { Count: > 0 } && item.StringAttrs is not { Count: > 0 } && item.Enchantments.Count == 0 &&
        item.BindType == 0 && item.BindExpire == 0;

    /// <summary>The same row with a larger (or equal) stack and nothing else changed.</summary>
    private static bool GrownOnly(InvItem before, InvItem after) => after.Stack >= before.Stack &&
        ItemValue.Capture(after) with { Stack = before.Stack } == ItemValue.Capture(before);

    private static FieldGainsJournal Journal(GameSession session)
    {
        long role = session.Role?.Id ?? throw new InvalidOperationException("Field gains need a role.");
        if (session.FieldGains is { } journal && journal.RoleId == role) return journal;
        if (session.FieldGains is { Dirty: true }) throw new InvalidOperationException("Another role's field gains are not written.");
        return session.FieldGains = new FieldGainsJournal(session, role);
    }

    /// <summary>
    /// A staged kill whose only parts are items and progress (checked by the caller) is applied without a write when its
    /// rows are plain gains, no level changes and the journal has room: guids for new rows come from the reserved blocks,
    /// <paramref name="publish"/> installs the staged state as a commit would, and the kill joins the journal.
    /// </summary>
    internal bool TryDefer(GameSession session, ExchangeRequest request, IReadOnlyList<InvItem> beforeItems,
        IReadOnlyList<InvItem> stagedItems, RoleProgress before, RoleProgress staged, EconomyMutation mutation, Action<long[]> publish)
    {
        // An in-process bot sleeps when no player is near and then persists nothing: its kills are written at once.
        if (session.IsBot) return false;
        var journal = Journal(session);
        var options = gains.Options;
        if (journal.Abandoned || journal.Sealed || journal.Holds > 0 || journal.Kills >= options.MaxKills ||
            journal.Dirty && gains.NowMs > journal.OpenedMs + options.IntervalMs + options.OverdueMs)
            return false;
        if (staged.Level != before.Level || staged.JobLevel != before.JobLevel || staged.ParagonLevel != before.ParagonLevel ||
            staged.Career != before.Career || !PlainRows(beforeItems, stagedItems, out int created))
            return false;
        if (stagedItems.Count > MaxCheckpointRows || !mutation.Goods.All(g => IsPlainGood((int)g.Asset.Id)) ||
            journal.Goods.Keys.Union(mutation.Goods.Select(g => (int)g.Asset.Id)).Count() > CheckpointAssets) return false;
        var guids = roles.ItemGuids;
        if (guids.Available < created) { guids.Prime(); return false; }
        var ids = new long[stagedItems.Count];
        for (int i = 0; i < ids.Length; i++)
            if ((ids[i] = stagedItems[i].Guid) == 0 && !guids.TryTake(out ids[i])) return false;
        if (mutation.Goods.Count == 0 && request.BaseExp == 0 && request.JobExp == 0)
        {
            publish(ids); // nothing gained: nothing to write later either
            return true;
        }
        bool opened = !journal.Dirty;
        if (opened) Open(journal, beforeItems, before);
        try { publish(ids); }
        catch
        {
            if (opened) Close(journal);
            throw;
        }
        journal.Add(mutation.Goods.Select(g => ((int)g.Asset.Id, g.Quantity)), request.BaseExp, request.JobExp);
        return true;
    }

    /// <summary>Every staged row is an existing one grown in place or a new plain stackable; none left the bag.</summary>
    private bool PlainRows(IReadOnlyList<InvItem> beforeItems, IReadOnlyList<InvItem> stagedItems, out int created)
    {
        created = 0;
        var before = beforeItems.ToDictionary(item => item.Guid);
        int kept = 0;
        foreach (var item in stagedItems)
        {
            if (item.Guid == 0)
            {
                if (!IsPlainRow(item)) return false;
                created++;
            }
            else if (!before.TryGetValue(item.Guid, out var old) || !GrownOnly(old, item) ||
                item.Stack > old.Stack && !IsPlainRow(item)) return false; // a known card joining its stack stays durable
            else kept++;
        }
        return kept == before.Count;
    }

    private void Open(FieldGainsJournal journal, IReadOnlyList<InvItem> beforeItems, RoleProgress before)
    {
        journal.Open(beforeItems, CharacterService.CloneProgress(before), gains.NowMs, gains.Options.IntervalMs);
        journal.Writer = WriteAsync;
        gains.Opened(journal.Session);
        roles.FieldGainsDirty(journal.RoleId, true);
    }

    private void Close(FieldGainsJournal journal)
    {
        journal.Clear();
        gains.Closed(journal.Session);
        roles.FieldGainsDirty(journal.RoleId, false);
    }

    /// <summary>
    /// Writes <paramref name="journal"/> as one checkpoint; the caller holds the character lock. Memory minus the journal's
    /// base must be exactly the journal's sums, with nothing else changed; otherwise a write bypassed the barrier and the
    /// role reloads from SQL (the window's gains are lost). A refused admission (queue full) keeps the journal for a retry.
    /// </summary>
    private async Task WriteAsync(FieldGainsJournal journal)
    {
        var session = journal.Session;
        try
        {
            if (session.Role?.Id != journal.RoleId || session.Progress is not { } live)
                throw new InvalidOperationException("Field gains outlived their role.");
            var (grown, created) = CheckpointRows(journal, session.Items);
            CheckProgress(journal, live, grown, created);
            var after = CharacterService.CloneProgress(live);
            var builder = roles.NewTransaction();
            builder.FieldCheckpointItems(journal.RoleId, grown, created);
            builder.Progress(journal.RoleId, after);
            builder.WithEconomy(CheckpointMutation(session, journal, after));
            await roles.CommitAsync(builder, "character/field-checkpoint", _ => live.SourceRevision = after.SourceRevision);
            Close(journal);
        }
        catch (Exception error) when (Retryable(error))
        {
            LogRetried(log, error, journal.RoleId);
            // Nothing was written (refused admission, or receipt resolution found no commit): keep the journal sealed and
            // try again; the caller that needed it written is refused meanwhile.
            journal.Postpone(gains.NowMs + 1000);
            gains.Opened(session);
            throw;
        }
        catch (Exception error)
        {
            LogAbandoned(log, error, journal.RoleId, journal.Kills);
            // The gains stay unwritten and the role stays marked: no later write may carry them into SQL. The role leaves
            // and reloads from SQL (an unknown outcome was already put in recovery by the writer path).
            journal.Abandon();
            gains.Closed(session);
            session.CancelPendingCharacterIntents();
            session.AbortForRecovery();
            throw;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Field checkpoint of role {Role} was not written; it is retried")]
    private static partial void LogRetried(ILogger logger, Exception error, long role);

    [LoggerMessage(Level = LogLevel.Error, Message = "Field checkpoint of role {Role} failed after {Kills} kills; the role reloads")]
    private static partial void LogAbandoned(ILogger logger, Exception error, long role, int kills);

    /// <summary>A write that certainly did not commit and may succeed later. An unknown outcome, a conflict (something
    /// wrote the role meanwhile) or a broken invariant is not.</summary>
    private static bool Retryable(Exception error) => error is DbQueueFullException ||
        error is not (EconomyOutcomeUnknownException or EconomyOperationConflictException or RolePlanConflictException
            or OwnerRevisionConflictException or InvalidOperationException);

    /// <summary>Base versus memory: rows grown in place and rows created under reserved guids, nothing else.</summary>
    private (List<(InvItem Before, InvItem After)> Grown, List<InvItem> Created) CheckpointRows(FieldGainsJournal journal,
        IReadOnlyList<InvItem> items)
    {
        var before = journal.BaseItems.ToDictionary(item => item.Guid);
        var grown = new List<(InvItem Before, InvItem After)>();
        var created = new List<InvItem>();
        int kept = 0;
        foreach (var item in items)
        {
            if (before.TryGetValue(item.Guid, out var old))
            {
                kept++;
                if (!GrownOnly(old, item)) throw new InvalidOperationException($"Item {item.Guid} changed outside its field kills.");
                if (item.Stack > old.Stack) grown.Add((old, item.Clone()));
            }
            else if (item.Guid > 0 && IsPlainRow(item)) created.Add(item.Clone());
            else throw new InvalidOperationException($"Item {item.Guid} appeared outside its field kills.");
        }
        if (kept != before.Count) throw new InvalidOperationException("An item left the bag outside its field kills.");
        return (grown, created);
    }

    /// <summary>The progress row the checkpoint rewrites differs from the base only in EXP and currencies, and those, with
    /// the rows, add up to exactly what the kills granted.</summary>
    private static void CheckProgress(FieldGainsJournal journal, RoleProgress live,
        List<(InvItem Before, InvItem After)> grown, List<InvItem> created)
    {
        var baseProgress = journal.BaseProgress!;
        static RoleProgressValue Fixed(RoleProgress p) => RoleProgressValue.Capture(p) with { Exp = 0, JobExp = 0, ParagonExp = 0, Currency = "" };
        if (Fixed(live) != Fixed(baseProgress)) throw new InvalidOperationException("Progress changed outside its field kills.");
        var actual = new Dictionary<int, long>();
        foreach (var (before, after) in grown) actual[after.Entry] = actual.GetValueOrDefault(after.Entry) + after.Stack - before.Stack;
        foreach (var item in created) actual[item.Entry] = actual.GetValueOrDefault(item.Entry) + item.Stack;
        foreach (int entry in live.Currency.Keys.Union(baseProgress.Currency.Keys))
            if (live.Currency.GetValueOrDefault(entry) - baseProgress.Currency.GetValueOrDefault(entry) is var delta and not 0)
                actual[entry] = actual.GetValueOrDefault(entry) + delta;
        if (actual.Count != journal.Goods.Count || actual.Any(x => journal.Goods.GetValueOrDefault(x.Key) != x.Value))
            throw new InvalidOperationException("The bag and currencies differ from the field kills' sums.");
    }

    /// <summary>The checkpoint's receipt: summed goods and EXP as reward evidence, the kill count in its outcome.</summary>
    private EconomyMutation CheckpointMutation(GameSession session, FieldGainsJournal journal, RoleProgress after)
    {
        var before = journal.BaseProgress!;
        var settlement = new RewardSettlement(RewardSourceId.FieldCheckpointKey(journal.RoleId, gains.NextSequence()),
            EconomyMutation.FieldCheckpoint);
        EconomyQuantity[] goods = [.. journal.Goods.Where(g => g.Value > 0).Select(g => new EconomyQuantity(
            new EconomyAsset(character.IsCurrency(g.Key) ? EconomyAssetKind.Currency : EconomyAssetKind.Item, g.Key), g.Value))];
        var evidence = new EconomyRewardEvidence(before.Level, before.Exp, after.Level, after.Exp,
            before.JobLevel, before.JobExp, after.JobLevel, after.JobExp, journal.BaseExp, journal.JobExp, [], [],
            checked(before.Exp + journal.BaseExp - after.Exp), checked(before.JobExp + journal.JobExp - after.JobExp), goods, [], []);
        return new EconomyMutation(settlement.OperationId, session.Account!, journal.RoleId, settlement.CommandKind,
            JsonSerializer.Serialize(new { Version = 1, settlement.SourceKey, settlement.CommandKind }), settlement.SourceKey,
            settlement.EffectiveUtcMs, [], goods,
            JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, Result = 0, settlement.SourceKey, Reward = evidence, journal.Kills }),
            evidence);
    }
}
