# Durable activity settlement (payout obligations)

An activity that ends with rewards for several roles (a match, a boss kill, a raid) must never lose a payout and
never pay one twice, whatever fails in between: a refused commit, a disconnect, a restart. The server does this with
**payout obligations**: one row per (settlement, role), saved before anyone is told the result and paid on its own
afterwards. `Game/Character/RoleObligations.cs` owns the rules; `Accounts/Persistence/RoleObligationPlans.cs` holds the shared
plans.

## The rules

1. **Persist, then announce.** The settlement's rows are saved in one transaction (`RoleObligations.FreezeAsync`, or
   `RoleObligations<T>.CreatePlan` added to a larger settlement commit) before the settlement counts as done and before
   any result notice. A refused save leaves nothing durable: keep the settlement in memory and try again later.
   `FreezeAsync` adopts a save whose acknowledgement was lost (the stored rows of the scope are exactly these).
2. **Pay each row once.** A row is paid by the activity's pay callback in **one** commit holding the goods, the role
   state it changes, the activity's receipt (its idempotent source is the row's `source_key`) and
   `RoleObligations<T>.DeliverPlan(row)`. The deliver plan refuses unless the row is still undelivered, so a second
   payment can never commit. Pay under `CharacterService.Lock(session, [RoleObligations<T>.Key(source)])`.
