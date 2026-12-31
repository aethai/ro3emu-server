# Play with friends and host a server

**On Windows.** The host runs `RO3Emu.exe host`; it prints the address to share (Windows asks once whether the server
may use the network: allow it). Friends run `RO3Emu.exe join <that address>`. For friends outside your home network,
forward TCP ports `5380`, `20000` and `33100` on your router to the host and share your public IP. Party voice chat
is off unless the host adds `--voice-port 33101` (any free port); then forward that port too.

**On Linux.** Download **`RO3Emu-server-linux-x64.tar.gz`**, extract it and run `server.sh`; nothing to install:

```bash
./server.sh --client /path/to/ROO_PC --host <public IP> --gm <your account>     # a game folder copied from Windows
./server.sh --download /srv/ro3/ROO_PC --host <public IP> --gm <your account>   # or only the files it needs, from Genesis
./server.sh --service ...                                                       # install it as a systemd service
```

Open TCP `5380`, `20000` and `33100`, and the voice port if you turn voice on with `--voice-port 33101`.

**Good to know**
- **GM commands** (`!help` in chat) are on for every account when you play on your own PC. A hosted server gives them
  only to the accounts you name with `--gm` ([GM access](gm-access.md)).
- **Web panel:** a website for your players (account, characters, who's online, rankings) and for you (accounts,
  bans, server numbers) on port `5381`. Open that port too, or put it behind https ([web panel](panel.md)). Admins are
  the accounts you name with `--gm`. `--panel-port <n>` moves it, `--no-panel` turns it off (RO3Emu.exe and
  `server.sh`).
