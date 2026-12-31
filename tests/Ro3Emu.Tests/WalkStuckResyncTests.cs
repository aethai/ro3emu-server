using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server.Diagnostics;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Ownership;
using Ro3Emu.Server.Maps;
using Ro3Emu.Server.Net;

namespace Ro3Emu.Tests;

/// <summary>
/// Stuck-player recovery on a nav grid and control-state expiry: client _detectAndSyncWalk probes at an off-ground or
/// unwalkable cell (LC_Movement_Smooth_Local._detectAndSyncWalk -> WALK 31082 -> MOVEMENT_CHANGE 31040) and stale
/// control bits in BuffService.
/// </summary>
public sealed class WalkStuckResyncTests
{
    private const float FloorY = 4f;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(8);
    private static readonly (int X, int Z, float Y)[] UpperFloorLayers = [(50, 50, FloorY + 6f)];

    private static GameSession Session(SyntheticHost host, BotClient bot) =>
        host.Service<SessionRegistry>().All().Single(s => s.Account == bot.Account && s.Role != null);

    private static Task<T> OnLoop<T>(SyntheticHost host, Func<T> read) =>
        host.Service<GameLoop>().InvokeAsync(() => Task.FromResult(read()));

    private static async Task<Vec3> PositionAsync(SyntheticHost host, BotClient bot)
    {
        await bot.HeartbeatAsync();
        return await OnLoop(host, () => Session(host, bot).Position.Clone());
    }

    private static BotExpectation ExpectTeleport(BotClient bot, long uid) =>
        bot.Inbox.Expect(
            m => m.IsGame(GameAoiSink.MovementChange)
                && MovementChangeNtf.Parser.ParseFrom(m.Body) is { } ntf
                && ntf.Uid == uid
                && ntf.TransType is MovementTransitionType.MoveTransForceTeleport or MovementTransitionType.MoveTransResetPos);

    private static async Task<MovementChangeNtf> WaitTeleportAsync(BotExpectation pending) =>
        MovementChangeNtf.Parser.ParseFrom((await pending.WaitAsync(Wait)).Body);

    [Fact]
    public async Task AnOffGroundStandStillWalkIsSnappedBackToTheFloor()
    {
        using var data = new NavFixture(FloorY, hole: (100, 102, 100, 102));
        await using var host = await SyntheticHost.StartAsync(o =>
        {
            o.GameDataDir = data.Dir;
            o.WalkCheck = "enforce";
        });
        await using var bot = await host.InWorldAsync("Floater");
        long uid = await OnLoop(host, () => Session(host, bot).Role!.Id);
        var start = await PositionAsync(host, bot);

        // Client stuck 2.7 m above walkable floor (past NavGrid.WalkHeightTolerance 2 m) sends _detectAndSyncWalk.
        using (var pending = ExpectTeleport(bot, uid))
        {
            await bot.WalkAsync(start.X, FloorY + 2.7f, start.Z, stop: true);
            var snap = await WaitTeleportAsync(pending);
            Assert.Equal(FloorY, snap.MovementInfo.Pos.Y, 2);
        }
        Assert.Equal(FloorY, (await PositionAsync(host, bot)).Y, 2);

        // Even if the server's own stored position was already off-ground, a standstill probe drops it back onto the floor
        // without adding an anti-cheat refusal against the account.
        long refusalsBefore = host.Service<CheatMonitor>().LoggedCount(bot.Account!, CheatMonitor.Walk);
        await host.Service<GameLoop>().InvokeAsync(() =>
        {
            Session(host, bot).Position = new Vec3 { X = start.X, Y = FloorY + 2.7f, Z = start.Z };
            return Task.CompletedTask;
        });
        using (var pending = ExpectTeleport(bot, uid))
        {
            await bot.WalkAsync(start.X, FloorY + 2.7f, start.Z, stop: true);
            var rescued = await WaitTeleportAsync(pending);
            Assert.Equal(FloorY, rescued.MovementInfo.Pos.Y, 2);
        }
        Assert.Equal(FloorY, (await PositionAsync(host, bot)).Y, 2);
        Assert.Equal(refusalsBefore, host.Service<CheatMonitor>().LoggedCount(bot.Account!, CheatMonitor.Walk));
    }

