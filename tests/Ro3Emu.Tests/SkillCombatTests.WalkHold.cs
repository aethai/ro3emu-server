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
}
