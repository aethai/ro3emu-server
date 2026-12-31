namespace Ro3Emu.Server;

public sealed class ServerOptions
{
    /// <summary>Address the client is told to connect to (server list gate addresses). Must be an IP literal.</summary>
    public string PublicHost { get; set; } = "127.0.0.1";

    /// <summary>
    /// Interface the HTTP and gate ports listen on. Empty: loopback when <see cref="PublicHost"/> is a loopback
    /// address (local play and the tests: no Windows Firewall prompt per test host), otherwise every interface.
    /// </summary>
    public string? BindAddress { get; set; }

    public System.Net.IPAddress ListenAddress() =>
        BindAddress is { Length: > 0 } bind ? System.Net.IPAddress.Parse(bind)
        : System.Net.IPAddress.TryParse(PublicHost, out var host) && System.Net.IPAddress.IsLoopback(host) ? System.Net.IPAddress.Loopback
        : System.Net.IPAddress.Any;

    /// <summary>The web panel's listen address: its own bind address, else the server's.</summary>
    public System.Net.IPAddress PanelListenAddress() =>
        Panel.BindAddress is { Length: > 0 } bind ? System.Net.IPAddress.Parse(bind) : ListenAddress();

    /// <summary>
    /// Only this machine reaches the server: the client is told a loopback address, the game ports and the panel listen
    /// on loopback and no proxy serves the panel (<see cref="Ro3Emu.Panel.PanelOptions.PublicFacing"/>). Local play and
    /// the tests. A public <see cref="PublicHost"/> with a loopback bind is a tunnel (frp, ssh -R, nginx stream): it
    /// delivers strangers to loopback. An address that does not parse counts as public, so a typo never opens GM.
    /// </summary>
    public bool LocalOnly()
    {
        if (!System.Net.IPAddress.TryParse(PublicHost, out var told) || !System.Net.IPAddress.IsLoopback(told)) return false;
        if (BindAddress is { Length: > 0 } bind && !System.Net.IPAddress.TryParse(bind, out _)) return false;
        if (Panel.BindAddress is { Length: > 0 } panel && !System.Net.IPAddress.TryParse(panel, out _)) return false;
        return System.Net.IPAddress.IsLoopback(ListenAddress()) && !Panel.PublicFacing(PanelListenAddress());
    }

    /// <summary>The voice relay serves whenever a port is set (the stream is sealed, so off loopback too).</summary>
    public bool VoiceServed() => Voice.Port > 0;

    /// <summary>The game's time zone, an IANA id such as Europe/Warsaw: the 05:00 daily reset, the week and every event
    /// schedule turn by it. Empty: the machine's own zone. The client shows schedules in the player's own PC zone.</summary>
    public string? TimeZone { get; set; }

    public int HttpPort { get; set; } = 5380;

    public int MicroGatePort { get; set; } = 20000;

    public int GameGatePort { get; set; } = 33100;

    public string DataDir { get; set; } = "data";

    /// <summary>Story dungeons whose encounter scripts are not in the client use the reconstructed waves in
    /// Reconstructed/dungeon-monsters.json (inferred, marked "odtworzone"); off refuses them as before.</summary>
    public bool ReconstructedDungeons { get; set; } = true;

    /// <summary>Field monsters whose Ragnarok Online 1 counterpart is aggressive (rAthena pre-renewal mob_db, listed in
    /// Reconstructed/ro1-aggressive-monsters.json) attack on sight like the client's AIConfig 20000004 monsters. An RO1
    /// reference, not client evidence (inferred); on by default as a trial (owner's decision, 28.10), off changes nothing.</summary>
    public bool Ro1AggressiveMonsters { get; set; } = true;

    /// <summary>The RO1 aggression stays off for a monster on an open field (not a dungeon, town or sandbox) whose own field
    /// spawns hold a common monster (MonsterService.Ro1GateMinSharePercent of the population) more than this many levels
    /// below it (Payon Forest: Greatest General 55 and Elder Willow 34 among Horns 16), so new characters can follow the
    /// story there; bosses and MVPs are never gated; 0 or negative: no gate. (inferred, owner's decision 31.10)</summary>
    public int Ro1AggressiveMaxLevelGap { get; set; } = 15;

    /// <summary>Monsters whose Ragnarok Online 1 counterpart is much tougher than the client makes them get the RO1 HP
    /// (Reconstructed/ro1-monster-hp.json: the Pupa, 4 HP in the client, 427 here). An RO1 reference, not
    /// client evidence (inferred). Off by default: the client cuts their HP on purpose (_kAttriScale), so the 1:1 server
    /// keeps it; an operator who wants the RO1 feel turns it on.</summary>
    public bool Ro1MonsterHp { get; set; }

    /// <summary>A pet in the active setup plan walks beside its owner as a type-7 world unit (PetFollowerService). Off by
    /// default: the client shows a deployed pet only in its guardian skill (LC_Scene_Sync._useInSkill, petConfigId, a local
    /// model effect), and its only follower, PendantType.PetFollow, has no PendantConfig row while LC_PetHelper.IsFollowPet
    /// returns false. The projection is (inferred), kept for an operator who wants the pet visible.</summary>
    public bool PetWorldFollower { get; set; }

    /// <summary>A battle mount rider (Peco Peco, dragon, gryphon, Madogear, wolf) who dies is put back on it when revived
    /// (MountService.RemountAfterReviveAsync). Off by default: a dead rider is taken off its mount and calling it
    /// again is left to the player; this is the emulator's own addition for an operator who wants it.</summary>
    public bool RemountBattleMountOnRevive { get; set; }

    /// <summary>Bonus Time a player switched off with time left stays off across the 05:00 reset (WildAfkService.Restore);
    /// a switch that is off because the time ran out is still turned on. Off by default: the client's UIWords 37014 says
    /// the switch "will automatically reactivate at 5:00 the next day"; this is the emulator's own addition.</summary>
    public bool BonusTimeKeepsSwitchOff { get; set; }

    /// <summary>An optional night look (NightCycleService, docs/systems/night-cycle.md): each player's client draws a dark
    /// layer over the world by the PC clock (dusk 17-19, night 19-05, dawn 05-06), in towns and fields only. Off by default:
    /// the original game has no day and night (MapConfig _iWeather is 0 on every map and the client has no weather, sky or
    /// time-of-day module), so this is the emulator's own addition for an operator who wants it.</summary>
    public bool NightCycle { get; set; }

    /// <summary>Show overhead guild names and emblems on every map (Ro3Emu.ClientHooks.GuildOverhead, #517). Off by
    /// default: the original client shows them only on the three maps whose MapConfig._iShowNamePara enables ShowGuildName
    /// and ShowGuildIcon (plus escort carts). When on, the server sends "guildoverhead on" (message 77012) on login so the
    /// client hook lifts the per-map limit everywhere.</summary>
    public bool GuildOverheadAllMaps { get; set; }