    [Fact]
    public async Task AStandStillWalkInsideAnUnwalkableCellIsRescuedToWalkableGround()
    {
        using var data = new NavFixture(FloorY, hole: (100, 102, 100, 102));
        await using var host = await SyntheticHost.StartAsync(o =>
        {
            o.GameDataDir = data.Dir;
            o.WalkCheck = "enforce";
        });
        await using var bot = await host.InWorldAsync("Walled");
        long uid = await OnLoop(host, () => Session(host, bot).Role!.Id);
        var nav = host.Service<WorldData>().Map(SyntheticData.Town)!.Nav!;

        // Place the player at the interior center (2 cells from any walkable cell) of the 3x3 blocked hole, then send a standstill probe.
        await host.Service<GameLoop>().InvokeAsync(() =>
        {
            Session(host, bot).Position = new Vec3 { X = 101.5f, Y = FloorY, Z = 101.5f };
            return Task.CompletedTask;
        });
        Assert.False(nav.IsWalkable(101.5f, FloorY, 101.5f));
        Assert.Null(nav.NearestWalkable(101.5f, 101.5f, FloorY));

        using var pending = ExpectTeleport(bot, uid);
        await bot.WalkAsync(101.5f, FloorY, 101.5f, stop: true);
        var rescued = await WaitTeleportAsync(pending);
        var p = rescued.MovementInfo.Pos;
        Assert.True(nav.IsWalkable(p.X, p.Y, p.Z), $"rescued point ({p.X},{p.Y},{p.Z}) is still unwalkable");
        Assert.Equal(0, host.Service<CheatMonitor>().LoggedCount(bot.Account!, CheatMonitor.Walk));
    }

    [Fact]
    public async Task WallEdgeStopAndRejectedLadderWalkKeepTheirPosition()
    {
        using var data = new NavFixture(FloorY, hole: (100, 102, 100, 102));
        await using var host = await SyntheticHost.StartAsync(o =>
        {
            o.GameDataDir = data.Dir;
            o.WalkCheck = "enforce";
        });
        await using var bot = await host.InWorldAsync("EdgeAndLadder");
        var scene = host.Service<SceneService>();

        // Stopping 0.5 m inside the edge of a blocked cell (within 1-cell margin at ground height) is accepted without snapping.
        await host.Service<GameLoop>().InvokeAsync(() =>
        {
            Session(host, bot).Position = new Vec3 { X = 100.5f, Y = FloorY, Z = 100.5f };
            return Task.CompletedTask;
        });
        await bot.WalkAsync(100.5f, FloorY, 100.5f, stop: true);
        var edge = await PositionAsync(host, bot);
        Assert.Equal(100.5f, edge.X, 2);
        Assert.Equal(100.5f, edge.Z, 2);
        Assert.Equal(0, host.Service<CheatMonitor>().LoggedCount(bot.Account!, CheatMonitor.Walk));

        // On a bridged siege ladder inside blocked cells, a refused walk (e.g. air wall) returns to the exact ladder point.
        var ladder = new Vec3 { X = 101.5f, Y = FloorY, Z = 101.5f };
        await host.Service<GameLoop>().InvokeAsync(() =>
        {
            Session(host, bot).Position = ladder.Clone();
            return Task.CompletedTask;
        });
        scene.WalkBridged = (_, _, _) => true;
        scene.WalkBlocked = (_, _, _) => true;
        await bot.WalkAsync(102.5f, FloorY, 101.5f, stop: true);
        var afterRefusal = await PositionAsync(host, bot);
        Assert.Equal(ladder.X, afterRefusal.X, 2);
        Assert.Equal(ladder.Z, afterRefusal.Z, 2);
    }

