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
        // Invented rows: buff 1 lowers skill 777's cost (a _kSkillAttributeList tuple), buff 2 carries no tuple.
        Directory.CreateDirectory(Path.Combine(_dir.FullName, "config"));
        File.WriteAllText(Path.Combine(_dir.FullName, "config", "BuffConfig.json"),
            """{"1":{"_iID":1,"_iBuffID":1,"_kSkillAttributeList":[[0,777,35,5,-1000,0,3]]},"2":{"_iID":2,"_iBuffID":2}}""");
        _data = new GameData(Options.Create(new ServerOptions { GameDataDir = _dir.FullName }), NullLogger<GameData>.Instance);
    }

    public void Dispose() => _dir.Delete(recursive: true);

    private static ActiveBuff Buff(long guid, int config) => new(guid, config, long.MaxValue, 60000, [], 0);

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
}
