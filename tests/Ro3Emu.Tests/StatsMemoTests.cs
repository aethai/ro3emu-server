using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using Romsg;

namespace Ro3Emu.Tests;

/// <summary>
/// The memoized stat sheet (CharacterStatsService.Memo): a combat path reuses the build across work items while its
/// inputs are unchanged, and rebuilds when a worn item, a skill, a buff or its age says so. Every test host also checks each
/// reuse against a fresh build (Testing:VerifyStatsCache), so these cover when the memo is used, not its values.
/// </summary>
public sealed class StatsMemoTests : IAsyncLifetime
{
    private readonly FakeTimeProvider _clock = TestServer.CreateFakeClock();
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartSyntheticAsync(clock: _clock);

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private CharacterService Character => _server.Service<CharacterService>();
    private CharacterStatsService StatsService => _server.Service<CharacterStatsService>();

    /// <summary>One combat work item: opts in and reads the sheet, as a cast or a hit does. Returns the builds it made.</summary>
    private long HotRead(GameSession s, Action? before = null)
    {
        before?.Invoke();
        long builds = StatsService.Builds;
        Character.ReuseStatsInThisWork(s);
        Character.Stats(s);
        return StatsService.Builds - builds;
    }

    private async Task<GameSession> PlayerAsync()
    {
        var bot = await _server.InWorldAsync("Memo");
        var s = _server.Session(bot);
        await _server.OnLoopAsync(() => Assert.Equal(1, HotRead(s))); // the first hot read builds
        return s;
    }

    [Theory]
    [InlineData("[]", true, 0)]
    [InlineData("[[4,1]]", true, 0)]
    [InlineData("[[]]", false, 0)]
    [InlineData("[[9,1,1]]", false, 0)]
    [InlineData("[[1,2000,10000,0]]", false, 1)]
    [InlineData("[[7,2000,101,10000]]", false, 1)]
    [InlineData("[[1,2001,0,999999],[1,2000,0,1]]", false, 1)]
    public async Task AutomaticSwingChecksItsCostsWithAtMostOneSheet(string tuples, bool accepted, int expectedReads)
    {
        var s = await PlayerAsync();
        var combat = _server.Service<CombatService>();
        using var skill = JsonDocument.Parse("{\"_kCost\":" + tuples + "}");
        await _server.OnLoopAsync(async () =>
        {
            Character.ReuseStatsInThisWork(s);
            int reads = 0;
            using var observer = Character.DynamicProperties.Subscribe(player =>
            {
                if (ReferenceEquals(s, player)) reads++;
                return [];
            });
            var hp = s.CurrentHp;
            var sp = s.CurrentSp;
            Assert.Equal(accepted, await combat.AdmitAutomaticCostAsync(s, skill.RootElement, new CastSkillReq(), 1));
            Assert.Equal(expectedReads, reads);
            Assert.Equal(hp, s.CurrentHp);
            Assert.Equal(sp, s.CurrentSp);
        });
    }

    [Fact]
    public async Task BuffRefreshSendsEachCurrentOrRemovedPropertyOnceInOrder()
    {
        var bot = await _server.InWorldAsync("Memo");
        var s = _server.Session(bot);
        const int removed = 91001, earlier = 91002;
        var current = await _server.OnLoopAsync(async () =>
        {
            s.EntityProperties = [.. s.EntityProperties, (removed, 35, 35)];
            s.Profile.SentPropertyIds.Clear();
            s.Profile.SentPropertyIds.Add(earlier);
            await Character.RefreshBuffStatsAsync(s);
            return s.EntityProperties.Select(p => (int)p.Id).ToArray();
        });
        var change = await TestServer.NextAsync(bot, CharacterService.OnePropertyChange, OnePropertyChange.Parser,
            m => m.Property.Propertys.Any(p => p.PropertyId == removed));
        var properties = change.Property.Propertys;
        Assert.Equal(current.Append(removed).Append(earlier).Order(), properties.Select(p => p.PropertyId));
        Assert.All(properties.Where(p => p.PropertyId is removed or earlier), p =>
        {
            Assert.Equal(0, p.Data);
            Assert.Equal(0, p.BaseData);
            Assert.Equal(0, p.Vd64);
        });
    }

    [Fact]
    public async Task AHotPathReusesTheSheetInLaterWorkItems()
    {
        var s = await PlayerAsync();
        await _server.OnLoopAsync(() => Assert.Equal(0, HotRead(s)));
        await _server.OnLoopAsync(() => Assert.Equal(0, HotRead(s, () => s.CurrentHp = 1))); // HP is applied, not built
        await _server.OnLoopAsync(() =>
        {
            long builds = StatsService.Builds;
            Character.Stats(s); // a path that did not opt in builds fresh
            Assert.Equal(1, StatsService.Builds - builds);
        });
    }