    [Fact]
    public async Task WalkReqWhileFlyingDoesNotMovePlayerOrBypassFlightValidation()
    {
        using var data = new NavFixture(FloorY, hole: (100, 102, 100, 102));
        await using var host = await SyntheticHost.StartAsync(o =>
        {
            o.GameDataDir = data.Dir;
            o.WalkCheck = "enforce";
        });
        await using var bot = await host.InWorldAsync("Flyer");
        await bot.HeartbeatAsync();
        var airborne = new Vec3 { X = 98.5f, Y = FloorY + 12f, Z = 101.5f };
        await host.Service<GameLoop>().InvokeAsync(async () =>
        {
            var s = Session(host, bot);
            Assert.False(s.SceneLoading);
            // Keep flight legal across a heartbeat. Otherwise WorldCoreService lands the player before
            // the walk arrives whenever the server happens to tick between these two messages.
            await host.Service<BuffService>().AddAsync(s, NavFixture.FlightBuffId, 60_000, s.Role!.Id);
            Assert.Contains(s.Buffs, b => b.ConfigId == NavFixture.FlightBuffId);
            s.Position = airborne.Clone();
            s.WorldState.Flying = true;
        });

        // Ordinary WalkReq (31082) during flight must not move across blocked cells or alter the airborne position.
        await bot.WalkAsync(104.5f, FloorY + 12f, 101.5f, stop: true);
        var pos = await PositionAsync(host, bot);
        Assert.Equal(airborne.X, pos.X, 2);
        Assert.Equal(airborne.Y, pos.Y, 2);
        Assert.Equal(airborne.Z, pos.Z, 2);
        Assert.True(await OnLoop(host, () => Session(host, bot).WorldState.Flying));
    }

    [Fact]
    public async Task ScriptedRideStillDrainsWalkAllowance()
    {
        using var data = new NavFixture(FloorY, hole: null);
        await using var host = await SyntheticHost.StartAsync(o =>
        {
            o.GameDataDir = data.Dir;
            o.WalkCheck = "enforce";
        });
        await using var bot = await host.InWorldAsync("Rider");
        var scene = host.Service<SceneService>();
        var start = await PositionAsync(host, bot);
        bool onRide = true;
        scene.WalkOnRide = _ => onRide;

        // A long ride leg is accepted without snapping, but still spends walk allowance.
        await bot.WalkAsync(start.X + 80f, FloorY, start.Z, stop: true);
        var dismount = await PositionAsync(host, bot);
        Assert.Equal(start.X + 80f, dismount.X, 1);

        // Immediately after the ride ends, the saved allowance is empty so a big on-foot jump is refused.
        onRide = false;
        await bot.WalkAsync(dismount.X + 10f, FloorY, dismount.Z, stop: true);
        Assert.Equal(dismount.X, (await PositionAsync(host, bot)).X, 1);
        Assert.Equal(1, host.Service<CheatMonitor>().LoggedCount(bot.Account!, CheatMonitor.Walk));
    }

    [Fact]
    public async Task FailedControlBroadcastDuringRemovalStillRepublishesClearedMask()
    {
        using var data = new NavFixture(FloorY, hole: null);
        await using var host = await SyntheticHost.StartAsync(o =>
        {
            o.GameDataDir = data.Dir;
            o.WalkCheck = "enforce";
        });
        await using var bot = await host.InWorldAsync("DropOnce");
        var buffs = host.Service<BuffService>();
        var loop = host.Service<GameLoop>();
        long uid = await OnLoop(host, () => Session(host, bot).Role!.Id);

        using var pending = bot.Inbox.Expect(
            m => m.IsGame(CharacterService.AoiAttrChange)
                && AOIAttrChange.Parser.ParseFrom(m.Body) is { } attr
                && attr.EntityUuid == (ulong)uid
                && attr.ForbidInfo?.Data?.Values.FirstOrDefault() == 0
                && attr.StaggerInfo?.StaggerMask == 0);

        await loop.InvokeAsync(async () =>
        {
            var s = Session(host, bot);
            await buffs.AddAsync(s, NavFixture.PetrifyBuffId, 60_000, 1);
            Assert.True(buffs.HasForbidden(s, ForbiddenState.Walk));

            var realChannel = s.Channel;
            var buff = s.Buffs.Single(b => b.ConfigId == NavFixture.PetrifyBuffId);
            s.Channel = new FailOnceChannel(realChannel);
            try
            {
                await Assert.ThrowsAsync<IOException>(() => buffs.RemoveAsync(s, buff));
            }
            finally
            {
                s.Channel = realChannel;
            }
            // In-memory control bits were cleared by finally even though the broadcast threw.
            Assert.False(buffs.HasForbidden(s, ForbiddenState.Walk));
            Assert.Equal(0UL, s.Combat.ForbiddenBits);
        });

        // The next tick sees ControlSyncPending and forces a fresh 31048 broadcast to unlock the client.
        var cleared = await pending.WaitAsync(Wait);
        Assert.NotNull(cleared);
    }