3. **Retry.** With `ObligationRetry.TickWithBackoff` a failed payment stays pending and `Tick()` (call it from the
   service's tick) retries it after 5, 10, 20 ... 300 s while the role is online. `NextRecovery` (MVP) leaves it to
   the activity's next delivery pass and the next login.
4. **Deliver on login.** Add `LoginKeysAsync(role)` to `RoleSystems.LoginKeysAsync` (the role select reserves the
   pending rows) and call `DeliverPendingAsync(session, role, current)` from the activity's login step.
5. **Account for it.** The table is classified by the economy snapshot reader.

## Adding an activity

1. A table with `source_key TEXT PRIMARY KEY`, a role column, the frozen columns (keep the payout as data: grants,
   a JSON result, pool ids) and `delivered INTEGER NOT NULL DEFAULT 0 CHECK(delivered IN (0,1))`, an index on
   `(role, delivered)` and the `owner_revision` seed, in a schema plan listed in `DatabaseSchema`
   (`CasualBattleSchemaPlan` is the smallest example).
2. A row record implementing `IRoleObligationRow<TRow>`: its `RoleObligationTable` (table, revision kind, role column,
   columns, pending order, labels, optional scope column such as `match_id`), `Read`, `Values`, `Detach`, `SameFrozen`.
3. A `RoleObligations<TRow>` in the service, with the pay callback (rule 2), wired to its tick and login (rules 3-4).
4. The economy reader: the table's columns in `EconomySnapshotReader.KnownColumns`, a reader for its unpaid rows
   (frozen goods as `Pending`, an unrolled reward as a `RecoveryDebt`, see `ReadCasualBattle`) and, when a JSON
   payload type is new, its entry in the format manifest (`S3EconomyTests.Persisted_type_surface` prints the new hash).
   `RoleObligationsTests.EveryObligationTableMatchesItsSchemaAndIsKnownToTheEconomyReader` fails until the table and
   its columns are known.

## Activities on it

| Activity | Table | Retry | Notes |
|---|---|---|---|
| Mock Battle | `casual_battle_obligation` | tick with backoff | rows saved alone (`FreezeAsync`); pools rolled at payment |
| MVP | `mvp_award_obligation` (revision kind `mvp_obligation`) | next kill / login | rows saved with the kill's settlement (`mvp_settlement`, counters, realm receipt); goods rolled at the kill |
| Survivor, Dragon Island, Rift | `timed_battle_obligation` | login | shared plans and login reservation; delivery stays in `TimedBattleService` (role + row scope right after the settlement commit, again at login) |
| Dungeons | `dungeon_reward_obligation` | own | not on the shared component: two-phase rows (prepared, then activated by the terminal kill) with their own ledger earn rows (`DungeonObligationLedger`) |

## Receipts and their retention

Every economy commit writes one `operation_receipt` row: its gap-free `commit_seq`, the request fingerprint, the
intent (`intent_hash` and `intent_payload`), the result returned to the caller (`outcome`), its child receipts and
the owner revisions it moved. A repeated operation id (a lost acknowledgement, a crash before the reply) is matched
against that row and gets the stored result instead of a second payment; a different request under the same id is a
conflict.

- **Intent v2.** The intent no longer embeds the outcome (it used to, in base64, so large activity results were stored
  twice); it binds it with `OutcomeHash`. Receipts written with the v1 intent stay valid: replay and
  `EconomyLedgerReader` recompute the v1 bytes (`LegacyIntent()`) when the stored hash is not the v2 one.
- **Retention** (`Accounts/ReceiptRetention.cs`, options `ReceiptRetention`). A receipt older than `Days` (1) has its
  `intent_payload` replaced by the marker `compacted`, its `outcome` emptied, its `child_receipts` replaced by the
  same marker, its revision vectors emptied and its `owner_operation_receipt` row deleted, at most `BatchSize` (500) rows
  per write transaction, every `IntervalMinutes` (60). Every retention batch runs on the writer's background lane
  (`DbWriter.ExecuteInBackgroundAsync`): it starts only when no game write is queued (or once it waited 10 s) and never
  joins a group of game writes. A phase starts at 16 rows and sizes each batch by how long the last one held the writer
  (about 20 ms), then waits at least that long before the next, so on a cold file on a slow disk a batch shrinks to a
  few rows instead of holding every save for seconds (issue #692). The row, its hashes, sequence, legs and source claims stay. A replay
  of a compacted operation is refused as a conflict (`EconomyTransactionPlan.DecodeChildReceipts`): it is never paid
  twice, but it is no longer answered with its old result, which only a retry within seconds of the commit needs.
  Kept forever, the child results and owner acknowledgements of monster kills grew a small realm by about 3 GB a week
  (issue #473). The ledger reader certifies a compacted receipt's sequence, legs and sources and counts it in
  `CompactedReceipts` instead of re-checking its intent. This step skips `mail/*` receipts: a delivery's payload is
  read again when its delivery key comes back, so mail waits for its own step below. Escrow receipts (auction, market) keep their child receipts. Each
  run starts from the watermark `economy_meta.compacted_seq` and stops at the first receipt that is not due yet, so it
  walks only the receipts recorded since the last run instead of the whole history. Receipts compacted by a version
  that kept child results are walked once more, from `economy_meta.compacted_full_seq`, before new ones.
- **Mail compaction** (`Accounts/Persistence/EconomyRetentionPlan.cs`, option `MailDays`, 2). A `mail/*` receipt's
  replay key is copied into `mail_delivery_replay` first, then its payload is compacted like any other receipt;
  `MailDeliveryReceiptReadPlan` answers a returning delivery key from that table.
- **Ledger pruning** (`Accounts/Persistence/EconomyRetentionPlan.cs`, option `LedgerDays`, 3). Older legs roll into
  `economy_daily_aggregate` (day, asset, reason, leg kind) and `economy_owner_daily_aggregate` (the same per owner) in
  the transaction that deletes them. Panel totals, a character's totals and the suspicion window add these sums, so only
  row-level detail is lost; legs pruned before the per-owner table existed count in the global sums only.
- **Expiry** (`Accounts/Persistence/ReceiptExpiryPlan.cs`, option `ExpireDays`, 3, never before `Days`, `LedgerDays` or
  `MailDays`). A compacted receipt still kept about 1 KB forever (issue #667). Once a single-use receipt is behind both
  the compaction and the ledger pruning watermarks and past the window, the receipt and its source claim are deleted.
  Single use means an explicit kind with the exact key shape its builder mints (`Accounts/Persistence/SingleUseSources.cs`):
  monster kills `kill/{realm}/{run}/{generation}` (three server GUIDs, `RewardSourceId`), gathering, the per-call
  `{kind}/{role}/{guid}` keys of login reconciles, item-consuming casts, EXP and bound grants, and quest awards
  `task/{role}/{quest}/{count}/{daily epoch}/{weekly epoch}` once their day closed (epochs only move forward and the
  completion count commits with the award; the week is not waited for, since the walk passes each receipt once). Starter kits, daily resets, mail and escrow stay compacted.
  Kills a dungeon reward obligation names (`KillSourceKey`) stay. Each batch that deletes something writes
  `economy_expiry(from_seq, to_seq, expired)`; the ledger reader accepts a sequence gap only inside those ranges, requires
  each range to miss exactly its count (a lost kept receipt is still corruption), and reports `ledger/expired` coverage
  for a window that contains one. The walk starts from `economy_meta.expired_seq`.
- New realms use incremental auto-vacuum and retention returns freed pages to the disk; an older file shrinks with
  `Ro3Emu.Server --vacuum` (`Accounts/DatabaseVacuum.cs`).
