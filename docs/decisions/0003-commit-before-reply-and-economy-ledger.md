# ADR 0003: Commit-Before-Reply, Ownership Reservations, and Economy Ledger

- **Status:** Accepted

## Context

Item duplication, lost currency, and split-brain state happen when a server mutates in-memory player state or sends success replies before persistence succeeds, or when two async operations modify the same character or shared market record concurrently. At the same time, retaining full raw intent payloads and `economy_entry` rows indefinitely caused unbounded database growth on live realms.

## Decision

1. Economy and progression mutations reserve all participating roles and entities in `OwnerRegistry`, build a detached `DbPlan` with expected revision vectors (`owner_revision` and `role_lifecycle`), commit atomically in `DbWriter`, and publish in-memory state only after commit succeeds.
2. State that changes often and is cheap to lose for a few seconds is the exception: position, settings and Bonus Time (`wild_afk`) are saved later through `LazyRolePart`, as a compare-and-swap on the part's revision on the writer's lazy queue (within 5 s, 1 s and 30 s).
3. Every economy plan appends its receipt (`operation_receipt`), natural source claim (`operation_source`), and asset movement legs (`economy_entry`) through a single helper (`EconomyLedgerWrite.Append`), guarded by a test in `PersistenceRoutingTests`.
4. Persisted `DbPlan` type and field names are pinned by `ReceiptFieldNamesTests` (`Snapshots/receipt-field-names.txt`) so historical receipts remain valid across upgrades.
5. Ordinary field kills are the second exception (amended 12.2026, architecture stage C): their plain gains (stackable
   drops, currencies, EXP without a level change, and the counters the kill moves) apply in memory and are written per
   role by a field checkpoint, one receipt every 45-75 s or 200 kills. Every other write of the role writes the
   checkpoint first, and the store refuses one that bypasses it. Measured on 60 farmers: writer time -74%, statements
   per kill -72%. `Ro3Emu:FieldKillCheckpoint:Enabled=false` restores a receipt per kill.
6. `ReceiptRetention` keeps database size bounded, on the writer's background queue in self-sizing batches: it compacts old receipt payloads, extracts replay keys into `mail_delivery_replay` before compacting old `mail/*` receipts, rolls old `economy_entry` rows into `economy_daily_aggregate` and `economy_owner_daily_aggregate`, and expires single-use receipts with their source claims (`economy_expiry`). Every persisted table must be classified in `EconomySnapshotReader` and covered by an explicit retention policy.

## Consequences

- Crashes, lost acknowledgements, and concurrent requests cannot duplicate items or currency.
- A crash can roll back a few seconds of position or settings, up to 30 s of Bonus Time (80 s while farming), and the field-kill gains of
  the last checkpoint window (about 60 s of farming, at most 80 s while the writer is behind).
- A binary from before field checkpoints does not know their receipts: rolling a realm back past this change needs the
  database backup taken before it. Items and currency from anything else (trades, awards, shops,
  mail) are never rolled back, and a checkpoint is never applied in part.
- Refactors must preserve persisted `DbPlan` field names and namespaces.
- Long-running realms stabilize in disk usage while keeping idempotency and daily economic telemetry intact.
