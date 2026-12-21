# For developers

## Running from source

You need only the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) and the ASP.NET Core
[.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0) the projects run on. `scripts\start.cmd` builds the server, the
client DLLs and RO3Emu from source and runs RO3Emu with this repository as its home; `scripts\join.cmd <address>` does the
same for joining, and both take any RO3Emu.exe option. On Linux, `scripts/server.sh` builds and runs the server from source.

The same steps by hand:

```bash
# game data from your client into data/ (config, scene editor, skills, nav, message table, English texts, and the
# web panel's pictures in data/icons; --no-icons skips them)
dotnet run --project src/Ro3Emu.Setup -c Release -- export C:\Games\ROO_PC data
# the server: HTTP 5380, micro gate 20000, game gate 33100, all on loopback; data/ holds its keys and database
dotnet run --project src/Ro3Emu.Server -c Release
# the client against it (originals kept in <client>\ro3emu-backup; "restore <client>" undoes it)
dotnet run --project src/Ro3Emu.ClientTools -- play C:\Games\ROO_PC http://127.0.0.1:5380
```

The export runs the client's own Lua bytecode in a Lua 5.4 VM and reads its file system directly
(`src/Ro3Emu.DataExport`); no decompiler is involved. To read the client's Lua yourself, `tools/LuaDecode` turns its
chunks into standard Lua 5.4 bytecode for any decompiler.

## Repository layout

| Path | What |
|---|---|
| `src/Ro3Emu.Server` | the server: HTTP, micro gate, game gate, game loop, services, SQLite stores, voice relay, in-process bots |
| `src/Ro3Emu.Server.Generators` | source generator for the typed config views |
| `src/Ro3Emu.Panel` | the web panel for players and admins (port 5381) |
| `src/Ro3Emu.Setup` · `src/Ro3Emu.Setup.Core` | RO3Emu.exe: finds or installs the game, exports data, runs the server, patches the client |
| `src/Ro3Emu.ClientPatching` | client binary, URL and Lua patching shared by Setup and ClientTools |
| `src/Ro3Emu.DataExport` | game data export from the client (Lua VM, file system, nav meshes, English text map) |
| `src/Ro3Emu.ClientTools` | client patcher (patch, restore, play; the chat and voice redirects) and patch-repository releases |
| `src/Ro3Emu.ClientHooks` · `src/Ro3Emu.Loc` | code injected into the client: Lua patches, party voice and the English text layer |
| `src/Ro3Emu.Bot` · `src/Ro3Emu.BotCli` | a scripted client speaking the real protocol (tests, load, extra players) |
| `src/Ro3Emu.LoadTest` | load runner: scenarios S1-S10 with protocol bots |
| `src/Ro3Emu.Launcher` · `src/Ro3Emu.Patcher` | Ro3EmuLauncher.exe (RO3Emu's own window, or an operator's launcher with a `launcher.json`) and its content-addressed update engine |
| `tests/` | the server in-process with bots over real sockets (`Ro3Emu.Tests`), RO3Emu.exe and the export (`Ro3Emu.Setup.Tests`), the update engine (`Ro3Emu.Patcher.Tests`) |
| `tools/` | Lua, config, nav and message-table export, release scripts |
| `docs/` | guides, system notes, client research |

## Tests

```powershell
dotnet test tests/Ro3Emu.Tests -c Release --filter "Category!=Slow"   # server: real server, bots over sockets
dotnet test tests/Ro3Emu.Setup.Tests -c Release --filter "Category!=Slow" # RO3Emu.exe, data export, installer
dotnet test tests/Ro3Emu.Patcher.Tests -c Release                       # update engine
```

Tests of content need the exported `data/` and are skipped without it; tests of rules (persistence, retries,
ownership, logins) run on a small invented data set in `tests/Ro3Emu.Tests/Fixtures/GameData`, so CI runs them too
([docs/guide/testing.md](guide/testing.md)). CI runs all three suites on Linux for every pull request, and on Linux and Windows for every push to `main`. The suite runs as if the machine were in UTC+08, so results don't depend on where it runs
(`RO3EMU_TEST_HOST_TZ=<zone id>` picks another zone, `host` keeps the real one).

## Load tests

```powershell
dotnet run -c Release --project src/Ro3Emu.LoadTest -- --scenario S2 --server-local --bots 300 --duration-seconds 600 --output .loadtest/s2
```