    /// <summary>
    /// The To-Do panel's Activity (item 5) builds up over the game week and resets on Monday 05:00, with its five
    /// boxes (GenericStageRewardsConfig type 7) at seven times their _iScore and claimable once a week, and a Bonus Time
    /// bank of two weeks of daily allowance (DailyActivityService, WildAfkService). Off by default: the original client
    /// data has no weekly mode (UI_Sys_ActivityCalenderWidgetCtrl reads the type-7 rows' _iScore as they are, the bar
    /// caps at PublicMaxActivityLevel 120 and Localization_en says Bonus Time is restored daily). The emulator's own
    /// choice for a client modified to show the week (inferred: 140-700 and 840 minutes are such a client's figures, not
    /// the tables'). Data that is already weekly (the Genesis client since 2026-12: every point-paying DailyActivityConfig
    /// row resets on 105, boxes 7011-7015 score 140-700, PublicParamConfig OnHookPointsLimit) gets the week from the
    /// tables whatever this says, and the scores and the bank are then the tables' own (DailyActivityService.WeeklyData).
    /// </summary>
    public bool WeeklyActivity { get; set; }

    /// <summary>
    /// The zlib level of everything the gates send. Fastest by default: on the test server (60 fighters, 2.12) it took
    /// 17% less process CPU than Optimal for 16% more outbound traffic, the game loop unchanged (the deflate runs on the
    /// connections' writers). A host that pays for its traffic sets Optimal or SmallestSize; the client inflates any level.
    /// </summary>
    public System.IO.Compression.CompressionLevel OutboundCompression { get; set; } = System.IO.Compression.CompressionLevel.Fastest;

    /// <summary>
    /// The HP and SP a player meditating out of combat (emote 10001) recovers per tick, in percent of its normal recovery.
    /// 100, the original, by default: the client gives meditation no recovery of its own (#633), so anything above is the
    /// server's choice. Accepted from 100 to 1000.
    /// </summary>
    public int MeditationRecoveryPercent { get; set; } = 100;

    /// <summary>
    /// Each pet faction's own bonus (#685): PetBaseConfig _iCamp to [AttributeConfig id, value] entries, as
    /// PublicParamConfig.PetCampDestinyAttribute holds them (the value in 1/10000 of the attribute's _iPreAttri, from 0 to
    /// 10000). Empty by default, the original: the client reads the Destiny row for every camp (PetCampRules), so all four
    /// factions give the same bonus. A camp left out keeps that row. The login sends the lists ("petcamp" over message
    /// 77012) to the client hook Ro3Emu.ClientHooks.PetCampBonus, so the pet panels show the bonus the server applies.
    /// </summary>
    public Dictionary<int, Dictionary<int, int>> PetCampAttributes { get; set; } = [];

    /// <summary>
    /// How long a stop (Ctrl+C, SIGTERM, the panel, POST /ro3emu/shutdown) waits for every online character to be logged
    /// out and saved before the process exits. Logouts run one after another at roughly 80 a second, so 120 seconds covers
    /// a few thousand players; a stop that runs out of time exits without the clean-shutdown marker. Accepted from 5 to
    /// 3600. A service manager must allow more than this plus 30 seconds (systemd TimeoutStopSec, docs/guide/hosting.md).
    /// </summary>
    public int ShutdownDrainSeconds { get; set; } = 120;

    /// <summary>
    /// A kill that only adds to currencies and existing stacks holds its bag sync (5009) until the player has not killed
    /// for this many milliseconds, then one 5009 carries everything (Game/Character/KillBagSync.cs, inferred; server
    /// tuning): one 5009 per kill made the client stall for about 100 ms on every kill (#708). 0 sends one 5009 per kill.
    /// Accepted from 0 to 10000.
    /// </summary>
    public int KillBagSyncMs { get; set; } = 2000;

    /// <summary>The longest a held kill bag sync waits while the player keeps killing, in milliseconds (at least
    /// <see cref="KillBagSyncMs"/>). Accepted from 0 to 60000.</summary>
    public int KillBagSyncMaxMs { get; set; } = 15000;

    /// <summary>Game-message JSON log (data/logs/traffic-*.jsonl): "off", "on" or a comma-separated account list.
    /// Formatting and writes run off the game loop; keep it off for load tests and production.</summary>
    public string TrafficLog { get; set; } = "off";

    /// <summary>Parse client config tables and load Rift and field MVP maps before the gates open (tools/run-server.ps1 turns it on). Off by
    /// default so the hundreds of short-lived test hosts load only the tables they touch.</summary>
    public bool PreloadGameData { get; set; }

    /// <summary>Collect young generations after preloading, before the loop and gates start. Only for a
    /// dedicated server process, since a collection affects all hosts sharing the process.</summary>
    public bool CollectAfterPreload { get; set; }

    /// <summary>
    /// Folder with the data exported from the client: config/ (tools/ConfigExport), sceneeditor/ and nav/
    /// (tools/WorldData); default DataDir.
    /// </summary>
    public string? GameDataDir { get; set; }

    /// <summary>
    /// Walk check (SceneService.AcceptWalkAsync): the distance budget of the speed attribute and the client's nav grid.
    /// "enforce" (default) snaps a refused walk back to the last good position, "log" only reports it (CheatMonitor), "off"
    /// skips the check. A walk to a position that is not a number is refused in every mode but "off".
    /// </summary>
    public string WalkCheck { get; set; } = "enforce";

    /// <summary>
    /// Travel check (SceneService.Travel): which raw 30012 and 30131 requests a client may send. "enforce" (default) refuses
    /// the others, "log" counts them and lets them through (CheatMonitor), "off" skips the check.
    /// </summary>
    public string TravelCheck { get; set; } = "enforce";

    /// <summary>
    /// Debugging only: holds every game gate frame sent to a client this long before it goes out (PhonestChannel.SendDelay),
    /// in order, so a local client plays as at that ping (a round trip of about this much). 0 (default) sends at once.
    /// </summary>
    public int DebugSendDelayMs { get; set; }

    /// <summary>Anti-cheat limits and the web panel's suspicious-activity thresholds (CheatMonitor, docs/systems/anticheat.md).</summary>
    public AntiCheatOptions AntiCheat { get; set; } = new();

    public int ClusterId { get; set; } = 1;

    public string ClusterName { get; set; } = "RO3Emu";

    /// <summary>The server (area) inside the cluster: the login screen shows the cluster name above it.</summary>
    public string AreaName { get; set; } = "Prontera";

    /// <summary>
    /// Stall title limit in characters. The original's PublicParamConfig.StallsNameCharacterLimit (10) was sized for
    /// Chinese; English titles need more. ClientHooks.LuaPatches sets the client's input limit to the same value.
    /// </summary>
    public int StallNameMaxLength { get; set; } = 24;

    /// <summary>
    /// The live season playbook (SeasonService). 101 is the only one this client has season content for; a value
    /// set in game with "!season" overrides it.
    /// </summary>
    public int PlayBook { get; set; } = 101;

    /// <summary>The season's first day, yyyy-MM-dd; empty means the server's first start (kept in the database).</summary>
    public string? SeasonStart { get; set; }

    /// <summary>
    /// Owner policy (2026-10-11): every piece of content the client can show is playable. Off by default so the tests
    /// keep pinning the original's rules; appsettings.json turns it on for the real server.
    /// </summary>
    public OpenContentOptions OpenContent { get; set; } = new();

