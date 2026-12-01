# Architecture

How the server is built: the projects, the path of a message from the client to the database, the threads, and what
the database promises. It is written for someone reading the code without a game client; everything here can be built
and tested from `Ro3Emu.NoClient.slnf`:

```bash
dotnet build Ro3Emu.NoClient.slnf
dotnet test tests/Ro3Emu.Tests -c Release --filter "Category!=Slow"
```

The architecture decision records in [`decisions/`](decisions/) explain why the main choices were made.

## 1. Projects

`Ro3Emu.NoClient.slnf` holds every project except the four that need a game client or Windows desktop: the client
DLLs `Ro3Emu.ClientHooks` and `Ro3Emu.Loc`, the `Ro3Emu.ClientTools` CLI that builds them, and `Ro3Emu.Launcher`
(WPF; CI builds it on Windows).

| Project | Role |
|---|---|
| `src/Ro3Emu.Server` | The server: HTTP, micro gate, game gate, the game loop and gameplay services, SQLite persistence and the economy ledger, the voice relay, metrics, in-process bots and the self-updater. |
| `src/Ro3Emu.Server.Generators` | Source generator for the typed config views (`[ConfigTable]`, `[ConfigConstants]`). |
| `src/Ro3Emu.Panel` | The web panel for players and admins, on its own port (5381). |
| `src/Ro3Emu.Setup.Core` / `src/Ro3Emu.Setup` | `RO3Emu.exe`: finds or installs the client, exports its data, runs the server, patches the client. |
| `src/Ro3Emu.ClientPatching` | Client binary, URL and Lua patching shared by `Setup.Core` and `ClientTools`. |
| `src/Ro3Emu.DataExport` | Export of the client's data: its Lua config tables run in Lua 5.4, assets, nav meshes, localization. |
| `src/Ro3Emu.Launcher` | `Ro3EmuLauncher.exe` (WPF + WebView2). Without a `launcher.json` it is RO3Emu's own window over the Setup flows, with updates and news from GitHub releases; with one it is an operator's launcher for their own server and patch repository. |
| `src/Ro3Emu.Patcher` | The launcher's content-addressed update engine (FastCDC chunks, signed channels). |
| `src/Ro3Emu.ClientTools` | CLI: `play`, `patch`, `restore` for a client, and patch-repository releases. |
| `src/Ro3Emu.ClientHooks` / `src/Ro3Emu.Loc` | Code injected into the client: Lua patches, party voice, the English text layer. |
| `src/Ro3Emu.Bot` / `Ro3Emu.BotCli` / `Ro3Emu.LoadTest` | A scripted client speaking the real protocol, and the S1-S10 load scenarios built on it. |

### Inside `src/Ro3Emu.Server`

- `Data/`: the exported config tables, their generated typed views (`Data/Config/Tables`) and the startup check of the
  export. No reference to `Game`.
- `Net/`: Phonest framing, RC4 and zlib (`StreamConvertor`), the TCP listener (`GateListener`) and the per-connection
  channel (`PhonestChannel`). No reference to `Game`.
- `Maps/`: scenes, spawns from the scene editor, navigation grids, AOI (`World`, `MapInstance`, `WorldUnit`).
- `Accounts/`, `Accounts/Persistence/`: the SQLite database: `AccountStore`, `DbWriter`, the read pools, `DbPlan`s,
  migrations, retention, backups, restore.
- `Economy/`: the economy's write-side contracts (mutations, envelopes, escrow intents) and the ledger readers that
  verify it (`EconomyLedgerReader`, `EconomySnapshotReader`). The single write path, `EconomyLedgerWrite`, is in
  `Accounts/Persistence`.
- `Http/`: SDK login and the server list, operator endpoints (`/ro3emu/gm`), gift codes, the panel backends.
- `Diagnostics/`: metrics (`/ro3emu/metrics`, `/routes`, `/persistence`), the loop profile log.
- `Micro/`: the micro gate's services: login, cluster and name selection, friends, ranks, user data, platform proxy
  (`MicroServiceRouter`, one `IMicroService` each).
