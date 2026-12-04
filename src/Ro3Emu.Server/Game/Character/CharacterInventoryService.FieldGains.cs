using System.Text.Json;
using Microsoft.Extensions.Logging;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Stage C3 (Ro3Emu:FieldKillCheckpoint, inferred server tuning): an ordinary field kill whose staged result only grows
/// stacks, adds plain stackable rows and currencies and moves EXP within the level is applied in memory without a write
/// and summed into the role's <see cref="FieldGainsJournal"/>. The journal is written as one field-checkpoint receipt
/// (EconomyMutation.FieldCheckpoint) when due, and before any other write of the role (the character lock's barrier).
/// </summary>
public sealed partial class CharacterInventoryService
{
    /// <summary>The most distinct goods one receipt may carry (EconomyMutation: costs + goods).</summary>
    private const int CheckpointAssets = 32;

    /// <summary>Installed by composition; null keeps every kill on its own write.</summary>
    internal FieldGainsService? FieldGains { get; set; }

    private bool DefersKills(ExchangeRequest request) => FieldGains?.Options.Enabled == true &&
        request.RewardSettlement is { CommandKind: "monster-kill", Deferrable: true } && request.Cost.Count == 0 &&
        request.Instances is not { Count: > 0 } && request.AttributedGoods is not { Count: > 0 } &&
        request.BoundGoods is not { Count: > 0 } && request.ExactGoods is not { Count: > 0 } && request.CurrencyGoods is not { Count: > 0 };

    /// <summary>A kill that will be written on its own (its drops are not all plain) writes the journal before staging,
    /// so the item instances it generates (equipment rolls) are generated once.</summary>
    private async Task FlushBeforeOrdinaryKillAsync(GameSession session, ExchangeRequest request)
    {
        if (session.FieldGains is not { Dirty: true } journal) return;
        if (DefersKills(request) && request.Goods.All(g => g.Entry is BaseExpItem or JobExpItem || IsPlainGood(g.Entry))) return;
        await journal.FlushLockedAsync();
    }

    /// <summary>A good that never has an instance of its own: a currency, or a stackable that is not equipment, a card, an
    /// emblem or a totem and carries no time bound.</summary>
    private bool IsPlainGood(int entry)
    {
        if (IsCurrency(entry)) return true;
        if (ItemConfig.Get(data, entry) is not { } row || row.Type == ItemTypeEquip || row.StackLimit <= 1 || row.TimeBoundEnum != 0)
            return false;
        return !IsCard(entry) && !EmblemService.IsEmblem(data, entry) && !TotemService.IsTotem(data, entry);
    }

    private bool IsPlainRow(InvItem item) => IsPlainGood(item.Entry) && item.Grid == 0 && !item.IsLocked &&
        item.Attrs is not { Count: > 0 } && item.StringAttrs is not { Count: > 0 } && item.Enchantments.Count == 0 &&
        item.BindType == 0 && item.BindExpire == 0;

    /// <summary>The same row with a larger (or equal) stack and nothing else changed.</summary>
    private static bool GrownOnly(InvItem before, InvItem after) => after.Stack >= before.Stack &&
        ItemValue.Capture(after) with { Stack = before.Stack } == ItemValue.Capture(before);

    private FieldGainsJournal Journal(GameSession session)
    {
        long role = session.Role!.Id;
        if (session.FieldGains is { } journal && journal.RoleId == role) return journal;
        if (session.FieldGains is { Dirty: true }) throw new InvalidOperationException("Another role's field gains are not written.");
        return session.FieldGains = new FieldGainsJournal(session, role);
    }

    /// <summary>Applies a staged kill without a write when it qualifies; false leaves the staging to be committed.</summary>
    private bool TryDeferKill(ExchangeStaging s)
    {
        var journal = Journal(s.Session);
        var options = FieldGains!.Options;
        if (journal.Holds > 0 || journal.Kills >= options.MaxKills ||
            journal.Dirty && FieldGains.NowMs > journal.OpenedMs + options.IntervalMs + options.OverdueMs)
            return false;
        if (!PlainKill(s, out int created) || s.Builder.Economy is not { } mutation) return false;
        if (journal.Goods.Keys.Union(mutation.Goods.Select(g => (int)g.Asset.Id)).Count() > CheckpointAssets) return false;
        var guids = roles.ItemGuids;
        if (guids.Available < created) { guids.Prime(); return false; }
        var ids = new long[s.StagedItems.Count];
        for (int i = 0; i < ids.Length; i++)
            if ((ids[i] = s.StagedItems[i].Guid) == 0 && !guids.TryTake(out ids[i])) return false;
        bool opened = !journal.Dirty;
        if (opened) Open(journal, s);
        var receipts = new object?[s.ItemReceipt + 1];
        receipts[s.ItemReceipt] = ids;
        try { PublishExchangeSnapshot(s, receipts); }
        catch
        {
            if (opened) Close(journal);
            throw;
        }
        journal.Add(mutation.Goods.Select(g => ((int)g.Asset.Id, g.Quantity)), s.Request.BaseExp, s.Request.JobExp);
        return true;
    }

