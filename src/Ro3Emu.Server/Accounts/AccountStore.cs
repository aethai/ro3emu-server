using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.ObjectPool;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Diagnostics;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Accounts;

/// <summary>
/// Accounts and login tokens in SQLite. An unknown identity is registered on its first login (research server), or on
/// the web panel's sign-up page through the same code (<see cref="RegisterAsync"/>).
/// </summary>
public sealed partial class AccountStore : IDisposable
{
    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly Lazy<EconomyCatalog> _escrowCatalog;
    internal EconomyCatalog EscrowCatalog => _escrowCatalog.Value;
    private readonly Lazy<EconomyCatalog> _economyCatalog;
    private readonly Lazy<DbWriter> _writer;

    /// <summary>Generations of the stores' caches over this database, bumped by its writer.</summary>
    internal CacheGenerations Caches { get; } = new();
    internal ObjectPool<ItemDeltaWritePlan.Indexes> ItemDeltaIndexes { get; } = ItemDeltaWritePlan.CreatePool();
    private readonly Lazy<DbReadPool> _readers;
    private readonly Lazy<DbReadPool> _panelReaders;
    private readonly Game.GameLoop? _loop;
    private readonly ILogger<AccountStore>? _log;
    private readonly IHostApplicationLifetime? _lifetime;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _standingEconomyIssues = new();

    /// <summary>Stored rows the economy decoder could not read, each logged once: operations go on without them, so this is
    /// what tells the operator (EconomyEnvelopePlan).</summary>
    internal int StandingEconomyIssues => _standingEconomyIssues.Count;

