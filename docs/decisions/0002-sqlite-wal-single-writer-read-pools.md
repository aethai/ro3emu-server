# ADR 0002: SQLite WAL, Single Writer, and Isolated Read Pools

- **Status:** Accepted

## Context

RO3Emu targets single-realm self-hosted deployments where zero-dependency setup (one database file, easy backups/restores) is essential. Under concurrent login storms and active gameplay, ad-hoc SQLite connections suffered from write lock contention, high fsync latency per commit, and web panel analytics queries competing with gameplay reads. Furthermore, silent corruption or disk-full errors during `COMMIT` could leave the server running in an inconsistent state. Later, upkeep on large aged databases (retention over millions of ledger rows) held the single writer long enough to stall gameplay.

## Decision

1. Open `ro3emu.db` in WAL mode with `PRAGMA synchronous=FULL` and enforce single-process ownership via `RealmLock` plus `DatabaseRestore.ThrowIfUnfinished`.
2. Funnel every runtime write through one dedicated `DbWriter` thread (`ro3-db-writer`) with three bounded queues: durable, lazy (saved later, takes turns with durable work once it has waited 2 s) and background (upkeep: runs only when the writer is otherwise idle or after 10 s, and always commits alone). Durable and lazy jobs share savepoint-isolated group commits (64 jobs or 25 ms). `DbWriteGuard`'s SQLite authorizer limits what the writer may touch.
3. Serve reads through bounded read-only pools (`PRAGMA query_only=ON`): a 4-worker gameplay pool (`AccountStore.ReadAsync`) and an isolated 2-worker web panel pool (`AccountStore.ReadPanelAsync`).
4. Manage schema changes exclusively through transactional `PRAGMA user_version` migrations (`DatabaseMigrations`). Verify integrity at startup (`PRAGMA quick_check(5)`, or `integrity_check(5)` with `StartupFullIntegrityCheck`) unless the previous close was clean and the file is unchanged (`CleanShutdown` marker). Retry `SQLITE_BUSY`/`SQLITE_LOCKED` at `COMMIT` with bounded backoff, and treat any other failed commit or group-level storage error as a terminal fault that stops the host (`IHostApplicationLifetime.StopApplication()`).

## Consequences

- Operations stay simple (single SQLite file, online WAL backups, verified restores) while sustaining high write throughput via group commit.
- Heavy admin/analytics queries in the web panel cannot starve gameplay login or market reads, and retention cannot hold game writes back for more than one small batch.
- Storage failures fail fast and cleanly rather than acknowledging uncommitted gameplay progress.
- A clean restart of a big database skips a startup check that would otherwise take minutes.