    /// <summary>Only items and progress staged; no cost, card sight, life use, plan pruning, conversion or level change;
    /// every row either an existing one grown in place or a new plain stackable.</summary>
    private bool PlainKill(ExchangeStaging s, out int created)
    {
        created = 0;
        if (s.Builder.StagedParts is not [ItemDeltaWritePlan, RoleProgressWritePlan] || s.Need.Count != 0 || s.Picked.Count != 0 ||
            s.LifeUse != null || s.CardSight != null || s.PrunedPlans != null || s.Decomposed.DecomposeItemInfo.Count != 0)
            return false;
        var (b, a) = (s.BeforeProgress, s.StagedProgress);
        if (a.Level != b.Level || a.JobLevel != b.JobLevel || a.ParagonLevel != b.ParagonLevel || a.Career != b.Career) return false;
        var before = s.BeforeItems.ToDictionary(item => item.Guid);
        int kept = 0;
        foreach (var item in s.StagedItems)
        {
            if (item.Guid == 0)
            {
                if (!IsPlainRow(item)) return false;
                created++;
            }
            else if (!before.TryGetValue(item.Guid, out var old) || !GrownOnly(old, item)) return false;
            else kept++;
        }
        return kept == before.Count;
    }

    private void Open(FieldGainsJournal journal, ExchangeStaging s)
    {
        journal.Open(s.BeforeItems, CloneProgress(s.BeforeProgress), FieldGains!.NowMs, FieldGains.Options.IntervalMs);
        journal.Writer = WriteCheckpointAsync;
        FieldGains.Opened(journal.Session);
        roles.FieldGainsDirty(journal.RoleId, true);
    }

    private void Close(FieldGainsJournal journal)
    {
        journal.Clear();
        FieldGains?.Closed(journal.Session);
        roles.FieldGainsDirty(journal.RoleId, false);
    }

    /// <summary>
    /// Writes <paramref name="journal"/> as one checkpoint; the caller holds the character lock. Memory minus the journal's
    /// base must be exactly the journal's sums, with nothing else changed; otherwise a write bypassed the barrier and the
    /// role reloads from SQL (the window's gains are lost). A refused admission (queue full) keeps the journal for a retry.
    /// </summary>
    private async Task WriteCheckpointAsync(FieldGainsJournal journal)
    {
        var session = journal.Session;
        try
        {
            if (session.Role?.Id != journal.RoleId || session.Progress is not { } live)
                throw new InvalidOperationException("Field gains outlived their role.");
            var (grown, created) = CheckpointRows(journal, session.Items);
            CheckCheckpointProgress(journal, live, grown, created);
            var after = CloneProgress(live);
            var builder = roles.NewTransaction();
            builder.FieldCheckpointItems(journal.RoleId, grown, created);
            builder.Progress(journal.RoleId, after);
            builder.WithEconomy(CheckpointMutation(session, journal, after));
            await roles.CommitAsync(builder, "character/field-checkpoint", _ => live.SourceRevision = after.SourceRevision);
            Close(journal);
        }
        catch (DbQueueFullException)
        {
            journal.Postpone(FieldGains!.NowMs + 1000);
            throw;
        }
        catch (Exception error)
        {
            log.LogError(error, "Field checkpoint of role {Role} failed after {Kills} kills; the role reloads", journal.RoleId, journal.Kills);
            Close(journal);
            session.CancelPendingCharacterIntents();
            session.AbortForRecovery();
            throw;
        }
    }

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
    private void CheckCheckpointProgress(FieldGainsJournal journal, RoleProgress live,
        List<(InvItem Before, InvItem After)> grown, List<InvItem> created)
    {
        var baseProgress = journal.BaseProgress!;
        RoleProgressValue Fixed(RoleProgress p) => RoleProgressValue.Capture(p) with { Exp = 0, JobExp = 0, ParagonExp = 0, Currency = "" };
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
        var settlement = new RewardSettlement(RewardSourceId.FieldCheckpointKey(journal.RoleId, FieldGains!.NextSequence()),
            EconomyMutation.FieldCheckpoint);
        EconomyQuantity[] goods = [.. journal.Goods.Where(g => g.Value > 0).Select(g => new EconomyQuantity(
            new EconomyAsset(IsCurrency(g.Key) ? EconomyAssetKind.Currency : EconomyAssetKind.Item, g.Key), g.Value))];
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
