using Google.Protobuf;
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
        InvItem.SamePersistedValue(before, after, ignoreStack: true);

    private static FieldGainsJournal Journal(GameSession session)
    {
        long role = session.Role?.Id ?? throw new InvalidOperationException("Field gains need a role.");
        if (session.FieldGains is { } journal && journal.RoleId == role) return journal;
        if (session.FieldGains is { Dirty: true }) throw new InvalidOperationException("Another role's field gains are not written.");
        return session.FieldGains = new FieldGainsJournal(session, role);
    }

    /// <summary>A staged kill as the exchange built it, offered for deferral.</summary>
    internal sealed record Candidate(GameSession Session, ExchangeRequest Request, IReadOnlyList<DbPlan> Parts,
        CharacterService.FirstCardSightPlan? CardSight, IReadOnlyList<InvItem> BeforeItems, IReadOnlyList<InvItem> StagedItems,
        RoleProgress Before, RoleProgress Staged, EconomyMutation Mutation);

    /// <summary>The role parts a deferred kill may carry besides its items and progress, as the checkpoint writes them.</summary>
    private static readonly string[] JournalColumns = ["wild_afk", "area_concur", "library"];

    /// <summary>Items and progress, then at most one each of Bonus Time, Monster Hunt and (a count-only card sight) the Codex.</summary>
    private static bool DeferrableParts(Candidate c) => c.Parts is [ItemDeltaWritePlan, RoleProgressWritePlan, ..] &&
        (c.CardSight is null or { CountOnly: true }) && c.Parts.Skip(2).All(p => p is RoleBlobWritePlan blob &&
            JournalColumns.Contains(blob.Column) && (blob.Column != "library" || c.CardSight != null)) &&
        c.Parts.Skip(2).OfType<RoleBlobWritePlan>().Select(b => b.Column).Distinct().Count() == c.Parts.Count - 2;

    /// <summary>
    /// A staged kill (checked by the caller for cost, life use and conversion) is applied without a write when its parts are
    /// deferrable, its rows plain gains, no level changes and the journal has room: guids for new rows come from the reserved
    /// blocks, <paramref name="publish"/> installs the staged state as a commit would (the stages see the settlement's
    /// Deferred flag and register their parts), and the kill joins the journal.
    /// </summary>
    internal bool TryDefer(Candidate c, Action<long[]> publish)
    {
        var (session, request, mutation) = (c.Session, c.Request, c.Mutation);
        // An in-process bot sleeps when no player is near and then persists nothing: its kills are written at once.
        if (session.IsBot || !DeferrableParts(c)) return false;
        var journal = Journal(session);
        var options = gains.Options;
        if (journal.Abandoned || journal.Sealed || journal.Holds > 0 || journal.Kills >= options.MaxKills ||
            journal.Dirty && gains.NowMs > journal.OpenedMs + options.IntervalMs + options.OverdueMs)
            return false;
        if (c.Staged.Level != c.Before.Level || c.Staged.JobLevel != c.Before.JobLevel || c.Staged.ParagonLevel != c.Before.ParagonLevel ||
            c.Staged.Career != c.Before.Career || !PlainRows(c.BeforeItems, c.StagedItems, out int created))
            return false;
        if (c.StagedItems.Count > MaxCheckpointRows || !mutation.Goods.All(g => IsPlainGood((int)g.Asset.Id)) ||
            journal.Goods.Keys.Union(mutation.Goods.Select(g => (int)g.Asset.Id)).Count() > CheckpointAssets) return false;
        var guids = roles.ItemGuids;
        if (guids.Available < created) { guids.Prime(); return false; }
        var ids = new long[c.StagedItems.Count];
        for (int i = 0; i < ids.Length; i++)
            if ((ids[i] = c.StagedItems[i].Guid) == 0 && !guids.TryTake(out ids[i])) return false;
        if (mutation.Goods.Count == 0 && request.BaseExp == 0 && request.JobExp == 0 && c.Parts.Count == 2)
        {
            publish(ids); // nothing gained and no part changed: nothing to write later either
            return true;
        }
        bool opened = !journal.Dirty;
        if (opened) Open(journal, c.BeforeItems, c.Before);
        var settlement = request.RewardSettlement!;
        if (c.CardSight != null) journal.LibraryBase ??= session.Profile.Library!.Clone();
        settlement.Deferred = true;
        try { publish(ids); }
        catch
        {
            settlement.Deferred = false;
            if (opened) Close(journal);
            throw;
        }
        if (c.CardSight != null) CountLibrary(journal, settlement.LibraryMonster);
        journal.Add(mutation.Goods.Select(g => ((int)g.Asset.Id, g.Quantity)), request.BaseExp, request.JobExp);
        return true;
    }

    /// <summary>
    /// Stage C3.3: a kill's Pass EXP (a currency) joins the role's open journal instead of its own award commit, with the
    /// pass state it moves (new_activities, activity_runtime). <paramref name="apply"/> installs it in memory; the caller
    /// holds the character gate. False when the journal cannot take it (the caller then commits as before).
    /// </summary>
    internal bool TryDeferPassExp(GameSession session, int entry, long exp, Action apply)
    {
        var options = gains.Options;
        if (!options.Enabled || session.IsBot || exp <= 0 || !character.IsCurrency(entry) ||
            session.FieldGains is not { Dirty: true } journal || journal.Abandoned || journal.Sealed || journal.Holds > 0 ||
            gains.NowMs > journal.OpenedMs + options.IntervalMs + options.OverdueMs ||
            !journal.Goods.ContainsKey(entry) && journal.Goods.Count >= CheckpointAssets)
            return false;
        apply();
        journal.AddGoods(entry, exp);
        journal.Touch(new("new_activities", () => (session.Activities.NewActivities!.ToByteArray(), () => { })));
        journal.Touch(new("activity_runtime", () =>
        {
            // What was unsaved of the pass play is in this capture.
            if (session.Activities.ActivityRuntime?.PassPlay is { } play) play.Unsaved = 0;
            return (JsonSerializer.SerializeToUtf8Bytes(session.Activities.ActivityRuntime), () => { });
        }));
        return true;
    }

    /// <summary>
    /// Stage C3.5: a party member's EXP share of an ordinary field kill joins the member's journal (opening it when clean:
    /// memory then equals SQL) instead of its own commit, unless it changes a level. The caller holds the member's gate and
    /// installs <paramref name="staged"/> on true.
    /// </summary>
    internal bool TryDeferShare(GameSession session, RoleProgress live, RoleProgress staged, long baseExp, long jobExp)
    {
        var options = gains.Options;
        if (!options.Enabled || session.IsBot || session.Role is null || baseExp + jobExp <= 0 ||
            staged.Level != live.Level || staged.JobLevel != live.JobLevel || staged.ParagonLevel != live.ParagonLevel)
            return false;
        var journal = Journal(session);
        if (journal.Abandoned || journal.Sealed || journal.Holds > 0 ||
            journal.Dirty && gains.NowMs > journal.OpenedMs + options.IntervalMs + options.OverdueMs)
            return false;
        if (!journal.Dirty) Open(journal, session.Items, live);
        journal.AddExp(baseExp, jobExp);
        return true;
    }

    /// <summary>The Codex counted the kill in memory (CardSight.Apply): the checkpoint writes the Codex as it then stands.</summary>
    private static void CountLibrary(FieldGainsJournal journal, int npc)
    {
        journal.LibraryKills[npc] = journal.LibraryKills.GetValueOrDefault(npc) + 1;
        var session = journal.Session;
        journal.Touch(new("library", () => (session.Profile.Library!.ToByteArray(), () => { })));
    }

    /// <summary>Every staged row is an existing one grown in place or a new plain stackable; none left the bag.</summary>
    private bool PlainRows(IReadOnlyList<InvItem> beforeItems, IReadOnlyList<InvItem> stagedItems, out int created)
    {
        created = 0;
        using var index = StagedBag.ByGuid(data, beforeItems);
        var before = index.Rows;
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
        journal.Open(beforeItems, IsPlainRow, CharacterService.CloneProgress(before), gains.NowMs, gains.Options.IntervalMs);
        journal.Writer = WriteAsync;
        journal.PartsChanged = j => roles.FieldGainsDirty(j.RoleId, j.Parts.Keys);
        gains.Opened(journal.Session);
        roles.FieldGainsDirty(journal.RoleId, []);
    }

    private void Close(FieldGainsJournal journal)
    {
        journal.Clear();
        gains.Closed(journal.Session);
        roles.FieldGainsDirty(journal.RoleId, null);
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
            CheckLibrary(journal, session.Profile.Library);
            var after = CharacterService.CloneProgress(live);
            var builder = roles.NewTransaction();
            builder.FieldCheckpointItems(journal.RoleId, grown, created);
            builder.Progress(journal.RoleId, after);
            // The parts as they stand now; each acknowledges exactly what was captured once it is written.
            var parts = journal.Parts.Values.Select(part => (part.Column, Capture: part.Capture())).ToArray();
            foreach (var (column, capture) in parts) builder.RoleBlob(journal.RoleId, column, capture.Bytes);
            builder.WithEconomy(CheckpointMutation(session, journal, after));
            await roles.CommitAsync(builder, "character/field-checkpoint", _ =>
            {
                live.SourceRevision = after.SourceRevision;
                foreach (var (_, capture) in parts) capture.Written();
            });
            Close(journal);
        }
        catch (Exception error) when (Retryable(error) && !roles.IsWriterFailed) // a failed writer (a full disk) takes no retry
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
        var before = journal.BaseItems;
        var grown = new List<(InvItem Before, InvItem After)>();
        var created = new List<InvItem>();
        int kept = 0;
        foreach (var item in items)
        {
            if (before.TryGetValue(item.Guid, out var row))
            {
                kept++;
                // Only the stack of a plain row may grow; a row that was not plain cannot grow under deferral (PlainRows
                // refuses the kill): it stays as it was.
                if ((row.Plain ? item.Stack < row.Stack : item.Stack != row.Stack) || InvItem.PersistedFingerprint(item) != row.Fingerprint)
                    throw new InvalidOperationException($"Item {item.Guid} changed outside its field kills.");
                if (item.Stack > row.Stack)
                {
                    var after = item.Clone();
                    var durable = item.Clone();
                    durable.Stack = row.Stack; // the durable row: the same value but its stack (the fingerprint says so)
                    grown.Add((durable, after));
                }
            }
            else if (item.Guid > 0 && IsPlainRow(item)) created.Add(item.Clone());
            else throw new InvalidOperationException($"Item {item.Guid} appeared outside its field kills.");
        }
        if (kept != before.Count) throw new InvalidOperationException("An item left the bag outside its field kills.");
        return (grown, created);
    }

    /// <summary>The Codex differs from its base only by the deferred kills' counts (an entry they created included).</summary>
    private static void CheckLibrary(FieldGainsJournal journal, Romsg.DBLibraryInfo? library)
    {
        if (journal.LibraryBase is not { } expected) return;
        expected = expected.Clone();
        foreach (var (npc, kills) in journal.LibraryKills)
        {
            if (!expected.Monsters.TryGetValue(npc, out var entry)) expected.Monsters[npc] = entry = new Romsg.LibraryMonsterInfo { MonsterId = npc };
            entry.KillCount = (int)Math.Min(int.MaxValue, (long)entry.KillCount + kills);
        }
        if (!expected.Equals(library)) throw new InvalidOperationException("The Codex changed outside its field kills.");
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
