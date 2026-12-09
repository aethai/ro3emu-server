using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed partial class EmblemTests
{
    [ClientDataFact]
    public async Task DismantlingALeveledEchoReturnsItsExperienceAsCores()
    {
        await using var alice = await InWorld("Alice");
        await Gm("alice", "!quest done 10103040");
        await Gm("alice", "!lvl 20"); // dismantling (function 2602) opens at Base 20
        await Gm("alice", "!item 1850111"); // quality 5, _kDecompose = one 1257001
        await Gm("alice", "!item 1257002 2");
        var session = _app.Services.GetRequiredService<SessionRegistry>().All().Single(s => s.Account == "alice");
        long echo = session.Items.Single(i => i.Entry == 1850111).Guid;

        await alice.SendGameAsync(EmblemService.Upgrade, new UpgradeEmblemReq { EmblemGuid = echo, ConsumeItems = { [1257002] = 2 } });
        Assert.Equal(0, (await Next(alice, EmblemService.Upgrade, UpgradeEmblemResp.Parser)).Result);
        var leveled = session.Items.Single(i => i.Guid == echo).Attrs!;
        Assert.Equal(20000, leveled[1003]);
        Assert.Equal(9, leveled[1001]);

        var req = new ItemDecomposeReq(); req.DecomposeItem[echo] = 1;
        await alice.SendGameAsync(EquipmentService.ItemDecompose, req);
        Assert.Equal(0, (await Next(alice, EquipmentService.ItemDecompose, ItemDecomposeResp.Parser)).Result);

        // Level 9 keeps 9000/10000 of 20000 (EmblemLvExpRate 6-10): 18000 = one 1257002 and eight 1257001, plus the base 1257001.
        var saved = _app.Services.GetRequiredService<ItemStore>().Load(session.Role!.Id);
        Assert.DoesNotContain(saved, i => i.Guid == echo);
        Assert.Equal(1, saved.Where(i => i.Entry == 1257002).Sum(i => i.Stack));
        Assert.Equal(9, saved.Where(i => i.Entry == 1257001).Sum(i => i.Stack));
    }
}