    internal void ReportStandingEconomyIssue(EconomyIssue issue)
    {
        if (_standingEconomyIssues.TryAdd(issue.Key, 0) && _log != null) LogStandingEconomyIssue(_log, issue.Key, issue.Kind, issue.Detail);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Economy decoder cannot read the stored row {Key} ({Kind}): {Detail}. Its value is left out of economy checks until it is repaired.")]
    private static partial void LogStandingEconomyIssue(ILogger logger, string key, EconomyIssueKind kind, string detail);
    private readonly object _runtimeGate = new();
    private bool _disposed;
    private int _failNextEconomyAcknowledgementForTest;
    private int _failNextEconomyResolutionForTest;
    public DbAccessMetrics AccessMetrics { get; } = new();
    /// <summary>Role snapshots installed for logins; every committed role write invalidates its parts.</summary>
    public RoleSnapshots Snapshots { get; } = new();

    private readonly Diagnostics.ServerMetrics? _metrics;

    public AccountStore(IOptions<ServerOptions> options, Diagnostics.ServerMetrics? metrics = null, Game.GameLoop? loop = null,
        ILogger<AccountStore>? log = null, IHostApplicationLifetime? lifetime = null)
    {
        _metrics = metrics;
        if (metrics != null) metrics.DbAccess = AccessMetrics;
        _loop = loop;
        _log = log;
        _lifetime = lifetime;
        // A half-done restore may have moved the live file away; opening now would create an empty realm.
        DatabaseRestore.ThrowIfUnfinished(options.Value.DataDir);
        PrivateFiles.Directory(options.Value.DataDir);
        _databasePath = Path.Combine(options.Value.DataDir, "ro3emu.db");
        _escrowCatalog = new Lazy<EconomyCatalog>(() =>
        {
            if (options.Value.GameDataDir is { } configured) return EconomyCatalog.Load(configured);
            for (var parent = new DirectoryInfo(AppContext.BaseDirectory); parent is not null; parent = parent.Parent)
                if (File.Exists(Path.Combine(parent.FullName, "data", "config", "ItemConfig.json")))
                    return EconomyCatalog.Load(Path.Combine(parent.FullName, "data"));
            return EconomyCatalog.Load(options.Value.DataDir);
        });
        _economyCatalog = new(() => EconomyCatalog.Load(options.Value.GameDataDir ?? options.Value.DataDir));
        _connectionString = new SqliteConnectionStringBuilder { DataSource = _databasePath, Pooling = false }.ToString();
        bool closedCleanly = CleanShutdown.Consume(_databasePath);
        bool created = !File.Exists(_databasePath);
        using var db = OpenBootstrap();
        using (var wal = db.CreateCommand())
        {
            // A new realm returns the pages retention frees to the disk (ReceiptRetention's incremental vacuum); the mode
            // only takes before the first table, so an existing file keeps its own until `--vacuum` (DatabaseVacuum).
            if (created)
            {
                wal.CommandText = "PRAGMA auto_vacuum=INCREMENTAL;";
                wal.ExecuteNonQuery();
            }
            // WAL (persistent in the file): readers stop blocking the writer, and a commit is an append instead of a
            // rollback-journal round trip (2.9-3.1 ms -> 0.5-0.8 ms per write in the audit's benchmark). synchronous
            // stays FULL (the bundled SQLite default, asserted in the tests): commits survive an OS crash / power loss,
            // which the economy's commit-before-reply rule relies on.
            wal.CommandText = "PRAGMA journal_mode=WAL;";
            wal.ExecuteNonQuery();
        }
        // SQLite gives the WAL and shared-memory files the database file's mode, so they follow it.
        PrivateFiles.Files(_databasePath, _databasePath + "-wal", _databasePath + "-shm");
        if (options.Value.StartupIntegrityCheck && (!closedCleanly || options.Value.StartupIntegrityCheckAfterCleanShutdown))
            VerifyStartupIntegrity(db, options.Value.StartupFullIntegrityCheck);
        else if (closedCleanly && _log != null) LogStartupCheckSkipped(_log, _databasePath);
        AppliedMigrations = DatabaseMigrations.Migrate(db, _log);
        _rewardRealmId = RewardSourceReadPlan.ReadRealmId(db);
        _writer = new(() => new DbWriter(_connectionString, AccessMetrics, _metrics, _log,
            startup: new()
            {
                CacheMegabytes = Math.Clamp(options.Value.WriterCacheMegabytes, 8, 8192),
                TerminalFault = HandleWriterTerminalFault,
            })
        {
            RoleWritesCommitted = Snapshots.Committed, Caches = Caches, StandingIssue = ReportStandingEconomyIssue,
            CommitDelayMs = Math.Clamp(options.Value.Testing.WriterCommitDelayMs, 0, 1000),
        });
        _readers = new(() => new DbReadPool(_databasePath, AccessMetrics, _metrics, _log));
        _panelReaders = new(() => new DbReadPool(_databasePath, AccessMetrics, _metrics, _log, workerCount: 2, threadPrefix: "ro3-db-panel"));
    }

    private void VerifyStartupIntegrity(SqliteConnection db, bool full)
    {
        using var check = db.CreateCommand();
        check.CommandText = full ? "PRAGMA integrity_check(5)" : "PRAGMA quick_check(5)";
        using var reader = check.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(reader.GetString(0));
        if (rows is ["ok"]) return;
        string problem = string.Join("; ", rows);
        if (_log != null) LogStartupIntegrityFailed(_log, _databasePath, problem);
        throw new InvalidDataException($"Database startup integrity check failed: {problem}");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{DatabasePath} was closed cleanly and is unchanged: the startup integrity check is skipped")]
    private static partial void LogStartupCheckSkipped(ILogger logger, string databasePath);

    /// <summary>Set by a terminal writer fault: the close that follows is not clean (<see cref="CleanShutdown"/>).</summary>
    private volatile bool _writerFaulted;

    private void HandleWriterTerminalFault(Exception error)
    {
        _writerFaulted = true;
        if (_lifetime == null) return;
        if (_log != null) LogStoppingOnWriterFault(_log, error);
        _lifetime.StopApplication();
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "SQLite startup integrity check failed for {DatabasePath}: {Problem}")]
    private static partial void LogStartupIntegrityFailed(ILogger logger, string databasePath, string problem);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Stopping host after terminal database writer failure")]
    private static partial void LogStoppingOnWriterFault(ILogger logger, Exception exception);

    internal int AppliedMigrations { get; }
    // Schema-only databases may lack the singleton. Keep them openable but never invent a
    // replacement identity for a missing realm. Only a request for a reward key needs it.
    private readonly string? _rewardRealmId;
    internal string RewardRealmId => _rewardRealmId ?? throw new InvalidDataException("Missing reward realm");

    internal string DatabasePath => _databasePath;
    internal EconomyCatalog EconomyCatalog => _economyCatalog.Value;
    /// <summary>Instance-scoped test-only lost-ack seam; no runtime or network surface.</summary>
    internal void FailNextEconomyAcknowledgementForTest() =>
        Interlocked.Exchange(ref _failNextEconomyAcknowledgementForTest, 1);
    internal bool ConsumeEconomyAcknowledgementFaultForTest() =>
        Interlocked.Exchange(ref _failNextEconomyAcknowledgementForTest, 0) != 0;
    internal void FailNextEconomyResolutionForTest() =>
        Interlocked.Exchange(ref _failNextEconomyResolutionForTest, 1);
    internal bool ConsumeEconomyResolutionFaultForTest() =>
        Interlocked.Exchange(ref _failNextEconomyResolutionForTest, 0) != 0;
    internal RoleItemPlanBuilder NewTransaction() => new(this);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string[]> _fieldGainsDirty = new();
    /// <summary>A role with field kills in memory and the role parts (besides inventory and progress) they touched; null
    /// when they are written.</summary>
    internal void FieldGainsDirty(long role, IEnumerable<string>? parts)
    {
        if (parts != null) _fieldGainsDirty[role] = [.. parts];
        else _fieldGainsDirty.TryRemove(role, out _);
    }

    /// <summary>Stage C3 fail-closed check: only a role's own field checkpoint writes its inventory or progress while
    /// deferred kills are in memory. Anything else reached SQL without the barrier and would lose or double them.</summary>
    private void RequireFieldGainsWritten(DbPlan plan)
    {
        if (_fieldGainsDirty.IsEmpty || plan is EconomyTransactionPlan { IsFieldCheckpoint: true }) return;
        foreach (var key in plan.RoleWrites)
            if (_fieldGainsDirty.TryGetValue(key.RoleId, out var parts) &&
                (key.Part is RevisionStore.Inventory or RevisionStore.Progress || parts.Contains(key.Part)))
                throw new InvalidOperationException($"{plan.Label} writes role {key.RoleId} before its field kills are written.");
    }

    private ItemGuidBlocks? _itemGuids;
    /// <summary>Stage C2: item guids the loop hands out before their rows are written (field-kill checkpoints).</summary>
    internal ItemGuidBlocks ItemGuids => LazyInitializer.EnsureInitialized(ref _itemGuids,
        // Straight to the writer: its continuation runs on the thread pool, never back on a loop permit that has ended.
        () => new(size => Writer.ExecuteAsync<long>(Prepare(new ItemGuidBlockPlan(size)))));

    /// <summary>Compatibility reads and online backup only. Runtime writes must enter DbWriter.</summary>
    internal SqliteConnection Open([System.Runtime.CompilerServices.CallerMemberName] string source = "read")
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        using var measurement = _metrics?.MeasureDatabaseOpen();
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = _databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        try
        {
            db.Open();
            Diagnostics.SqliteMetrics.Attach(db, _metrics);
            using var queryOnly = db.CreateCommand();
            queryOnly.CommandText = "PRAGMA query_only=ON";
            queryOnly.ExecuteNonQuery();
            DbWriteGuard.AttachRead(db, AccessMetrics, source);
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private SqliteConnection OpenBootstrap()
    {
        using var measurement = _metrics?.MeasureDatabaseOpen();
        var db = new SqliteConnection(new SqliteConnectionStringBuilder(_connectionString) { Pooling = false }.ToString());
        try
        {
            db.Open();
            Diagnostics.SqliteMetrics.Attach(db, _metrics);
            DbWriteGuard.AttachBootstrap(db, AccessMetrics);
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    /// <summary>Banned: the credential matched (or registered the name) but the account has an active ban. Unknown: no
    /// account has the name and the sign-in was told not to register it (ServerOptions.RefuseUnknownAccounts).</summary>
    public enum LoginResult { Ok, Registered, BadPassword, Banned, Unknown }

    internal bool OnLoop => _loop?.IsOnLoop == true || _metrics != null && ReferenceEquals(ServerMetrics.LoopOwner, _metrics);
    private DbWriter Writer { get { lock (_runtimeGate) { ObjectDisposedException.ThrowIf(_disposed, this); return _writer.Value; } } }
    /// <summary>Whether <paramref name="plan"/>'s own statements ran in a committed transaction (not a receipt replay).</summary>
    internal bool RanStatements(DbPlan plan) => Writer.RanStatements(plan);
    internal Action<string>? BeforeCommitForTest { get => Writer.BeforeCommitForTest; set => Writer.BeforeCommitForTest = value; }
    internal Action? BeforeGroupCommitForTest { get => Writer.BeforeGroupCommitForTest; set => Writer.BeforeGroupCommitForTest = value; }
    internal TimeSpan[] WriterCommitRetryDelaysForTest { get => Writer.CommitRetryDelays; set => Writer.CommitRetryDelays = value; }
    internal bool IsWriterFailed => _writer.IsValueCreated && _writer.Value.IsTerminalFailed;
    private DbReadPool Readers { get { lock (_runtimeGate) { ObjectDisposedException.ThrowIf(_disposed, this); return _readers.Value; } } }
    private DbReadPool PanelReaders { get { lock (_runtimeGate) { ObjectDisposedException.ThrowIf(_disposed, this); return _panelReaders.Value; } } }
    internal async Task<T> WriteAsync<T>(DbPlan plan)
    {
        plan = Prepare(plan);
        T result = await Writer.ExecuteAsync<T>(plan);
        RecordResolvedCommit(plan, result);
        return result;
    }
    /// <summary>The writer's background lane: durable upkeep that waits for an idle writer (<see cref="DbWriter.ExecuteInBackgroundAsync{T}"/>).</summary>
    internal async Task<T> WriteInBackgroundAsync<T>(DbPlan plan, Action<TimeSpan>? ran = null)
    {
        plan = Prepare(plan);
        T result = await Writer.ExecuteInBackgroundAsync<T>(plan, ran);
        RecordResolvedCommit(plan, result);
        return result;
    }
    /// <summary>Test barrier: a lazy write's capture is taken, its submission to the writer has not happened yet.</summary>
    internal Func<string, Task>? BeforeLazyWriteForTest { get; set; }
    /// <summary>The writer's lazy lane for a plan whose expectations the caller captured (for example, lazy position writes).</summary>
    internal async Task<T> WriteLazyAsync<T>(DbPlan plan)
    {
        if (BeforeLazyWriteForTest is { } beforeLazy) await beforeLazy(plan.Label);
        plan = Prepare(plan);
        T result = await Writer.ExecuteAsync<T>(plan, lazy: true);
        RecordResolvedCommit(plan, result);
        return result;
    }
    internal Func<string, Task>? BeforeOwnedCommitForTest { get; set; }
    internal Func<string, Task>? BeforeOwnedApplyForTest { get; set; }
    internal Action<string>? AfterWriterCommitForTest { set => Writer.AfterCommitForTest = value; }
    /// <summary>Converted owner families retain their full capability through receipt/apply.
    /// This does not enable async writes for legacy families.</summary>
    internal Task<T> WriteOwnedAsync<T>(DbPlan plan) => OnWorldWhenSharedAsync(plan, () => WriteOwnedCoreAsync<T>(plan));
    private async Task<T> WriteOwnedCoreAsync<T>(DbPlan plan)
    {
        plan = Prepare(plan);
        if (_loop?.IsOnLoop == true && _loop.Owners is { } owners)
        {
            var context = owners.Current ?? throw new InvalidOperationException("Async owner commit needs a reservation.");
            var keys = plan.EntityWrites.Concat(plan.EntityDeltaWrites).Distinct()
                .Select(key => Game.Ownership.ReservationKey.Entity(key.Kind, key.Id, key.Part));
            if (!owners.Reservations.Covers(context.Operation, keys) &&
                !owners.AuditUncovered($"{context.Origin} commits {plan.Label} with unreserved entities"))
                throw new InvalidOperationException("Async owner commit did not reserve every entity.");
        }
        if (BeforeOwnedCommitForTest is { } beforeCommit) await beforeCommit(plan.Label);
        T result;
        try { result = await Writer.ExecuteAsync<T>(plan); }
        catch (OwnerOutcomeUnknownException) { RequireOwnerRecovery(plan); throw; }
        try
        {
            if (BeforeOwnedApplyForTest is { } beforeApply) await beforeApply(plan.Label);
            RecordResolvedCommit(plan, result);
        }
        catch { RequireOwnerRecovery(plan); throw; }
        return result;
    }
    /// <summary>Family envelopes resolve their own retained receipt after an ambiguous writer ACK.</summary>
    internal Func<string, Task>? BeforeEconomyResolveForTest { get; set; }
    /// <summary>Resolve an escrow plan's retained typed result before owner Apply when the writer ACK is lost.</summary>
    internal Task<object?[]> WriteEscrowEconomyAsync(DbPlan plan, EscrowEconomyIntent intent, RoleItemPlan child) =>
        OnWorldWhenSharedAsync(plan, () => WriteEscrowEconomyCoreAsync(plan, intent, child));
    private async Task<object?[]> WriteEscrowEconomyCoreAsync(DbPlan plan, EscrowEconomyIntent intent, RoleItemPlan child)
    {
        plan = Prepare(plan);
        if (_loop?.IsOnLoop == true && _loop.Owners is { } owners)
        {
            var context = owners.Current ?? throw new InvalidOperationException("Async E03 commit needs a reservation.");
            var keys = plan.EntityWrites.Concat(plan.EntityDeltaWrites).Distinct()
                .Select(key => Game.Ownership.ReservationKey.Entity(key.Kind, key.Id, key.Part));
            if (!owners.Reservations.Covers(context.Operation, keys))
                throw new InvalidOperationException("Async E03 commit did not reserve every entity.");
        }
        if (BeforeOwnedCommitForTest is { } beforeCommit) await beforeCommit(plan.Label);
        object?[] result;
        try { result = await Writer.ExecuteAsync<object?[]>(plan); }
        catch (EconomyOperationConflictException) { throw; }
        // Not admitted: nothing was written, so this is a definite failure, never an unknown outcome to resolve.
        catch (DbQueueFullException) { throw; }
        catch (Exception original)
        {
            object?[]? resolved;
            try
            {
                if (ConsumeEconomyResolutionFaultForTest())
                    throw new IOException("Test-only E03 receipt resolution failure.");
                if (BeforeEconomyResolveForTest is { } beforeResolve) await beforeResolve(intent.OperationId);
                resolved = await ReadAsync<object?[]?>(new EscrowEconomyReceiptResolveReadPlan(intent, child));
            }
            catch (EconomyOperationConflictException) { throw; }
            catch (Exception readError)
            {
                RequireOwnerRecovery(plan, intent.OperationId);
                throw new EconomyOutcomeUnknownException(intent.OperationId, original, readError);
            }
            if (resolved is null) throw;
            result = resolved;
        }
        try
        {
            if (BeforeOwnedApplyForTest is { } beforeApply) await beforeApply(plan.Label);
            RecordResolvedCommit(plan, result);
        }
        catch { RequireOwnerRecovery(plan, intent.OperationId); throw; }
        return result;
    }
    internal Task<object?[]> WriteFamilyEconomyAsync(DbPlan plan, EconomyMutation mutation, int expectedIds,
        int expectedChildren, FieldCheckpointItemPlan? checkpointRows = null) =>
        OnWorldWhenSharedAsync(plan, () => WriteFamilyEconomyCoreAsync(plan, mutation, expectedIds, expectedChildren, checkpointRows));
    private async Task<object?[]> WriteFamilyEconomyCoreAsync(DbPlan plan, EconomyMutation mutation, int expectedIds,
        int expectedChildren, FieldCheckpointItemPlan? checkpointRows = null)
    {
        plan = Prepare(plan);
        if (_loop?.IsOnLoop == true && _loop.Owners is { } owners)
        {
            var context = owners.Current ?? throw new InvalidOperationException("Async family commit needs a reservation.");
            var keys = plan.EntityWrites.Concat(plan.EntityDeltaWrites).Distinct()
                .Select(key => Game.Ownership.ReservationKey.Entity(key.Kind, key.Id, key.Part));
            if (!owners.Reservations.Covers(context.Operation, keys) &&
                !owners.AuditUncovered($"{context.Origin} commits {plan.Label} with unreserved entities"))
                throw new InvalidOperationException("Async family commit did not reserve every entity.");
        }
        if (BeforeOwnedCommitForTest is { } beforeCommit) await beforeCommit(plan.Label);
        object?[] result;
        try { result = await Writer.ExecuteAsync<object?[]>(plan); }
        catch (EconomyOperationConflictException) { throw; }
        // Not admitted: nothing was written, so this is a definite failure, never an unknown outcome to resolve.
        catch (DbQueueFullException) { throw; }
        catch (Exception original)
        {
            object?[]? resolved;
            try
            {
                if (ConsumeEconomyResolutionFaultForTest())
                    throw new IOException("Test-only economy receipt resolution failure.");
                if (BeforeEconomyResolveForTest is { } beforeResolve)
                    await beforeResolve(mutation.OperationId);
                resolved = await ReadAsync<object?[]?>(new EconomyReceiptResolveReadPlan(mutation, expectedIds,
                    expectedChildren, checkpointRows));
            }
            catch (EconomyOperationConflictException) { throw; }
            catch (Exception readError)
            {
                RequireOwnerRecovery(plan, mutation.OperationId);
                throw new EconomyOutcomeUnknownException(mutation.OperationId, original, readError);
            }
            if (resolved is null) throw;
            result = resolved;
        }
        try
        {
            if (BeforeOwnedApplyForTest is { } beforeApply) await beforeApply(plan.Label);
            RecordResolvedCommit(plan, result);
        }
        catch { RequireOwnerRecovery(plan, mutation.OperationId); throw; }
        return result;
    }
    internal void RequireOwnerRecovery(DbPlan plan, string? operationId = null)
    {
        if (_loop?.IsOnLoop != true || _loop.Owners is not { } owners) return;
        foreach (long role in plan.RolePins)
            if (owners.Cached(role) is { } owner) owner.State = Game.Ownership.RoleOwnerState.RecoveryRequired;
        var keys = plan.RolePins.Select(role => Game.Ownership.ReservationKey.Role(role))
            .Concat(plan.EntityWrites.Concat(plan.EntityDeltaWrites).Select(key => Game.Ownership.ReservationKey.Entity(key.Kind, key.Id, key.Part)));
        owners.Reservations.Quarantine(operationId ?? plan.OperationId!, keys);
        _log?.LogError("Owner operation {Operation} quarantined its participants for recovery", operationId ?? plan.OperationId);
    }
    internal Task<T> ReadAsync<T>(DbReadPlan plan) => Readers.ExecuteAsync<T>(plan);
    /// <summary>Dedicated read pool for web panel queries so admin/analytics reads cannot starve gameplay reads.</summary>
    internal Task<T> ReadPanelAsync<T>(DbReadPlan plan) => PanelReaders.ExecuteAsync<T>(plan);
    /// <summary>Test/diagnostic observer of synchronous writes (plan label, on loop).</summary>
    internal Action<string, bool>? WriteSyncObserved { get; set; }
    internal Action<DbPlan, bool>? WriteSyncPlanObserved { get; set; }
    internal T WriteSync<T>(DbPlan plan)
    {
        WriteSyncObserved?.Invoke(plan.Label, OnLoop);
        WriteSyncPlanObserved?.Invoke(plan, OnLoop);
        plan = Prepare(plan);
        T result = Writer.ExecuteLegacySync<T>(plan, OnLoop);
        RecordResolvedCommit(plan, result);
        return result;
    }
    /// <summary>Keep the owners' committed vectors exact: a commit resolved on the loop is recorded; one resolved
    /// elsewhere (a test, an HTTP endpoint, a micro service thread) marks its roles, whose owner vectors are then not
    /// served until a SQL read resynchronizes them.</summary>
    internal void RecordResolvedCommit(DbPlan plan, object? result)
    {
        if (plan.IsReplay) return;
        if (_loop?.IsOnLoop == true && _loop.Owners is { } owners)
            foreach (var group in plan.MutatedRoleWrites(result).Distinct().GroupBy(key => key.RoleId))
                owners.RecordCommittedRole(plan.ExpectedRevisions![group.Key], group.Select(key => key.Part));
        else
            foreach (long role in plan.MutatedRoleWrites(result).Select(key => key.RoleId).Distinct())
                _unrecordedCommits.AddOrUpdate(role, 1, (_, count) => count + 1);
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, long> _unrecordedCommits = new();

    /// <summary>A role's expected vector for a plan - the owner's when it is exact, else SQL (which also
    /// resynchronizes an attached owner whose commits were made off the loop).</summary>
    internal RoleRevisionVector RoleVector(long role, bool sqlOnly = false)
    {
        if (!sqlOnly && OwnerVector(role) is { } cached) return cached;
        return ReadVector(role, overtaken: false);
    }
    /// <summary>The role's durable vector from SQL. An owner behind it is resynchronized: after off-loop commits
    /// (marked roles, attached or loading owners) or after an overtaken capture (<paramref name="overtaken"/>). The
    /// marks taken before the read are then cleared, so the owner vector is served again.</summary>
    private RoleRevisionVector ReadVector(long role, bool overtaken)
    {
        long marks = _unrecordedCommits.GetValueOrDefault(role);
        var read = ReadSync<RoleRevisionVector>(new RoleRevisionReadPlan(role));
        if ((overtaken || marks != 0) && _loop?.IsOnLoop == true && _loop.Owners?.Cached(role) is { } owner
            && (overtaken || owner.State is Game.Ownership.RoleOwnerState.Attached or Game.Ownership.RoleOwnerState.Loading)
            && owner.LifecycleEpoch == read.Epoch && !read.Deleted)
        {
            owner.Revisions = read.Parts;
            if (marks != 0) _unrecordedCommits.TryRemove(new KeyValuePair<long, long>(role, marks));
        }
        return read;
    }
    /// <summary>Compatibility path only: direct store methods capture and submit in one call.</summary>
    internal T WriteLegacySync<T>(DbPlan plan)
    {
        bool cached = CaptureLegacy(plan);
        try { return WriteSync<T>(plan); }
        catch (OwnerRevisionConflictException) when (cached ||
            plan is RoleIdentityWritePlan && plan.RoleWrites.Count == 1 &&
            plan.RoleWrites[0].Part == RevisionStore.Position &&
            plan.EntityWrites.Count == 0 && plan.EntityDeltaWrites.Count == 0)
        {
            // The position barrier's fresh SQL capture can be overtaken by an in-flight lazy write during
            // handover. Other fresh plans may contain mixed entity/role state and must keep their conflict.
            var initial = plan.ExpectedRevisions!;
            if (cached) VectorCacheRetries++;
            plan.ResetExpectations();
            CaptureLegacy(plan, fresh: true);
            foreach (var (role, vector) in initial)
                if (!plan.ExpectedRevisions!.TryGetValue(role, out var fresh) || fresh.Deleted ||
                    fresh.Epoch != vector.Epoch)
                    throw;
            return WriteSync<T>(plan);
        }
    }
    internal async Task<T> WriteLegacyAsync<T>(DbPlan plan)
    {
        if (!CaptureLegacy(plan)) return await WriteAsync<T>(plan);
        try { return await WriteAsync<T>(plan); }
        catch (OwnerRevisionConflictException)
        {
            VectorCacheRetries++;
            plan.ResetExpectations();
            CaptureLegacy(plan, fresh: true);
            return await WriteAsync<T>(plan);
        }
    }
    internal long VectorCacheHits, VectorCacheRetries;

    /// <summary>
    /// An attached role's committed vector from its owner, or null (then read it from SQL). A legacy write of
    /// an attached role captures its expected vector here instead of a synchronous SQL read on the loop. The owner
    /// records every commit made on the loop; should the cache ever be behind, the writer refuses the capture and
    /// the legacy write recaptures from SQL and retries once, which is exactly the old read-then-write behaviour
    /// (<see cref="WriteLegacySync"/> also checks the epoch; <see cref="WriteLegacyAsync"/> does not).
    /// </summary>
    private RoleRevisionVector? OwnerVector(long role)
    {
        if (_loop?.IsOnLoop != true || _loop.Owners?.Cached(role) is not { } owner) return null;
        if (_unrecordedCommits.ContainsKey(role)) return null;
        if (owner.State is not (Game.Ownership.RoleOwnerState.Attached or Game.Ownership.RoleOwnerState.Loading)
            || owner.Revisions.Count == 0) return null;
        VectorCacheHits++;
        return new RoleRevisionVector(role, owner.LifecycleEpoch, false, owner.Revisions);
    }

    /// <summary>Returns true when any role vector came from the owner cache.</summary>
    private bool CaptureLegacy(DbPlan plan, bool fresh = false)
    {
        plan.ResolveRoleWrites(this);
        FlushStagedFor(plan);
        bool cached = false;
        if (plan.RolePins.Count != 0)
            plan.Expect([.. plan.RolePins.Distinct().Select(role =>
            {
                if (!fresh && OwnerVector(role) is { } vector) { cached = true; return vector; }
                return ReadVector(role, overtaken: fresh);
            })]);
        if (plan.EntityWrites.Count != 0)
            plan.ExpectEntities([.. plan.EntityWrites.Distinct().Select(key => ReadSync<OwnerRevisionValue>(new OwnerRevisionReadPlan(key)))]);
        return cached;
    }
    /// <summary>
    /// Stage E1: a shared entity's revisions are the world loop's. An owned commit from a map loop (a player's bag
    /// exchange that also pays a guild, an auction or a caravan) checks, writes and records on the world's loop, under
    /// the keys its operation holds; the player's own publication afterwards stays on the caller's loop.
    /// </summary>
    private Task<T> OnWorldWhenSharedAsync<T>(DbPlan plan, Func<Task<T>> write)
    {
        if (_loop?.IsOnLoop != true || _loop.Shards is not { Enabled: true } shards || shards.Current == Game.LoopShards.World
            || !WritesShared(plan)) return write();
        return shards.RunOnWorldAsync(write);
    }
    private static bool WritesShared(DbPlan plan)
    {
        var owned = plan.RoleEntityWrites;
        return plan.EntityDeltaWrites.Count != 0 || plan.EntityWrites.Any(key => !owned.Any(item => item.Key == key));
    }

    private DbPlan Prepare(DbPlan plan)
    {
        plan.ResolveRoleWrites(this);
        RequireFieldGainsWritten(plan);
        FlushStagedFor(plan);
        ObserveBotWrite(plan);
        var roles = plan.RolePins.Concat(plan.RoleWrites.Select(key => key.RoleId)).Distinct().ToArray();
        if (roles.Length != 0 && plan.ExpectedRevisions is null)
            throw new InvalidOperationException($"Role-writing plan {plan.Label} has no captured lifecycle vector.");
        foreach (long role in roles)
            if (!plan.ExpectedRevisions!.ContainsKey(role))
                throw new InvalidOperationException($"Missing captured role {role} for {plan.Label}.");
        var entities = plan.EntityWrites.Distinct().ToArray();
        if (entities.Length != 0 && plan.ExpectedEntities is null)
            throw new InvalidOperationException($"Entity-writing plan {plan.Label} has no captured revision vector.");
        foreach (var key in entities)
            if (!plan.ExpectedEntities!.ContainsKey(key))
                throw new InvalidOperationException($"Missing captured entity {key} for {plan.Label}.");
        if (_loop?.IsOnLoop == true && _loop.Shards is { } shards)
        {
            // Stage E1 accounting: a shared entity's write belongs to the world loop, a role's (and an entity of one
            // role's, DbPlan.RoleEntityWrites) to its session's loop.
            var owned = plan.RoleEntityWrites;
            if (WritesShared(plan)) shards.TouchWorld("db-entity");
            foreach (long role in roles.Concat(owned.Select(item => item.Role)).Distinct())
                shards.ReserveRole(role, "db-role");
        }
        if (_loop?.IsOnLoop == true && _loop.Owners?.Current is { } context)
        {
            if (context.RuntimeOnly && (plan.RoleWrites.Count != 0 || plan.EntityWrites.Count != 0 || plan.EntityDeltaWrites.Count != 0)
                && !_loop.Owners!.AuditUncovered($"{context.Origin} runtime writes {plan.Label}"))
                throw new InvalidOperationException($"Runtime intent cannot authorize persistence mutation in {plan.Label}.");
            var coveredByPart = plan.RoleWrites.Select(key => key.RoleId).ToHashSet();
            foreach (var key in plan.RoleWrites.Distinct()) context.AssertPart(key.RoleId, key.Part);
            foreach (long role in roles)
            {
                if (!coveredByPart.Contains(role)) context.AssertRole(role);
                if (context.ExpectedRoleEpoch(role) is long epoch && plan.ExpectedRevisions![role].Epoch != epoch)
                    throw new RolePlanConflictException();
                context.Pin(_loop.Owners!.Get(role));
            }
        }
        return plan;
    }
    /// <summary>Test/diagnostic observer of synchronous reads (plan label, on loop).</summary>
    internal Action<string, bool>? ReadSyncObserved { get; set; }
    internal T ReadSync<T>(DbReadPlan plan)
    {
        ReadSyncObserved?.Invoke(plan.Label, OnLoop);
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try { return Readers.ExecuteLegacySync<T>(plan); }
        finally { AccessMetrics.LegacyWait(started, OnLoop, label: plan.WaitLabel); }
    }

    /// <summary>True when the account exists and the password matches (no registration, unlike Login).</summary>
    public bool Verify(string name, string password)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try { return VerifyAsync(name, password).GetAwaiter().GetResult(); }
        finally { AccessMetrics.LegacyWait(started, OnLoop, label: "account/verify"); }
    }
    public async Task<bool> VerifyAsync(string name, string password) => await VerifiedAccountAsync(name, password).ConfigureAwait(false) != null;

    /// <summary>The account's stored name when the password matches and the account is not banned, else null.</summary>
    public async Task<string?> VerifiedAccountAsync(string name, string password)
    {
        var credentials = await ReadAsync<AccountCredentials?>(new AccountCredentialsRead(name)).ConfigureAwait(false);
        return credentials != null && await MatchesAsync(password, credentials).ConfigureAwait(false)
            ? await UnlessBannedAsync(credentials.Name, "password").ConfigureAwait(false) : null;
    }

    public LoginResult Login(string name, string password)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try { return LoginAsync(name, password).GetAwaiter().GetResult(); }
        finally { AccessMetrics.LegacyWait(started, OnLoop, label: "account/login"); }
    }
    public async Task<LoginResult> LoginAsync(string name, string password) => (await SignInAsync(name, password).ConfigureAwait(false)).Result;

    /// <summary>
    /// Login or first-time registration. <see cref="SignIn.Account"/> is the account's stored name, which can differ
    /// from <paramref name="name"/> in letter case; tokens and sessions must carry it, never the typed spelling. The ban
    /// is checked only once the password matched, so a wrong password answers the same whether or not the account is
    /// banned; a name that has no account but a ban row is refused before it is registered. With
    /// <paramref name="register"/> false a name that has no account is answered Unknown and nothing is written.
    /// </summary>
    public async Task<SignIn> SignInAsync(string name, string password, bool register = true)
    {
        var signIn = await CheckOrRegisterAsync(name, password, register).ConfigureAwait(false);
        if (signIn.Result is LoginResult.BadPassword or LoginResult.Banned or LoginResult.Unknown) return signIn;
        return await UnlessBannedAsync(signIn.Account, "sign-in").ConfigureAwait(false) == null
            ? signIn with { Result = LoginResult.Banned } : signIn;
    }

    private async Task<SignIn> CheckOrRegisterAsync(string name, string password, bool register)
    {
        var existing = await ReadAsync<AccountCredentials?>(new AccountCredentialsRead(name)).ConfigureAwait(false);
        if (existing != null) return await Check(existing).ConfigureAwait(false);
        if (!register) return new(LoginResult.Unknown, name);
        switch (await TryRegisterAsync(name, password).ConfigureAwait(false))
        {
            case Registration.Banned: return new(LoginResult.Banned, name);
            case Registration.Created: return new(LoginResult.Registered, name);
        }
        // A concurrent registration won the unique-name constraint; compare against its committed credentials.
        existing = await ReadAsync<AccountCredentials?>(new AccountCredentialsRead(name)).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Account registration collision did not leave a visible account.");
        return await Check(existing).ConfigureAwait(false);

        async Task<SignIn> Check(AccountCredentials credentials) =>
            new(await MatchesAsync(password, credentials).ConfigureAwait(false) ? LoginResult.Ok : LoginResult.BadPassword, credentials.Name);
    }

    public readonly record struct SignIn(LoginResult Result, string Account);

    public enum Registration { Created, Taken, Banned }

    /// <summary>
    /// Creates the account the game's first login would create for this name and password (the panel's sign-up):
    /// the same row, the same hash, the same ban check. Taken when the name exists in any letter case.
    /// </summary>
    public async Task<Registration> RegisterAsync(string name, string password) =>
        await ReadAsync<AccountCredentials?>(new AccountCredentialsRead(name)).ConfigureAwait(false) != null
            ? Registration.Taken : await TryRegisterAsync(name, password).ConfigureAwait(false);

    private async Task<Registration> TryRegisterAsync(string name, string password)
    {
        // A ban outlives its account (deleting an account keeps its ban row), so a banned name is refused before it is
        // registered again.
        if (await UnlessBannedForRegistrationAsync(name).ConfigureAwait(false) == null) return Registration.Banned;
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hash = await Task.Run(() => AccountHash.Hash(password, salt)).ConfigureAwait(false);
        return await WriteAsync<bool>(new AccountRegisterPlan(name, hash, salt, DateTime.UtcNow.ToString("O"))).ConfigureAwait(false)
            ? Registration.Created : Registration.Taken;
    }

    /// <summary>
    /// Sets <paramref name="replacement"/> as the password once <paramref name="current"/> matched (a banned account cannot),
    /// and drops the account's login tokens, so a client still holding one signs in again with the new password.
    /// </summary>
    public async Task<bool> ChangePasswordAsync(string name, string current, string replacement)
    {
        if (await VerifiedAccountAsync(name, current).ConfigureAwait(false) is not { } account) return false;
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hash = await Task.Run(() => AccountHash.Hash(replacement, salt)).ConfigureAwait(false);
        return await WriteAsync<bool>(new AccountPasswordPlan(account, hash, salt)).ConfigureAwait(false);
    }
    private static Task<bool> MatchesAsync(string password, AccountCredentials existing)
        => Task.Run(() => CryptographicOperations.FixedTimeEquals(existing.Hash, AccountHash.Hash(password, existing.Salt)));

    /// <summary>
    /// The spelling each account last typed at /sdk/login. The client keeps that spelling and only asks for its GM button
    /// when the role's account equals it, case-sensitively (Lua LC_DAL_GM [GMPanelCapability] identity check); everything
    /// server-side keeps the stored name. In memory: after a restart the stored name is sent until the next login.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _typedNames = new(StringComparer.OrdinalIgnoreCase);

    public void RecordTypedName(string account, string typed) => _typedNames[account] = typed;

    /// <summary>The account name to show the client: its typed spelling when it is the same name, else the stored one.</summary>
    public string ClientAccount(string account) =>
        _typedNames.TryGetValue(account, out var typed) && string.Equals(typed, account, StringComparison.OrdinalIgnoreCase) ? typed : account;

    /// <summary>Token returned by /sdk/login, presented as the verifySdk ticket.</summary>
    public string IssueSdkToken(string account) => IssueToken("sdk", account, 24);
    public Task<string> IssueSdkTokenAsync(string account) => IssueTokenAsync("sdk", account, 24);

    public string? ResolveSdkToken(string? token) => ResolveToken("sdk", token);
    public Task<string?> ResolveSdkTokenAsync(string? token) => ResolveTokenAsync("sdk", token);

    /// <summary>Sign of the engine token (MixedLoginToken) handed out by LoginService.verifySdk.</summary>
    public string IssueEngineSign(string account) => IssueToken("engine", account, 16);
    public Task<string> IssueEngineSignAsync(string account) => IssueTokenAsync("engine", account, 16);

    public string? ResolveEngineSign(string? sign) => ResolveToken("engine", sign);
    public Task<string?> ResolveEngineSignAsync(string? sign) => ResolveTokenAsync("engine", sign);

    /// <summary>
    /// Tokens live in the database so a server restart does not invalidate sessions of running clients
    /// (they reconnect with the token they already hold). Valid for a day.
    /// </summary>
    private string IssueToken(string kind, string account, int bytes)
    {
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(bytes));
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return WriteSync<string>(new AccountTokenPlan(kind, account, token, now, now + 86400));
    }
    private Task<string> IssueTokenAsync(string kind, string account, int bytes)
    {
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(bytes));
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return WriteAsync<string>(new AccountTokenPlan(kind, account, token, now, now + 86400));
    }

    /// <summary>The token's account, or null when the token is unknown or expired or the account is banned.</summary>
    private string? ResolveToken(string kind, string? token)
        => string.IsNullOrEmpty(token) ? null
            : UnlessBanned(ReadSync<string?>(new AccountTokenRead(kind, token, DateTimeOffset.UtcNow.ToUnixTimeSeconds())), kind + " token");
    private async Task<string?> ResolveTokenAsync(string kind, string? token)
        => string.IsNullOrEmpty(token) ? null
            : await UnlessBannedAsync(await ReadAsync<string?>(new AccountTokenRead(kind, token, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                .ConfigureAwait(false), kind + " token").ConfigureAwait(false);

    public void Dispose()
    {
        void StopWorkers()
        {
            lock (_runtimeGate)
            {
                if (_disposed) return;
                _disposed = true;
                // Readers first: SQLite copies the WAL into the file and removes it only when the last connection closes and
                // that one may write, so the writer closes last (CleanShutdown wants no WAL left).
                try
                {
                    try { if (_readers.IsValueCreated) _readers.Value.Dispose(); }
                    finally { if (_panelReaders.IsValueCreated) _panelReaders.Value.Dispose(); }
                }
                finally { if (_writer.IsValueCreated) _writer.Value.Dispose(); }
                // Reached only when no worker threw; a worker that outlived its stop timeout may still write, so no marker then.
                if (!_writerFaulted && PersistenceWorkersExited.IsCompletedSuccessfully) CleanShutdown.Write(_databasePath);
            }
        }
        if (_loop?.IsWorkerActive == true)
        {
            var debt = _loop.DrainStatus;
            _log?.LogWarning("Database worker shutdown deferred until game loop exits: phase={Phase}, outstanding={Outstanding}, queued={Queued}",
                debt.Phase, debt.Outstanding, debt.Queued);
            _ = _loop.WorkerExited.ContinueWith(_ => StopWorkers(), TaskScheduler.Default);
        }
        else StopWorkers();
    }

    internal Task PersistenceWorkersExited
    {
        get
        {
            lock (_runtimeGate)
                return Task.WhenAll(_writer.IsValueCreated ? _writer.Value.WorkerExited : Task.CompletedTask,
                    _readers.IsValueCreated ? _readers.Value.WorkersExited : Task.CompletedTask,
                    _panelReaders.IsValueCreated ? _panelReaders.Value.WorkersExited : Task.CompletedTask);
        }
    }
}