    [Fact]
    public async Task FailedDeferredControlFlushStillRepublishesClearedMask()
    {
        using var data = new NavFixture(FloorY, hole: null);
        await using var host = await SyntheticHost.StartAsync(o =>
        {
            o.GameDataDir = data.Dir;
            o.WalkCheck = "enforce";
        });
        await using var bot = await host.InWorldAsync("DeferredDrop");
        var buffs = host.Service<BuffService>();
        var loop = host.Service<GameLoop>();
        var owners = host.Service<OwnerRegistry>();
        long uid = await OnLoop(host, () => Session(host, bot).Role!.Id);

        using var pending = bot.Inbox.Expect(
            m => m.IsGame(CharacterService.AoiAttrChange)
                && AOIAttrChange.Parser.ParseFrom(m.Body) is { } attr
                && attr.EntityUuid == (ulong)uid
                && attr.ForbidInfo?.Data?.Values.FirstOrDefault() == 0);

        await loop.InvokeAsync(async () =>
        {
            var s = Session(host, bot);
            await buffs.HoldWalkForCastAsync(s, loop.NowMs + 60_000);
            Assert.NotEqual(0UL, s.Combat.ForbiddenBits);

            var realChannel = s.Channel;
            OwnerNotices? captured;
            using (var scope = await owners.EnterAsync("test/deferred-unlock", [ReservationKey.Role(uid)]))
            using (var notices = new OwnerNotices(scope.Context))
            {
                captured = notices;
                await buffs.EndCastHoldAsync(s);
            }
            // Server bits are already 0, while the unlock packet is still inside OwnerNotices.
            Assert.Equal(0UL, s.Combat.ForbiddenBits);

            s.Channel = new FailOnceChannel(realChannel);
            try
            {
                await Assert.ThrowsAsync<IOException>(() => captured.FlushAsync());
            }
            finally
            {
                s.Channel = realChannel;
            }
        });

        // Because the deferred flush failed, ControlSyncPending stayed true and the next tick republishes 31048.
        var cleared = await pending.WaitAsync(Wait);
        Assert.NotNull(cleared);
    }

    [Fact]
    public async Task LogModeDoesNotTeleportOnRepeatedOffGroundStandStillReports()
    {
        using var data = new NavFixture(FloorY, hole: null);
        await using var host = await SyntheticHost.StartAsync(o =>
        {
            o.GameDataDir = data.Dir;
            o.WalkCheck = "log";
        });
        await using var bot = await host.InWorldAsync("LogOnly");
        var start = await PositionAsync(host, bot);

        // First off-ground walk is accepted in report-only mode.
        await bot.WalkAsync(start.X, FloorY + 2.7f, start.Z, stop: true);
        Assert.Equal(FloorY + 2.7f, (await PositionAsync(host, bot)).Y, 2);

        // A subsequent standstill walk at the same position must not enforce a teleport in log mode.
        await bot.WalkAsync(start.X, FloorY + 2.7f, start.Z, stop: true);
        Assert.Equal(FloorY + 2.7f, (await PositionAsync(host, bot)).Y, 2);
        long uid = await OnLoop(host, () => Session(host, bot).Role!.Id);
        Assert.DoesNotContain(bot.Inbox.Snapshot(), m =>
            m.IsGame(GameAoiSink.MovementChange)
            && MovementChangeNtf.Parser.ParseFrom(m.Body) is { } ntf
            && ntf.Uid == uid
            && ntf.TransType is MovementTransitionType.MoveTransForceTeleport or MovementTransitionType.MoveTransResetPos);
    }