    /// <summary>Battle pass policy: the premium track is free for now.</summary>
    public PassOptions Pass { get; set; } = new();

    /// <summary>Paid products and top-ups: free for now (owner decision 2026-10-31).</summary>
    public ShopOptions Shop { get; set; } = new();

    /// <summary>
    /// Accounts allowed to use GM commands in game ("!" lines in chat, the client's GM panel, 1031/1034). Empty:
    /// <see cref="GmOpenWhenEmpty"/> decides. docs/guide/gm-access.md.
    /// </summary>
    public string[] GmAccounts { get; set; } = [];

    /// <summary>
    /// What an empty <see cref="GmAccounts"/> means in game: true = every account has GM (research server, tests,
    /// local play), false = nobody has GM. Left unset, ServerHost decides: true only on a server that only this machine
    /// reaches (<see cref="LocalOnly"/>) and that was not set to Production explicitly (ASPNETCORE_ENVIRONMENT,
    /// DOTNET_ENVIRONMENT or --environment); false on a public bind, behind a proxy, or in Production. The loopback
    /// HTTP POST /ro3emu/gm (the operator's tools) keeps the old rule either way: empty = every account.
    /// </summary>
    public bool? GmOpenWhenEmpty { get; set; }

    /// <summary>The web control panel on its own port (docs/guide/panel.md).</summary>
    public Ro3Emu.Panel.PanelOptions Panel { get; set; } = new();

    /// <summary>In-game bug reports (FeedbackService, docs/guide/feedback.md).</summary>
    public FeedbackOptions Feedback { get; set; } = new();

    /// <summary>In-process players that populate the towns of a single-player realm (Game/Bots). Off by default.</summary>
    public SoloWorldOptions SoloWorld { get; set; } = new();

    /// <summary>Database copies in DataDir/backups (DatabaseBackup).</summary>
    public BackupOptions Backup { get; set; } = new();

    /// <summary>SQLite page cache of the database writer, in MB (inferred; server tuning). The writer's indexes (receipts,
    /// sources, ledger legs, items) outgrow a small cache on a realm of several GB, and every miss is a disk read inside a
    /// write transaction that every other save waits behind.</summary>
    public int WriterCacheMegabytes { get; set; } = 256;

    /// <summary>Every this many minutes the server log gets where the game loop spent its time (LoopProfileLog; 0 off).</summary>
    public int LoopProfileLogMinutes { get; set; } = 10;

    /// <summary>Capture slow ticks or late starts to DataDir/tick-recorder at this many milliseconds (0 off).</summary>
    public int TickRecorderMs { get; set; }

    internal void ValidateLoopDiagnostics(string parameter)
    {
        if (LoopProfileLogMinutes is < 0 or > 1440)
            throw new ArgumentOutOfRangeException(parameter, LoopProfileLogMinutes,
                "Ro3Emu:LoopProfileLogMinutes must be from 0 (off) to 1440.");
        if (TickRecorderMs is < 0 or > 60000)
            throw new ArgumentOutOfRangeException(parameter, TickRecorderMs,
                "Ro3Emu:TickRecorderMs must be from 0 (off) to 60000.");
    }

    /// <summary>Run SQLite PRAGMA quick_check(5) on startup before opening the writer. Fails fast on a corrupt file.</summary>
    public bool StartupIntegrityCheck { get; set; } = true;

    /// <summary>When true (with StartupIntegrityCheck), run full PRAGMA integrity_check(5) instead of quick_check(5) at startup.</summary>
    public bool StartupFullIntegrityCheck { get; set; }

    /// <summary>Check at startup even when the last close was clean and the file is unchanged since (Accounts.CleanShutdown).
    /// Off by default: after a crash, a restore or any change to the file the check always runs.</summary>
    public bool StartupIntegrityCheckAfterCleanShutdown { get; set; }

    /// <summary>The web panel's update manager (Updates.UpdateManager, docs/guide/panel.md).</summary>
    public UpdateOptions Updates { get; set; } = new();

    /// <summary>How long economic receipts keep their payload and outcome bytes (ReceiptRetention).</summary>
    public ReceiptRetentionOptions ReceiptRetention { get; set; } = new();

    /// <summary>
    /// Credential checks (SDK login, character deletion) one remote address may make per minute; past it the server
    /// answers 429 without hashing. Each check costs a 100 000-round PBKDF2 hash, and logins register accounts.
    /// Loopback is exempt (local play, the load tests, RO3Emu.exe); behind a reverse proxy every player shares the
    /// proxy's address, so raise this there.
    /// </summary>
    public int LoginAttemptsPerMinute { get; set; } = 20;

    /// <summary>Tests: the credential limit and the gift code address limit apply to loopback too.</summary>
    public bool LoginLimitIncludesLoopback { get; set; }

    /// <summary>
    /// The operator token the loopback tools (/ro3emu/gm, /shutdown, /online, /reports, /metrics) must send in
    /// X-Ro3Emu-Operator (Http.OperatorToken). Unset: a random one, kept in DataDir/operator.token. Set (at least 32
    /// characters): this one, also written to that file, for scripts that already hold a secret.
    /// </summary>
    public string? OperatorToken { get; set; }

    /// <summary>
    /// A game login (SDK login) with an account name that has no account is refused instead of creating the account,
    /// so accounts come only from the web panel's sign-up (a closed test). The client shows its wrong-credentials
    /// popup, as for a wrong password. Off: the first login creates the account, as before.
    /// </summary>
    public bool RefuseUnknownAccounts { get; set; }

    /// <summary>Chat flood protection (ChatService.Flood.cs). Off by default.</summary>
    public ChatFloodOptions ChatFlood { get; set; } = new();

    /// <summary>
    /// The cooldown the client keeps between two lines on a chat channel (#632): ChatChannelConfig _iID (1 world, 2 guild,
    /// 3 party ...) to seconds, from 0 to 3600. Empty by default: the client's own _iCD. The client alone keeps the
    /// cooldown (tip 34047), so the server sends the listed channels on login ("chatcd" over message 77012) and the
    /// client hook Ro3Emu.ClientHooks.ChatCooldown answers them; AntiCheat:ChatLines and ChatFlood still apply.
    /// </summary>
    public Dictionary<int, int> ChatCooldowns { get; set; } = [];

    /// <summary>
    /// Gift code attempts (POST /gift-card/use/v2, docs/systems/gift-codes.md) one remote address, and separately one
    /// account, may make per minute; past it the server answers the refusal code GiftCardRateLimited without looking
    /// the code up. Loopback is exempt from the address budget, as for <see cref="LoginAttemptsPerMinute"/>, but not
    /// from the account budget. Behind a reverse proxy every player shares the proxy's address, so raise this there.
    /// </summary>
    public int GiftCodeAttemptsPerMinute { get; set; } = 10;

    /// <summary>Chat voice messages (ChatService.Voice): clips the client hooks record, kept in memory for fetching.</summary>
    public ChatVoiceOptions ChatVoice { get; set; } = new();