- `Voice/`: the party voice relay and its tickets. `Updates/`: the server's self-update from GitHub releases.
- `Reconstructed/`: content the client does not ship, rebuilt as JSON (scripted scenes and the like).
- `Protos/`: the client's protobuf messages (`phonest`, `romsg`).
- `Composition/`: DI registration per feature (`CoreComposition`, `CharacterComposition`, `CombatComposition`,
  `ActivitiesComposition`, `GuildComposition`, `MarketComposition`, `DungeonComposition`, `TerritoryComposition`,
  `SocialComposition`, `PanelComposition`, `BotComposition`), called from `ServerHost.cs`.
- `Game/`: gameplay, in 14 folders. Ten keep `namespace Ro3Emu.Server.Game;`, because persisted receipts store full
  type names:
  - `Core`: `GameLoop`, `GameMessageHandler`, `GameGateServer`, `GameSession`, `SessionRegistry`, `RoleSystems`,
    `RoleLifecycle`, `AsyncHook`, `GameCalendar`, scenes and world services, GM commands.
  - `Character`, `Combat`, `Activities`, `Dungeon`, `Guild`, `Market`, `Social`, `Territory`: the game systems. A
    service sits with the system that owns it, so a few are not where their name suggests (`MailService` is in
    `Social`, `TowerService` in `Dungeon`, `GatheringService` in `Character`, the `IDungeonMode` implementations in
    `Guild`).
  - `Messages`: the `IMessageModule`s that map message ids to handlers.
  - Four newer folders have their own namespaces: `Messaging` (`MessageRoutes`, admission, session stages),
    `Ownership` (`OwnerRegistry`, `ReservationCoordinator`), `Persistence` (lazily saved role parts) and `Bots`
    (in-process bots).

`CodeShapeTests.CoreLayersRespectGameBoundaries` keeps `Data` and `Net` at zero references to `Game` and holds
`Accounts`, `Maps` and `Economy` at their current counts.

## 2. Message pipeline

1. **SDK login (HTTP, port 5380).** `/sdk/login` checks or registers the account (PBKDF2, off the loop), refuses a
   banned one and issues an SDK token. The server list (`/serverlist/...`) gives the client the micro gate and game
   gate addresses.
2. **Micro gate (port 20000).** The client logs in with the SDK ticket (`LoginService`), picks a server and gets an
   engine token (`MixedLoginToken`). Micro services run off the loop (`MicroAdmission.SelfManaged`) or on it under an
   account or realm reservation (`Account`, `Realm`; `Realm` is the default).
3. **Game gate (port 33100).** `GameGateServer` creates a `GameSession` when the connection is accepted. The session
   signs in when the client's connect message carries a valid engine token (`AccountStore.ResolveEngineSign`). Framing,
   RC4 and zlib run on the connection's task (`PhonestChannel`).
4. **Onto the loop.** The connection task parses the outer message and awaits `loop.InvokeAsync` for the whole handler,
   reservation waits and database commit included, before it reads the next frame. A connection has one message in
   flight; the loop interleaves connections at their `await`s.
5. **`GameMessageHandler.HandleAsync`**, in order:
   - the **stage** check: each id is allowed from `SessionStage.Connected`, `RoleScreen` or `World`
     (`MessageRoutes.AllowFrom`); anything else is dropped;
   - the per-session **rate** budget;
   - **admission** (`MessageRoutes.Admit`): the route's `RouteAdmission` picks the reservation it runs under.
     `Economic` routes reserve for themselves, `Runtime` ones hold no keys, and the rest run under the session's
     `Account` or `Role` keys. A route that declares nothing gets the `Realm` key, which excludes everything else
     while it runs. `Snapshots/dispatcher-admission.txt` pins the table;
   - **dispatch** (`MessageRoutes.DispatchAsync`): interceptors, then the route. Typed `Map<TReq>` routes parse their
     payload here, inside the reservation.
