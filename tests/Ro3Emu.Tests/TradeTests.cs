using System.Net;
using System.Net.Sockets;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>326xx player market with two roles, durable escrow, mail delivery and 5033.</summary>
[Collection("Market server")]
public sealed partial class TradeTests : IAsyncLifetime
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "ro3emu-trade-" + Guid.NewGuid().ToString("N"));
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    private readonly MutableClock _clock = new();
    private WebApplication _app = null!;
    private string _http = "";

    public async Task InitializeAsync()
    {
        var (httpPort, microPort, gamePort) = TestPorts.FreePorts();
        _app = ServerHost.Create([], o =>
        {
            o.DataDir = _dataDir; o.GameDataDir = Path.Combine(ClientData.RepoRoot, "data");
            o.HttpPort = httpPort; o.MicroGatePort = microPort; o.GameGatePort = gamePort;
        }, _clock);
        await _app.StartAsync();
        _http = $"http://127.0.0.1:{httpPort}";
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync(); await _app.DisposeAsync();
        try { Directory.Delete(_dataDir, true); } catch (IOException) { }
    }

    private async Task<BotClient> InWorld(string name, bool create = true)
    {
        var bot = new BotClient(_http, File.ReadAllText(Path.Combine(_dataDir, "gate_rsa_public.pem")));
        await bot.LoginAsync(name.ToLowerInvariant(), "pw");
        await bot.EnterGateAsync();
        long id = create ? (await bot.CreateRoleAsync(name)).RoleBaseInfo.Id : bot.Roles.Single().Id;
        await bot.EnterWorldAsync(id);
        return bot;
    }

    private static async Task<T> Next<T>(BotClient bot, uint id, MessageParser<T> parser, Func<T, bool>? match = null)
        where T : IMessage<T> => parser.ParseFrom((await bot.Inbox.WaitAsync(
            e => e.IsGame(id) && (match == null || match(parser.ParseFrom(e.Body))), Wait)).Body);

    private async Task Gm(string name, string command)
    {
        using var client = new HttpClient();
        (await client.PostAsync($"{_http}/ro3emu/gm?account={name}", Operator.Command(command))).EnsureSuccessStatusCode();
    }

    private List<InvItem> Items(BotClient bot) => _app.Services.GetRequiredService<ItemStore>().Load((long)bot.Self!.Uuid);

    private async Task Stage(BotClient bot, Action<MarketParticipant> edit)
    {
        var loop = _app.Services.GetRequiredService<GameLoop>();
        var registry = _app.Services.GetRequiredService<SessionRegistry>();
        var store = _app.Services.GetRequiredService<MarketStore>();
        long role = (long)bot.Self!.Uuid;
        int result = await loop.InvokeAsync(async () =>
        {
            var session = registry.All().Single(x => x.Role?.Id == role);
            return await store.RunAsync(session, tx => { MarketFixtureEconomy.Edit(tx, tx.Role(role), edit); return 0; });
        });
        Assert.Equal(0, result);
    }

    private static async Task<(string Id, int Template, MailItemList Goods)[]> Mail(BotClient bot, long role)
    {
        var answer = await bot.MicroAsync("MailService", "getUserMailList", new()
        { ["Uid"] = role.ToString(), ["Start"] = 0, ["Limit"] = 150, ["MailType"] = 1 });
        return [.. Assert.IsType<object?[]>(answer["MailList"]).Select(raw =>
        {
            var row = Assert.IsType<Dictionary<object, object?>>(raw);
            var args = Assert.IsType<Dictionary<object, object?>>(row["Params"]);
            return (Assert.IsType<string>(row["MailId"]), Convert.ToInt32(args["cfg_id"]),
                MailItemList.Parser.ParseFrom(Assert.IsType<byte[]>(args["items"])));
        })];
    }

    [ClientDataFact]
    public async Task OrdinaryListingPurchaseAndMailClaimPreserveInstanceState()
    {
        await using var seller = await InWorld("Seller");
        await using var buyer = await InWorld("Buyer");
        var initial = await Next(seller, TradeService.TradeSync, DBUserTradeInfoIncrement.Parser);
        Assert.True(initial.SyncAllMark);
        Assert.True(initial.LastRefreshTime > 0);
        Assert.Equal(6, initial.StallsNum);
        Assert.Equal(1000, initial.CreditPoint);
        // Nothing grants Credit yet: the client's own "no Credit" state, or every top purchase fails (#609).
        Assert.Equal(TradeService.CreditScoreRatio, initial.CreditScoreRatio);
        await seller.SendGameAsync(TradeService.Credit, new CFindUserCreditScoreRequest());
        var credit = (await Next(seller, TradeService.Credit, CFindUserCreditScoreResponse.Parser)).Data;
        Assert.Equal(0, credit.CreditScoreRatio);
        Assert.Equal(7, credit.UserCreditScoreRate); // the default 1000 is past every TradeCredibilityConfig range: top tier

        await Gm("seller", "!lvl 30");
        await Gm("buyer", "!lvl 30");
        await Gm("seller", "!item 1254013 2");
        await Gm("seller", "!item 2 700");
        var source = Assert.Single(Items(seller), i => i.Entry == 1254013);
        long originalGuid = source.Guid;
        await Stage(seller, p =>
        {
            var item = p.Items.Single(i => i.Guid == originalGuid);
            item.Attrs = new() { [999] = 42 };
            item.StringAttrs = new() { [510] = "escrow-string" };
            item.Enchantments = new() { [7] = new ItemEnchantment { Attr = new() { [103] = 5 }, GetTime = 123 } };
        });

        await seller.SendGameAsync(TradeService.FindPrice, new FindItemPriceRequest { ItemId = "1254013" });
        var price = await Next(seller, TradeService.FindPrice, FindItemPriceResponse.Parser);
        Assert.Equal(0, price.Errno);
        Assert.True(price.Data.MinPrice < 600 && price.Data.MaxPrice > 600);
        Assert.Contains(600d, price.Data.PriceLadder);

        await seller.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
        { ItemGuid = originalGuid, ItemPrice = 600, CurrencyType = 1, Quantity = 2, ItemName = "forged display name" });
        var listed = await Next(seller, TradeService.PutOn, TradePutOnItemResp.Parser);
        Assert.Equal(0, listed.Result);
        Assert.Equal(700, listed.Tax);
        var commodity = Assert.Single(listed.BoothInfos);
        var tradeUpdate = await Next(seller, TradeService.TradeSync, DBUserTradeInfoIncrement.Parser,
            state => state.TradeTimes.TryGetValue(1254013, out var count) && count.All == 2);
        Assert.Equal(2, tradeUpdate.TradeTimes[1254013].All);
        Assert.Equal(2, commodity.Quantity);
        // Commodity times are Unix seconds (the client compares them with GetSystemTime); the listing is not expired.
        long nowSeconds = _clock.GetUtcNow().ToUnixTimeSeconds();
        Assert.InRange(commodity.SaleTime, nowSeconds - 5, nowSeconds + 5);
        Assert.True(commodity.SuspensionTime > nowSeconds && commodity.SuspensionTime == commodity.TakeDownTime);
        Assert.Equal(1254013, ItemBaseInfo.Parser.ParseFrom(commodity.ItemBaseInfo).ItemEntry);
        Assert.DoesNotContain(Items(seller), i => i.Guid == originalGuid);

        await buyer.SendGameAsync(TradeService.QueryProduct, new SQueryProductByParamRequest
        { ItemId = "1254013", PageNo = 1, PageSize = 10 });
        var page = await Next(buyer, TradeService.QueryProduct, CQueryProductByParamWithPageResp.Parser);
        Assert.Equal(0, page.Errno);
        Assert.Equal(1, page.Data.TotalCount);
        Assert.Equal(commodity.SkuId, Assert.Single(page.Data.DataList).SkuId);
        Assert.Equal("Asc", page.Data.SortFiled["item_price"]);
        await buyer.SendGameAsync(TradeService.BuyTop, new TradeBuyItemsReq
        { ItemId = 1254013, SkuId = commodity.SkuId, Price = 600, TotalPrice = 600, TotalQuantity = 1 });
        Assert.Equal(ErrorCodes.TradeRequest,
            (await Next(buyer, TradeService.BuyTop, TradeBuyItemsResp.Parser)).Result);
        await Stage(buyer, p => p.Currency[1] = 0);
        await buyer.SendGameAsync(TradeService.BuyNormal, new TradeBuyNormalItemsReq
        { ItemId = 1254013, SpuId = commodity.SpuId, Price = 600, TotalPrice = 600, TotalQuantity = 1 });
        Assert.Equal(ErrorCodes.TradeCurrencyShort,
            (await Next(buyer, TradeService.BuyNormal, TradeBuyNormalItemsResp.Parser)).Result);
        await Stage(buyer, p => p.Currency[1] = 600);

        await buyer.SendGameAsync(TradeService.BuyNormal, new TradeBuyNormalItemsReq
        { ItemId = 1254013, SpuId = commodity.SpuId, Price = 600, TotalPrice = 600, TotalQuantity = 1 });
        Assert.Equal(0, (await Next(buyer, TradeService.BuyNormal, TradeBuyNormalItemsResp.Parser)).Result);
        Assert.DoesNotContain(Items(buyer), i => i.Entry == 1254013); // goods remain a mail attachment.
        var inbox = await Mail(buyer, (long)buyer.Self!.Uuid);
        var award = Assert.Single(inbox, m => m.Template == 1064);
        Assert.Equal(42, award.Goods.Items[0].ItemInfos[999].LongVal);
        Assert.Equal(1, award.Goods.Items[0].Stack);
        Assert.Contains((await Mail(seller, (long)seller.Self!.Uuid)), m => m.Template == 1063);

        await buyer.SendGameAsync(MailService.ClaimMail, new ClaimMailReq { MailUid = { award.Id } });
        Assert.Equal(0, (await Next(buyer, MailService.ClaimMail, ClaimMailRsp.Parser)).Result);
        var claimed = Assert.Single(Items(buyer), i => i.Entry == 1254013);
        Assert.Equal(42, claimed.Attrs![999]);
        Assert.Equal("escrow-string", claimed.StringAttrs![510]);
        Assert.Equal(5, claimed.Enchantments[7].Attr[103]);
        Assert.NotEqual(originalGuid, claimed.Guid); // split-off bag copy gets a new GUID (inferred).
        await buyer.SendGameAsync(MailService.ClaimMail, new ClaimMailReq { MailUid = { award.Id } });
        Assert.Equal(ErrorCodes.MailAlreadyClaimed, (await Next(buyer, MailService.ClaimMail, ClaimMailRsp.Parser)).Result);
        _clock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1));
        await seller.SendGameAsync(TradeService.OwnBooth, new QueryPlayerBoothInfoRequest());
        Assert.Equal(0, (await Next(seller, TradeService.OwnBooth, CQueryPlayerBoothInfoResp.Parser)).Data.TotalCount);
        Assert.Equal(1, (await Next(seller, 32630, TradeCommonNtf.Parser, n => n.ExpireNtf != null)).ExpireNtf.ExpiredCount);
        var expired = Assert.Single(await Mail(seller, (long)seller.Self!.Uuid), m => m.Template == 1067);
        Assert.Equal(1, Assert.Single(expired.Goods.Items).Stack);
        await seller.SendGameAsync(MailService.ClaimMail, new ClaimMailReq { MailUid = { expired.Id } });
        Assert.Equal(0, (await Next(seller, MailService.ClaimMail, ClaimMailRsp.Parser)).Result);
        Assert.Equal(1, Assert.Single(Items(seller), i => i.Entry == 1254013).Stack);
    }

    [ClientDataFact]
    public async Task SpecificTopBuyRefusalsAndListingSurviveRelog()
    {
        var seller = await InWorld("Seller");
        await using var buyer = await InWorld("Buyer");
        await Gm("seller", "!lvl 30"); await Gm("buyer", "!lvl 30");
        await Gm("seller", "!item 1450100 1"); await Gm("seller", "!item 2 50000");
        await Gm("buyer", "!item 1 2000000");
        long guid = Assert.Single(Items(seller), i => i.Entry == 1450100).Guid;

        await Stage(seller, p => p.Items.Single(i => i.Guid == guid).IsLocked = true);
        await seller.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
        { ItemGuid = guid, ItemPrice = 2000000, CurrencyType = 1, Quantity = 1 });
        Assert.Equal(ErrorCodes.ItemLocked, (await Next(seller, TradeService.PutOn, TradePutOnItemResp.Parser)).Result);
        await Stage(seller, p => { var item = p.Items.Single(i => i.Guid == guid); item.IsLocked = false; item.BindType = 1; });
        await seller.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
        { ItemGuid = guid, ItemPrice = 2000000, CurrencyType = 1, Quantity = 1 });
        Assert.Equal(ErrorCodes.TradeBound, (await Next(seller, TradeService.PutOn, TradePutOnItemResp.Parser)).Result);
        await Stage(seller, p => p.Items.Single(i => i.Guid == guid).BindType = 0);

        await seller.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
        { ItemGuid = guid, ItemPrice = 2000000, CurrencyType = 1, Quantity = 1 });
        var listed = await Next(seller, TradeService.PutOn, TradePutOnItemResp.Parser);
        Assert.Equal(0, listed.Result);
        string sku = Assert.Single(listed.BoothInfos).SkuId;

        await buyer.SendGameAsync(TradeService.BuyTop, new TradeBuyItemsReq
        { ItemId = 1450100, SkuId = sku, Price = 1999999, TotalPrice = 1999999, TotalQuantity = 1 });
        Assert.NotEqual(0, (await Next(buyer, TradeService.BuyTop, TradeBuyItemsResp.Parser)).Result);
        await buyer.SendGameAsync(TradeService.PutOff, new TradePutOffItemReq { ItemId = 1450100, SkuId = sku, Quantity = 1 });
        Assert.NotEqual(0, (await Next(buyer, TradeService.PutOff, TradePutOffItemResp.Parser)).Result);

        await seller.DisposeAsync();
        await using (var sellerAgain = await InWorld("Seller", create: false))
        {
            await sellerAgain.SendGameAsync(TradeService.OwnBooth, new QueryPlayerBoothInfoRequest());
            var booth = await Next(sellerAgain, TradeService.OwnBooth, CQueryPlayerBoothInfoResp.Parser);
            Assert.Equal(sku, Assert.Single(booth.Data.DataList).SkuId);
        }
        // The top item starts in publicity for TradeItemHideTime._kHideTimeMin=1800 seconds.
        await buyer.SendGameAsync(TradeService.BuyTop, new TradeBuyItemsReq
        { ItemId = 1450100, SkuId = sku, Price = 2000000, TotalPrice = 2000000, TotalQuantity = 1 });
        Assert.NotEqual(0, (await Next(buyer, TradeService.BuyTop, TradeBuyItemsResp.Parser)).Result);
        _clock.Advance(TimeSpan.FromSeconds(1801));
        await buyer.SendGameAsync(TradeService.BuyTop, new TradeBuyItemsReq
        { ItemId = 1450100, SkuId = sku, Price = 2000000, TotalPrice = 2000000, TotalQuantity = 1 });
        Assert.Equal(0, (await Next(buyer, TradeService.BuyTop, TradeBuyItemsResp.Parser)).Result);
        var delivery = Assert.Single(await Mail(buyer, (long)buyer.Self!.Uuid), m => m.Template == 1064);
        Assert.Equal(1450100, delivery.Goods.Items[0].ItemEntry);
        Assert.DoesNotContain(Items(buyer), i => i.Entry == 1450100);
        await buyer.SendGameAsync(MailService.ClaimMail, new ClaimMailReq { MailUid = { delivery.Id } });
        Assert.Equal(0, (await Next(buyer, MailService.ClaimMail, ClaimMailRsp.Parser)).Result);
        Assert.Contains(Items(buyer), i => i.Entry == 1450100);
    }

    /// <summary>#835: TradeConfig lists 2030550 as pooled stock (_iTradeType 2), but the client buys an appraised piece by its
    /// SKU through 32612 (LC_TradeHelper.IsTopItem). A plain piece keeps the normal route only.</summary>
    [ClientDataTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAnAppraisedPieceOfPooledStockIsBoughtByItsSku(bool appraised)
    {
        await using var seller = await InWorld("Seller");
        await using var buyer = await InWorld("Buyer");
        await Gm("seller", "!lvl 60"); await Gm("buyer", "!lvl 60");
        await Gm("seller", "!item 2030550 1"); await Gm("seller", "!item 2 50000");
        await Gm("buyer", "!item 1 6000");
        long guid = Assert.Single(Items(seller), i => i.Entry == 2030550).Guid;
        await Stage(seller, p =>
        {
            var item = p.Items.Single(i => i.Guid == guid);
            item.BindType = 0;
            item.Attrs = appraised ? new() { [3] = 1, [100] = 1, [101] = 1 } : null; // two rolled entries: a listable appraisal
        });
        await seller.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
        { ItemGuid = guid, ItemPrice = 6000, CurrencyType = 1, Quantity = 1 });
        var listed = await Next(seller, TradeService.PutOn, TradePutOnItemResp.Parser);
        Assert.Equal(0, listed.Result);
        var listing = Assert.Single(listed.BoothInfos);

        await buyer.SendGameAsync(TradeService.BuyTop, new TradeBuyItemsReq
        { ItemId = 2030550, SkuId = listing.SkuId, Price = 6000, TotalPrice = 6000, TotalQuantity = 1 });
        int result = (await Next(buyer, TradeService.BuyTop, TradeBuyItemsResp.Parser)).Result;
        if (appraised)
        {
            Assert.Equal(ErrorCodes.TradePublicity, result);
            _clock.Advance(TimeSpan.FromSeconds(1801));
            await buyer.SendGameAsync(TradeService.BuyTop, new TradeBuyItemsReq
            { ItemId = 2030550, SkuId = listing.SkuId, Price = 6000, TotalPrice = 6000, TotalQuantity = 1 });
            result = (await Next(buyer, TradeService.BuyTop, TradeBuyItemsResp.Parser)).Result;
        }
        var delivered = (await Mail(buyer, (long)buyer.Self!.Uuid)).Where(m => m.Template == 1064).ToArray();
        if (!appraised)
        {
            Assert.Equal(ErrorCodes.TradeRequest, result);
            Assert.Empty(delivered);
            return;
        }
        Assert.Equal(0, result);
        var goods = Assert.Single(Assert.Single(delivered).Goods.Items);
        Assert.Equal(2030550, goods.ItemEntry);
        Assert.Equal(1, goods.ItemInfos[3].LongVal);
    }

    [ClientDataFact]
    public async Task EquipmentAppraisedInTheGameIsBoughtByItsSku()
    {
        await using var seller = await InWorld("Seller");
        await using var buyer = await InWorld("Buyer");
        await Gm("seller", "!lvl 60"); await Gm("buyer", "!lvl 60");
        await Gm("seller", "!quest done 10103020"); // opens appraisal
        // TradeConfig type 2, same EquipConfig entry group as 2030550. Quality 6 always
        // draws two entries (EquipEntryRandom), so listing this roll never depends on a stunt.
        const int entry = 2030560, price = 176000;
        await Gm("seller", $"!item {entry} 1"); await Gm("seller", "!item 2 50000");
        await Gm("buyer", $"!item 1 {price * 2}");
        long guid = Items(seller).Single(i => i.Entry == entry).Guid;
        await seller.SendGameAsync(AppraisalService.Appraise, new EquipAppraiseReq { ItemGuids = { guid } });
        Assert.Equal(0, (await Next(seller, AppraisalService.Appraise, EquipAppraiseResp.Parser)).Result);
        await seller.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
        { ItemGuid = guid, ItemPrice = price, CurrencyType = 1, Quantity = 1 });
        var listed = await Next(seller, TradeService.PutOn, TradePutOnItemResp.Parser);
        Assert.Equal(0, listed.Result);
        string sku = listed.BoothInfos.Single().SkuId;
        _clock.Advance(TimeSpan.FromSeconds(1801));
        await buyer.SendGameAsync(TradeService.BuyTop, new TradeBuyItemsReq
        { ItemId = entry, SkuId = sku, Price = price, TotalPrice = price, TotalQuantity = 1 });
        Assert.Equal(0, (await Next(buyer, TradeService.BuyTop, TradeBuyItemsResp.Parser)).Result);
    }

    [ClientDataFact]
    public async Task SingleEntryAppraisalWithoutAStuntStaysWithTheSeller()
    {
        await using var seller = await InWorld("Seller");
        await Gm("seller", "!lvl 60");
        await Gm("seller", "!item 2030550 1");
        await Gm("seller", "!item 2 50000");
        long guid = Assert.Single(Items(seller), i => i.Entry == 2030550).Guid;
        await Stage(seller, p =>
        {
            var item = p.Items.Single(i => i.Guid == guid);
            item.BindType = 0;
            item.Attrs = new() { [3] = 1, [100] = 1, [140] = 10 };
        });
        var before = Items(seller).Single(i => i.Guid == guid);
        await seller.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
        { ItemGuid = guid, ItemPrice = 6000, CurrencyType = 1, Quantity = 1 });
        var refused = await Next(seller, TradeService.PutOn, TradePutOnItemResp.Parser);
        Assert.Equal(ErrorCodes.TradeAppraised, refused.Result);
        Assert.Empty(refused.BoothInfos);
        Assert.True(InvItem.SamePersistedValue(before, Items(seller).Single(i => i.Guid == guid)));
    }

    /// <summary>Plain and appraised copies share the entry's SPU: a pool purchase at the same price must leave the older appraised
    /// listing alone, and the appraised one is then sold through 32612.</summary>
    [ClientDataFact]
    public async Task APoolPurchaseNeverTakesTheAppraisedCopy()
    {
        await using var seller = await InWorld("Seller");
        await using var buyer = await InWorld("Buyer");
        await Gm("seller", "!lvl 60"); await Gm("buyer", "!lvl 60");
        await Gm("seller", "!item 2030550 2"); await Gm("seller", "!item 2 50000");
        await Gm("buyer", "!item 1 12000");
        long[] guids = [.. Items(seller).Where(i => i.Entry == 2030550).Select(i => i.Guid)];
        Assert.Equal(2, guids.Length);
        await Stage(seller, p =>
        {
            foreach (var item in p.Items.Where(i => i.Entry == 2030550)) item.BindType = 0;
            p.Items.Single(i => i.Guid == guids[0]).Attrs = new() { [3] = 1, [100] = 1, [101] = 1 };
            p.Items.Single(i => i.Guid == guids[1]).Attrs = null;
        });
        var skus = new List<string>();
        foreach (long guid in guids) // the appraised copy is older
        {
            await seller.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
            { ItemGuid = guid, ItemPrice = 6000, CurrencyType = 1, Quantity = 1 });
            var listed = await Next(seller, TradeService.PutOn, TradePutOnItemResp.Parser);
            Assert.Equal(0, listed.Result);
            skus.Add(listed.BoothInfos.Select(b => b.SkuId).Single(id => !skus.Contains(id)));
        }
        _clock.Advance(TimeSpan.FromSeconds(1801)); // past publicity: only the pool rule keeps the appraised copy out
        await buyer.SendGameAsync(TradeService.BuyNormal, new TradeBuyNormalItemsReq
        { ItemId = 2030550, SpuId = "spu-2030550", Price = 6000, TotalPrice = 12000, TotalQuantity = 2 });
        Assert.Equal(ErrorCodes.TradeBuyFailed, (await Next(buyer, TradeService.BuyNormal, TradeBuyNormalItemsResp.Parser)).Result);
        await buyer.SendGameAsync(TradeService.BuyNormal, new TradeBuyNormalItemsReq
        { ItemId = 2030550, SpuId = "spu-2030550", Price = 6000, TotalPrice = 6000, TotalQuantity = 1 });
        Assert.Equal(0, (await Next(buyer, TradeService.BuyNormal, TradeBuyNormalItemsResp.Parser)).Result);
        var plain = Assert.Single((await Mail(buyer, (long)buyer.Self!.Uuid)), m => m.Template == 1064).Goods.Items[0];
        Assert.False(plain.ItemInfos.ContainsKey(3) && plain.ItemInfos[3].LongVal == 1);
        await buyer.SendGameAsync(TradeService.BuyTop, new TradeBuyItemsReq
        { ItemId = 2030550, SkuId = skus[0], Price = 6000, TotalPrice = 6000, TotalQuantity = 1 });
        Assert.Equal(0, (await Next(buyer, TradeService.BuyTop, TradeBuyItemsResp.Parser)).Result);
        await buyer.SendGameAsync(TradeService.BuyTop, new TradeBuyItemsReq
        { ItemId = 2030550, SkuId = skus[0], Price = 6000, TotalPrice = 6000, TotalQuantity = 1 });
        Assert.Equal(ErrorCodes.TradeBuyFailed, (await Next(buyer, TradeService.BuyTop, TradeBuyItemsResp.Parser)).Result); // sold
    }

    /// <summary>A listing past its publicity whose preorders a limited maintenance pass has not settled yet is not sold directly:
    /// its preorder is paid from it.</summary>
    [ClientDataFact]
    public async Task AListingWithUnsettledPreordersIsNotSoldDirectly()
    {
        await using var seller = await InWorld("Seller");
        await using var first = await InWorld("First");
        await using var second = await InWorld("Second");
        foreach (string name in new[] { "seller", "first", "second" }) await Gm(name, "!lvl 30");
        await Gm("seller", "!item 1450100 1"); await Gm("seller", "!item 2 50000");
        await Gm("first", "!item 1 2000000"); await Gm("second", "!item 1 2000000");
        long guid = Assert.Single(Items(seller), i => i.Entry == 1450100).Guid;
        await seller.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
        { ItemGuid = guid, ItemPrice = 2000000, CurrencyType = 1, Quantity = 1 });
        var listing = Assert.Single((await Next(seller, TradeService.PutOn, TradePutOnItemResp.Parser)).BoothInfos);
        await first.SendGameAsync(TradeService.Preorder, new CPreTradeTopRequest
        { SkuId = listing.SkuId, SpuId = listing.SpuId, ItemId = 1450100, Price = 2000000, TotalPrice = 2000000, TotalQuantity = 1 });
        Assert.Equal(0, (await Next(first, TradeService.Preorder, CPreTradeTopResponse.Parser)).Result);

        // A maintenance pass settles at most 256 listings, earliest first: these matured before the real one. There are enough
        // of them that a pass of the one-second stall timer in between does not reach it.
        const int Early = 1024;
        long nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds(), sellerId = (long)seller.Self!.Uuid;
        var loop = _app.Services.GetRequiredService<GameLoop>();
        var market = _app.Services.GetRequiredService<MarketStore>();
        await loop.InvokeAsync(async () => Assert.Equal(0, await market.RunMaintenanceAsync(tx =>
        {
            tx.Economy.Source(new(EconomyAssetKind.Item, 1254013), Early, EconomyReason.GmGrant);
            for (int i = 0; i < Early; i++)
                tx.Put("trade_listing", $"early-{i}", new TradeService.Listing
                {
                    Sku = $"early-{i}", Spu = "spu-1254013", SellerId = sellerId, Entry = 1254013, Currency = 1, UnitPrice = 600,
                    Quantity = 1, SaleTimeMs = nowMs, PublicUntilMs = nowMs + 1000, ExpiresAtMs = nowMs + 3_600_000_000,
                    Item = new InvItem { Entry = 1254013, Stack = 1, Pack = 1 },
                });
            return 0;
        })));
        _clock.Advance(TimeSpan.FromSeconds(1801));
        await second.SendGameAsync(TradeService.BuyTop, new TradeBuyItemsReq
        { ItemId = 1450100, SkuId = listing.SkuId, Price = 2000000, TotalPrice = 2000000, TotalQuantity = 1 });
        Assert.Equal(ErrorCodes.TradePublicity, (await Next(second, TradeService.BuyTop, TradeBuyItemsResp.Parser)).Result);
        int result;
        do // every trade message runs a maintenance pass; the listing is refused until its preorder is settled
        {
            await second.SendGameAsync(TradeService.BuyTop, new TradeBuyItemsReq
            { ItemId = 1450100, SkuId = listing.SkuId, Price = 2000000, TotalPrice = 2000000, TotalQuantity = 1 });
            result = (await Next(second, TradeService.BuyTop, TradeBuyItemsResp.Parser)).Result;
        } while (result == ErrorCodes.TradePublicity);
        Assert.Equal(ErrorCodes.TradeBuyFailed, result);
        Assert.Equal(1450100, Assert.Single(await Mail(first, (long)first.Self!.Uuid), m => m.Template == 1064).Goods.Items[0].ItemEntry);
    }

    [ClientDataFact]
    public async Task PublicityPreordersSettleOnceInReservationOrderAndRefundLoser()
    {
        await using var seller = await InWorld("Seller");
        await using var first = await InWorld("First");
        await using var second = await InWorld("Second");
        await using var locked = await InWorld("Locked");
        foreach (string name in new[] { "seller", "first", "second" }) await Gm(name, "!lvl 30");
        await Gm("seller", "!item 1450100 1"); await Gm("seller", "!item 2 50000");
        await Gm("first", "!item 1 2000000"); await Gm("second", "!item 1 2000000");
        long guid = Assert.Single(Items(seller), i => i.Entry == 1450100).Guid;
        await seller.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
        { ItemGuid = guid, ItemPrice = 2000000, CurrencyType = 1, Quantity = 1 });
        var listed = await Next(seller, TradeService.PutOn, TradePutOnItemResp.Parser);
        Assert.Equal(0, listed.Result);
        var listing = Assert.Single(listed.BoothInfos);
        await Gm("locked", "!item 1 2000000");
        await locked.SendGameAsync(TradeService.Preorder, new CPreTradeTopRequest
        {
            SkuId = listing.SkuId, SpuId = listing.SpuId, ItemId = 1450100,
            Price = 2000000, TotalPrice = 2000000, TotalQuantity = 1,
        });
        Assert.Equal(ErrorCodes.FunctionLocked,
            (await Next(locked, TradeService.Preorder, CPreTradeTopResponse.Parser)).Result);
        Assert.Empty(await Mail(locked, (long)locked.Self!.Uuid));
        await Gm("locked", "!lvl 30");
        await locked.SendGameAsync(TradeService.Preorder, new CPreTradeTopRequest
        {
            SkuId = listing.SkuId, SpuId = listing.SpuId, ItemId = 1450100,
            Price = 2000000, TotalPrice = 2000000, TotalQuantity = 1,
        });
        Assert.Equal(0, (await Next(locked, TradeService.Preorder, CPreTradeTopResponse.Parser)).Result);
        await locked.SendGameAsync(TradeService.QueryPreorders, new CPreTradeTopQueryRequest { PageNo = 1, PageSize = 10 });
        var cancelId = Assert.Single((await Next(locked, TradeService.QueryPreorders,
            CPreTradeTopQueryResponse.Parser)).Data.PreTradeOrder).PreTradeId;
        await locked.SendGameAsync(TradeService.RefundPreorder, new CRefundPreTradeTopRequest
        { PreTradeOrderIds = { cancelId } });
        Assert.Equal(0, (await Next(locked, TradeService.RefundPreorder, CRefundPreTradeTopResponse.Parser)).Errno);
        await locked.SendGameAsync(TradeService.QueryPreorders, new CPreTradeTopQueryRequest { PageNo = 1, PageSize = 10 });
        Assert.Equal(0, (await Next(locked, TradeService.QueryPreorders, CPreTradeTopQueryResponse.Parser)).Data.TotalCount);
        Assert.Equal(2000000, Assert.Single(Assert.Single(await Mail(locked, (long)locked.Self!.Uuid),
            m => m.Template == 1065).Goods.Items).Stack);

        foreach (var bot in new[] { first, second })
        {
            await bot.SendGameAsync(TradeService.Preorder, new CPreTradeTopRequest
            {
                SkuId = listing.SkuId, SpuId = listing.SpuId, ItemId = 1450100,
                Price = 2000000, TotalPrice = 2000000, TotalQuantity = 1,
            });
            Assert.Equal(0, (await Next(bot, TradeService.Preorder, CPreTradeTopResponse.Parser)).Result);
            Assert.Empty(await Mail(bot, (long)bot.Self!.Uuid));
            // 32622: "You have joined the Lineup... In ${1} seconds" counts down to the end of publicity.
            var lineup = await Next(bot, TradeService.InQueue, skuQueueNtf.Parser);
            Assert.Equal((1450100, 2000000, 1, listing.SkuId), (lineup.ItemId, lineup.Price, lineup.Quantity, lineup.SkuId));
            Assert.InRange(lineup.SaleTime - _clock.GetUtcNow().ToUnixTimeSeconds(), 1, 1801); // _kHideTimeMin 1800 s, rounded up
        }
        Assert.Single(locked.Inbox.Snapshot(), e => e.IsGame(TradeService.InQueue)); // the refused attempt joined nothing
        await first.SendGameAsync(TradeService.QueryPreorders, new CPreTradeTopQueryRequest { PageNo = 1, PageSize = 10 });
        var before = await Next(first, TradeService.QueryPreorders, CPreTradeTopQueryResponse.Parser);
        Assert.Equal(PreTradeStatusEnums.Init, Assert.Single(before.Data.PreTradeOrder).Status);
        string firstOrderId = Assert.Single(before.Data.PreTradeOrder).PreTradeId;
        Assert.InRange(Assert.Single(before.Data.PreTradeOrder).SaleBeginTime - _clock.GetUtcNow().ToUnixTimeSeconds(), 1, 1800); // Unix seconds
        await first.SendGameAsync(TradeService.RefundPreorder, new CRefundPreTradeTopRequest
        { PreTradeOrderIds = { firstOrderId, firstOrderId } });
        Assert.NotEqual(0, (await Next(first, TradeService.RefundPreorder, CRefundPreTradeTopResponse.Parser)).Errno);
        Assert.Empty(await Mail(first, (long)first.Self!.Uuid));

        _clock.Advance(TimeSpan.FromSeconds(1801));
        await seller.SendGameAsync(TradeService.OwnBooth, new QueryPlayerBoothInfoRequest());
        Assert.Equal(0, (await Next(seller, TradeService.OwnBooth, CQueryPlayerBoothInfoResp.Parser)).Data.TotalCount);
        var winner = Assert.Single(await Mail(first, (long)first.Self!.Uuid), m => m.Template == 1064);
        Assert.Equal(1450100, Assert.Single(winner.Goods.Items).ItemEntry);
        var refund = Assert.Single(await Mail(second, (long)second.Self!.Uuid), m => m.Template == 1065);
        Assert.Equal(2000000, Assert.Single(refund.Goods.Items).Stack);
        await second.SendGameAsync(TradeService.QueryPreorders, new CPreTradeTopQueryRequest { PageNo = 1, PageSize = 10 });
        var after = await Next(second, TradeService.QueryPreorders, CPreTradeTopQueryResponse.Parser);
        var lost = Assert.Single(after.Data.PreTradeOrder);
        Assert.Equal(PreTradeStatusEnums.NotSelected, lost.Status);
        await second.SendGameAsync(TradeService.RefundPreorder, new CRefundPreTradeTopRequest
        { PreTradeOrderIds = { lost.PreTradeId } });
        Assert.NotEqual(0, (await Next(second, TradeService.RefundPreorder, CRefundPreTradeTopResponse.Parser)).Errno);
        await second.SendGameAsync(TradeService.RefundPreorder, new CRefundPreTradeTopRequest
        { IsReward = true, PreTradeOrderIds = { lost.PreTradeId } });
        Assert.Equal(0, (await Next(second, TradeService.RefundPreorder, CRefundPreTradeTopResponse.Parser)).Errno);
        await second.SendGameAsync(TradeService.QueryPreorders, new CPreTradeTopQueryRequest { PageNo = 1, PageSize = 10 });
        Assert.Equal(0, (await Next(second, TradeService.QueryPreorders, CPreTradeTopQueryResponse.Parser)).Data.TotalCount);
        Assert.Single(await Mail(second, (long)second.Self!.Uuid), m => m.Template == 1065);
    }

    [ClientDataFact]
    public async Task TwoBuyersCannotConsumeTheSameEscrow()
    {
        await using var seller = await InWorld("Seller");
        await using var first = await InWorld("First");
        await using var second = await InWorld("Second");
        foreach (string name in new[] { "seller", "first", "second" }) await Gm(name, "!lvl 30");
        await Gm("seller", "!item 1254013 1"); await Gm("seller", "!item 2 700");
        long guid = Assert.Single(Items(seller), i => i.Entry == 1254013).Guid;
        await seller.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
        { ItemGuid = guid, ItemPrice = 600, CurrencyType = 1, Quantity = 1 });
        var listed = await Next(seller, TradeService.PutOn, TradePutOnItemResp.Parser);
        Assert.Equal(0, listed.Result);
        string spu = Assert.Single(listed.BoothInfos).SpuId;
        var request = new TradeBuyNormalItemsReq
        { ItemId = 1254013, SpuId = spu, Price = 600, TotalPrice = 600, TotalQuantity = 1 };
        await Task.WhenAll(first.SendGameAsync(TradeService.BuyNormal, request),
            second.SendGameAsync(TradeService.BuyNormal, request));
        var outcomes = await Task.WhenAll(
            Next(first, TradeService.BuyNormal, TradeBuyNormalItemsResp.Parser),
            Next(second, TradeService.BuyNormal, TradeBuyNormalItemsResp.Parser));
        Assert.Single(outcomes, r => r.Result == 0);
        Assert.Single(outcomes, r => r.Result != 0);
        Assert.Equal(1, (await Mail(first, (long)first.Self!.Uuid)).Count(m => m.Template == 1064)
            + (await Mail(second, (long)second.Self!.Uuid)).Count(m => m.Template == 1064));
        await seller.SendGameAsync(TradeService.OwnBooth, new QueryPlayerBoothInfoRequest());
        Assert.Equal(0, (await Next(seller, TradeService.OwnBooth, CQueryPlayerBoothInfoResp.Parser)).Data.TotalCount);
    }


    /// <summary>
    /// A deleted seller's expired listing refused the whole expiry pass (its return mail cannot be admitted), so every
    /// other seller's expired listing stayed up (live, 9 Dec 2026). The deleted seller's listing is now left untouched for
    /// a panel restore, and the others are returned.
    /// </summary>
    [ClientDataFact]
    public async Task ADeletedSellersListingDoesNotHoldBackOtherSellersExpiry()
    {
        await using var kept = await InWorld("Kept");
        var gone = await InWorld("Gone");
        long goneId = (long)gone.Self!.Uuid;
        foreach (var (name, bot) in new[] { ("kept", kept), ("gone", gone) })
        {
            await Gm(name, "!lvl 30"); await Gm(name, "!item 1254013 1"); await Gm(name, "!item 2 700");
            long guid = Assert.Single(Items(bot), i => i.Entry == 1254013).Guid;
            await bot.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
            { ItemGuid = guid, ItemPrice = 600, CurrencyType = 1, Quantity = 1 });
            Assert.Equal(0, (await Next(bot, TradeService.PutOn, TradePutOnItemResp.Parser)).Result);
        }
        var session = _app.Services.GetRequiredService<SessionRegistry>().All().Single(s => s.Role?.Id == goneId);
        var handover = _app.Services.GetRequiredService<Ro3Emu.Server.Game.Ownership.RoleHandover>();
        var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handover.PhaseForTest = (phase, leaving) =>
        {
            if (phase == "Detached" && ReferenceEquals(leaving, session)) detached.TrySetResult();
        };
        try
        {
            await gone.DisposeAsync();
            await detached.Task.WaitAsync(Wait);
        }
        finally { handover.PhaseForTest = null; }
        using (var http = new HttpClient())
        using (var response = await http.PostAsync($"{_http}/ro3emu/account/delete-role", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["identity"] = "gone", ["credential"] = "pw", ["role"] = "Gone" })))
        {
            using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(0, json.RootElement.GetProperty("code").GetInt32());
        }

        _clock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1));
        var trade = _app.Services.GetRequiredService<TradeService>();
        await _app.Services.GetRequiredService<GameLoop>().InvokeAsync(() => trade.TickMaintenanceAsync());

        var returned = Assert.Single(await Mail(kept, (long)kept.Self!.Uuid), m => m.Template == 1067);
        Assert.Equal(1254013, Assert.Single(returned.Goods.Items).ItemEntry);
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_dataDir, "ro3emu.db")};Mode=ReadOnly");
        db.Open();
        using var count = db.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM trade_listing WHERE seller_id=$id";
        count.Parameters.AddWithValue("$id", goneId);
        Assert.Equal(1L, (long)count.ExecuteScalar()!); // kept for a restore, not mailed to a deleted role
    }

    private sealed class MutableClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public async Task MaintenanceRunsOnlyAfterAMarketCommitOrWhenAListingIsDue()
    {
        // Stage G: every trade message and the 1 s stall maintenance ran a full market transaction here.
        var trade = _app.Services.GetRequiredService<TradeService>();
        var market = _app.Services.GetRequiredService<MarketStore>();
        var loop = _app.Services.GetRequiredService<GameLoop>();
        await loop.InvokeAsync(() => trade.TickMaintenanceAsync());
        long passes = trade.MaintenancePasses;
        await loop.InvokeAsync(() => trade.TickMaintenanceAsync());
        await loop.InvokeAsync(() => trade.TickMaintenanceAsync());
        Assert.Equal(passes, trade.MaintenancePasses); // nothing committed, nothing due
        await loop.InvokeAsync(() => { market.CommittedForTest(); return Task.CompletedTask; });
        await loop.InvokeAsync(() => trade.TickMaintenanceAsync());
        Assert.Equal(passes + 1, trade.MaintenancePasses); // a market commit since the last pass
    }

    /// <summary>LC_TradeHelper.CheckCanTransactionByItem took an appraised totem only when it was rare (PublicParam.TotemIfGem
    /// [[8,0],[6,1],[4,2]] counts skills and talent skills). The Genesis client (2026-12) also takes one whose item has a
    /// TradeConfig row (IsAppraisedDivineTotem), and only such a totem can be traded at all, so rare or not it is listed.</summary>
    [ClientDataTheory]
    [InlineData(1, 1, false)]
    [InlineData(4, 1, false)]
    [InlineData(4, 2, true)]
    [InlineData(8, 0, true)]
    public async Task AnAppraisedTotemIsListedRareOrNot(int skills, int talents, bool rare)
    {
        await using var seller = await InWorld("Seller");
        await Gm("seller", "!lvl 60");
        await Gm("seller", "!item 17500101 1"); await Gm("seller", "!item 2 50000");
        long guid = Assert.Single(Items(seller), i => i.Entry == 17500101).Guid;
        int[] talent = [10051001, 10051002], plain = [10052014, 10052015, 10052017, 10052018, 10052019, 10052020, 10052022, 10052023];
        int[] rolled = [.. talent.Take(talents), .. plain.Take(skills - talents)];
        await Stage(seller, p =>
        {
            var item = p.Items.Single(i => i.Guid == guid);
            item.BindType = 0;
            item.Attrs = new() { [3] = 1 };
            for (int i = 0; i < rolled.Length; i++) item.Attrs[240 + i] = rolled[i];
        });
        await seller.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
        { ItemGuid = guid, ItemPrice = 5000, CurrencyType = 1, Quantity = 1 });
        var listed = await Next(seller, TradeService.PutOn, TradePutOnItemResp.Parser);
        Assert.True(skills >= talents && rare == (talents >= 2 || skills >= 8)); // the cases cover both sides of TotemIfGem
        Assert.Equal(0, listed.Result);
        Assert.Equal(0, Assert.Single(listed.BoothInfos).PublicityTime); // the Showing pages have no totem tab
    }

    /// <summary>Delisting a reserved listing refunds its preorder and shows it as taken off the shelf, not as a lost draw.</summary>
    [ClientDataFact]
    public async Task DelistingAReservedListingMarksItsPreorderOffline()
    {
        await using var seller = await InWorld("Seller");
        await using var buyer = await InWorld("Buyer");
        await Gm("seller", "!lvl 60"); await Gm("buyer", "!lvl 60");
        await Gm("seller", "!item 1450100 1"); await Gm("seller", "!item 2 50000");
        await Gm("buyer", "!item 1 2000000");
        long guid = Assert.Single(Items(seller), i => i.Entry == 1450100).Guid;
        await Stage(seller, p => p.Items.Single(i => i.Guid == guid).BindType = 0);
        await seller.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
        { ItemGuid = guid, ItemPrice = 2000000, CurrencyType = 1, Quantity = 1 });
        var listing = Assert.Single((await Next(seller, TradeService.PutOn, TradePutOnItemResp.Parser)).BoothInfos);
        await buyer.SendGameAsync(TradeService.Preorder, new CPreTradeTopRequest
        { SkuId = listing.SkuId, SpuId = listing.SpuId, ItemId = 1450100, Price = 2000000, TotalPrice = 2000000, TotalQuantity = 1 });
        Assert.Equal(0, (await Next(buyer, TradeService.Preorder, CPreTradeTopResponse.Parser)).Result);
        await seller.SendGameAsync(TradeService.PutOff, new TradePutOffItemReq { ItemId = 1450100, SkuId = listing.SkuId, Quantity = 1 });
        Assert.Equal(0, (await Next(seller, TradeService.PutOff, TradePutOffItemResp.Parser)).Result);
        await buyer.SendGameAsync(TradeService.QueryPreorders, new CPreTradeTopQueryRequest { PageNo = 1, PageSize = 10 });
        var orders = await Next(buyer, TradeService.QueryPreorders, CPreTradeTopQueryResponse.Parser);
        Assert.Equal(PreTradeStatusEnums.Offline, Assert.Single(orders.Data.PreTradeOrder).Status);
    }

    /// <summary>The Showing card tabs take quality 4-6 cards; pooled (_iTradeType 2) cards are quality 3, so they have no
    /// publicity period to sit in.</summary>
    [ClientDataFact]
    public async Task APooledCardIsOnSaleAtOnce()
    {
        await using var seller = await InWorld("Seller");
        await Gm("seller", "!lvl 60");
        await Gm("seller", "!item 1430100 1"); await Gm("seller", "!item 2 50000");
        long guid = Assert.Single(Items(seller), i => i.Entry == 1430100).Guid;
        await Stage(seller, p =>
        {
            var item = p.Items.Single(i => i.Guid == guid);
            item.BindType = 0;
            item.Attrs = new() { [530] = 1 }; // even were it a Flash card
        });
        await seller.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
        { ItemGuid = guid, ItemPrice = 5000, CurrencyType = 1, Quantity = 1 });
        var listed = await Next(seller, TradeService.PutOn, TradePutOnItemResp.Parser);
        Assert.Equal(0, listed.Result);
        Assert.Equal(0, Assert.Single(listed.BoothInfos).PublicityTime);
    }

    [ClientDataFact]
    public async Task SellerCanDelistUsingBaseSkuIdAndAllInventoryFindsDivineTotems()
    {
        await using var seller = await InWorld("TotemSeller");
        await using var buyer = await InWorld("TotemBuyer");
        await Gm("totemseller", "!lvl 30"); await Gm("totembuyer", "!lvl 30");
        await Gm("totemseller", "!item 17500101 1"); await Gm("totemseller", "!item 2 50000");
        long guid = Assert.Single(Items(seller), i => i.Entry == 17500101).Guid;

        await seller.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
        { ItemGuid = guid, ItemPrice = 5000, CurrencyType = 1, Quantity = 1 });
        var listed = await Next(seller, TradeService.PutOn, TradePutOnItemResp.Parser);
        Assert.Equal(0, listed.Result);
        var booth = Assert.Single(listed.BoothInfos);
        Assert.False(string.IsNullOrEmpty(booth.BaseSkuId));
        Assert.Equal(booth.SkuId, booth.BaseSkuId);

        // Client queries AllInventory with special=0 (None) for Divine Totems even though SpecialTypeOf marks type 7.
        var allReq = new CQueryAllItemInventoryInfoByItemIdRequest();
        allReq.ItemInfo[0] = new TradeSpecialTypeInfo { Itemid = { "17500101" } };
        await buyer.SendGameAsync(TradeService.QueryAllInventory, allReq);
        var allResp = await Next(buyer, TradeService.QueryAllInventory, CAllItemInventoryInfoByItemIdResponse.Parser);
        var info = Assert.Single(allResp.Data.ItemInfo[0].ItemInventoryInfos);
        Assert.Equal(1, info.InventoryQuantity);

        // Client sends CCommodityInfo.base_sku_id as TradePutOffItemReq.skuId when delisting.
        await seller.SendGameAsync(TradeService.PutOff, new TradePutOffItemReq
        { ItemId = 17500101, SkuId = booth.BaseSkuId, Quantity = 1 });
        var delisted = await Next(seller, TradeService.PutOff, TradePutOffItemResp.Parser);
        Assert.Equal(0, delisted.Result);
        Assert.Empty(delisted.BoothInfos);
        Assert.Contains(await Mail(seller, (long)seller.Self!.Uuid), m => m.Template == 1066);
    }

    [ClientDataFact]
    public async Task MaturedAndExpiredListingReturnsOnlyRemainingQuantityAfterPartialPreorder()
    {
        await using var seller = await InWorld("Seller");
        await using var buyer = await InWorld("Buyer");
        await Gm("seller", "!lvl 30"); await Gm("buyer", "!lvl 30");
        await Gm("seller", "!item 1450100 3"); await Gm("seller", "!item 2 50000");
        await Gm("buyer", "!item 1 2000000");
        long sellerId = (long)seller.Self!.Uuid;
        long guid = Assert.Single(Items(seller), i => i.Entry == 1450100).Guid;
        await seller.SendGameAsync(TradeService.PutOn, new TradePutOnItemReq
        { ItemGuid = guid, ItemPrice = 2000000, CurrencyType = 1, Quantity = 1 });
        var listed = await Next(seller, TradeService.PutOn, TradePutOnItemResp.Parser);
        Assert.Equal(0, listed.Result);
        var booth = Assert.Single(listed.BoothInfos);

        // Move the seller's remaining 2 units into the same publicity listing so a single preorder fills it partially.
        var market = _app.Services.GetRequiredService<MarketStore>();
        var loop = _app.Services.GetRequiredService<GameLoop>();
        Assert.Equal(0, await loop.InvokeAsync(() => market.RunMaintenanceAsync(tx =>
        {
            var owner = tx.Role(sellerId);
            var extra = owner.Items.Single(i => i.Entry == 1450100);
            owner.Items.Remove(extra);
            var row = tx.Get<TradeService.Listing>(TradeService.Listings, booth.SkuId)!;
            row.Quantity = 3;
            row.Item.Stack = 3;
            tx.Put(TradeService.Listings, row.Sku, row);
            return 0;
        })));

        await buyer.SendGameAsync(TradeService.Preorder, new CPreTradeTopRequest
        {
            SkuId = booth.SkuId, SpuId = booth.SpuId, ItemId = 1450100,
            Price = 2000000, TotalPrice = 2000000, TotalQuantity = 1,
        });
        Assert.Equal(0, (await Next(buyer, TradeService.Preorder, CPreTradeTopResponse.Parser)).Result);

        // Jump past both publicity maturity (1800 s) and top listing expiration (168 h) so both loops hit the SKU.
        _clock.Advance(TimeSpan.FromDays(8));
        await seller.SendGameAsync(TradeService.OwnBooth, new QueryPlayerBoothInfoRequest());
        Assert.Equal(0, (await Next(seller, TradeService.OwnBooth, CQueryPlayerBoothInfoResp.Parser)).Data.TotalCount);

        var bought = Assert.Single(await Mail(buyer, (long)buyer.Self!.Uuid), m => m.Template == 1064);
        Assert.Equal(1, Assert.Single(bought.Goods.Items).Stack);
        var sellerMail = await Mail(seller, (long)seller.Self!.Uuid);
        Assert.Single(sellerMail, m => m.Template == 1063);
        var returned = Assert.Single(sellerMail, m => m.Template == 1067);
        Assert.Equal(2, Assert.Single(returned.Goods.Items).Stack);
    }
}