    /// <summary>Team voice relay proof of concept (Voice/, docs TBD). Off until a port is set.</summary>
    public VoiceOptions Voice { get; set; } = new();

    /// <summary>(inferred) Locally configured text blocklist; the original service's sensitive-word dictionary is unavailable.</summary>
    public string[] GuildBlockedWords { get; set; } = [];

    /// <summary>
    /// "responders" (as the client says): a guild costs GuildCreateCostShow and is founded through GuildResponsePeopleLimit
    /// responders within GuildResponseTimeLimit, or the founder gets the cost back by mail; the create widget's toggle only
    /// waives the founder's approval of each response. "instant": a host's shortcut, a guild is free and Normal at once.
    /// </summary>
    public string GuildFounding { get; set; } = "responders";

    /// <summary>
    /// Guild League registration's membership threshold. Unset: GuildSettingConfig GuildLeaguePeopleNum (40, read as the
    /// "Guild membership reaches ${1}" requirement, inferred). A small realm or a test can lower it.
    /// </summary>
    public int? GuildLeagueMinMembers { get; set; }

    /// <summary>Turns the Guild League off: no draw, no letters, the ladder unchanged; a tournament under way stops after the
    /// matches already fought are rewarded. Default false, the original calendar. Turned off again, the League wakes at the
    /// next tournament's registration.</summary>
    public bool GuildLeagueAsleep { get; set; }

    /// <summary>With fewer registered guilds than this the Guild League sleeps the same way until the next registration.
    /// 0 = never.</summary>
    public int GuildLeagueMinGuilds { get; set; }

    /// <summary>
    /// Seconds an in-game role stays in the world after its game socket drops, waiting for the client's silent
    /// reconnect (Phonest ConnectServerReq ReConnection). 60 is the reference
    /// AVATAR_LOSE_CONNECTION_TIMEOUT_SECONDS; it must exceed the client's 20 s + 10 s budgets. 0 turns grace off.
    /// </summary>
    public int ReconnectGraceSeconds { get; set; } = 60;

    /// <summary>
    /// Seconds a scene load (a map change, a line switch, entering the world) may take before the role must reconnect
    /// (SceneService.ExpireLineLoad). The client names no deadline, so the value is (inferred). It was 30, which dropped
    /// slower PCs on a busy realm: a live server running a fork saw 615 such timeouts in a day at 30 s and none in its
    /// first 112 loads at 90 s. Each timeout is logged with its map and the deadline.
    /// </summary>
    public int SceneLoadTimeoutSeconds { get; set; } = 90;

    /// <summary>
    /// TEST AID, not original behaviour: Survivor Battle (match entry 2) starts with this many entrants in teams of
    /// <see cref="ChickenTestTeamSize"/> instead of EatChickenMatchConfig's 100 in teams of 5 (the client gives no sign of
    /// server-side filler bots). 0 keeps the config. GM "!chicken shape" sets the same in memory.
    /// </summary>
    public int ChickenTestPlayers { get; set; }
    public int ChickenTestTeamSize { get; set; }

    /// <summary>
    /// (inferred) Seconds of a Realm of the Gods raid's preparation phase: the boss waits until the team leader presses the
    /// scene's "Start Battle" button (DungeonLua_30201xx DungeonBase.FunctionButtons, sent as 30125) or this time runs out.
    /// The client has the button, not the phase length.
    /// </summary>
    public int RaidPreparationSeconds { get; set; } = 120;

    /// <summary>
    /// Pace of the scripted scenes' own timers (the hide-and-seek rounds), in percent of their reconstructed length:
    /// 100 plays them as designed, a test makes them shorter.
    /// </summary>
    public int ScriptedScenePacePercent { get; set; } = 100;

    /// <summary>
    /// Fewer of one monster on one map (Ro3Emu:SpawnLimits). Empty by default: every spawn pool group creates as many as the
    /// client's own scene data says (docs/systems/monster-ai.md). A rule only lowers the count a pool group rolls for its NPC
    /// at the first spawn of a map line; respawns replace each defeated monster one for one.
    /// </summary>
    public List<SpawnLimitRule> SpawnLimits { get; set; } = [];

    /// <summary>
    /// More (or less) EXP from the monsters of the open field, by the killer's base level (Ro3Emu:FieldExpRates). Empty by
    /// default: a kill pays what the client's drop tables say (docs/systems/monster-ai.md). The first rule whose level range
    /// holds the killer's level scales that kill's Base EXP, and the Job EXP that equals it, by its percent. (inferred: the
    /// original had no such knob.)
    /// </summary>
    public List<FieldExpRule> FieldExpRates { get; set; } = [];

    /// <summary>
    /// Kill EXP shared with the killer's party (Ro3Emu:PartyExpShare). On by default (owner, 27 Nov 2026), Split. The client
    /// says nothing on how the original split a kill's EXP; its party tip only promises the TeamExpBuffNum bonus for
    /// fighting together on one field map (Localization 24112-24116). `Enabled: false` gives a kill's EXP to the killer
    /// alone. (inferred)
    /// </summary>
    public PartyExpShareOptions PartyExpShare { get; set; } = new();

    /// <summary>
    /// Field-kill checkpoints (Ro3Emu:FieldKillCheckpoint, architecture stage C, inferred server tuning): an ordinary field
    /// kill that only adds stackable drops, currencies and EXP without a level change applies in memory at once and is
    /// written with the role's other such kills in one receipt every <see cref="FieldKillCheckpointOptions.IntervalMs"/>.
    /// A hard crash can lose that window; every trade, award, level change and logout writes it first. On by default;
    /// Ro3Emu__FieldKillCheckpoint__Enabled=false writes every kill on its own (each with its own receipt).
    /// </summary>
    public FieldKillCheckpointOptions FieldKillCheckpoint { get; set; } = new();

    /// <summary>
    /// (inferred) Star Cores drop for roles with the Astral Level open (ParagonService.StarCoreDrops). The client data gives
    /// them no source; false turns the reconstructed drop off.
    /// </summary>
    public bool StarCoreDrops { get; set; } = true;

    /// <summary>
    /// (inferred) Chance in percent that an MVP kill drops a Lord's Mane, the Starshatter Dragon's unseal material, to one
    /// participant (MvpService). The client data gives it no source; 0 turns it off.
    /// </summary>
    public int LordsManePercent { get; set; } = 10;

    /// <summary>
    /// (inferred) Chance in percent that a boss kill drops a title Crest of the boss level's tier (TitleService). The
    /// client data gives the Crests no source; 0 turns it off.
    /// </summary>
    public int TitleCrestPercent { get; set; } = 25;

    /// <summary>
    /// (inferred) Every Tavern active day (20 minutes in a room) also brings one higher drink: Grape Wine every 7th
    /// active day, Craft Brew every 3rd, Gingerbread otherwise (TavernService). The client data gives only Hot Cocoa a
    /// source (the daily quest's award); false leaves it at that.
    /// </summary>
    public bool TavernDayDrinks { get; set; } = true;

    /// <summary>
    /// (inferred) Seconds from a raid boss fight's start to its enrage, against which the Final Trial "more than N minutes
    /// remaining until enrage" honors (TenGameplayFinalTrialConfig, condition 7004) are judged. The enrage timer lives in
    /// the boss's server script, which the client does not carry.
    /// </summary>
    public int RaidEnrageSeconds { get; set; } = 600;

