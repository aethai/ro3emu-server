# ADR 0005: Explicit Hooks, Role Lifecycle, Combat Rules, and Route Admission

- **Status:** Accepted

## Context

As gameplay features grew, cross-service wiring accumulated over 100 public `List<Func<...>>` hook lists, a 68-dependency `RoleSystems` coordinator, manual combat delegate wiring in `ServerHost.cs`, and message handlers that repeated boilerplate session/role checks and `#pragma warning disable CS1998` suppressions. Ordering bugs were easy to introduce silently.

## Decision

1. Replace raw hook lists with `AsyncHook<T>` supporting explicit `(handler, order, name)` subscriptions and a CI-pinned order snapshot (`tests/Ro3Emu.Tests/Snapshots/hook-order.txt`). A hook created with `isolateErrors` keeps one subscriber's failure from stopping the others and records it.
2. Compose combat mode overrides through DI (`IEnumerable<ICombatRule>`) instead of manual delegate assignment in `ServerHost.cs`.
3. Coordinate role load, login, movement and leave, and the reservation keys taken at login and leave, through `IRoleLifecycle` implementations ordered explicitly and pinned by `Snapshots/role-lifecycle-order.txt`, keeping `RoleSystems` small and decoupled. Scene loads go through `SceneService`'s hooks.
4. Register game messages in `MessageRoutes` with typed sync or async `Map<TReq>` overloads (no numeric route literals or `#pragma CS1998`). An id is accepted only once the session reaches `SessionStage.World`, unless `MessageRoutes.AllowFrom` declares an earlier stage (`Connected`, `RoleScreen`). Each route declares its `RouteAdmission`, which picks the reservation it runs under: `Economic` (the handler reserves for itself), `Runtime` (no keys), `Account` or `Role`. An undeclared route runs under the realm-wide `Realm` key; an id unknown to the client's message table runs as `Runtime`, so made-up ids cannot serialize the realm. `IMicroService` declares `MicroAdmission` the same way (`SelfManaged`, `Account`, or `Realm` by default).

## Consequences

- Adding or removing a feature no longer requires editing `ServerHost.cs` or central switch statements.
- Unintended changes to hook or lifecycle execution order fail deterministically in CI snapshot tests.
- Messages from the wrong stage are dropped before any handler runs.
- The admission of every route is pinned by `Snapshots/dispatcher-admission.txt` (`DispatcherAdmissionTests`, which needs client data, so CI skips it). Many older routes still run under `Realm`; narrowing them is how the loop gains concurrency between players.