    [Fact]
    public async Task AWornItemChangeOrASkillLevelEndsTheMemoAndBagLootDoesNot()
    {
        var s = await PlayerAsync();
        var loot = new InvItem { Guid = 9_100_001, Entry = 1000000, Stack = 1, Pack = 1 };   // a bag consumable
        var worn = new InvItem { Guid = 9_100_002, Entry = 2010121, Stack = 1, Pack = 2, Grid = 1 }; // worn gear
        await _server.OnLoopAsync(() => Assert.Equal(0, HotRead(s, () => s.Items.Add(loot))));
        await _server.OnLoopAsync(() => Assert.Equal(0, HotRead(s, () => loot.Stack++)));
        await _server.OnLoopAsync(() => Assert.Equal(1, HotRead(s, () => s.Items.Add(worn))));
        // A commit replaces the item's attribute map (CharacterService.CopyItem); the list and its count stay.
        await _server.OnLoopAsync(() => Assert.Equal(1, HotRead(s, () => worn.Attrs = new(worn.Attrs ?? []))));
        await _server.OnLoopAsync(() => Assert.Equal(1, HotRead(s, () => worn.Grid = 0))); // taken off
        await _server.OnLoopAsync(() => s.Items.Remove(worn));
        // Skill levels are copied into the same dictionary (SkillService.CopySkills).
        await _server.OnLoopAsync(() => Assert.Equal(1, HotRead(s, () => s.Progress!.Skills[999_999] = 1)));
        await _server.OnLoopAsync(() => Assert.Equal(0, HotRead(s)));
    }

    [Fact]
    public async Task ABuffReachingItsExpiryEndsTheMemoBeforeItIsRemoved()
    {
        var s = await PlayerAsync();
        await _server.OnLoopAsync(() =>
        {
            var buff = new ActiveBuff(1, 0, s.NowMs + 200, 200, [], 0);
            Assert.Equal(1, HotRead(s, () => s.Buffs.Add(buff))); // a new buff: a new list
            Assert.Equal(0, HotRead(s));
            // The same work item, so BuffService cannot remove it meanwhile: only its expiry ends the memo.
            _clock.Advance(TimeSpan.FromMilliseconds(200));
            Assert.Equal(1, HotRead(s));
            Assert.Contains(buff, s.Buffs);
            s.Buffs.Remove(buff);
        });
    }

    [Fact]
    public async Task TheMemoLastsThreeSeconds()
    {
        var s = await PlayerAsync();
        await _server.OnLoopAsync(() =>
        {
            _clock.Advance(TimeSpan.FromMilliseconds(3000));
            Assert.Equal(0, HotRead(s));
            _clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.Equal(1, HotRead(s));
        });
    }

    [Fact]
    public async Task LoginPlanUsesOnlyTheUnchangedSheetFromThisWorkAndDoesNotEnableGeneralReuse()
    {
        var s = await PlayerAsync();
        await _server.OnLoopAsync(() =>
        {
            Character.Refresh(s);
            long builds = StatsService.Builds;
            Character.LoginPlanStats(s);
            Assert.Equal(builds, StatsService.Builds);
            Character.Stats(s);
            Assert.Equal(builds + 1, StatsService.Builds);
            s.StatsMemoBypass++;
            try { Character.LoginPlanStats(s); }
            finally { s.StatsMemoBypass--; }
            Assert.Equal(builds + 2, StatsService.Builds);
            s.Progress!.Stats[0]++;
            try { Character.LoginPlanStats(s); }
            finally { s.Progress.Stats[0]--; }
            Assert.Equal(builds + 3, StatsService.Builds);
        });
        await _server.OnLoopAsync(() =>
        {
            long builds = StatsService.Builds;
            Character.LoginPlanStats(s);
            Assert.Equal(builds + 1, StatsService.Builds);
        });
    }

    [Fact]
    public async Task ARefreshBuildsAndKeepsItsSheetAndAProjectionNeverServesTheMemo()
    {
        var s = await PlayerAsync();
        await _server.OnLoopAsync(() =>
        {
            long builds = StatsService.Builds;
            Character.Refresh(s); // not a combat path, but a sheet built from the inputs now: the next hot read takes it
            Assert.Equal(1, StatsService.Builds - builds);
            Assert.Equal(0, HotRead(s));
            s.StatsMemoBypass++;
            try { Assert.Equal(1, HotRead(s)); }
            finally { s.StatsMemoBypass--; }
            Assert.Equal(0, HotRead(s)); // the projection neither read nor replaced the role's own sheet
        });
    }