    /// <summary>Boss special skills (BossSkillSets, MonsterService.BossSkills): the scheduler's inferred numbers.</summary>
    public BossSkillOptions BossSkills { get; set; } = new();

    /// <summary>
    /// TEST AIDS, not original behaviour (Ro3Emu:Testing, docs/guide/hosting.md): To-Do activities open at any hour and
    /// rewards that never run out, so testers need not wait for a weekday or a weekly reset. All off by default; GM
    /// "!testing" changes them in memory.
    /// </summary>
    public TestingOptions Testing { get; set; } = new();

    /// <summary>The split of the game loop (stage E). Off here; the released server turns it on (ShippedDefaults).</summary>
    public LoopOptions Loops { get; set; } = new();
}

/// <summary>
/// The split of the game loop into a world loop and map loops (stage E of the architecture plan). Today every "loop" is
/// the one game loop thread: with <see cref="MapLoops"/> above 0 the server only places maps on logical map loops and
/// counts work that touches a session another loop would own (/ro3emu/metrics/shards). Nothing behaves differently.
/// </summary>
public sealed class LoopOptions
{
    /// <summary>Logical map loops; 0 (default) turns the accounting off. Accepted from 0 to 64.</summary>
    public int MapLoops { get; set; }

    /// <summary>
    /// Stage E2.0, for tests and soaks: a hop to another logical loop yields to the loop's queue on its way there and on its
    /// way back, as a message between threads would, so other work runs between the hop's queueing, its work and the
    /// caller's continuation. Off (default) a hop runs inline. Only with <see cref="MapLoops"/> above 0.
    /// </summary>
    public bool YieldHops { get; set; }

    /// <summary>
    /// Stage E2.3: each map loop runs on a thread of its own besides the world's (GameLoop lanes); a hop to another loop is
    /// a message to its thread. Off (default) one thread runs every logical loop. Only with <see cref="MapLoops"/> above 0.
    /// The released server runs with it on (ShippedDefaults); <c>Ro3Emu__Loops__Threads=false</c> goes back to one thread.
    /// </summary>
    public bool Threads { get; set; }

    /// <summary>Spread the map threads' tick deadlines over the world's 50 ms interval.
    /// Opt in only with threaded lanes. Does not change the rate or run missed ticks.</summary>
    public bool StaggerTicks { get; set; }
}

/// <summary>
/// A single-player realm's in-process players (Game/Bots): not the original game. They log in through the same handlers
/// as clients, stand in the towns and are shown to players; nothing of theirs is saved after their creation. Run them on
/// a realm of their own (its own DataDir): their accounts and roles live in that database.
/// </summary>
public sealed class SoloWorldOptions
{
    /// <summary>How many bots log in at start; 0 (default) turns the feature off. Accepted from 0 to 5000.</summary>
    public int Bots { get; set; }

    /// <summary>The towns bots are spread over (scene ids), each filled below its public line's soft limit so a player
    /// shares the first line with them. Unset: <see cref="DefaultTowns"/>.</summary>
    public long[]? Towns { get; set; }

    /// <summary>Prontera, Izlude, Payon, Archer Village, Geffen, Morroc, Alberta: outdoor towns the client loads, with nav grids
    /// and public lines (MapConfig _iRoleAlert 200 or 75).</summary>
    public static readonly long[] DefaultTowns = [10100, 10101, 10200, 10201, 10300, 10500, 10600];

    /// <summary>The field maps farming bots fight on (scene ids), whatever their monsters' levels. Unset: every hunting map
    /// of the client data, each bot on one that suits its level (Game/Bots/BotFields.cs).</summary>
    public long[]? Fields { get; set; }

    /// <summary>The share of bots that hunt (0 to 1, inferred default 0.65), each field filled to its room at most; the rest
    /// stand in the towns.</summary>
    public double FieldShare { get; set; } = 0.65;

    /// <summary>The highest level that hunts on a field, and the highest monster level a bot attacks (inferred default 35): bots
    /// fight with the normal attack only, which stops holding its own against the monsters above it (from level 39-40 ordinary
    /// monsters hit far harder, AttriMonsterConfig). A higher hunter stays offline.</summary>
    public int FarmMaxLevel { get; set; } = 35;
}

/// <summary>
/// Switches for test realms (Game/TestingSwitches.cs). None of them is the original game's behaviour; the server logs a
/// warning at startup while one is on.
/// </summary>
public sealed class TestingOptions
{
    /// <summary>Every To-Do activity (DailyActivityConfig) counts as open now, any weekday and hour: its occurrence repeats
    /// back to back with its own length, phases included. The Guild League and Territory Wars rows keep their calendars.</summary>
    public bool AlwaysOpen { get; set; }

    /// <summary>Reward allowances and attempt counters never run out: dungeon reward counts (Realm of the Gods, Phantom
    /// Realm), MVP daily reward counts, the Commendation Vault extra awards and Dodo's Request.</summary>
    public bool UnlimitedRewards { get; set; }

    /// <summary>Load tests only: the database writer sleeps this long (0-1000 ms) before every commit, emulating a slow
    /// disk such as a VPS one, so loop waits on the writer reproduce on a fast local disk. 0 is off.</summary>
    public int WriterCommitDelayMs { get; set; }

    /// <summary>Load tests only: the game's local time zone as a fixed offset from UTC, in minutes (-840 to 840), instead
    /// of the machine's. Like starting the server with TZ=Etc/GMT-N, but to the minute, so the 05:00 daily reset can be put
    /// inside a measurement window. UTC is unchanged. Null keeps the machine's zone.</summary>
    public int? LocalUtcOffsetMinutes { get; set; }

    /// <summary>Tests only: every reuse of a memoized stat sheet (CharacterStatsService.Stats) is compared with a fresh
    /// build and a difference throws, so a state change the memo does not notice fails the test that makes it.</summary>
    public bool VerifyStatsCache { get; set; }
}

/// <summary>
/// The boss skill scheduler. The skill rows, their cooldowns, cast and action times, ranges, damage and buffs come from
/// SkillConfig; the original server's AI scripts that decided when to cast are not in the client, so every number here
/// is (inferred) and can be tuned without a code change.
/// </summary>
public sealed class BossSkillOptions
{
    /// <summary>Off: bosses only swing their normal attack, as before the scheduler.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Delay after a boss engages before its first special skill.</summary>
    public int FirstCastDelayMs { get; set; } = 3000;

    /// <summary>Pause after a special's action ends before the next one (the boss swings meanwhile); a row's longer
    /// _iPubCD wins.</summary>
    public int GlobalCooldownMs { get; set; } = 2000;

    /// <summary>Cooldown of a skill whose family carries only placeholder cooldowns (every row 0-2 s: Realm of the
    /// Gods, story Baphomet and Pharaoh), where the encounter script set the pace.</summary>
    public int PlaceholderCooldownMs { get; set; } = 15000;