- **Updates:** the web panel's Server control shows the installed version against the newest release, downloads and
  checks one, and, under systemd (`./server.sh --service`) or a Windows service wrapper, installs it or rolls it back
  through a planned restart with a database backup first. In a terminal, under RO3Emu.exe or in Docker it downloads
  and checks, then lists the steps ([web panel, Updates](panel.md#updates)).
- **Not as root:** `server.sh` refuses to run as root (`--allow-root` overrides it); run it as an ordinary user, and
  `--service` asks for sudo only to install the unit. The unit runs with `NoNewPrivileges`, `ProtectSystem=strict`,
  `ProtectHome=read-only` and a private `/tmp`: the server can write only inside the folder you extracted (its
  single-file build unpacks to `.net` there) and to a `/tmp` of its own. A data dir elsewhere
  (`Ro3Emu__DataDir`) needs `ReadWritePaths=<that dir>` in a drop-in. The data dir and its private files (the gate
  key, the database, the backups, the operator token) are readable only by the server's user: modes 0700 and 0600 on
  Linux, an access list of that user, SYSTEM and the Administrators on Windows. Your own scripts send
  that token (`data/operator.token`) to the loopback tools ([GM access](gm-access.md#the-loopback-tool)).
- **Bug reports from players:** the Feedback button in the game menu or `/bug <text>` in chat ([feedback](feedback.md)), optionally posted to a Discord channel.
- **Monsters that attack on sight as in RO1** (on by default, as a trial): set `Ro3Emu__Ro1AggressiveMonsters=false` (or
  `"Ro1AggressiveMonsters": false` under `Ro3Emu` in `appsettings.json`) to turn it off. The field monsters whose Ragnarok Online 1
  counterpart is aggressive then attack players they see, like the few that already do. This follows RO1
  (rAthena's monster database), not the original RO3 server. RO3 mixes levels on one map (Payon Forest: Greatest
  Generals at 55 among Horns at 16, on the level 16 story's path), so such a monster stays passive, as in the client,
  on an open field whose own spawns hold a common monster (at least 10% of them) more than
  `Ro3Emu__Ro1AggressiveMaxLevelGap` levels below it (default 15; `0` turns the gate off). Dungeons, towns, Territory
  War sandboxes, story and team rooms, bosses and MVPs, and monsters a map's spawns do not place keep the RO1 behaviour.
- **Pets walking beside their owner** (off by default, as in the client): `Ro3Emu__PetWorldFollower=true` shows the pet
  of the active setup plan in the field next to its owner. The client draws a deployed pet only while its guardian skill
  plays; the walking pet is the emulator's own (inferred).
- **Night look** (not the original game, off by default): `Ro3Emu__NightCycle=true` makes each player's client draw a
  dark layer over towns and fields by the player's own PC clock (dusk 17-19, night 19-05, dawn 05-06), never in
  dungeons, raids or story scenes. GMs can try it with `!day`, `!dusk`, `!night`, `!dawn` and `!time`
  ([night look](../systems/night-cycle.md)).
- **Overhead guild names and emblems on all maps** (off by default, as in the client): `Ro3Emu__GuildOverheadAllMaps=true`
  lifts the client's 3-map limit so overhead guild names and emblems appear on every map instead of only the three
  configured maps.
- **Back on the battle mount after reviving** (not the original game, off by default):
  `Ro3Emu__RemountBattleMountOnRevive=true` puts a rider who died on a battle mount (Peco Peco, dragon, gryphon,
  Madogear, wolf) back on it when revived, where it may still ride. In the original a revived rider stands on foot.
- **Bonus Time stays off across the daily reset** (not the original game, off by default):
  `Ro3Emu__BonusTimeKeepsSwitchOff=true` keeps Bonus Time off at 05:00 for a player who switched it off with time left,
  so an overnight auto-battle does not spend the new hour. A switch that is off because the time ran out still turns on.
- **Weekly Activity** (not the original game, off by default): `Ro3Emu__WeeklyActivity=true` lets the To-Do panel's
  Activity build up over the week and reset on Monday 05:00; its five boxes need seven times their table score (140 to
  700) and are claimed once a week, and the Bonus Time bank holds two weeks of the daily 60 minutes (840). Only for a
  client modified to show the week: the original client shows the boxes at 20 to 100 and would offer boxes the server
  then refuses. Switch it at a Monday reset: Activity gathered before the switch carries over until the next reset of
  the new period, and that reset settles the unclaimed boxes at the new period's scores.
- **Faster recovery while meditating** (not the original game, off by default): `Ro3Emu__MeditationRecoveryPercent=300`
  makes a player meditating out of combat (the Meditate emote) recover 300% of its normal HP and SP per 5 s tick. The
  client gives meditation no recovery of its own; accepted values are 100 (the original) to 1000.
- **Bag sync while farming** (server tuning, on by default): a kill that only adds to currencies and existing stacks,
  and the Pass EXP it brings, sends its bag update (5009) once the player has not killed for 2 s, at the latest 15 s after
  the first held kill, instead of once per kill: the client re-runs its bag listeners on every 5009, which stalled each
  kill for about 100 ms. Gear drops and every other bag change still sync at once. `Ro3Emu__KillBagSyncMs` (0 to 10000,
  `0` one update per kill) and `Ro3Emu__KillBagSyncMaxMs` (0 to 60000) change the two times.
- **A bonus of its own for each pet faction** (not the original game, off by default): the client gives all four
  factions the same bonus (PublicParamConfig `PetCampDestinyAttribute`, max HP +15%) for 3 deployed fight pets of one
  faction. `Ro3Emu:PetCampAttributes` sets a faction's own bonus by its PetBaseConfig `_iCamp`, as AttributeConfig id to
  value in 1/10000 (0 to 10000), the way that row holds them, e.g. `Ro3Emu__PetCampAttributes__2__1011=1500`. A faction
  left out keeps the client's row. The login sends the lists to the client hook (needs the patched client of this
  release), so the pet panels show the bonus the server applies.
- **Outbound compression:** the gates deflate what they send at zlib's fastest level, which costs about 17% less
  server CPU than `Optimal` for about 16% more outbound traffic (measured with 60 fighters). On a host that
  pays for its traffic, `Ro3Emu__OutboundCompression=Optimal` (or `SmallestSize`) trades that CPU back for bandwidth.
  The setting takes the names `Fastest` (the default), `Optimal`, `SmallestSize` and `NoCompression`, not zlib's numbers.
- **First combat after restart.** The Windows and Linux x64 single-file Release builds use ReadyToRun to reduce
  on-demand compilation on the map threads during the first hits, buffs and rewards. The binary is larger and some
  code still compiles at runtime. To compare with an IL build, add `-p:PublishReadyToRun=false` to the same publish
  command. Compare first fights separately from sustained traffic, with the same map loop count and CPU capacity.
- **Map loops and GC:** the server splits its game loop into one map loop per core (2 to 8), each on a thread of its
  own, besides the world loop. With 2000 bots on 8 cores that kept tick overruns at 0.06% and request p99 at 15 ms; 4
  cores were CPU-bound at that load. `Ro3Emu__Loops__MapLoops=<n>` (0 to 64) sets the count, `Ro3Emu__Loops__Threads=false`
  runs every loop on one thread again, and `MapLoops=0` turns the split off. The runtime uses Server GC with DATAS off,
  so it keeps one GC heap per core: fewer and shorter pauses than DATAS's adaptive heaps in 12 h soaks (total pause
  624 s to 109 s), for about 0.1 GB more working set. On a host with many cores `DOTNET_GCHeapCount=<n>` caps the heaps
  and their memory. Per-loop numbers are on `/ro3emu/metrics/shards`.
- **Spread tick deadlines (opt-in).** With threaded map loops, `Ro3Emu__Loops__StaggerTicks=true`
  places the first map deadlines at equal intervals within the world's 50 ms tick. With two map lanes,
  the first deadlines fall at about 16.7 and 33.3 ms, followed by the world at 50 ms. Each lane still
  ticks every 50 ms. Missed deadlines advance by whole intervals. The default keeps all lanes aligned.
  Staggering can reduce simultaneous wakeups and skipped ticks when cores are busy. It can also increase
  CPU use. Compare throughput, CPU, timer lateness and skipped deadlines with the same traffic.
- **Shorter pauses during login bursts (experimental, .NET 10 Server GC).** Set the process environment
  before launch. The runtime reads this setting before `appsettings.json`. For example, on an eight-heap
  server try `DOTNET_GCGen0MaxBudget=1800000` (hexadecimal, 24 MiB per heap). This limits the Gen0
  allocation budget. The maximum pause can fall while collections become more frequent and total
  pause time increases. Check both, plus login p99 and working set during play. This is a
  [runtime implementation setting](https://github.com/dotnet/runtime/blob/v10.0.0/src/coreclr/gc/gcconfig.h).
  Retest after runtime upgrades. It does not impose a process memory limit.
  For the Linux service, test one line at a time in a dedicated `ro3emu.service.d/90-latency.conf` drop-in.

  ```ini
  [Service]
  Environment=Ro3Emu__Loops__StaggerTicks=true
  Environment=DOTNET_GCGen0MaxBudget=1800000
  ```

  Reload systemd and restart the service during maintenance. To roll back, remove only the settings
  you added, reload systemd and restart. For foreground runs, prefix `./server.sh` with the desired
  environment variables. Leave other GC settings unchanged during the comparison.
- **Diagnosing Gen2 pauses.** The loop profile lists Gen2 starts by trigger, including `allocSmall` and
  `allocLarge` for allocation pressure and `inducedLowMemory` for a low-memory notification. `blocking` counts
  blocking starts. A background collection can also pause the process. The pause total covers all generations.
  The counters in `runtime.gc.reasons` come from [CLR GCStart events](https://learn.microsoft.com/en-us/dotnet/fundamentals/diagnostics/runtime-garbage-collection-events).
  They can arrive late or be missed, so compare them with `runtime.gen2` over several intervals.
  The memory line describes the last completed GC of any generation. The heap includes fragments and the
  large object heap (LOH). Load and its high threshold refer to the host. Check available memory, commit
  headroom and competing processes before tuning. For a memory-constrained host, try `DOTNET_GCHeapCount=4`
  in the server process environment before launch, leaving map loops unchanged. Compare working set, pauses,
  tick p99 and timeouts at similar load. Fewer heaps can increase collection frequency. Unset the variable
  and restart to restore automatic sizing.
- **Collection after preload (opt-in).** With `Ro3Emu__PreloadGameData=true`, setting
  `Ro3Emu__CollectAfterPreload=true` requests one compacting collection through generation 1 before the loop
  and gates start. This can move part of the first collection into startup, but can also change the timing
  and cost of later collections. Leave it off for hosts sharing a process. The startup log records
  `Post-preload collection`. Process GC totals since launch include this pause. Compare login and play separately
  at similar CPU load. Remove the setting to return to the default.
- **Activity maps at startup.** With `Ro3Emu__PreloadGameData=true` (also set by the release's `server.sh`),
  the server loads the Rift candidate maps, field MVP catalog, maps and monster templates before starting the game
  loop and opening the gates. This can extend startup and use memory earlier. It avoids loading scenes under the
  shared map lock on the first ticks. The round and boss spawn timers still start on the game loop.
- **Backups:** the database is backed up to `data/backups/` at start and every 6 hours (newest 20 kept). All but the
  newest two are gzip-compressed (`.db.gz`, about a quarter of the size); `Ro3Emu.Server --restore-backup` takes either
  kind. `Ro3Emu__Backup__Keep`, `Ro3Emu__Backup__IntervalHours` and `Ro3Emu__Backup__Uncompressed` (or `Backup` under
  `Ro3Emu` in `appsettings.json`) change the three numbers; `Uncompressed` equal to `Keep` compresses nothing, and `0`
  compresses every scheduled copy right after its check (a copy made for an update or from the panel stays plain).
  `Ro3Emu__Backup__AtHour` (0-23, the machine's local time; default `-1`) makes the scheduled copy once a day at that hour instead.
  A backup leaves 1 GB free for the live database (`Ro3Emu__Backup__ReserveMegabytes`): when the disk is short it removes
  the oldest copies (never the newest two), or skips the backup and logs it as critical. `Ro3Emu__Backup__MaxTotalMegabytes`
  (default `0`, unlimited) caps the total size of completed backups in `data/backups/` by pruning the oldest copies past
  the newest two. From 4 GB (`Ro3Emu__Backup__BigDatabaseMegabytes`, 0 turns this off) a restart makes no copy while the
  newest is younger than the interval, and scheduled copies are integrity checked once a day
  (`Ro3Emu__Backup__BigDatabaseCheckHours`).
- **Startup integrity check:** on startup `AccountStore` runs `PRAGMA quick_check(5)` before opening the writer
  (`Ro3Emu__StartupIntegrityCheck`, default `true`). Set `Ro3Emu__StartupFullIntegrityCheck=true` (default `false`) to
  run a full `PRAGMA integrity_check(5)` instead.
- **Writer cache:** the database writer keeps a 256 MB SQLite page cache (`Ro3Emu__WriterCacheMegabytes`). On a realm of
  several GB a smaller one misses on the receipt, ledger and item indexes, and every miss is a disk read inside a write
  that other saves wait behind. `/ro3emu/metrics` shows where the writer spends its time (`database.routedAccess.writerByLabel`).
- **Time zone:** the 05:00 daily reset, the week and every event schedule run in the server machine's time zone. To run
  them in another one without changing the machine's, set `Ro3Emu__TimeZone` to an IANA id (`Europe/Warsaw`,
  `America/New_York`; on Linux the `tzdata` package must be installed); an unknown id stops the start. Pick your players'
  zone: the client works out event windows itself in its PC's zone (`LC_TimeLimitHelper`, `os.date`), so a player in
  another zone sees them open and close shifted by the difference. Set it before the realm opens: changing it on a live
  realm moves the reset hour, and a day can reset twice. `Ro3Emu__Testing__LocalUtcOffsetMinutes`, when set, wins over it.
- **Slow tick recorder** (optional). Set `Ro3Emu__TickRecorderMs=80` for a diagnostic run, then restart.
  The default is `0` (off). A lane captures up to 600 tick completions, about 30 seconds, when its panel tick
  duration or start delay reaches the threshold. An asynchronous writer rotates six JSON files per lane in
  `<DataDir>/tick-recorder`. Lane 0 is the world. Archive the files soon after the incident. A 30-second cooldown
  per lane limits reports. The largest further spike is saved when the cooldown expires or the lane shuts down.
  A spike at least twice the size of the last report triggers an immediate capture instead. A full writer queue drops reports.
  Check `DroppedReports` and the server log for write failures. To disable recording, remove the setting and restart.

  `EndUtc` timestamps the sample. `WindowMs` spans consecutive tick completions and includes idle time.
  `BusyMs` uses the panel's tick formula (queued work and leftover timers since the previous tick, then the
  timer and ticker pass). `StartDelayMs` measures lateness against the deadline. The trigger is also the last
  sample. `ThreadCpuMs` covers the entire window, with coarse accounting on Windows. Linux `RunQueueMs` uses
  [thread scheduler statistics](https://docs.kernel.org/scheduler/sched-stats.html) where available. A null value
  means unavailable. Some kernels leave the counter at zero. It does not expose host hypervisor steal time.
  `IdleWaitMs` includes wake-up delay. `LifecycleMs` measures contested acquisitions of the loop lifecycle
  monitor on this lane. Phase snapshot reads do not take that lock. `ParkMs` measures barrier waits. `ProcessGcMs` is the change in the
  process-wide GC pause counter. Counters can overlap and GC updates can arrive late. Avoid adding these times
  or treating the remainder as CPU starvation. Compare the same UTC window across lanes.

  The same threshold enables skill reply timing (31102). The loop profile logs each stage's p99 upper
  bound. The metrics snapshot under `loop.skillReplies` also keeps the last 128 slow replies in memory.
  Match each sample's `ms` array to `order` and compare `endUtc` with the tick files.
  The values in one row sum to the time from gate receipt
  to the socket accepting the reply, excluding the trip to the client. Percentiles from separate stages
  need not describe the same request. The samples contain timings and stage labels without player identifiers.

  `WorldQueue` and `MapHop` measure entry onto the world and session loops. `RoleWait`, `CastGate`
  and `StateLock` include admission, scheduling and resumption. `PriorHit` and `ShownHit` cover pending
  hits. `WriterQueue` ends when the writer starts the batch, `Batch` includes conversion and `Socket`
  covers the send calls until completion. A reply that skips stages (such as an early refusal) charges
  the elapsed time to the next recorded boundary.
- **Loop profile in the log:** every 10 minutes (`Ro3Emu__LoopProfileLogMinutes`, `0` off) the server logs where the game
  loop spent that interval: busy share, tick p50/p99, overruns, CPU, gen2 GC and memory, then the tickers, messages and
  work items (await continuations and posted work, by the method they run) that took the most loop time, and the loop's
  waits on the database. With several map loops it also says what stopped all of them at once (`map loops stopped`), how
  often and for how long: such a stop is felt on every map. Attach a few of these lines to a performance report: they show what grew with uptime or players.
  The `map ticks` and `combat timers` lines rank pairs of physical lane and runtime scene ID. The first breaks down
  `MapInstance` time. The second covers the start of scheduled combat callbacks up to their first suspension. Later
  continuations appear under work items. Both rankings reuse elapsed time already counted above. A single GC pause
  can raise several maps' totals at once, so compare the same interval across lanes before changing placement.
  The operator metrics expose these counters under `loop.mapWork`, keyed by `lane/scene`. Each `tick` and `combat`
  counter has a `count` and a `sum` in milliseconds. After 512 distinct keys, new keys share `(other)` until reset.
  The deadlines line counts world and map lanes together. The skipped percentage uses completed plus skipped ticks.
  Lane busy percentages measure elapsed time in work, including waits. The wire reply lines cover skill use and
  personal auction reads when replies were observed. They measure receive through the first same-ID socket send,
  excluding the trip back to the client. Each p99 is an upper bucket bound for this interval.
  With threaded map loops, each lane also reports its tick distribution, work over 50 ms, start delay and skipped
  deadlines separately. Lane 0 runs the world. The per-lane histograms in `loop.lanes` reset with the global metrics.
- **GC scheduling on shared hosts (optional).** If skipped deadlines coincide with long Server GC pauses,
  test `DOTNET_GCNoAffinitize=1` in the server process environment and restart. This lets the scheduler
  move GC threads among the allowed CPUs. It can also reduce locality. Keep the executable, heap count,
  map loops and CPU limits fixed. Compare similar traffic after warmup, including pause totals, skipped
  deadlines, tick p99 and CPU use. Restore the previous environment and restart to undo the experiment.
- **Database size:** every reward, purchase and activity writes a receipt so a lost or repeated request is never paid
  twice. A retry comes within seconds, so receipts older than a day are trimmed to their hashes every hour, in small
  batches that run only while no game save is waiting (`Ro3Emu__ReceiptRetention__Days`, 1, `__BatchSize`, `__IntervalMinutes`; `Days` 0 keeps them whole).
  `Ro3Emu__ReceiptRetention__LedgerDays` (3) rolls `economy_entry` rows older than that into `economy_daily_aggregate` and,
  per character or other owner, into `economy_owner_daily_aggregate`, then prunes the raw legs: the panel's economy totals,
  a character's totals and the suspicion window keep counting them, and only the row-level detail (counterparty, exact
  time) stops at that age. `Ro3Emu__ReceiptRetention__MailDays` (2) extracts compact replay keys into
  `mail_delivery_replay` before compacting older `mail/*` receipt payloads. `Ro3Emu__ReceiptRetention__ExpireDays` (3)
  then deletes old single-use receipts whole (monster kills, quest awards of closed days, gathering): none can come back,
  and the ledger audit counts the deleted ones. `0` turns each of these off. The
  `retention` block of `/ro3emu/metrics/persistence` shows how far behind compaction and pruning are and how much of the
  file is free, and the log warns when either falls more than a day behind its window. The space
  freed is reused. A realm created by this version returns it to the disk as retention goes (SQLite's incremental
  auto-vacuum, a few MB per hourly run). An older file keeps its size until it is shrunk once: stop the server and run
  `Ro3Emu.Server --vacuum` (with the same config arguments as the server). It writes a compact copy in incremental mode,
  checks it and swaps it in like `--restore-backup`, keeping the previous file in `data/restore-saved/`; it needs about
  twice the used part of the file free. A database that grew with monster kills before the child results were trimmed
  too (#473) is cleaned the same way after the update: the first runs trim the old receipts in the background, then
  `--vacuum` gives the space back. A clean stop also lets the next start skip its integrity check
  (`Ro3Emu__StartupIntegrityCheckAfterCleanShutdown=true` checks every time); after a crash or a restore it always runs.
- **Stopping with players online**: a stop (Ctrl+C, `systemctl stop`, the panel, `POST /ro3emu/shutdown`) logs every
  online character out and saves it before the process exits. Logouts run at roughly 80 a second, so a full realm
  takes a while; the log reports how many are left every 5 seconds. `Ro3Emu__ShutdownDrainSeconds` (120, from 5 to
  3600) bounds the whole wait; a stop that runs out of time exits without the clean-shutdown marker, and the
  characters still logging out keep only their last periodic save. A service manager must allow that bound plus 30
  seconds: the unit `./server.sh --service` writes sets `TimeoutStopSec=180`; raise it with the setting.
- **Test realm switches** (not the original game, off by default): `Ro3Emu__Testing__AlwaysOpen=true` opens every
  To-Do activity at any hour of any weekday (Survivor Battle, Dragon Coffin Island, Ilmata, the bonfire, Festival
  Invitation, Wedding Crashers, Hunting Challenge, Mock Battle, the Commendation Vault...), each repeating back to back
  with its own length. `Ro3Emu__Testing__UnlimitedRewards=true` lets the weekly and daily reward counts never run out:
  Realm of the Gods and Phantom Realm rewards, MVP rewards, the Commendation Vault's extra awards and Dodo's Request.
  (`"Testing": { "AlwaysOpen": true }` under `Ro3Emu` in `appsettings.json` does the same.) The server warns at startup
  while one is on. A GM turns them on or off without a restart: `!testing alwaysopen on|off`, `!testing unlimited
  on|off`, `!testing reset`, `!testing` to show them; that change lasts until the next start. The Guild League and the
  Territory Wars keep their calendars (`!league`, `!siege open`, `!twpoint`). Details:
  [activities](../systems/activities.md#test-realm-switches-ro3emutesting).
  `Ro3Emu__Testing__WriterCommitDelayMs=<ms>` is for load tests only: every database commit waits that long, as on a
  slow disk. Leave it at 0 on a realm people play on. `Ro3Emu__Testing__LocalUtcOffsetMinutes=<minutes>` (load tests
  only) runs the game's day and week in a fixed zone that far from UTC, to the minute, so the 05:00 daily reset can
  fall inside a measurement window; UTC stays the machine's. `Ro3Emu__Testing__VerifyStatsCache=true` is for the test suite:
  it rebuilds every reused stat sheet to check it, which costs a full build per use.
- **Field-kill checkpoints** (on by default): an ordinary field kill's stackable drops, currencies and EXP are kept in
  memory and written per player about once a minute in one receipt, instead of a database write per kill, which cuts the
  writer's work by about three quarters on a busy realm. A crash (power loss, a killed process) can lose up to the last
  80 s of farming; a normal stop, an update and every trade, award and logout write them first.
  `Ro3Emu__FieldKillCheckpoint__Enabled=false` writes every kill on its own again.
- **One session per account:** a second login takes over from the first. The client runs one instance per PC;
  `Ro3Emu.BotCli` can stand in for extra players when you test alone.

| Hardware | Minimum | Measured target (500 players) |
|---|---|---|
| CPU | 2 cores | at most 2 cores used by the server |
| RAM | 2 GB | at most 2 GB working set |
| Disk | 3 GB plus the game | SSD recommended |

## Running a public test server

A server strangers can reach (a closed test, an open beta) wants a few protections that a server among friends does
not. Each is an option and off by default, so a plain `host` or `server.sh` install behaves as before.

| Option | Default | What it does |
|---|---|---|
| `Ro3Emu:RefuseUnknownAccounts` | `false` | a game login with a name that has no account is refused instead of creating the account: accounts come only from the web panel's sign-up |
| `Ro3Emu:ChatFlood:Enabled` | `false` | chat flood protection for every account not in `Ro3Emu:GmAccounts` (GMs are exempt) |
| `Ro3Emu:ChatFlood:WindowSeconds` | `10` | the window the two line budgets count in |
| `Ro3Emu:ChatFlood:OpenLines` | `5` | lines per window on world, map, recruitment and the other open channels |
| `Ro3Emu:ChatFlood:PrivateLines` | `10` | lines per window on whispers, party, guild and friend-group chat, counted apart |
| `Ro3Emu:ChatFlood:DuplicateSeconds` | `30` | a line with the same text (case and spaces aside) to the same channel or player within this time is dropped; `0` turns it off |
| `Ro3Emu:ChatFlood:MuteSeconds` | `60` | going past a budget mutes the account for this long, on every channel, across relogs |
| `Ro3Emu:ChatCooldowns` | empty (the client's) | the seconds the client waits between two lines on a channel, by ChatChannelConfig `_iID`: `1` world (client 10 s), `2` guild (5 s), `3` party (3 s), `4` nearby (15 s), `5` whisper (0), `6` build (15 s), `7` tree hollow (10 s), `8` recruit (0), `10` tavern (5 s), `11` ritual (5 s); 0 to 3600, e.g. `Ro3Emu__ChatCooldowns__2=0` and `Ro3Emu__ChatCooldowns__3=0`. Sent on login to the client hook (needs the patched client of this release); `AntiCheat:ChatLines` and `ChatFlood` still limit the lines |
| `Ro3Emu:Panel:SignUpsPerAddressPerDay` | `0` (no limit) | accounts the panel's sign-up creates for one client address (an IPv6 one by its /64) in any 24 hours |
| `Ro3Emu:Panel:SignUpsPerHour` | `0` (no limit) | accounts the sign-up creates in any hour from all addresses together, a brake on a sign-up flood from many addresses |

**Accounts.** With `RefuseUnknownAccounts` an unknown name gets the client's own "Incorrect Username or Password"
popup, the same as a wrong password: the client words no other login refusal, and it cannot show a text from the
server there. The server log says `refused, no such account`. So tell your players the sign-up address
(`https://<panel>/register`) wherever they find you. The server warns at startup when the panel or its sign-up is
off, since no account could then be made. Accounts that already exist keep working.

**Chat flood.** The chat budgets stay above the client's own channel cooldowns (world: one line per 5 seconds), so a
player typing normally never meets them. A refused line is shown to nobody. A repeated line just does not go out. When
a mute starts, and on each line tried during it, the player gets the client's own notice "You have been muted until
..." with the end time, in their local time. Dropped lines count against the budget too, so a script that keeps
resending is muted. Mutes are kept in memory: a server restart lifts them. Bans stay on the panel (Admin, Accounts).

**Sign-up limits.** A taken name or a refused sign-up does not use the budget, only an account actually created. The
panel's existing limit still applies on top: `Ro3Emu:LoginAttemptsPerMinute` credential checks (sign-up, login,
password change) per address and minute. Behind a reverse proxy the panel needs `Ro3Emu:Panel:TrustedProxies` to see
the real client address, or every visitor shares the proxy's address and its budget. There is no proof-of-work or
CAPTCHA: the page allows only its own scripts and a plain-http panel has no browser crypto to build one on, so the
per-address and hourly limits do that job.

**Example.** A closed test with the panel behind a TLS proxy (nginx on port 8443, [Behind nginx with
https](panel.md#behind-nginx-with-https)) at `https://playnusky.com:8443`. With the unit `server.sh --service`
installs, put this in `/etc/systemd/system/ro3emu.service.d/closed-test.conf`:

```ini
[Service]
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=Ro3Emu__GmAccounts__0=your-admin-login
Environment=Ro3Emu__RefuseUnknownAccounts=true
Environment=Ro3Emu__Panel__Enabled=true
Environment=Ro3Emu__Panel__Registration=true
Environment=Ro3Emu__Panel__BindAddress=127.0.0.1
Environment=Ro3Emu__Panel__TrustedProxies__0=127.0.0.1
Environment=Ro3Emu__Panel__SignUpsPerAddressPerDay=3
Environment=Ro3Emu__Panel__SignUpsPerHour=30
Environment=Ro3Emu__ChatFlood__Enabled=true
```

then `sudo systemctl daemon-reload && sudo systemctl restart ro3emu`. Players sign up at
`https://playnusky.com:8443/register` and log in to the game with that account; the chat numbers above are the
defaults (`Environment=Ro3Emu__ChatFlood__OpenLines=3` and so on to change one).

## Purchase links

The game's recharge, shop top-up and monthly-card buttons open Genesis' payment page. RO3Emu never sends a
player there: a payment made there reaches Genesis, not your server. Without any option the buttons open
nothing. To send players to your own page (donations, a store), give its address every time you patch the game:

```
RO3Emu.exe join 203.0.113.10 --purchase-url https://example.com/donate
```

`start` and `host` take the option too. Only an `http` or `https` address is accepted. The patcher writes it into the
client hooks it installs; the redirect sits on `UnityEngine.Application.OpenURL`, the call every one of those buttons
ends in (`OpenUrlPatch`, `Ro3Emu.ClientHooks.UrlRewrite`).