    /// <summary>The base layer (gear, cards, echoes, the base providers): a buff change rebuilds the sheet but keeps the
    /// layer, a hot read after it too; any other refresh, an item change and an explicit drop rebuild it.</summary>
    [Fact]
    public async Task ABuffChangeKeepsTheBaseLayerAndOtherChangesRebuildIt()
    {
        var s = await PlayerAsync();
        Task<long> Rebuilt(Func<Task> step) => _server.OnLoopAsync(async () =>
        {
            long before = StatsService.BaseBuilds;
            await step();
            return StatsService.BaseBuilds - before;
        });
        var buff = new ActiveBuff(1, 0, long.MaxValue, 0, [(13L, 50d)], 0);
        Assert.Equal(0, await Rebuilt(async () =>
        {
            s.Buffs.Add(buff);
            await Character.RefreshBuffStatsAsync(s); // a new sheet, the same layer
            Assert.Equal(1, HotRead(s, () => s.Buffs.Remove(buff))); // the sheet again, still the layer
        }));
        Assert.Equal(1, await Rebuilt(() => Character.RefreshStatsAsync(s))); // any other refresh
        var worn = new InvItem { Guid = 9_100_003, Entry = 2010121, Stack = 1, Pack = 2, Grid = 1 };
        Assert.Equal(1, await Rebuilt(() => { HotRead(s, () => s.Items.Add(worn)); return Task.CompletedTask; }));
        Assert.Equal(0, await Rebuilt(() => { HotRead(s, () => s.CurrentHp = 1); return Task.CompletedTask; }));
        Assert.Equal(1, await Rebuilt(() => { HotRead(s, () => { s.Buffs.Add(buff); s.DropStatsMemo(); }); return Task.CompletedTask; }));
        await _server.OnLoopAsync(() => { s.Buffs.Remove(buff); s.Items.Remove(worn); });
    }

    /// <summary>Contributions are added in the order they always were, a kept base layer's too: a volatile provider's 1 before
    /// a base provider's 0.57 and 0.43 is 1.9999999999999998 (base value 1, value 2); the base first would make it 2.</summary>
    [Fact]
    public async Task ABaseLayerKeepsTheOrderOfTheSums()
    {
        const int Unknown = 99_999; // no AttributeConfig row: published as its own floor (base) and rounding (value)
        var s = await PlayerAsync();
        using var first = Character.SubscribeVolatileAttributes(x => ReferenceEquals(x, s) ? [(Unknown, 1d)] : []);
        using var then = Character.ExtraAttributes.Subscribe(x => ReferenceEquals(x, s) ? [(Unknown, 0.57), (Unknown, 0.43)] : []);
        await _server.OnLoopAsync(() =>
        {
            s.DropStatsMemo(); // new providers, as their owners drop the memo when they change
            Character.ReuseStatsInThisWork(s);
            var built = Character.Stats(s); // the layer is built
            Assert.Equal((1L, 2L), (built.Base[Unknown], built[Unknown]));
            s.Buffs.Add(new ActiveBuff(3, 0, long.MaxValue, 0, [], 0));
            long reuses = StatsService.BaseReuses;
            var again = Character.Stats(s); // a new sheet on the kept layer
            Assert.Equal(reuses + 1, StatsService.BaseReuses);
            Assert.Equal((1L, 2L), (again.Base[Unknown], again[Unknown]));
            s.Buffs.Clear();
        });
    }

    /// <summary>A sheet built on a kept base layer lasts only as long as that layer: three seconds from the layer's build.</summary>
    [Fact]
    public async Task ASheetOnAKeptLayerExpiresWithTheLayer()
    {
        var s = await PlayerAsync(); // sheet and layer built now
        await _server.OnLoopAsync(async () =>
        {
            _clock.Advance(TimeSpan.FromMilliseconds(2999));
            var buff = new ActiveBuff(4, 0, long.MaxValue, 0, [(13L, 1d)], 0);
            s.Buffs.Add(buff);
            await Character.RefreshBuffStatsAsync(s); // a new sheet on the 2999 ms old layer
            _clock.Advance(TimeSpan.FromMilliseconds(500));
            Assert.Equal(1, HotRead(s)); // past the layer's three seconds: built again
            s.Buffs.Remove(buff);
        });
    }

    /// <summary>The same volatile provider subscribed twice stays volatile until both subscriptions are disposed.</summary>
    [Fact]
    public void AVolatileProviderSubscribedTwiceStaysVolatileUntilBothEnd()
    {
        Func<GameSession, IEnumerable<(long, double)>> provider = _ => [];
        var first = Character.SubscribeVolatileAttributes(provider);
        using (Character.SubscribeVolatileAttributes(provider))
        {
            first.Dispose();
            Assert.True(Character.VolatileAttributeProviders.ContainsKey(provider));
        }
        Assert.False(Character.VolatileAttributeProviders.ContainsKey(provider));
    }
}