    [Fact]
    public async Task WallEdgeWalkBesideMixedElevationNeighboursPicksHeightCompatibleCell()
    {
        // Blocked cell (100, 100) sits beside an upper cell at (101, 100) (y = 10) and a lower cell at (99, 100) (y = 4).
        using var data = new NavFixture(FloorY, hole: (100, 100, 100, 100), cellHeights: new()
        {
            [(101, 100)] = FloorY + 6f,
        });
        await using var host = await SyntheticHost.StartAsync(o =>
        {
            o.GameDataDir = data.Dir;
            o.WalkCheck = "enforce";
        });
        await using var bot = await host.InWorldAsync("MixedEdge");

        // Place player on lower floor beside the blocked edge, then step onto the blocked edge closer in XZ to (101, 100).
        await host.Service<GameLoop>().InvokeAsync(() =>
        {
            Session(host, bot).Position = new Vec3 { X = 99.5f, Y = FloorY, Z = 100.5f };
            return Task.CompletedTask;
        });
        await bot.WalkAsync(100.7f, FloorY, 100.5f, stop: false);
        Assert.Equal(100.7f, (await PositionAsync(host, bot)).X, 2);

        // Stopping at that same edge cell stays accepted rather than comparing against the upper neighbour.
        await bot.WalkAsync(100.7f, FloorY, 100.5f, stop: true);
        Assert.Equal(100.7f, (await PositionAsync(host, bot)).X, 2);

        // Walking back out to the lower floor also resolves the starting height-compatible neighbour.
        await bot.WalkAsync(99.5f, FloorY, 100.5f, stop: true);
        Assert.Equal(99.5f, (await PositionAsync(host, bot)).X, 2);
        Assert.Equal(0, host.Service<CheatMonitor>().LoggedCount(bot.Account!, CheatMonitor.Walk));
    }

    [Fact]
    public async Task BlockedPocketRescueDoesNotCrossActiveAirWall()
    {
        using var data = new NavFixture(FloorY, hole: (100, 102, 100, 102));
        await using var host = await SyntheticHost.StartAsync(o =>
        {
            o.GameDataDir = data.Dir;
            o.WalkCheck = "enforce";
        });
        await using var bot = await host.InWorldAsync("AirWalled");
        host.Service<SceneService>().WalkBlocked = (_, _, _) => true;

        await host.Service<GameLoop>().InvokeAsync(() =>
        {
            Session(host, bot).Position = new Vec3 { X = 101.5f, Y = FloorY, Z = 101.5f };
            return Task.CompletedTask;
        });

        await bot.WalkAsync(101.5f, FloorY, 101.5f, stop: true);
        var pos = await PositionAsync(host, bot);
        Assert.Equal(101.5f, pos.X, 2);
        Assert.Equal(101.5f, pos.Z, 2);
    }

    [Fact]
    public async Task StandStillOutsideUncoveredNavGridIsNotRelocated()
    {
        using var data = new NavFixture(FloorY, hole: null);
        await using var host = await SyntheticHost.StartAsync(o =>
        {
            o.GameDataDir = data.Dir;
            o.WalkCheck = "enforce";
        });
        await using var bot = await host.InWorldAsync("OffGrid");

        // Three cells outside the 300x300 grid boundary: must not be pulled onto the grid.
        await host.Service<GameLoop>().InvokeAsync(() =>
        {
            Session(host, bot).Position = new Vec3 { X = -3.5f, Y = FloorY, Z = 50.5f };
            return Task.CompletedTask;
        });
        await bot.WalkAsync(-3.5f, FloorY, 50.5f, stop: true);
        var pos = await PositionAsync(host, bot);
        Assert.Equal(-3.5f, pos.X, 2);
        Assert.Equal(50.5f, pos.Z, 2);
        Assert.Equal(0, host.Service<CheatMonitor>().LoggedCount(bot.Account!, CheatMonitor.Walk));
    }

