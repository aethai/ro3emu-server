using Microsoft.Extensions.DependencyInjection;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed partial class SkillCombatTests
{
    /// <summary>Detoxify (PoisonBoom 1500701, buff 1501101 for 5 s): "Immune to [Poisoned]". A new poison used to land right after the cast.</summary>
    [ClientDataFact]
    public async Task DetoxifyKeepsANewPoisonOut()
    {
        await using var alice = await InWorld("Alice");
        var buffs = _app.Services.GetRequiredService<BuffService>();
        bool Poisoned() => Session("alice").Buffs.Any(b => b.ConfigId == 903001);

        await Loop.InvokeAsync(() => buffs.AddAsync(Session("alice"), 1501101, 5000, Session("alice").Role!.Id));
        await Loop.InvokeAsync(() => buffs.AddAsync(Session("alice"), 903001, 5000, 1));
        Assert.False(await Loop.InvokeAsync(() => Task.FromResult(Poisoned())));

        await Loop.InvokeAsync(() => buffs.RemoveAsync(Session("alice"), Session("alice").Buffs.First(b => b.ConfigId == 1501101)));
        await Loop.InvokeAsync(() => buffs.AddAsync(Session("alice"), 903001, 5000, 1));
        Assert.True(await Loop.InvokeAsync(() => Task.FromResult(Poisoned())));
    }
}