6. **Between systems.**
   - Role load, login, move, leave and the reservation keys of login and leave run in a fixed order through
     `IRoleLifecycle` (`Snapshots/role-lifecycle-order.txt`). Scene loads use `SceneService`'s hooks.
   - Events between services (kills, damage, scene loaded, item changes) go through `AsyncHook<T>`, with explicit
     order and names (`Snapshots/hook-order.txt`). A hook isolates its subscribers' errors only when it is created
     with `isolateErrors`.
   - Combat modes (PvP, events) are `ICombatRule`s composed through DI.

## 3. Threads and the game loop

### One loop thread

`GameLoop` runs all gameplay on one thread, `game-loop`. Work reaches it through `Post`, `InvokeAsync` and
`Schedule`, and a `SynchronizationContext` brings every `await` continuation back to it. Each pass runs a tick when
one is due (every 50 ms, `TickInterval`), then one queued item. Missed ticks are skipped, not caught up.

A tick:

1. starts due timers, at most 64 or 10 ms (`TimerBudgetMs`);
2. pulses the reservation coordinator;
3. ticks every `IGameTicker` in registration order (`GameLoopTickers` in `CoreComposition`, then each `MapInstance` as
   it is first used, the AOI rebalancer and the bots);
4. scans for stuck work.

New work is admitted with a `WorkPermit`, at most 4096 ordinary and 4096 cleanup permits (`TryAdmit`). Continuations
of an open permit are always admitted; one that arrives after its permit closed runs as an "orphan" and is logged.

### Reservations on the one thread

One thread does not mean no coordination: handlers interleave at every `await`, so two requests can be half way
through the same role. `OwnerRegistry` and `ReservationCoordinator` give each operation an all-or-none set of
`ReservationKey`s: `Role` or a role part, `RoleLifecycle`, `AccountAttachment`, `Entity` (shared or exclusive), or
`Realm`, which overlaps every key. An operation waits until its whole set is free. A `Realm` request that has waited
250 ms holds back younger keyed requests so it cannot starve; if nothing is released for 2 s it gives up that priority
and logs "Realm priority stood aside".

Tickers run in a keyless runtime scope (`GameLoop.TickOwned`), where a durable write throws; `Deadlines` and the eight
world event families (Festival, Mvp, Training, PronteraDefense, TimedEvent, TimedBattle, TerritoryWars,
TerritoryEscort) tick bare. Delayed work picks its scope: `PostOwned` (role keys, cancelled by a role switch),
`PostRuntime`/`ScheduleRuntime` (no keys) or `PostLegacy`/`ScheduleLegacy` (`Realm`).

There are also a few async gates: per-map AOI dispatch (`SceneDispatch.Gate`; a scene change takes both maps' gates in
order), `GameSession.TaskLock`/`StateLock` and `WorldUnit.PresentationGate`.

### Maps

`MapInstance.Tick` skips a map with no players whose units all rest and ticks it once a second
(`RestingTickEvery = 20`); on a map with players, unseen resting monsters tick once a second. A dormant monster (no
viewers, not moving, fighting, returning or slowed) only advances its roam clock, and aggressive monsters look around
every fourth tick. A view holds at most the client's limit of players, nearest first. Once a second the rebalancer
visits every full view (spread over the 20 ticks) and swaps its farthest players for nearer ones, 10 at most per pass.

### Time

Game time comes from the injected `TimeProvider` and `GameCalendar` (resets, server days, time zones); CI keeps
`DateTime.Now`, `Environment.TickCount` and ad-hoc reset offsets out of `Game/`. `GameLoop.Now` is monotonic.
`GameLoop.NowMs` is wall-clock UTC milliseconds, read without a lock under the system clock and anchored to loop time
under a test clock. Tests drive a `FakeTimeProvider` through `GameLoop.AdvanceAsync`, which steps in 50 ms ticks.
The loop's own budgets, the watchdog, the shutdown drain and realm priority use real time.

### Other threads

- **Network:** one read task and one write task per connection. Outbound messages are serialized by the caller; deflate
  and RC4 run on the writer task, so a send never blocks the loop.
- **Database:** the writer thread `ro3-db-writer`, 4 gameplay readers `ro3-db-read-N` and 2 panel readers
  `ro3-db-panel-N` (section 4).