    [Fact]
    public async Task StandStillCannotJumpToDisconnectedUpperFloor()
    {
        // Cell (50, 50) has both a lower floor (y = 4) and a disconnected upper extra layer (y = 10).
        using var data = new NavFixture(FloorY, hole: null, extraLayers: UpperFloorLayers);
        await using var host = await SyntheticHost.StartAsync(o =>
        {
            o.GameDataDir = data.Dir;
            o.WalkCheck = "enforce";
        });
        await using var bot = await host.InWorldAsync("FloorHop");
        long uid = await OnLoop(host, () => Session(host, bot).Role!.Id);

        await host.Service<GameLoop>().InvokeAsync(() =>
        {
            Session(host, bot).Position = new Vec3 { X = 50.5f, Y = FloorY, Z = 50.5f };
            return Task.CompletedTask;
        });

        using var pending = ExpectTeleport(bot, uid);
        await bot.WalkAsync(50.5f, FloorY + 6f, 50.5f, stop: true);
        var snap = await WaitTeleportAsync(pending);
        Assert.Equal(FloorY, snap.MovementInfo.Pos.Y, 2);
        Assert.Equal(FloorY, (await PositionAsync(host, bot)).Y, 2);
    }

    [Fact]
    public async Task AnOffGroundMovingWalkIsRefusedEvenWithinSpeedBudget()
    {
        using var data = new NavFixture(FloorY, hole: (100, 102, 100, 102));
        await using var host = await SyntheticHost.StartAsync(o =>
        {
            o.GameDataDir = data.Dir;
            o.WalkCheck = "enforce";
        });
        await using var bot = await host.InWorldAsync("Jumper3D");
        long uid = await OnLoop(host, () => Session(host, bot).Role!.Id);
        var start = await PositionAsync(host, bot);

        using var pending = ExpectTeleport(bot, uid);
        await bot.WalkAsync(start.X + 2f, FloorY + 3f, start.Z, stop: true);
        var snap = await WaitTeleportAsync(pending);
        Assert.Equal(start.X, snap.MovementInfo.Pos.X, 2);
        Assert.Equal(FloorY, snap.MovementInfo.Pos.Y, 2);
        Assert.Equal(start.X, (await PositionAsync(host, bot)).X, 2);
    }

    [Fact]
    public async Task ExpiredControlBuffDoesNotBlockWalkAndStaleBitsReconcile()
    {
        using var data = new NavFixture(FloorY, hole: null);
        await using var host = await SyntheticHost.StartAsync(o =>
        {
            o.GameDataDir = data.Dir;
            o.WalkCheck = "enforce";
        });
        await using var bot = await host.InWorldAsync("Petrified");
        var buffs = host.Service<BuffService>();
        var loop = host.Service<GameLoop>();
        var start = await PositionAsync(host, bot);

        // Apply a Petrify-like control buff (state 12, forbids Walk ordinal 3), then expire it in place before Tick removes it.
        await loop.InvokeAsync(async () =>
        {
            var s = Session(host, bot);
            await buffs.AddAsync(s, NavFixture.PetrifyBuffId, 60_000, 1);
            Assert.True(buffs.HasForbidden(s, ForbiddenState.Walk));

            var expired = s.Buffs.Single(b => b.ConfigId == NavFixture.PetrifyBuffId) with { ExpireMs = loop.NowMs - 10 };
            s.Buffs.Clear();
            s.Buffs.Add(expired);
            Assert.False(buffs.HasForbidden(s, ForbiddenState.Walk));
        });

        // A walk succeeds immediately once the buff's ExpireMs has passed.
        await bot.WalkAsync(start.X + 1.5f, FloorY, start.Z, stop: true);
        Assert.Equal(start.X + 1.5f, (await PositionAsync(host, bot)).X, 2);

        // Stale control bits with no backing buff (e.g. if a removal broadcast failed) are cleared by the tick and sent via 31048.
        long uid = await OnLoop(host, () => Session(host, bot).Role!.Id);
        using var pending = bot.Inbox.Expect(
            m => m.IsGame(CharacterService.AoiAttrChange)
                && AOIAttrChange.Parser.ParseFrom(m.Body) is { } attr
                && attr.EntityUuid == (ulong)uid
                && attr.ForbidInfo?.Data?.Values.FirstOrDefault() == 0
                && attr.StaggerInfo?.StaggerMask == 0);
        await loop.InvokeAsync(() =>
        {
            var s = Session(host, bot);
            s.Buffs.Clear();
            s.Combat.ForbiddenOrdinals.Add(ForbiddenState.Walk);
            s.Combat.ForbiddenBits = 0x1814;
            s.Combat.StaggerBits = 0x1000;
            s.Combat.BuffStatusBits = 0x0800;
            s.StatusBits |= 0x0800;
            Assert.False(buffs.HasForbidden(s, ForbiddenState.Walk));
            return Task.CompletedTask;
        });

        var cleared = await pending.WaitAsync(Wait);
        Assert.NotNull(cleared);
        var (forbidBits, staggerBits) = await OnLoop(host, () =>
        {
            var s = Session(host, bot);
            return (s.Combat.ForbiddenBits, s.Combat.StaggerBits);
        });
        Assert.Equal(0UL, forbidBits);
        Assert.Equal(0UL, staggerBits);
    }

