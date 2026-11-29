using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;
using Op = Romsg.KafraWarehouseReq.Types.Operation;

namespace Ro3Emu.Tests;

public sealed class KafraWarehouseTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "warehouse-" + Guid.NewGuid().ToString("N"));
    private readonly string _password = Guid.NewGuid().ToString("N");
    private WebApplication _app = null!;
    private string _url = "";
    private WorldNpc _kafra = null!;

    public async Task InitializeAsync()
    {
        var (h, m, g) = TestPorts.FreePorts();
        _app = ServerHost.Create([], o =>
        {
            o.DataDir = _dir;
            o.GameDataDir = Path.Combine(ClientData.RepoRoot, "data");
            o.HttpPort = h; o.MicroGatePort = m; o.GameGatePort = g;
        });
        await _app.StartAsync();
        _url = $"http://127.0.0.1:{h}";
        _kafra = Service<WorldData>().Map(10514)!.Npcs.First(n => n.Kind == WorldNpcKind.Kafra);
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private T Service<T>() where T : notnull => _app.Services.GetRequiredService<T>();
    private GameSession Role => Service<SessionRegistry>().All().Single(s => s.Account == "kafratest" && s.Role != null);
    private async Task<BotClient> Connect(bool first)
    {
        var bot = new BotClient(_url, File.ReadAllText(Path.Combine(_dir, "gate_rsa_public.pem")));
        await bot.LoginAsync("kafratest", _password);
        await bot.EnterGateAsync();
        long id = first ? (await bot.CreateRoleAsync("KafraTest")).RoleBaseInfo.Id : bot.Roles.Single().Id;
        await bot.EnterWorldAsync(id);
        await Service<GameLoop>().InvokeAsync(() =>
        {
            Role.SceneEntry = _kafra.SceneEntry;
            Role.Position = new Vec3 { X = _kafra.X, Y = _kafra.Y, Z = _kafra.Z };
            if (first)
            {
                Role.Progress!.Currency[1001] = 5;
                Service<RoleStore>().SaveProgress(id, Role.Progress);
            }
            return Task.CompletedTask;
        });
        return bot;
    }

    private static async Task<T> Receive<T>(BotClient bot, uint id, MessageParser<T> parser) where T : IMessage<T>
    {
        var m = await bot.Inbox.WaitAsync(m => m.IsGame(id), TimeSpan.FromSeconds(15));
        return parser.ParseFrom(m.Body);
    }

    private async Task<KafraWarehouseResp> Send(BotClient bot, Op op, int tab, long revision, long guid = 0, int qty = 0)
    {
        await bot.SendGameAsync(CharacterService.KafraWarehouse, new KafraWarehouseReq
        { NpcUid = _kafra.Uid, Operation = op, Tab = tab, Revision = revision, ItemGuid = guid, Quantity = qty });
        return await Receive(bot, CharacterService.KafraWarehouse, KafraWarehouseResp.Parser);
    }

    private async Task<KafraWarehouseResp> Open(BotClient bot)
    {
        await bot.SendGameAsync(SceneService.NpcInteraction, new NpcInteractionReq
        { InteractionId = SceneService.InteractKafraWarehouse, NpcUid = _kafra.Uid, SceneConfigId = _kafra.SceneEntry });
        Assert.Equal(0, (await Receive(bot, SceneService.NpcInteraction, NpcInteractionRsp.Parser)).Result);
        return await Receive(bot, CharacterService.KafraWarehouse, KafraWarehouseResp.Parser);
    }

    [ClientDataFact]
    public async Task TransfersAndPaidTabsSurviveReconnectWithBalancedReceipts()
    {
        long storedPotion, equipment;
        await using (var bot = await Connect(true))
        {
            var initial = await Open(bot);
            Assert.Equal((long[])[0, 5, 6, 7, 8], initial.Tabs.Select(t => t.PriceAmount));
            Assert.All(initial.Tabs, t => Assert.Equal(30, t.Capacity));
            Assert.Equal(1, Assert.Single(initial.Tabs, t => t.Unlocked).Id);
            var potion = Role.Items.Single(i => i.Entry == 1000000);
            var spare = Role.Items.First(i => i.Grid == 0 && i.Entry == 2010121);
            equipment = spare.Guid;
            Assert.Equal(ErrorCodes.FunctionLocked, (await Send(bot, Op.Deposit, 2, 0, potion.Guid, 1)).Result);
            Assert.Equal(ErrorCodes.Parameter, (await Send(bot, Op.Deposit, 1, 0, potion.Guid, 0)).Result);
            Assert.Equal(ErrorCodes.ItemsShort, (await Send(bot, Op.Deposit, 1, 0, potion.Guid, potion.Stack + 1)).Result);
            var split = await Send(bot, Op.Deposit, 1, 0, potion.Guid, 2);
            Assert.Equal(0, split.Result);
            var slot = Assert.Single(split.Slots);
            storedPotion = slot.Item.ItemGuid;
            Assert.NotEqual(potion.Guid, storedPotion);
            Assert.Equal((1, 1, 2), (slot.Tab, slot.Slot, slot.Item.Stack));
            Assert.Equal(ErrorCodes.Parameter, (await Send(bot, Op.Deposit, 1, 0, potion.Guid, 1)).Result);
            var merged = await Send(bot, Op.Deposit, 1, 1, potion.Guid, 2);
            Assert.Equal(4, Assert.Single(merged.Slots).Item.Stack);
            var partial = await Send(bot, Op.Withdraw, 1, 2, storedPotion, 1);
            Assert.Equal(3, Assert.Single(partial.Slots).Item.Stack);
            var unlocked = await Send(bot, Op.Unlock, 2, 3);
            Assert.Equal(0, unlocked.Result);
            Assert.True(unlocked.Tabs[1].Unlocked);
            Assert.Equal(0, Role.Progress!.Currency[1001]);
            Assert.Equal(ErrorCodes.CurrencyShort, (await Send(bot, Op.Unlock, 3, 4)).Result);
            var held = await Send(bot, Op.Deposit, 2, 4, equipment, 1);
            Assert.Equal(0, held.Result);
            Assert.Equal(equipment, held.Slots.Single(s => s.Tab == 2).Item.ItemGuid);
            Assert.DoesNotContain(Role.Items, i => i.Guid == equipment);
        }
        await using var again = await Connect(false);
        var restored = await Open(again);
        Assert.Equal(5, restored.Revision);
        Assert.True(restored.Tabs[1].Unlocked);
        Assert.Equal(storedPotion, restored.Slots.Single(s => s.Tab == 1).Item.ItemGuid);
        var returned = await Send(again, Op.Withdraw, 2, 5, equipment, 1);
        Assert.Equal(0, returned.Result);
        Assert.Equal(2010121, Role.Items.Single(i => i.Guid == equipment).Entry);
        using var db = new SqliteConnection($"Data Source={Path.Combine(_dir, "ro3emu.db")};Mode=ReadOnly");
        db.Open();
        object? Scalar(string sql) { using var c = db.CreateCommand(); c.CommandText = sql; return c.ExecuteScalar(); }
        Assert.Equal("ok", Scalar("PRAGMA integrity_check"));
        Assert.Equal(5L, Scalar("SELECT COUNT(DISTINCT operation_id) FROM economy_entry WHERE compartment_kind=24"));
        Assert.Equal(3L, Scalar("SELECT SUM(delta) FROM economy_entry WHERE compartment_kind=24 AND asset_id=1000000"));
        Assert.Equal(0L, Scalar("SELECT SUM(delta) FROM economy_entry WHERE asset_id=2010121 AND operation_id IN (SELECT operation_id FROM economy_entry WHERE compartment_kind=24)"));
        Assert.Equal(-5L, Scalar("SELECT SUM(delta) FROM economy_entry WHERE asset_id=1001 AND owner_id='" + Role.Role!.Id + "'"));
    }

    [ClientDataFact]
    public async Task FullTabAndProtectedItemRefusalsLeaveBothCompartmentsIntact()
    {
        await using var bot = await Connect(true);
        long role = Role.Role!.Id;
        var item = Role.Items.First(i => i.Grid == 0 && i.Entry == 2010121);
        var worn = Role.Items.First(i => i.Guid != item.Guid);
        worn.Grid = 1;
        Assert.Equal(ErrorCodes.ItemMissing, (await Send(bot, Op.Deposit, 1, 0, worn.Guid, 1)).Result);
        worn.Grid = 0;
        item.BindType = 1;
        Assert.Equal(ErrorCodes.TradeBound, (await Send(bot, Op.Deposit, 1, 0, item.Guid, 1)).Result);
        item.BindType = 0;
        item.IsLocked = true;
        Assert.Equal(ErrorCodes.ItemLocked, (await Send(bot, Op.Deposit, 1, 0, item.Guid, 1)).Result);
        item.IsLocked = false;
        for (int i = 1; i <= 30; i++)
            Service<ItemStore>().Insert(role, new InvItem { Entry = item.Entry, Stack = 1, Pack = ItemStore.WarehousePack, Grid = 1, Sort = i });
        var full = await Send(bot, Op.Deposit, 1, 0, item.Guid, 1);
        Assert.Equal(ErrorCodes.BagFull, full.Result);
        Assert.Equal(30, full.Slots.Count);
        Assert.Equal(0, full.Revision);
        Role.Position = new Vec3 { X = _kafra.X + 100, Z = _kafra.Z };
        var far = await Send(bot, Op.Withdraw, 1, 0, full.Slots[0].Item.ItemGuid, 1);
        Assert.Equal(ErrorCodes.NpcTooFar, far.Result);
        Assert.Empty(far.Slots);
        Assert.Contains(Role.Items, i => i.Guid == item.Guid);
    }
}