S1 is a login storm (500 logins in 60 s), S2 300 players in one town, S3 500 players in a mixed economy with a ledger
check, S4 map changes and relogs, S5 a full castle siege (two guilds of 80), S6 100 players fighting on one field,
S7 the same fight plus the background requests a real client sends while it plays (a flyer's moves, the activity poll),
S8 S7 in parties of four that fight together, so kills have several contributors, and S9 level 99 players on auto
battle: each bot takes one of the client's level 99 GM presets (job, skill build and bar, gear, mount, talents), farms on
an open field map with a few others and sends what a live server's farming players send (a cast from its bar every
205 ms, its own auction list every 525 ms, a walk when the target is out of reach, a ping). S3's bots cast about once
every 7 s, S9's about five times a second, so S9 is the one to size a server for players on auto battle. S10 replays
a live realm's capture: farmers on auto battle spread over field maps, who revive when they die and swing their job's
normal attacks while the skill bar rests, beside a few players idling in town and looking up the profiles of the players around them; `--cast-interval-ms 250` with
`--bots 132` gives about 30 hits a second. `--disk-delay-ms 15` makes every database commit of the local server wait
15 ms (`Ro3Emu:Testing:WriterCommitDelayMs`), so a fast local disk behaves like a VPS disk and every loop wait on the
database writer shows up; `--snapshot-minutes N` saves the server's metrics every N minutes beside the report. The
metrics, loop waits and Realm tables are reset after setup, so the report covers the scenario only.
Each report marks every target (tick p99,
reply latency, login time, players per view, database work on the loop, GC, CPU, memory) as PASS, FAIL or NOT MEASURED
with the evidence. Against a server started elsewhere (`--server URL`), pass a copy of its `data/operator.token` with
`--operator-token-file`: the metrics and the GM tool answer only with it.

## Releases

`pwsh tools/release/pack.ps1` builds both archives (self-contained, single file) and fails if anything from the game
would ship. `pwsh tools/release/smoke.ps1` then tests the zip as a stranger would: a fresh folder, a copy of the
client, no .NET, Java or Node on the PATH, export, server, patch, a bot logging in, join, restore. CI has no game
client, so a tag build uses the committed `prebuilt/client` DLLs: refresh them with
`pack.ps1 -UpdatePrebuiltClientDlls` whenever `src/Ro3Emu.ClientHooks` or `src/Ro3Emu.Loc` change.

## Architecture

```mermaid
flowchart LR
  C[RO3 client<br/>Unity + Lua] -- SDK / server list --> H[HTTP :5380]
  C -- RSA then RC4 + zlib --> M[Micro gate :20000<br/>account, social]
  C -- RSA then RC4 + zlib --> G[Game gate :33100]
  G -- parsed messages --> L{{Game loop<br/>one thread · 50 ms tick}}
  L --> W[World<br/>scenes · lines · AOI grid]
  L --> S[Services<br/>combat · guilds · economy · instances ...]
  S -- value-only plans --> DW[(DB writer thread<br/>SQLite WAL + FULL)]
  W -- prepared messages --> O[Per-connection writers<br/>deflate · RC4 · coalesced sends]
  O --> C
```

- **One game loop** owns all game state on a 50 ms tick; network readers only parse and queue. Requests that span
  awaits reserve the roles and entities they touch instead of locking ([architecture](architecture.md)).
- **Persistence off the loop:** stores hand immutable plans to a single writer thread, which commits them in groups
  (one savepoint per plan) and runs upkeep such as retention on a background queue.
  Activity rewards are settled through durable payout obligations ([docs](systems/durable-settlement.md)).
- **Visibility:** a grid per scene, views capped at the client's own limit, nearest players first; broadcasts are
  serialized once and shared.
- **Map lines:** busy public maps open more channels and close empty ones.
- **Metrics:** `/ro3emu/metrics` (loopback, with the operator token: [GM access](guide/gm-access.md#the-loopback-tool)) shows tick, queue and per-message costs and database work by call
  site.

## Contributing

Issues and pull requests are welcome. [CONTRIBUTING.md](../CONTRIBUTING.md) covers the build checks, the evidence rules and
what to include in a report or a change. Thanks to everyone who has sent fixes so far.
Report a security issue privately, as [SECURITY.md](../SECURITY.md) describes.
