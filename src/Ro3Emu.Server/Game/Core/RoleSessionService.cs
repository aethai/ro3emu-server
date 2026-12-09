using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;

namespace Ro3Emu.Server.Game;

/// <summary>
/// A role's session: create and select, the login -> world sequence, position and
/// settings persistence, the handover cleanup and role switching. Its messages are mapped by CoreMessages.
/// </summary>
public sealed partial class RoleSessionService(
    RoleStore roles, Data.GameData data, BuffService buffs, SceneService scene, Micro.FriendService friends,
    SeasonService seasons, GuildService guilds, WildAfkService afk, TimeProvider clock, Deadlines deadlines,
    Ownership.RoleHandover handover, SessionRegistry sessions, Persistence.PositionPersistence positions,
    Persistence.SettingsPersistence settings, ReconnectService reconnects, RoleSystems systems,
    ILogger<RoleSessionService> log, Microsoft.Extensions.Options.IOptions<ServerOptions> options)
{
    /// <summary>Novice; JobConfig[1000] picks the male/female unit.</summary>
    private const int NoviceCareer = 1000;

    /// <summary>Speed attribute (enum_unitAttrMap 113) when JobConfig is unavailable; Novice's _kAttri has 700.</summary>
    public const long DefaultSpeed = 700;

    private const long AttrSpeed = 113;
    private const long AttrBaseAtkSpeed = 115;

    private const int ErrNameExist = 2;
    private const int ErrNameLengthInvalid = 32;

    /// <summary>WALK is reported many times a second; the position goes to the database at most this often (and on stop).</summary>
    private static readonly TimeSpan PositionSaveInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Avatar RPC "SwitchToAccount" (HappyEngineClient.SwitchToAccount, after PRE_SWITCH_ROLE): the server answers
    /// with "SwitchToAccountCB"; the client drops its entities and reconnects as the account (ConnectServerReq
    /// SwitchToAccount, handled by the gate).
    /// </summary>
    public async Task SwitchToAccountAsync(GameSession session)
    {
        await handover.Begin(session);
        log.LogInformation("{Account} leaves its role for the role screen", session.Account);
        await session.SendRpcAsync("SwitchToAccountCB");
    }

    public Task OnDisconnectedAsync(GameSession session) => handover.Begin(session);

    /// <summary>The handover cleanup reserves the role, its lifecycle and account plus the shared keys its
    /// steps write - its own guild's keys (offline publication) and its timed battle's leave and settlement - not
    /// Realm. LogoutScopeAuditTests and the owner audit inventory guard that nothing else is needed.</summary>
    internal Ownership.ReservationKey[] CleanupReservation(GameSession session) =>
        [.. session.Role is { } role ? new[] { Ownership.ReservationKey.Lifecycle(role.Id) } : [],
            .. session.Account is { } account ? new[] { Ownership.ReservationKey.Account(account) } : [],
            .. systems.LeaveKeys(session)];

    /// <summary>Essential unlinking runs after admitted role work, under the handover's cleanup capability.</summary>
    internal Func<string, GameSession, Exception?>? CleanupFailureForTest { get; set; }
    /// <summary>How long one handover waits, in all, for room in a full database queue.</summary>
    internal TimeSpan CleanupQueuePatience { get; set; } = TimeSpan.FromSeconds(60);

    internal async Task CleanupRoleAsync(GameSession session)
    {
        var failures = new List<Exception>();
        long? snapshotRole = session.Role?.Id;
        var patience = new Accounts.Persistence.QueueFullPatience(CleanupQueuePatience);
        async Task Step(string name, Func<Task> work)
        {
            while (true)
            {
                try
                {
                    if (CleanupFailureForTest?.Invoke(name, session) is { } injected) throw injected;
                    await work();
                    return;
                }
                // A full queue wrote nothing and only means the disk is behind: wait for room, the steps run again safely.
                catch (Exception e) when (patience.MayRetry(e)) { LogCleanupWaits(log, snapshotRole, name); }
                catch (Exception e) { failures.Add(e); return; }
                await patience.WaitAsync();
            }
        }
        // Stage C3: field kills applied in memory are written before anything of the role is let go. The character gate is
        // taken directly: the attachment is already cancelled, and the handover's cleanup capability covers the write.
        await Step("field-checkpoint", async () =>
        {
            if (session.FieldGains is not { Dirty: true, Abandoned: false } gains) return;
            await session.StateLock.WaitAsync();
            try { await gains.FlushLockedAsync(); }
            finally { session.StateLock.Release(); }
        });
        // Read before leaving the scene, written after the position: the position barrier goes first.
        byte[]? offlineBuffs = session.OfflineBuffsLoaded ? buffs.OfflineState(session) : null;
        session.OfflineBuffsLoaded = false;
        await systems.LeaveAsync(session, Step, () =>
        {
            if (session.IsBot) return; // bots are placed afresh at every start: nothing of theirs is saved
            if (roles.IsWriterFailed)
            {
                var p = session.Position;
                LogShutdownSaveSkipped(log, snapshotRole ?? 0, session.Account ?? "", session.SceneEntry, p.X, p.Y, p.Z, offlineBuffs != null);
                return;
            }
            SavePosition(session);
            if (offlineBuffs != null && snapshotRole is { } kept) roles.SaveOfflineBuffs(kept, offlineBuffs);
        });
        if (snapshotRole is { } released) roles.ReleaseLoginSnapshot(released);
        // A failed cleanup leaves the role for recovery with its writes still refused.
        if (failures.Count != 0) throw new AggregateException("Essential role cleanup failed.", failures);
        // Abandoned field gains (a failed checkpoint) are never written; the role has left, so its writes are admitted again.
        if (session.FieldGains is { Abandoned: true } abandoned) { roles.FieldGainsDirty(abandoned.RoleId, null); session.FieldGains = null; }
    }

    internal async Task CreateRoleAsync(GameSession session, AccountLoginCreateRoleReq req)
    {
        // A replacement may have claimed the account while this request waited for its account reservation.
        if (!sessions.IsWinner(session) || session.Channel.PeerClosed) return;
        string name = req.RoleName.Trim();
        int result = 0;
        Role? role = null;
        if (name.Length is < 2 or > 16)
        {
            result = ErrNameLengthInvalid;
        }
        else if ((await roles.ForAccountAsync(session.Account!)).Count >= options.Value.AntiCheat.MaxRolesPerAccount)
        {
            // The role screen has m_iMaxRoleNumber (6) slots and no create button past them (LC_SelectRoleManager).
            scene.Cheats.Refused(session, CheatMonitor.RoleLimit, $"role create past {options.Value.AntiCheat.MaxRolesPerAccount} roles");
            result = ErrorCodes.Parameter;
        }
        else
        {
            req.Appearances.TryGetValue(RoleProto.HairSlot, out int hair);
            int sex = req.Sex is 1 or 2 ? req.Sex : 1;
            // The first quest (10101010) waits next to South Gate's born point, ~200 m from SpawnScenePos.
            // One insert with that position on the writer thread, under the account's reservation; the
            // unique name index decides a race between accounts.
            var born = scene.BornPoint(RoleStore.SpawnSceneEntry);
            role = await roles.CreateAsync(session.Account!, req.AreaId, name, sex, NoviceCareer, hair,
                born == null ? 0 : RoleStore.SpawnSceneEntry, born?.X ?? 0, born?.Y ?? 0, born?.Z ?? 0, born?.Face ?? 0);
            if (role == null) result = ErrNameExist;
        }
        log.LogInformation("Create role '{Name}' for {Account}: result {Result} id {Id}", name, session.Account, result, role?.Id);

        var resp = new AccountLoginCreateRoleResp { Result = result };
        if (role != null)
        {
            resp.RoleBaseInfo = RoleProto.BaseInfo(role, session.ClientAccount);
            resp.Appearances.Add(RoleProto.Appearances(role));
        }
        await session.SendGameAsync(MsgId.LoginRoleCreate, resp);
    }

    internal Func<string, GameSession, Task>? SelectionPhaseForTest { get; set; }

    private bool SelectionAvailable(GameSession session) => sessions.IsWinner(session) && !session.Channel.PeerClosed;

    private void EnsureSelection(GameSession session, Ownership.AttachmentLease lease)
    {
        if (!SelectionAvailable(session) || lease.Cancelled ||
            !ReferenceEquals(session.Attachment, lease) ||
            !ReferenceEquals(session.Owner?.Attachment, lease) ||
            session.Owner.State != Ownership.RoleOwnerState.Loading)
            throw new OperationCanceledException("Role selection was superseded or its connection closed.");
    }

    internal async Task SelectRoleAsync(GameSession session, AccountLoginSelectRoleReq req)
    {
        var role = await roles.GetAsync(req.Id);
        if (role == null || role.Account != session.Account)
        {
            log.LogWarning("Select role {Id} refused for {Account}", req.Id, session.Account);
            await session.SendGameAsync(MsgId.LoginRoleSelect, new AccountLoginSelectRoleResp { Result = 1 });
            return;
        }
        // A target is validated before the valid old role is touched. Neither predecessor wait nor
        // old-role cleanup owns the target or Realm reservation.
        await session.PredecessorFence;
        if (session.Role != null) await handover.Begin(session);
        // A role switch arrives on the old role's map loop; like a login, the new role loads on the world's (stage E1.4).
        if (session.Shards is { } shards && shards.Current != LoopShards.World)
            await shards.RunAsync(LoopShards.World, () => SelectAfterHandoverAsync(session, req));
        else await SelectAfterHandoverAsync(session, req);
    }

    private async Task SelectAfterHandoverAsync(GameSession session, AccountLoginSelectRoleReq req)
    {
        if (!SelectionAvailable(session)) return;
        // Read the whole role at one SQLite snapshot on a reader worker, after the old role's handover and
        // before the Realm scope. The loads below are served from it instead of synchronous SQL on the loop; every
        // write committed after the read began invalidates its part, so nothing older than a commit is served.
        bool prepared = await roles.PrepareLoginSnapshotAsync(req.Id, session.Account!);
        try
        {
            if (!SelectionAvailable(session)) return;
            await SelectPreparedRoleAsync(session, req);
        }
        finally
        {
            // An attached role keeps its snapshot for the session (blob reads after login and
            // write-through of its own saves); role cleanup releases it. A failed or abandoned select releases now.
            if (prepared && !(session.Role?.Id == req.Id && session.Owner?.State == Ownership.RoleOwnerState.Attached))
                roles.ReleaseLoginSnapshot(req.Id);
        }
    }

    /// <summary>Team entry, guild online state and the scene guild id publish together under the role's own guild
    /// keys (not Realm, which starves behind sustained owned work). A membership change while waiting re-admits.</summary>
    internal async Task<Ownership.LegacyOwnerScope> EnterScenePublicationAsync(Ownership.OwnerRegistry owners, GameSession session)
    {
        while (true)
        {
            var scope = await owners.EnterAsync("scene online publication",
                [.. GuildPublication.Keys(guilds, session), .. session.Role is { } role ? new[] { Ownership.ReservationKey.Lifecycle(role.Id) } : []]);
            if (owners.Reservations.Covers(scope.Context.Operation, GuildPublication.Keys(guilds, session))) return scope;
            scope.Dispose();
        }
    }

    private async Task<Ownership.ReservationKey[]> LoginReservationAsync(long roleId, string account) =>
        [Ownership.ReservationKey.Role(roleId), Ownership.ReservationKey.Account(account), Ownership.ReservationKey.Lifecycle(roleId),
            .. await systems.LoginKeysAsync(roleId)];

    /// <summary>The login keys follow guild membership and pending obligations, which may change while the select
    /// waits: re-admit until the admitted reservation still covers them.</summary>
    private async Task<Ownership.LegacyOwnerScope> EnterSelectAsync(Ownership.OwnerRegistry owners, long roleId, string account)
    {
        while (true)
        {
            var scope = await owners.EnterAsync("role select", await LoginReservationAsync(roleId, account));
            try
            {
                if (owners.Reservations.Covers(scope.Context.Operation, await LoginReservationAsync(roleId, account))) return scope;
            }
            catch { scope.Dispose(); throw; }
            scope.Dispose();
        }
    }

    private async Task SelectPreparedRoleAsync(GameSession session, AccountLoginSelectRoleReq req)
    {
        Role? role;
        var owners = session.Owners ?? throw new InvalidOperationException("Selection has no owner registry.");
        Ownership.AttachmentLease? lease = null;
        try
        {
            // The select reserves its role, account and lifecycle plus the keys its login callees write (own
            // Prontera settlements, own Eve cycle, current territory season, its guild's caravan and challenge gates,
            // its pending MVP, dungeon, Mock Battle and timed-battle obligations) - not Realm. Realm-shared maintenance
            // runs on the services' own tickers; LoginScopeAuditTests guards that nothing else is needed.
            using (var scope = await EnterSelectAsync(owners, req.Id, session.Account!))
            {
                if (!SelectionAvailable(session)) return;
                role = roles.Get(req.Id);
                if (role == null || role.Account != session.Account)
                {
                    await session.SendGameAsync(MsgId.LoginRoleSelect, new AccountLoginSelectRoleResp { Result = 1 });
                    return;
                }
                if (SelectionPhaseForTest is { } beforeAttach)
                    await beforeAttach("BeforeAttach", session);
                if (!SelectionAvailable(session)) return;
                if (!session.IsBot) await roles.TouchLoginAsync(role.Id); // a bot's row is not touched after its creation
                if (!SelectionAvailable(session)) return;
                session.ClearRoleLoadState();
                session.Role = role;
                owners.BindLegacySelection(session);
                lease = session.Attachment!;
                session.InstanceId = 0;
                if (SelectionPhaseForTest is { } afterBind)
                    await afterBind("AfterBindBeforeLoad", session);
                EnsureSelection(session, lease);
                // The services' login blob writes go out as one asynchronous commit, still under this scope.
                roles.BeginLoginStaging(role.Id);
                try
                {
                    var arrival = await InitializeSelectedRoleAsync(session, role);
                    await PublishSelectedRoleAsync(session, role, arrival, lease);
                    await roles.CommitLoginStagingAsync(role.Id);
                }
                finally { roles.FlushLoginStaging(role.Id); } // a failed or cancelled selection keeps what it staged
                EnsureSelection(session, lease);
                session.Owner!.State = Ownership.RoleOwnerState.Attached;
            }
        }
        catch (OperationCanceledException) when (!SelectionAvailable(session) || lease?.Cancelled == true)
        {
            if (lease != null) await handover.Begin(session);
            else session.Role = null;
        }
        catch
        {
            if (lease != null) await handover.Begin(session);
            else session.Role = null;
            throw;
        }
    }

    private async Task<Maps.MapPoint> InitializeSelectedRoleAsync(GameSession session, Role role)
    {
        deadlines.Attach(session);
        session.Combat.SkillPlans = null; // each selected role loads its own 5025 state
        session.Combat.SkillPlanSwitchUtc = default;
        session.Activities.Lottery = null;
        session.Activities.LotteryDay = 0;
        session.Activities.Training = null;
        var arrival = scene.LoginPoint(role.SceneEntry, new Vec3 { X = role.X, Y = role.Y, Z = role.Z }, role.Face);
        session.WorldState.SceneRecoveryRequired = false;
        session.Handoff = null;
        session.LineNumber = 1;
        session.RuntimeKind = Maps.RuntimeMapKind.PublicLine;
        session.SceneEntry = role.SceneEntry;
        session.Position = new Vec3 { X = arrival.X, Y = arrival.Y, Z = arrival.Z };
        session.Face = arrival.Face;
        session.RolePositionReady = true;
        session.WorldState.LastWalkUtc = clock.GetUtcNow().UtcDateTime;
        session.Speed = data.JobAttributes(role.Career).GetValueOrDefault(AttrSpeed, DefaultSpeed);
        session.WorldState.PositionSavedUtc = clock.GetUtcNow().UtcDateTime;
        session.Profile.DeferFunctionSync = true;
        session.Profile.DeferTaskSync = true;
        session.Combat.SkillProtocol = new();
        session.Combat.SkillModeCds.Clear();
        session.Combat.SkillCds.Clear();
        session.Buffs.Clear();
        buffs.RestoreOffline(session, roles.LoadOfflineBuffs(role.Id));
        session.OfflineBuffsLoaded = true;
        session.Combat.BuffEffectCds.Clear();
        session.Combat.ImmuneDeathOffer = null;
        session.Combat.ImmuneRecoveryUntilMs = 0;
        session.Combat.CastWalkLockUntilMs = 0;
        session.StatusBits = 0;
        session.CurrentHp = null;
        session.CurrentSp = null;
        session.Dead = false;
        session.Profile.CareerSpecial = null; session.Profile.CareerPendants = []; session.Profile.CareerMountPendant = 0;
        session.Social.Personal = null;
        session.Mounts = null; session.Profile.MountState = new(); session.Profile.Wardrobe = null; session.Profile.Totems = null; session.Profile.Genre = null;
        session.Profile.TotemSwitchUtc = default;
        session.SceneLoading = true;
        await systems.LoadAsync(session);
        log.LogInformation("Role {Name} ({Id}) of {Account} enters scene {Scene} at {X},{Z}", role.Name, role.Id, session.Account, role.SceneEntry, role.X, role.Z);
        return arrival;
    }

    private async Task PublishSelectedRoleAsync(GameSession session, Role role, Maps.MapPoint arrival,
        Ownership.AttachmentLease lease)
    {
        if (SelectionPhaseForTest is { } beforePublish)
            await beforePublish("BeforePublish", session);
        EnsureSelection(session, lease);
        await session.SendGameAsync(MsgId.LoginRoleSelect, new AccountLoginSelectRoleResp
        {
            Result = 0,
            RoleAssets = new RoleAssets
            {
                BasicInfo = RoleProto.BaseInfo(role, session.ClientAccount),
                ServerTimeMs = NowMs(),
                ServerInfo = new ServerBasicInfo
                {
                    ServerOpenTime = (ulong)seasons.StartTime,
                    ServerLogicTime = (ulong)clock.GetUtcNow().ToUnixTimeSeconds(),
                },
            },
        });
        EnsureSelection(session, lease);

        // The avatar entity replaces ClientAccount; from now on client game messages arrive raw. It carries the
        // ReconnectInfo, and OnGetAuth follows.
        // A bot has no client to reconnect, so no avatar ticket.
        if (!session.IsBot) await reconnects.CreateAvatarAsync(session, $"ava-{role.Id}");
        EnsureSelection(session, lease);

        // Saved client settings (intro skipped, control mode, key bindings...) via the generic DB increment sync.
        session.Settings = LoadSettings(role.Id); // Kept on the session, merged and written lazily from now on
        session.SettingsPart = null;
        if (RepairClassicMovement(session.Settings)) settings.MarkDirty(session, urgent: false);
        await session.SendGameAsync(MsgId.AutoSyncSettings, SettingsSync(session.Settings));
        EnsureSelection(session, lease);
        await systems.LoginAsync(session, () => EnsureSelection(session, lease));

        await friends.OnlineChangedAsync(role.Id, online: true);
        EnsureSelection(session, lease);

        // The world is entered by a server push of 70010 with reason Login.
        if (!await scene.EnterSceneAsync(session, role.SceneEntry, arrival, reason: 7))
        {
            EnsureSelection(session, lease);
            // (inferred) A saved scene the server cannot place the role on (unknown, a dungeon scene outside its
            // instance, one the client cannot load): the spawn map's born point, where a new character starts.
            LogMovedToSpawn(log, role.Name, role.Id, role.SceneEntry, data.MapName(role.SceneEntry),
                scene.Unplaceable(role.SceneEntry) ?? "refused", RoleStore.SpawnSceneEntry);
            await scene.EnterSceneAsync(session, RoleStore.SpawnSceneEntry, null, reason: 7);
            EnsureSelection(session, lease);
        }
        EnsureSelection(session, lease);
    }

    internal async Task WalkAsync(GameSession session, WalkReq walk)
    {
        if (session.Role == null || walk.Pos == null || session.SceneLoading || session.WorldState.Flying) return;
        if (session.Dead || buffs.HasForbidden(session, ForbiddenState.Walk))
        {
            // The client cannot move now: what it reports later may not include distance covered meanwhile.
            SceneService.HoldWalk(session, clock.GetUtcNow().UtcDateTime, walking: false);
            session.WorldState.Walking = false; // it cannot be moving on now
            return;
        }
        // A skill's 31112 moved the player: the client stops its walk and its perform agent puts the unit at the move's
        // start and carries it to the end (LC_Scene_Sync._skillStartMove: StopMove, LC_PerformEffect_Agent.SkillStartMove).
        // A walk sent before the client had the move, or the stop that StopMove sends from its start, can arrive up to a
        // round trip later, well after a charge of 80-160 ms. Taken, it put the server back where the move began: viewers
        // saw the player go back, and the next 31112 (startPos) or walk-check correction took the client there too.
        // (inferred) Such a walk is dropped, without a correction (SkillCarry.Predates).
        if (session.Carry is { } carry)
        {
            long nowMs = (long)NowMs();
            if (carry.Predates(walk.Pos, nowMs)) return;
            if (carry.Expired(nowMs)) session.ClearCarry();
        }
        if (!await scene.AcceptWalkAsync(session, walk)) return;
        session.WorldState.PreviousPosition = session.Position;
        session.Position = walk.Pos;
        session.Face = walk.Face;
        session.WorldState.WalkDir = float.IsFinite(walk.Dir) ? walk.Dir : walk.Face;
        session.WorldState.LastWalkUtc = clock.GetUtcNow().UtcDateTime; // also when the walk check is off
        session.WorldState.Walking = !walk.BStop && walk.SpeedRate > 0;
        (session.WorldState.WalkFromX, session.WorldState.WalkFromZ) = (walk.Pos.X, walk.Pos.Z);
        session.WorldState.WalkSpeedMps = float.IsFinite(walk.SpeedRate) ? session.Speed / 100f * Math.Clamp(walk.SpeedRate, 0, 1) : 0;
        positions.MarkDirty(session, urgent: walk.BStop); // Written lazily, never on the loop
        await systems.MovedAsync(session, walk);
    }

    [LoggerMessage(Level = LogLevel.Critical,
        Message = "Skipping shutdown position/buff save for role {Role} (account {Account}, scene {Scene}, "
            + "pos {X:F1}/{Y:F1}/{Z:F1}, unsavedOfflineBuffs={HasOfflineBuffs}) because the database writer stopped")]
    private static partial void LogShutdownSaveSkipped(ILogger logger, long role, string account, long scene, float x, float y, float z, bool hasOfflineBuffs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Role {Role} cleanup step {Step} waits for room in a full database queue")]
    private static partial void LogCleanupWaits(ILogger logger, long? role, string step);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Role {Name} ({Id}) was saved on scene {Scene} {Map}, where it cannot log in ({Why}): moved to the spawn map {Spawn}")]
    private static partial void LogMovedToSpawn(ILogger logger, string name, long id, long scene, string map, string why, long spawn);

    /// <summary>The entity a remote client renders for this player (same shape as ENTITYSELF).</summary>
    public static EntityBase PlayerEntity(GameSession session) => SelfEntity(session);

    private void SavePosition(GameSession session)
    {
        // A private floor is not a persistent world location; entry saved the outside return position.
        if (session.Role is not { } role || session.InstanceId != 0) return;
        var p = session.Position;
        roles.SavePosition(role.Id, session.SceneEntry, p.X, p.Y, p.Z, session.Face);
        session.WorldState.PositionSavedUtc = clock.GetUtcNow().UtcDateTime;
        positions.Persisted(session); // a durable barrier: no older lazy capture may follow it
    }

    /// <summary>
    /// SETTING_SAVE_SETTING_INFO carries only the changed parts; merge them into the stored DBSettingInfo
    /// (map entries overwrite by key, sub-messages merge field by field).
    /// </summary>
    internal async Task SaveSettingAsync(GameSession session, SaveSettingReq req, ReadOnlyMemory<byte> wire)
    {
        if (session.Role is { } role && req.DbSettingInfo != null)
        {
            var stored = session.Settings ??= LoadSettings(role.Id);
            // The client's maps (clientSetting, commonSetting) take any key: settings past MaxSettingsBytes are a modified
            // client filling the role's row, which every login sends back (inferred bound, far above the client's own).
            var merged = stored.Clone();
            MergeSettings(merged, wire);
            if (merged.CalculateSize() > MaxSettingsBytes && merged.CalculateSize() > stored.CalculateSize())
            {
                scene.Cheats.Refused(session, CheatMonitor.Payload, $"settings of {merged.CalculateSize()} bytes");
                await session.SendGameAsync(MsgId.SaveSetting, new SaveSettingResp { Result = ErrorCodes.Parameter });
                return;
            }
            // Stage C3: a Bonus Time preference is saved with its reconciliation; field kills in memory are written first.
            using var fieldHold = req.Type.Contains(SettingType.WildAfk) ? await FieldGainsService.HoldAsync(session) : null;
            MergeSettings(stored, wire);
            bool repaired = RepairClassicMovement(stored);
            if (req.Type.Contains(SettingType.WildAfk) && stored.WildAFKInfo != null)
            {
                // AFK accounting follows this preference: durable now, together with its reconciliation.
                roles.SaveSettings(role.Id, stored.ToByteArray());
                settings.Persisted(session);
                await afk.SettingsChangedAsync(session, stored.WildAFKInfo);
                await session.SendGameAsync(MsgId.AutoSyncSettings, SettingsSync(stored));
            }
            else if (repaired)
            {
                settings.MarkDirty(session, urgent: false);
                await session.SendGameAsync(MsgId.AutoSyncSettings, SettingsSync(stored));
            }
            else settings.MarkDirty(session, urgent: false);
        }
        await session.SendGameAsync(MsgId.SaveSetting, new SaveSettingResp { Result = 0 });
    }

    /// <summary>
    /// LC_DAL_OnHook._onSaveOnHookSetting sends only edited keys. Merge the wire submessage: parsing into the existing message
    /// preserves explicitly encoded false and leaves absent siblings alone. MergeFrom(a parsed proto3 object) would lose that
    /// presence information.
    /// </summary>
    private static void MergeSettings(DBSettingInfo into, ReadOnlyMemory<byte> wire)
    {
        using var input = new CodedInputStream(wire.ToArray());
        for (uint tag; (tag = input.ReadTag()) != 0;)
            if (tag == 18) into.MergeFrom(input.ReadBytes()); // SaveSettingReq.dbSettingInfo, field 2
            else input.SkipLastField();
    }

    /// <summary>(inferred) Largest saved settings of one role: the key bindings and panels of a real client stay far below.</summary>
    private const int MaxSettingsBytes = 256 * 1024;

    private DBSettingInfo LoadSettings(long roleId)
    {
        var settings = roles.LoadSettings(roleId) is { } bytes ? DBSettingInfo.Parser.ParseFrom(bytes) : new DBSettingInfo();
        settings.WildAFKInfo ??= new SettingWildAFKInfo(); // OnHook's setting editor requires a real object.
        return settings;
    }

    /// <summary>
    /// Classic mode (GameModeSetting.gameMode 1, enum_GameMode.OldSchool) walks by mouse, but the client takes mouse
    /// movement from the saved KeyBoardInfo only: LC_DAL_Setting._processKeyBoardInfo turns EnableMouseMove on only when it
    /// is saved (or MovementCtrl is 2) and falls back to the mode's defaults only when both movement flags are off. The
    /// mode panel saves those defaults (_applyPCInteractDefault) only when the chosen mode differs from the one it opened
    /// with, and its close/timeout path (_returnCloseClock) never does: a role that keeps Classic that way has no
    /// KeyBoardInfo at all, so clicks do not walk. Such settings (absent or corrupt KeyBoardInfo only) get the Nostalgic
    /// defaults written (G_ClientCfg.PCInteractSetting.Nostalgic, as _applyPCInteractDefault saves them); any real save, including one with mouse movement
    /// turned off, is left untouched. True when they changed.
    /// </summary>
    internal static bool RepairClassicMovement(DBSettingInfo settings)
    {
        const int oldSchool = 1;
        if (!settings.ClientSetting.TryGetValue((int)SettingType.GameMode, out var modeBytes)) return false;
        GameModeSetting mode;
        try { mode = GameModeSetting.Parser.ParseFrom(modeBytes); }
        catch (InvalidProtocolBufferException) { return false; }
        if (mode.GameMode != oldSchool) return false;

        bool hasKeyBoard = settings.ClientSetting.TryGetValue((int)SettingType.KeyBoard, out var keyBytes);
        var keys = new KeyBoardInfo();
        if (hasKeyBoard)
        {
            try { keys = KeyBoardInfo.Parser.ParseFrom(keyBytes); }
            catch (InvalidProtocolBufferException) { keys = new KeyBoardInfo(); hasKeyBoard = false; }
        }

        // Repair only when no KeyBoardInfo exists at all (or it is corrupt): a player with saved settings owns them,
        // including one who turned mouse movement off. Never re-enable EnableMouseMove over a real save.
        if (hasKeyBoard) return false;

        keys.EnableMouseMove = true;
        keys.EnableKeyboardMove = false;
        keys.SelectBtn = 0;  // enum_PCMouseBtn.Left (Unity MouseButton 0)
        keys.MoveBtn = 0;    // enum_PCMouseBtn.Left (Unity MouseButton 0)
        keys.CameraMode = 0; // enum_PCCameraDragMode.RightDrag (Unity MouseButton 1)
        keys.KeyBoardMode = oldSchool;
        settings.ClientSetting[(int)SettingType.KeyBoard] = keys.ToByteString();
        return true;
    }

    /// <summary>Full-state increment (syncAllMark): each field N of DBSettingInfo travels as field N*10 { all = value }.</summary>
    private static DBSettingInfoIncrement SettingsSync(DBSettingInfo s)
    {
        var inc = new DBSettingInfoIncrement { Version = 1, SyncAllMark = true };
        if (s.GuildSettingInfo != null) inc.GuildSettingInfo = new() { All = s.GuildSettingInfo };
        if (s.ShowDetailInfo != null) inc.ShowDetailInfo = new() { All = s.ShowDetailInfo };
        if (s.WildAFKInfo != null) inc.WildAFKInfo = new() { All = s.WildAFKInfo };
        foreach (var (k, v) in s.ClientSetting) inc.ClientSetting[k] = new() { All = v };
        foreach (var (k, v) in s.CommonSetting) inc.CommonSetting[k] = new() { All = v };
        return inc;
    }

    private static EntityBase SelfEntity(GameSession session)
    {
        var (role, position, face) = (session.Role!, session.Position, session.Face);
        var entity = new EntityBase
        {
            State = session.Dead ? EntityState.Dead : EntityState.Alive,
            PlayerLifeStatus = (EPlayerLifeStatus)(session.Dead ? 1 : 0),
            WatchState = (WatchState)(session.WorldState.Watching ? 1 : 0),
            Uuid = (ulong)role.Id,
            EntityTemplateID = (ulong)role.Career,
            EntityType = 3, // UT_Player
            Gender = role.Sex,
            Name = role.Name,
            EntityCamp = session.Instances.EventFaction > 0 ? session.Instances.EventFaction : 1,
            TeamId = session.WorldState.UnitTeamId,
            GuildId = session.Guild?.GuildId ?? 0,
            Face = face,
            MovementInfo = new MovementInfo
            {
                Pos = position.Clone(),
                Face = face,
                ServerTime = session.NowMs,
            },
            NotifyType = EntityBase.Types.NotifyType.All,
        };
        entity.CurUseAppearances.Add(session.Profile.Wardrobe?.CurUseAppearances.ToDictionary(p => p.Key, p => p.Value) ?? RoleProto.Appearances(role));
        entity.CurRider = MountService.Rider(session);
        // AttributeConfig ids: STR..LUK 1-6, derived 101-116, HP/SP 2000/2001, level 2002 (CharacterService.Refresh).
        var properties = session.EntityProperties.Length > 0
            ? session.EntityProperties
            : [(101, 100, 100), (2000, 100, 100), (102, 50, 50), (2001, 50, 50), (AttrSpeed, session.Speed, session.Speed), (AttrBaseAtkSpeed, 100, 100)];
        // baseData: the pre-percentage part (CharacterService.EntityPropertiesOf), as 31008 sends it.
        foreach (var (idx, value, baseValue) in properties)
        {
            entity.Property.Add(new AoIProperty { Idx = idx, Data = value, BaseData = baseValue });
        }
        entity.EquipInfo.Add(session.Profile.EquipLook);
        BuffService.PopulateEntity(session, entity);
        EmojiService.PopulateEntity(session, entity);
        CareerSpecialService.PopulateEntity(session, entity);
        entity.CustomDatas.Add(session.WorldState.CustomData.Values);
        return entity;
    }

    internal ulong NowMs() => (ulong)clock.GetUtcNow().ToUnixTimeMilliseconds();
}
