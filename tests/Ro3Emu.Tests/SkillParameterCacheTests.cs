using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ro3Emu.Server;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>SkillParameterRules.Active stays cached while the buffs that carry skill modifiers are unchanged.</summary>
public sealed class SkillParameterCacheTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("ro3emu-skillparam-");
    private readonly GameData _data;

    public SkillParameterCacheTests()
    {
        // Invented rows: buffs 1 and 3 lower the cost of skills 777 and 778 (_kSkillAttributeList tuples); buff 2 carries no
        // tuple; buff 4 is in the Enhanced Battle Chant group and carries none either.
        Directory.CreateDirectory(Path.Combine(_dir.FullName, "config"));
        File.WriteAllText(Path.Combine(_dir.FullName, "config", "BuffConfig.json"),
            """
            {"1":{"_iID":1,"_iBuffID":1,"_kSkillAttributeList":[[0,777,35,5,-1000,0,3]]},"2":{"_iID":2,"_iBuffID":2},
             "3":{"_iID":3,"_iBuffID":3,"_kSkillAttributeList":[[0,778,35,5,-500,0,3]]},"4":{"_iID":4,"_iBuffID":11546}}
            """);
        _data = new GameData(Options.Create(new ServerOptions { GameDataDir = _dir.FullName }), NullLogger<GameData>.Instance);
    }

    public void Dispose() => _dir.Delete(recursive: true);

    private static ActiveBuff Buff(long guid, int config, int piles = 1, long expireMs = long.MaxValue) =>
        new(guid, config, expireMs, 60000, [], 0, PileCount: piles);

    private static SkillParameterRules.Modifier Tuple(string json) =>
        SkillParameterRules.Parse(System.Text.Json.JsonDocument.Parse(json).RootElement)!.Value;

    [Fact]
    public void EachCastUsesTheCurrentModifiersWithoutChangingTheConfiguredCost()
    {
        var session = new GameSession(null!, null!);
        using var skill = System.Text.Json.JsonDocument.Parse("""{"_iID":77701,"_iSkillID":777,"_kCost":[[1,2001,0,100]]}""");
        int Cost() => new SkillParameterRules.CastParameters(session, _data).Apply(skill.RootElement)
            .GetProperty("_kCost")[0][3].GetInt32();

        Assert.Equal(100, Cost());
        session.Buffs.Add(Buff(1, 1));
        Assert.Equal(90, Cost());
        Assert.Equal(90, Cost());
        session.Buffs[0] = Buff(1, 1, piles: 2);
        Assert.Equal(81, Cost());
        session.Buffs[0] = Buff(1, 1, expireMs: 1);
        Assert.Equal(100, Cost());
        Assert.Equal(100, skill.RootElement.GetProperty("_kCost")[0][3].GetInt32());
    }

    [Fact]
    public void RenewingABuffKeepsTheCachedModifiersAndOnlyAModifierBuffChangesThem()
    {
        var session = new GameSession(null!, null!);
        session.Buffs.Add(Buff(10, 2));
        var plain = SkillParameterRules.Active(session, _data);
        Assert.Empty(plain);

        session.Buffs[0] = Buff(11, 2); // a renewal mints a new guid
        Assert.Same(plain, SkillParameterRules.Active(session, _data));

        session.Buffs.Add(Buff(12, 1));
        var lowered = SkillParameterRules.Active(session, _data);
        Assert.NotSame(plain, lowered);
        Assert.Single(lowered);

        session.Buffs[1] = Buff(13, 1);
        Assert.Same(lowered, SkillParameterRules.Active(session, _data));

        session.Buffs.RemoveAt(1);
        Assert.Empty(SkillParameterRules.Active(session, _data));
    }

    [Fact]
    public void PilesExpiryAndOrderOfModifierBuffsChangeTheModifiers()
    {
        var session = new GameSession(null!, null!);
        session.Buffs.Add(Buff(1, 1));
        session.Buffs.Add(Buff(2, 3));
        var first = SkillParameterRules.Active(session, _data);

        session.Buffs[0] = Buff(1, 1, piles: 2);
        var piled = SkillParameterRules.Active(session, _data);
        Assert.NotSame(first, piled);
        Assert.Equal(3, piled.Count);

        session.Buffs[0] = Buff(1, 1, expireMs: 1); // expired, not yet removed
        Assert.Single(SkillParameterRules.Active(session, _data));

        session.Buffs.Clear();
        session.Buffs.Add(Buff(2, 3));
        session.Buffs.Add(Buff(3, 1)); // the same two buffs, renewed in the other order
        var reordered = SkillParameterRules.Active(session, _data);
        Assert.NotSame(first, reordered);
        Assert.Equal([778, 777], reordered.Select(m => m.Group));
    }

    [Fact]
    public void ATalentWaitingOnABuffGroupFollowsThatBuffWithoutModifiers()
    {
        // A "while Battle Chant is active" talent: the Enhanced Battle Chant group (11546) stands for Battle Chant (11505).
        var session = new GameSession(null!, null!)
        {
            TalentSkillModifiers = [(0L, 11505L, Tuple("""[0,779,35,5,-200,0,3]"""))],
        };
        Assert.Empty(SkillParameterRules.Active(session, _data));

        session.Buffs.Add(Buff(1, 4));
        var active = SkillParameterRules.Active(session, _data);
        Assert.Single(active);

        session.Buffs.Add(Buff(2, 2)); // an unrelated buff without modifiers
        Assert.Same(active, SkillParameterRules.Active(session, _data));

        session.Buffs.RemoveAt(0);
        Assert.Empty(SkillParameterRules.Active(session, _data));
    }
}
