# ADR 0006: Domain Folders with Preserved Namespaces and Layer Boundaries

- **Status:** Accepted

## Context

Nearly 500 source files lived flat in `src/Ro3Emu.Server/Game/`, making navigation and ownership boundaries opaque. At the same time, persisted receipts and reflection-based fingerprints embed full CLR type names (including namespaces), so changing namespaces for existing gameplay types would invalidate stored receipts or require invasive migration logic.

## Decision

1. Organize all `src/Ro3Emu.Server/Game/` source files into domain folders (`Activities`, `Character`, `Combat`, `Core`, `Dungeon`, `Guild`, `Market`, `Social`, `Territory`, and `Messages` for the message modules) using `git mv` so history is preserved, while keeping `namespace Ro3Emu.Server.Game;` unchanged on existing types. Infrastructure added later with no persisted type names gets its own folder and namespace: `Messaging`, `Ownership`, `Persistence` and `Bots`.
2. Enforce zero loose `.cs` files in the `Game/` root and layer dependency ceilings in `CodeShapeTests.CoreLayersRespectGameBoundaries`: `Data` and `Net` have 0 files referencing `Game`; `Maps`, `Accounts`, and `Economy` are held at their current counts, which a change may only lower (the test fails on any difference, so a fix lowers the constant in the same change).
3. Keep `GameSession` compact by grouping domain-specific per-session state into cohesive state containers and `SessionSlot<T>` typed slots rather than adding ad-hoc properties directly onto `GameSession`.

## Consequences

- Developers can navigate gameplay features by domain folder without breaking any persisted receipt or serialization format.
- `Data` and `Net` stay decoupled from gameplay services; `Accounts`, `Maps` and `Economy` still reference a few gameplay types and cannot add more.