- **Background services:** `DatabaseBackup`, `ReceiptRetention`, `CheatMonitor` and `PrivateChatStore` run off the
  loop.
- **Bots:** `BotDirector` logs in-process bots in from a pool task in batches of 20, through the normal handlers.
  `BotBrain` is one ticker with a 2 ms budget per tick, and its path searches run on the thread pool (16 at most).
  Bots are off by default (`SoloWorld:Bots`, up to 5000), sleep on maps without a real player and save nothing.
- **Off-loop readers:** `SessionRegistry` keeps a copy-on-write snapshot so the panel and metrics can list sessions.

### Loop health

Every queued item, timer and ticker is timed under a work name (the async method it resumes). Items of 10 ms or more
count as slow; a queue over 200 items logs what it holds, at most every 5 s. Admitted work older than 30 s is logged
once as "Game loop work stuck" with the reservations held. `LoopProfileLog` writes a profile every
`LoopProfileLogMinutes` (10 by default; 0 turns it off). Synchronous database calls made on the loop are counted as
loop waits (`DbAccessMetrics.LoopWaits`), per call site.

### Shutdown

Hosted services stop in reverse order: bots, reconnects, then `GameLoopQuiesceService` closes admission and starts the
drain, then the gates log everyone out and the loop drains. Logouts and drain share `ShutdownDrainSeconds` (120 by
default), with 5 s more for the loop; the host's shutdown timeout is that budget plus 30 s.

## 4. Persistence

### The database

`ro3emu.db` is one SQLite file in WAL mode; new files use `auto_vacuum=INCREMENTAL`. `RealmLock` lets one process own
it, and `DatabaseRestore.ThrowIfUnfinished` refuses to open it during a half-done restore.

At startup `AccountStore` runs `PRAGMA quick_check(5)` (`integrity_check(5)` with `StartupFullIntegrityCheck`),
unless the last close was clean: `CleanShutdown` leaves a marker with the file's length, time and hash, and a matching
file with an empty WAL skips the check (`StartupIntegrityCheckAfterCleanShutdown` forces it; `StartupIntegrityCheck`
turns it off). `DatabaseMigrations` then applies the `user_version` migrations (8 so far), one transaction each, and
refuses a database from a newer version.

### The writer

`DbWriter` owns the only write connection, on thread `ro3-db-writer`: `synchronous=FULL` (`RO3EMU_DB_SYNCHRONOUS=NORMAL`
is for load tests), `cache_size` from `WriterCacheMegabytes` (256 MB), `temp_store=MEMORY`, and `DbWriteGuard`'s
authorizer. It has three queues:

- **durable** (`WriteAsync`, `WriteOwnedAsync`, `WriteSync`): 1024 jobs or 4 MiB;
- **lazy** (`WriteLazyAsync`): 1024 jobs or 4 MiB; a lazy job that has waited 2 s takes turns with durable ones;
- **background** (`WriteInBackgroundAsync`, used by retention): counted against the durable limits, runs only when the
  other two are empty or after it has waited 10 s, never two overdue ones in a row, and always commits alone.

A full queue refuses a job with `DbQueueFullException` before anything runs; callers that use `QueueFullPatience`
wait and retry (50 ms doubling to 2 s between tries) until their own deadline. Durable and lazy jobs are
committed in groups: up to 64 jobs or 25 ms of work in one transaction, each in its own savepoint, so one failing plan
fails only its own job. Callers are released after the commit. Writer time is recorded per plan label
(`/ro3emu/metrics/persistence`).

Errors: `SQLITE_BUSY` or `SQLITE_LOCKED` at `COMMIT` re-runs the group after 50, 150 and 300 ms. Any other failed
commit, or a storage error that breaks the group (read-only, I/O, corrupt, full, cannot open, not a database), is
terminal: the writer fails everything queued, refuses new work, and `AccountStore` stops the host.

`WriteSync` still exists for a few small writes from the loop (`RoleStore.SavePosition`, `TouchLogin`, `SaveBlob`);
those waits show up as loop waits.

