# ADR 0001: Single-Threaded Game Loop and Virtualizable Clock

- **Status:** Accepted

## Context

Gameplay interactions (combat, movement, buffs, quests, instances, guild events) touch shared world and session state at high frequency. Fine-grained locking across dozens of services introduces deadlock risk, subtle race conditions, and inconsistent ordering between ticks and client messages. In addition, direct calls to `DateTime.UtcNow` / `DateTime.Now` and real-time `Task.Delay` waits made calendar reset boundaries (including DST transitions) fragile and caused tests to sleep in wall-clock time.

## Decision

1. All mutable gameplay state is owned by one `GameLoop` thread (`game-loop`). Work from outside reaches it through `Post`, `InvokeAsync` and `Schedule`, and a `SynchronizationContext` keeps every `await` continuation on it. Code that must run on the loop checks `GameLoop.IsOnLoop` or `OwnerRegistry`'s loop assertion.
2. Because handlers interleave at `await` points, operations that span awaits reserve what they touch through `OwnerRegistry` and `ReservationCoordinator` (all-or-none key sets: role, role part, role lifecycle, account, entity, or the realm-wide `Realm` key) instead of taking locks. See [ADR 0003](0003-commit-before-reply-and-economy-ledger.md) and [ADR 0005](0005-explicit-hooks-lifecycle-and-route-admission.md).
3. All gameplay time reads flow through an injected `TimeProvider` and `GameCalendar` (single source of truth for daily/weekly reset windows and server-day math across time zones). Direct `DateTime.UtcNow`/`Now` calls, `Environment.TickCount` and ad-hoc reset offsets in `Game/` are blocked by Roslyn tests in CI.
4. `GameLoop.Now` is monotonic loop time. `GameLoop.NowMs` is wall-clock UTC milliseconds, read without a lock under the system clock and anchored to loop time under a test clock. Tests step a `FakeTimeProvider` deterministically with `GameLoop.AdvanceAsync`, 50 ms tick by tick. The loop's own budgets, its stuck-work watchdog and the shutdown drain use real time on purpose.

## Consequences

- Gameplay handlers take no thread locks; consistency across awaits comes from reservations, which are cooperative and live on the same thread, plus a few async gates (`SemaphoreSlim`) for per-map dispatch and per-session state.
- A request that declares no narrower reservation runs under `Realm` and holds back everything else while it runs, so routes should declare their admission.
- Blocking I/O (including synchronous SQLite waits or logging sinks) on the loop stalls every player. The remaining synchronous database calls are counted per call site in `DbAccessMetrics.LoopWaits`.
- Time-dependent tests (daily resets, DST boundaries, boss schedules, gathering timers) run deterministically without real-time sleeps.
