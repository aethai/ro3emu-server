using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed partial class SkillCombatTests
{
    private const ulong WalkForbidden = 4; // enum_ForbiddenState.Walk in 2702 (StatusForbidden)

    /// <summary>
    /// A Lock skill (_bMovement 0) holds its caster: Double Strafe 1300310 sends Walk in 2702 when it starts and clears it at
    /// its show's m_fStartMoveTime, 0.3333 of a 0.7333 s timeline over its 800 ms action = 364 ms. In-game 1.12 the client
    /// stopped its own walk on the bit and walked on with the key held once it cleared.
    /// </summary>
    [ClientDataFact]
    public async Task ALockSkillHoldsItsCasterUntilItsStartMoveTime()
    {
        var (alice, a, _) = await Caster("Alice", 3100, 13003, 10);
        await using var _ = alice;
        var target = await Target("alice", stationary: true);
        var start = a.Position.Clone();

        await alice.SendGameAsync(MsgId.Walk, new WalkReq { Pos = new() { X = start.X, Y = start.Y, Z = start.Z + 0.1f }, SpeedRate = 1 });
        await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1300310, TargetId = target.Uid, ComboIndex = 1 });
        Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        var held = await Next(alice, CharacterService.AoiAttrChange, AOIAttrChange.Parser,
            c => c.EntityUuid == (ulong)a.Role!.Id && c.ForbidInfo is { } f && f.Data.Values.Any(v => (v & WalkForbidden) != 0));
        Assert.NotNull(held);
        var (startMs, until) = await Loop.InvokeAsync(() => Task.FromResult((a.SkillCast?.StartMs ?? 0, a.Combat.CastWalkLockUntilMs)));
        Assert.Equal(364, until - startMs);

        await Next(alice, CharacterService.AoiAttrChange, AOIAttrChange.Parser,
            c => c.EntityUuid == (ulong)a.Role!.Id && c.ForbidInfo is { } f && f.Data.Values.All(v => (v & WalkForbidden) == 0));
        Assert.Equal(0, await Loop.InvokeAsync(() => Task.FromResult(a.Combat.CastWalkLockUntilMs)));
    }

    /// <summary>
    /// A skill the panel types "Normal Attack" (_kSkilltag 100) replaces a basic attack and is not held: Focused Arrow
    /// Strike 1330525/1330545 (Ranger) and Cleaving Slash 1130201 are Lock rows like Double Strafe, which still is.
    /// </summary>
    [ClientDataFact]
    public void NormalAttackTaggedSkillsAreNotHeld()
    {
        var data = _app.Services.GetRequiredService<Ro3Emu.Server.Data.GameData>();
        bool Holds(int id) => SkillCastingService.HoldsCaster(Ro3Emu.Server.Data.Config.SkillConfig.Get(data, id)!.Value, data, 0);
        Assert.False(Holds(1330525));
        Assert.False(Holds(1330545));
        Assert.False(Holds(1130201));
        Assert.True(Holds(1300310));
    }

    /// <summary>Clearing the caster's skills (death, a scene change, a role switch) ends the hold with them.</summary>
    [ClientDataFact]
    public async Task ClearingSkillsEndsTheHold()
    {
        var (alice, a, _) = await Caster("Alice", 3100, 13003, 10);
        await using var _ = alice;
        var target = await Target("alice", stationary: true);

        await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1300310, TargetId = target.Uid, ComboIndex = 1 });
        Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        var combat = _app.Services.GetRequiredService<CombatService>();
        await Loop.InvokeAsync(() => combat.ClearSkillsAsync(a));

        Assert.Equal(0, await Loop.InvokeAsync(() => Task.FromResult(a.Combat.CastWalkLockUntilMs)));
        await Next(alice, CharacterService.AoiAttrChange, AOIAttrChange.Parser,
            c => c.EntityUuid == (ulong)a.Role!.Id && c.ForbidInfo is { } f && f.Data.Values.All(v => (v & WalkForbidden) == 0));
    }

    /// <summary>A skill the caster may walk through (_bMovement 2, Archer 1300610) sends no hold.</summary>
    [ClientDataFact]
    public async Task AWalkUnlockedSkillDoesNotHoldItsCaster()
    {
        var (alice, a, _) = await Caster("Alice", 3100, 13006, 10);
        await using var _ = alice;
        var target = await Target("alice", stationary: true);

        await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq
        {
            SkillId = 1300610, TargetId = target.Uid, ComboIndex = 1,
            TargetPos = new() { X = target.X, Y = a.Position.Y, Z = target.Z }
        });
        Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        Assert.Equal(0, await Loop.InvokeAsync(() => Task.FromResult(a.Combat.CastWalkLockUntilMs)));
    }

    /// <summary>An interrupted Lock skill lets its caster go at once instead of at the hold's end.</summary>
    [ClientDataFact]
    public async Task AnInterruptedLockSkillReleasesItsHold()
    {
        var (alice, a, _) = await Caster("Alice", 3100, 13003, 10);
        await using var _ = alice;
        var target = await Target("alice", stationary: true);

        await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1300310, TargetId = target.Uid, ComboIndex = 1 });
        Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        Assert.True(await Loop.InvokeAsync(() => Task.FromResult(a.Combat.CastWalkLockUntilMs > 0)));
        await alice.SendGameAsync(CombatService.SkillInterrupt, new SkillInterruptReq());

        await Next(alice, CharacterService.AoiAttrChange, AOIAttrChange.Parser,
            c => c.EntityUuid == (ulong)a.Role!.Id && c.ForbidInfo is { } f && f.Data.Values.All(v => (v & WalkForbidden) == 0));
        Assert.Equal(0, await Loop.InvokeAsync(() => Task.FromResult(a.Combat.CastWalkLockUntilMs)));
    }

    /// <summary>
    /// A normal attack holds no walk budget: a client on auto battle walks off its swing to the next target and reports that
    /// leg whole. Holding the budget for the swing refused that leg (a reported "too fast (6.4 m, 1.9 m allowed at 7.0 m/s)")
    /// and put the player back, swing after swing, until it relogged; most often mounted, where a swing first waits the
    /// dismount. Here the swing is mounted, and the leg walked off it right after the hit passes.
    /// </summary>
    [ClientDataFact]
    public async Task AWalkOffAMountedSwingIsNotPutBack()
    {
        await using var alice = await MountedNovice();
        var a = Session("alice");
        var target = await Target("alice", stationary: true);
        await Loop.InvokeAsync(() => { target.Hp = 1_000_000; return Task.CompletedTask; });
        await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = NoviceAttack, TargetId = target.Uid });
        Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        await alice.Inbox.WaitAsync(e => e.IsGame(CombatService.SkillHit), Wait);

        var cheats = _app.Services.GetRequiredService<CheatMonitor>();
        long refusedBefore = cheats.LoggedCount("alice", CheatMonitor.Walk);
        var from = await Loop.InvokeAsync(() => Task.FromResult(a.Position.Clone()));
        // One leg (0.9 s at the walking speed) in a direction the nav grid lets it walk.
        float leg = (float)(SceneService.WalkSpeed(a) * 0.9);
        var nav = _app.Services.GetRequiredService<Ro3Emu.Server.Maps.WorldData>().Map(a.SceneEntry)!.Nav!;
        var (x, z) = Enumerable.Range(0, 24).Select(i => i * MathF.PI / 12)
            .Select(angle => (X: from.X + leg * MathF.Cos(angle), Z: from.Z + leg * MathF.Sin(angle)))
            .First(to => nav.CanWalk(from.X, from.Y, from.Z, to.X, to.Z) && nav.NearestWalkable(to.X, to.Z, from.Y) != null);
        await alice.SendGameAsync(MsgId.Walk, new WalkReq { Pos = new() { X = x, Y = from.Y, Z = z }, BStop = true, SpeedRate = 1 });
        await alice.HeartbeatAsync();
        Assert.Equal(refusedBefore, cheats.LoggedCount("alice", CheatMonitor.Walk));
        Assert.Equal(x, await Loop.InvokeAsync(() => Task.FromResult(a.Position.X)), 1);
    }
}