### Reads

`DbReadPool`s run each job in its own snapshot with `query_only=ON` and a 16 MB cache, with at most 256 jobs waiting:
4 workers for gameplay (`AccountStore.ReadAsync`) and 2 for the web panel (`ReadPanelAsync`), so panel queries cannot
starve logins.

### Commit before reply

An economy or owned operation reserves its keys, builds a detached `DbPlan` with the revisions it expects
(`owner_revision`, `role_lifecycle`; `RevisionStore` checks and bumps them), commits it, and only then changes memory
and replies. Kill rewards are committed before the death is published.

What is saved later instead:

- role parts saved through `LazyRolePart`, as a compare-and-swap on the part's revision on the lazy queue: position
  within 5 s, settings within 1 s, Bonus Time (`wild_afk`) within 30 s, so a crash can give back up to 30 s of
  Bonus Time. They wait while a kill is being settled (`KillStageHoldMs`);
- the default data staged at role selection, committed right after the selection reply (and synchronously if that
  fails);
- private chat history, kept in `private-chat.jsonl` and rewritten about 5 s after a change.

### The economy ledger

Every economy plan writes its receipt (`operation_receipt`), source claim (`operation_source`) and asset legs
(`economy_entry`) through `EconomyLedgerWrite.Append`; `PersistenceRoutingTests` allows no other path. `DbPlan` type and
field names are stored in receipts and pinned by `ReceiptFieldNamesTests` (`Snapshots/receipt-field-names.txt`), so
renaming them breaks replay of old operations.

### Retention

`ReceiptRetention` first runs 3 minutes after start, then every `IntervalMinutes` (60), entirely on the background
queue. Its batches size themselves to hold the writer about 20 ms (16 rows at first, up to `BatchSize` 500, never over
1000) with at least 50 ms between them, and each phase stops after 600 batches or 15 minutes. The phases:

1. compact receipt payloads older than `Days` (1); mail and escrow receipts are left for later steps;
2. compact `mail/*` receipts older than `MailDays` (2), keeping their replay keys in `mail_delivery_replay`, and roll
   `economy_entry` legs older than `LedgerDays` (3) into `economy_daily_aggregate` and
   `economy_owner_daily_aggregate`;
3. delete single-use receipts and their source claims older than `ExpireDays` (3), recording the ranges in
   `economy_expiry`;
4. incremental vacuum, 1024 pages a step, 64 steps at most.

`ReceiptRetentionTests` requires a retention policy for every table. [Durable settlement](systems/durable-settlement.md)
has the details.

### Backups

`DatabaseBackup` copies the database with SQLite's online backup from a read-only connection, checks the copy with
`quick_check` and renames it into place. It runs at startup and every `IntervalHours` (6), or once a day at `AtHour`.
It keeps `Keep` (20) copies, gzips all but the newest `Uncompressed` (2), and respects `ReserveMegabytes` (1024) and
`MaxTotalMegabytes` (0, no cap). From `BigDatabaseMegabytes` (4096) a restart skips a copy while the newest is younger
than the interval, and scheduled copies run `quick_check` once per `BigDatabaseCheckHours` (24).

## 5. Architecture decisions

- [0001: One game loop thread and an injected clock](decisions/0001-single-threaded-game-loop.md)
- [0002: SQLite WAL, one writer and separate read pools](decisions/0002-sqlite-wal-single-writer-read-pools.md)
- [0003: Commit before reply, ownership reservations and the economy ledger](decisions/0003-commit-before-reply-and-economy-ledger.md)
- [0004: Generated config views and code-shape ratchets](decisions/0004-typed-config-views-and-roslyn-ratchets.md)
- [0005: Explicit hooks, role lifecycle, combat rules and route admission](decisions/0005-explicit-hooks-lifecycle-and-route-admission.md)
- [0006: Domain folders, preserved namespaces and layer boundaries](decisions/0006-domain-folders-and-layer-boundaries.md)
- [0007: Signed release channels, prebuilt verification and the export sandbox](decisions/0007-supply-chain-and-signed-channels.md)