    /// <summary>HP percent at which a boss with phase variants enters each next phase (phase 1, phase 2...).</summary>
    public int[] PhaseHpPercents { get; set; } = [50, 25];

    /// <summary>Area radius (m) when neither the row nor its show template gives one.</summary>
    public float DefaultRadius { get; set; } = 5f;

    /// <summary>Longest distance (m) to its target at which a boss starts a targeted skill; rows with "anywhere"
    /// ranges (_iDistanceMax 9999) are capped to it.</summary>
    public float MaxReach { get; set; } = 15f;

    /// <summary>Most hits one cast lands (a show's attack points; Ring of Light has three).</summary>
    public int MaxHitsPerCast { get; set; } = 6;

    /// <summary>Boss skill damage as a percent of the row's formula result.</summary>
    public int DamagePercent { get; set; } = 100;

    /// <summary>Minions of a summon skill whose description gives no count.</summary>
    public int SummonCount { get; set; } = 3;

    /// <summary>Life of a summoned minion without a self-destruct born buff.</summary>
    public int SummonLifeMs { get; set; } = 30000;
}

/// <summary>
/// Compaction of old economic receipts (Accounts/ReceiptRetention.cs, docs/guide/hosting.md). Every row, hash, child
/// receipt, revision, ledger leg and source claim stays; only the payload and outcome bytes of receipts older than
/// <see cref="Days"/> are dropped.
/// </summary>
public sealed class ReceiptRetentionOptions
{
    /// <summary>Age in days after which a receipt is compacted (1); 0 keeps every receipt whole. A replay follows a lost
    /// acknowledgement or a crash within seconds, so the window only bounds how far back the offline audit re-checks intents.</summary>
    public int Days { get; set; } = 1;

    /// <summary>Receipts compacted per writer transaction.</summary>
    public int BatchSize { get; set; } = 500;

    /// <summary>Minutes between compaction runs (the first runs a few minutes after startup).</summary>
    public int IntervalMinutes { get; set; } = 60;

    /// <summary>Age in days after which economy_entry rows are rolled into economy_daily_aggregate and, per owner, into
    /// economy_owner_daily_aggregate, then pruned (3); 0 keeps raw legs forever. The legs are the widest rows of a farming realm
    /// (issue #667). The panel's suspicion window and per-character totals add the per-owner sums, so only the row-level detail
    /// (counterparty, exact time) stops at this age: 3 days covers the panel's 24 h tab and a weekend (inferred; server tuning).</summary>
    public int LedgerDays { get; set; } = 3;

    /// <summary>Age in days after which mail/* receipt payloads are compacted once their replay keys are stored in
    /// mail_delivery_replay (2); 0 keeps mail receipts whole. A late repeat of a delivery is still answered from the replay key.</summary>
    public int MailDays { get; set; } = 2;

    /// <summary>Age in days after which a single-use receipt (a monster kill, a closed quest window, a gathering...) is deleted
    /// whole (3), once it is compacted and its legs are pruned; never before <see cref="Days"/>, <see cref="LedgerDays"/> or
    /// <see cref="MailDays"/>. Its key cannot recur, so nothing can need it back (Accounts.Persistence.SingleUseSources, issue
    /// #667). 0 keeps them compacted forever.</summary>
    public int ExpireDays { get; set; } = 3;
}

/// <summary>In-game bug reports: the menu's Feedback button and "/bug" in chat (FeedbackService).</summary>
public sealed class FeedbackOptions
{
    /// <summary>Longest report text kept (characters); longer text is cut and marked truncated.</summary>
    public int MaxLength { get; set; } = 1000;

    /// <summary>Server log lines about the player stored with a report (RecentLogBuffer); 0 keeps none and leaves the
    /// buffer out of the logging pipeline.</summary>
    public int ContextLines { get; set; } = 40;

    /// <summary>How far back those log lines may reach.</summary>
    public int ContextMinutes { get; set; } = 15;

    /// <summary>Minimum seconds between two reports of one account.</summary>
    public int CooldownSeconds { get; set; } = 5;

    /// <summary>
    /// A Discord channel webhook (https://discord.com/api/webhooks/...): each stored report is also posted there. Unset
    /// keeps reports in the file only. The URL lets anyone post to that channel, so keep it out of committed config.
    /// </summary>
    public string? DiscordWebhookUrl { get; set; }
}

/// <summary>
/// Ro3Emu:ChatFlood (Game.ChatFloodGuard): per-account chat limits for a public server, off by default. The numbers
/// stay above the client's own channel cooldowns (ChatChannelConfig _iCD: world 10 s), so an unmodified client typing
/// at its fastest is never refused. GM accounts (Ro3Emu:GmAccounts) are exempt.
/// </summary>
public sealed class ChatFloodOptions
{
    public bool Enabled { get; set; }

    /// <summary>The window the two line budgets count in.</summary>
    public int WindowSeconds { get; set; } = 10;

    /// <summary>Lines per window on the open channels: world, map, recruitment and every other channel anyone can join.</summary>
    public int OpenLines { get; set; } = 5;

    /// <summary>Lines per window on whispers, party, guild and friend-group chat, counted apart from the open channels.</summary>
    public int PrivateLines { get; set; } = 10;

    /// <summary>A line whose text (letter case and spaces aside) went to the same channel or player this many seconds
    /// before is dropped; 0 turns the check off.</summary>
    public int DuplicateSeconds { get; set; } = 30;

    /// <summary>How long an account that went past a budget cannot chat.</summary>
    public int MuteSeconds { get; set; } = 60;
}

/// <summary>
/// The update manager of the web panel's Server control (Updates.UpdateManager): the releases on GitHub, a checked
/// download and an install or rollback planned like a restart (docs/guide/panel.md, Updates).
/// </summary>
public sealed class UpdateOptions
{
    /// <summary>Ask GitHub for new releases: when the page asks and every <see cref="CheckHours"/>. Off: no request leaves
    /// the server and the page shows the installed version only.</summary>
    public bool Check { get; set; } = true;

    /// <summary>The GitHub repository whose releases are offered (owner/name).</summary>
    public string Repository { get; set; } = "aethai/ro3emu-server";

    /// <summary>Hours between two checks in the background; at least 1.</summary>
    public double CheckHours { get; set; } = 6;

    /// <summary>The GitHub API's address. Another one (a local copy of the releases list) is for testing; its own
    /// address may then serve the downloads too.</summary>
    public string ApiUrl { get; set; } = "https://api.github.com";

    /// <summary>
    /// How the server is run, which decides whether the page can install: auto (found from the environment), systemd,
    /// service (a Windows service wrapper that restarts it), docker, app (RO3Emu.exe or the launcher) or manual.
    /// </summary>
    public string Hosting { get; set; } = "auto";

    /// <summary>The release folder the server runs from (the one with server/ and RO3Emu). Empty: the folder above
    /// the server's own executable when it is a release's.</summary>
    public string? InstallDir { get; set; }
}

/// <summary>
/// Database copies (DatabaseBackup): one at start and one every <see cref="IntervalHours"/>. The receipt tables make the
/// database grow with play, and every copy is a whole database, so all but the newest <see cref="Uncompressed"/> are
/// gzip-compressed (about a quarter of the size).
/// </summary>
public sealed class BackupOptions
{
    /// <summary>Copies kept, compressed or not; older ones are deleted.</summary>
    public int Keep { get; set; } = 20;