    private sealed class NavFixture : IDisposable
    {
        public const int PetrifyBuffId = 902101;
        public const int FlightBuffId = 902102;
        private static readonly int[] FlightCategories = [3100000];
        private static readonly int[] PetrifyForbidden = [3, 5, 12, 13];
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ro3emu-walk-resync-" + Guid.NewGuid().ToString("N"));
        public string Dir => _root;

        public NavFixture(float floorY, (int X0, int X1, int Z0, int Z1)? hole,
            Dictionary<(int X, int Z), float>? cellHeights = null,
            (int X, int Z, float Y)[]? extraLayers = null)
        {
            CopyTree(SyntheticData.Dir, _root);
            WriteMerged("SpecialStatusConfig", new Dictionary<string, object>
            {
                ["12"] = new { _iID = 12, _iStaggerType = 12, _kForbidden = PetrifyForbidden },
            });
            WriteMerged("BuffConfig", new Dictionary<string, object>
            {
                [Key(FlightBuffId)] = new
                {
                    _iID = FlightBuffId, _iBuffID = FlightBuffId, _iTime = 60000, _iType = 1,
                    _iMaxStack = 1, _iStackType = 5, _kBuffCategory = FlightCategories,
                },
                [Key(PetrifyBuffId)] = new
                {
                    _iID = PetrifyBuffId, _iBuffID = BuffService.PetrifyGroup, _iTime = 3000, _iType = 2,
                    _iMaxStack = 1, _iStackType = 5, _iShowIcon = 1, _iDeadClear = 1, _iSceneClear = 1,
                },
            });
            WriteMerged("MapConfig", new Dictionary<string, object>
            {
                [Key(SyntheticData.Town)] = new
                {
                    _iID = SyntheticData.Town, _iFly = 1, _kResSceneEditorName = "synthetic_town", _iMapResourceID = 1990001,
                },
            });
            WriteMerged("MapResource", new Dictionary<string, object>
            {
                ["1990001"] = new { _iID = 1990001, _kNavDataName = "resync_dynamicmapdata.bytes" },
            });
            Directory.CreateDirectory(Path.Combine(_root, "nav"));
            File.WriteAllBytes(Path.Combine(_root, "nav", "resync_dynamicmapdata.bytes"), BuildGrid(floorY, hole, cellHeights, extraLayers));
        }