    /// <summary>Hours between two copies.</summary>
    public double IntervalHours { get; set; } = 6;

    /// <summary>Newest copies left as plain .db files, ready to restore or open. 0 compresses every copy right after its check
    /// (a large database on a small disk, issue #667); set it to <see cref="Keep"/> to compress nothing.</summary>
    public int Uncompressed { get; set; } = 2;

    /// <summary>Local hour (0-23) of the scheduled copy, once a day instead of every <see cref="IntervalHours"/>; -1 (default)
    /// keeps the interval. Lets a host put the copy of a large database in its quietest hour.</summary>
    public int AtHour { get; set; } = -1;

    /// <summary>Disk space a backup leaves free for the live database to grow (inferred; server tuning). When a copy and this
    /// do not fit, the oldest copies go first (never the newest two), or the backup is skipped and logged as critical.</summary>
    public int ReserveMegabytes { get; set; } = 1024;

    /// <summary>From this database size a restart makes no copy while the newest is younger than <see cref="IntervalHours"/>,
    /// and a scheduled copy is checked once per <see cref="BigDatabaseCheckHours"/> (inferred; server tuning). 0 turns this off.</summary>
    public int BigDatabaseMegabytes { get; set; } = 4096;

    /// <summary>Hours between integrity checks of scheduled copies on a big database.</summary>
    public int BigDatabaseCheckHours { get; set; } = 24;

    /// <summary>Maximum total size in megabytes of completed backups in DataDir/backups (0 = unlimited, default). Oldest copies past the newest two are pruned to stay within this cap.</summary>
    public int MaxTotalMegabytes { get; set; }
}

/// <summary>
/// Team voice relay (Talk/Listen/Mute in the party panel). The listener only opens when <see cref="Port"/> is set;
/// an off relay still answers the 77015 ticket request with port 0 so the client's menu can disable itself cleanly.
/// </summary>
/// <summary>
/// Ro3Emu:ChatVoice (Game.ChatService.Voice): chat voice messages. The client's IM SDK recorded, stored and played clips;
/// here the hooks record and play and the server keeps each clip in memory, for the players it reached only, until it
/// expires. Clip length comes from PublicParamConfig VoiceDurationLimit (30 s).
/// </summary>
public sealed class ChatVoiceOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>How long a clip can still be played.</summary>
    public int ClipMinutes { get; set; } = 60;

    /// <summary>All clips together; past it the oldest go first.</summary>
    public int StoreMegabytes { get; set; } = 64;

    /// <summary>Clips one account may have stored at once; past it its oldest go first.</summary>
    public int AccountClips { get; set; } = 20;

    /// <summary>Clips one player may send, "perSecond/burst".</summary>
    public string Clips { get; set; } = "0.1/4";

    /// <summary>Clip fetches one player may make, "perSecond/burst".</summary>
    public string Fetches { get; set; } = "1/10";
}

public sealed class VoiceOptions
{
    /// <summary>TCP port the voice gate listens on; 0 keeps the relay off.</summary>
    public int Port { get; set; }

    /// <summary>Members a single voice room (one party/team) may hold.</summary>
    public int MaxRoomSize { get; set; } = 40;

    /// <summary>Listeners a Tavern room's voice may hold. The room itself takes PublicParamConfig.BarroomPersonNum (1000)
    /// members; (inferred) the relay bounds its own fan-out, everyone past this keeps the room's text chat.</summary>
    public int MaxTavernRoomSize { get; set; } = 200;

    /// <summary>Audio frames a connection may send per second before the token bucket drops the extra ones.</summary>
    public int FramesPerSecond { get; set; } = 50;

    /// <summary>Extra frames the token bucket allows in a short burst on top of <see cref="FramesPerSecond"/>.</summary>
    public int Burst { get; set; } = 10;

    /// <summary>Control frames (Join, Leave, Mic, Speaker, Ping, anything else after Auth) a connection may send per
    /// second; the extra ones are dropped, and a sustained flood (3x this rate over 5 s) disconnects it. A real
    /// client sends a few per minute: a ping every 10 s plus the player's own clicks.</summary>
    public int ControlPerSecond { get; set; } = 10;

    /// <summary>Extra control frames allowed in a short burst on top of <see cref="ControlPerSecond"/>.</summary>
    public int ControlBurst { get; set; } = 20;

    /// <summary>Longest opus payload accepted in one Audio frame, in bytes.</summary>
    public int MaxPayload { get; set; } = 512;

    /// <summary>How long a 77015 ticket stays valid before a connection must present it.</summary>
    public int TicketSeconds { get; set; } = 60;

    /// <summary>Voice connections the listener accepts at once; past this new connections are refused.</summary>
    public int MaxConnections { get; set; } = 1024;

    /// <summary>Voice connections one IP address may hold at once (a LAN party behind one router needs a few).</summary>
    public int MaxConnectionsPerIp { get; set; } = 8;

    /// <summary>Connections from one IP that end without a valid Auth before that IP is refused for a minute.</summary>
    public int MaxFailedAuthPerIp { get; set; } = 10;

    /// <summary>Seconds a fresh connection has to send its Auth frame before it is closed. A test host lowers this.</summary>
    public int FirstFrameTimeoutSeconds { get; set; } = 5;

    /// <summary>Seconds without any frame before an authed connection is closed as idle. A test host lowers this.</summary>
    public int IdleTimeoutSeconds { get; set; } = 30;
}

/// <summary>
/// The client's cash shop (2001 CREATE_ORDER from the top-up panel, the pass and the month card): on this server a purchase
/// costs nothing (owner decision 2026-10-31, docs/systems/shop-currency.md). Off: every order is refused as unavailable.
/// </summary>
public sealed class ShopOptions
{
    /// <summary>Products, packs and top-ups are granted without payment.</summary>
    public bool FreeProducts { get; set; } = true;

    /// <summary>Free top-ups of one package a role may take per game day (inferred cap, at least 1).</summary>
    public int FreeTopUpsPerDay { get; set; } = 1;
}

/// <summary>Both off by default so the tests keep the original's pass; a realm turns them on (docs/systems/activities-battlepass-monthcard.md).</summary>
public sealed class PassOptions
{
    /// <summary>Every role gets the premium track and its privileges without the premium item 703.</summary>
    public bool FreePremium { get; set; }

    /// <summary>Pass EXP from play: challenges, daily activity, monsters, dungeons, MVPs and story (NewActivityService.PassPlay).</summary>
    public bool Play { get; set; }
}

/// <summary>
/// "Everything open" ("Policy: all content open"). The playbook stays 101: it is the only one
/// with its own content in this client, so seasons need no switch.
/// </summary>
public sealed class OpenContentOptions
{
    public bool Enabled { get; set; }

    /// <summary>
    /// Functions the original never opened (base level 999/9999) whose client UI and data work: 7201 Realm War map,
    /// 70122 Totem Shop, 41 Feedback, 1000000 Adv. Guild (AdventureGroupService), 96 Valhalla Trials (ValhallaService),
    /// 69 Season page (SeasonPageService; level 50 until the 20 Oct 2026 client closed it with condition 2000062, [1002,9999])
    /// (Feedback's panel comes from Ro3Emu.ClientHooks.FeedbackButton, its backend is FeedbackService), 14 Title (TitleService; its
    /// widget is hosted by Ro3Emu.ClientHooks.TitleButton). Shells without a working panel (Academy 34...) stay closed so the menu shows no dead
    /// buttons; a function joins this list together with its backend. Novice Challenge (90, activity 112) is left out
    /// (owner, 2026-10-11): its 15 random event texts are "Event Text..."/"Option A" filler and the first node's
    /// dialogues 9901-9904 do not exist, so the original never finished it.
    /// </summary>
    public long[] Functions { get; set; } = [7201, 70122, 41, 1000000, 96, 69, 14];

    /// <summary>
    /// NewActivityConfig rows whose own open condition is a level the cap never reaches (e.g. 112 Novice Challenge).
    /// 200 Pass I asks for base level 99 (condition 21000019). Pass II (201, the same condition and EXP currency) opens
    /// after Pass I, when the owner adds it here.
    /// </summary>
    public long[] Activities { get; set; } = [200];

    /// <summary>
    /// The season page's stage activities (MultiverseStage._kStageActivity of the playbook: for 101 that is 105 Fragment
    /// Gather, 106 Treasure, 107 Middle Season, 109/110 Racing, 111 World Exploration, 115 Emblem) are open whatever
    /// their own condition: every one is [1002,99], the final level cap (BaseLvLimitConfig day 198), so on a fresh realm
    /// the season page would list them all as locked for months. Their time windows still apply (107 keeps its
    /// settlement bounds, KeepTimeLimits), and World Exploration's chapters open with them (NewActivityService.WorldPhaseOpen).
    /// </summary>
    public bool SeasonStageActivities { get; set; } = true;

    /// <summary>Server-day conditions (3031 open days, 3030 playbook seconds) count as met from the first day.</summary>
    public bool IgnoreServerDay { get; set; } = true;

    /// <summary>
    /// TimeLimitConfig windows bounded by the server opening or by season stages open at the server opening and never
    /// close (every such id has a single state row: card pools, passes, Novice Challenge, Battle for Prontera, tower
    /// races...). Windows of activities given by absolute dates that already passed repeat with their own length.
    /// </summary>
    public bool PerpetualWindows { get; set; } = true;

    /// <summary>Windows that keep their original bounds: 1021 Midterm Settlement, 1023 Top 10 Guilds, 1036 Feedback (settlements, not content).</summary>
    public long[] KeepTimeLimits { get; set; } = [1021, 1023, 1036];

    /// <summary>NewActivityConfig rows that stay closed: 1011-1014, the original's "Test ... Pool" rows.</summary>
    public long[] ClosedActivities { get; set; } = [1011, 1012, 1013, 1014];

    /// <summary>Absolute windows that also become perpetual: 1060, the Territory War activity around the May block.</summary>
    public long[] PerpetualAbsolute { get; set; } = [1060];

    /// <summary>
    /// Territory Wars: the exported block of battles (2026-05-19..27, absolute dates) repeats every N days; 0 keeps the
    /// absolute dates. Each repeat is its own territory season (TerritoryWarsClock.Epoch), so rewards settle every cycle.
    /// </summary>
    public int TerritoryWarCycleDays { get; set; } = 14;

    /// <summary>Turns the Territory War off: no battle stage ever opens (the client's "ended" stage 99). The seasons go on
    /// turning; bids still held are not settled, so the next one refunds them. A round already settled before the switch
    /// keeps its winners' bids. Set it between seasons.</summary>
    public bool TerritoryWarAsleep { get; set; }

    public bool Perpetual(long timeLimitId) => Enabled && PerpetualWindows && !KeepTimeLimits.Contains(timeLimitId);
    public bool PerpetualAbsoluteWindow(long timeLimitId) => Enabled && PerpetualWindows && PerpetualAbsolute.Contains(timeLimitId);
    public long TerritoryWarPeriod => Enabled && TerritoryWarCycleDays > 0 ? TerritoryWarCycleDays * 86400L : 0;
    public bool Closes(long activityId) => Enabled && ClosedActivities.Contains(activityId);
    public bool Forces(long functionId) => Enabled && Functions.Contains(functionId);
    public bool ForcesActivity(long activityId) => Enabled && Activities.Contains(activityId);
    public bool OpensStageActivities => Enabled && SeasonStageActivities;
    public bool ServerDayFree => Enabled && IgnoreServerDay;
}

/// <summary>One <see cref="ServerOptions.SpawnLimits"/> rule: on the map <see cref="Scene"/>, at most <see cref="Max"/> of the
/// NPC <see cref="Npc"/> spawn from its pool group (a group that rolls fewer keeps its count).</summary>
public sealed class SpawnLimitRule
{
    public long Scene { get; set; }
    public int Npc { get; set; }
    public int Max { get; set; }
}

/// <summary>
/// <see cref="ServerOptions.PartyExpShare"/>: with <see cref="Enabled"/>, a kill's EXP pool (the Base EXP dropped times the
/// party bonus) is shared with the killer's party members who are alive on the same map line (in a 40-member team, the
/// killer's group of five). Each part then gets its recipient's own level gap, FieldExpRates rule and catch-up.
/// </summary>
public sealed class PartyExpShareOptions
{
    public bool Enabled { get; set; } = true;
    public PartyExpShareMode Mode { get; set; } = PartyExpShareMode.Split;
}

/// <summary><see cref="ServerOptions.FieldKillCheckpoint"/>.</summary>
public sealed class FieldKillCheckpointOptions
{
    public bool Enabled { get; set; } = true;
    /// <summary>A role's deferred kills are written this long after the first of them (60 s, inferred; server tuning). Each
    /// checkpoint is a receipt of about 2.5 KB: at 10 s a farming realm of 300 wrote about 0.66M of them a day (soak, 13-15.12),
    /// most of its database; a crash loses at most this window plus <see cref="OverdueMs"/> of field gains.</summary>
    public int IntervalMs { get; set; } = 60_000;
    /// <summary>... or once this many kills are waiting.</summary>
    public int MaxKills { get; set; } = 200;
    /// <summary>A checkpoint not settled this long after it was due stops further deferral for the role until it is.</summary>
    public int OverdueMs { get; set; } = 20_000;
}

/// <summary>Split: the EXP is divided evenly between the killer and the members. Full: every member gets the killer's EXP.</summary>
public enum PartyExpShareMode { Split, Full }

/// <summary>One <see cref="ServerOptions.FieldExpRates"/> rule: killers of base level <see cref="MinLevel"/> to
/// <see cref="MaxLevel"/> get <see cref="Percent"/> percent of the EXP a field monster pays (100 leaves it as it is).</summary>
public sealed class FieldExpRule
{
    public int MinLevel { get; set; }
    public int MaxLevel { get; set; }
    public int Percent { get; set; } = 100;
}