        private static byte[] BuildGrid(float floorY, (int X0, int X1, int Z0, int Z1)? hole,
            Dictionary<(int X, int Z), float>? cellHeights, (int X, int Z, float Y)[]? extraLayers)
        {
            const int Size = 300, Block = 30, Blocks = Size / Block, Header = 48, Table = Blocks * Blocks * 16;
            var byBlock = (extraLayers ?? []).GroupBy(e => e.Z / Block * Blocks + e.X / Block).ToDictionary(g => g.Key, g => g.ToArray());
            int extraBytes = byBlock.Values.Sum(a => a.Length * 8);
            var data = new byte[Header + Table + Size * Size * 4 + extraBytes];
            BitConverter.GetBytes(Size).CopyTo(data, 20);
            BitConverter.GetBytes(Size).CopyTo(data, 24);
            BitConverter.GetBytes(Block).CopyTo(data, 28);
            int extraOffset = Header + Table + Size * Size * 4;
            for (int b = 0; b < Blocks * Blocks; b++)
            {
                BitConverter.GetBytes(Header + Table + b * Block * Block * 4).CopyTo(data, Header + b * 16);
                if (byBlock.TryGetValue(b, out var layers))
                {
                    BitConverter.GetBytes(extraOffset).CopyTo(data, Header + b * 16 + 8);
                    BitConverter.GetBytes(layers.Length).CopyTo(data, Header + b * 16 + 12);
                    foreach (var (lx, lz, ly) in layers)
                    {
                        short lcm = (short)MathF.Round(ly * 100);
                        data[extraOffset] = 0x80;
                        data[extraOffset + 2] = (byte)(lcm & 0xff);
                        data[extraOffset + 3] = (byte)((lcm >> 8) & 0xff);
                        BitConverter.GetBytes((ushort)lx).CopyTo(data, extraOffset + 4);
                        BitConverter.GetBytes((ushort)lz).CopyTo(data, extraOffset + 6);
                        extraOffset += 8;
                    }
                }
            }
            for (int x = 0; x < Size; x++)
                for (int z = 0; z < Size; z++)
                {
                    int block = z / Block * Blocks + x / Block;
                    int cell = Header + Table + block * Block * Block * 4 + (z % Block * Block + x % Block) * 4;
                    bool open = hole is not { } h || x < h.X0 || x > h.X1 || z < h.Z0 || z > h.Z1;
                    float y = cellHeights != null && cellHeights.TryGetValue((x, z), out float custom) ? custom : floorY;
                    short heightCm = (short)MathF.Round(y * 100);
                    data[cell] = open ? (byte)0x80 : (byte)0;
                    data[cell + 2] = (byte)(heightCm & 0xff);
                    data[cell + 3] = (byte)((heightCm >> 8) & 0xff);
                }
            return data;
        }

        private void WriteMerged(string table, Dictionary<string, object> entries)
        {
            string path = Path.Combine(_root, "config", table + ".json");
            var merged = File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(path)) ?? []
                : [];
            foreach (var (k, v) in entries)
                merged[k] = JsonSerializer.SerializeToElement(v);
            File.WriteAllText(path, JsonSerializer.Serialize(merged));
        }

        private static void CopyTree(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string file in Directory.GetFiles(from))
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
            foreach (string dir in Directory.GetDirectories(from))
                CopyTree(dir, Path.Combine(to, Path.GetFileName(dir)));
        }

        private static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    private sealed class FailOnceChannel(IGameChannel inner) : IGameChannel
    {
        private bool _failed;
        public bool AcceptsOutbound => inner.AcceptsOutbound;
        public string Remote => inner.Remote;
        public System.Net.IPAddress? LocalAddress => inner.LocalAddress;
        public ConnectionMetrics? Metrics => inner.Metrics;
        public bool PeerClosed => inner.PeerClosed;
        public bool Encrypted => inner.Encrypted;
        public object? Session { get => inner.Session; set => inner.Session = value; }
        public Task SendAsync(ushort index, IMessage message) => inner.SendAsync(index, message);
        public Task SendFrameAsync(byte[] frame)
        {
            if (!_failed)
            {
                _failed = true;
                throw new IOException("simulated transient send failure");
            }
            return inner.SendFrameAsync(frame);
        }
        public void Abort() => inner.Abort();
        public void AbortAfterFlush() => inner.AbortAfterFlush();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
