using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed class LifeItemPublicationTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ro3emu-life-publish-" + Guid.NewGuid().ToString("N"));
    private WebApplication _app = null!;
    private string _http = "";

    public async Task InitializeAsync()
    {
        var (h, m, g) = TestPorts.FreePorts();
        _app = ServerHost.Create([], o =>
        {
            o.DataDir = _dir;
            o.GameDataDir = Path.Combine(ClientData.RepoRoot, "data");
            o.HttpPort = h;
            o.MicroGatePort = m;
            o.GameGatePort = g;
        });
        await _app.StartAsync();
        _http = $"http://127.0.0.1:{h}";
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [ClientDataFact]
    public async Task FirstSpecializedExchangeHookSeesCommittedLifeAndCooldown()
    {
        await using var bot = new BotClient(_http, File.ReadAllText(Path.Combine(_dir, "gate_rsa_public.pem")));
        await bot.LoginAsync("alice", "pw");
        await bot.EnterGateAsync();
        long role = (await bot.CreateRoleAsync("Alice")).RoleBaseInfo.Id;
        await bot.EnterWorldAsync(role);
        await Gm("!lvl 34");
        await Gm("!item 1001801 1");

        await _app.Services.GetRequiredService<GameLoop>().InvokeAsync(async () =>
        {
            var session = _app.Services.GetRequiredService<SessionRegistry>().All().Single(s => s.Account == "alice");
            long guid = session.Items.Single(i => i.Entry == 1001801).Guid;
            var character = _app.Services.GetRequiredService<CharacterService>();
            int calls = 0;
            void Observe(GameSession changed)
            {
                if (!ReferenceEquals(changed, session)) return;
                calls++;
                if (calls != 1) return;
                Assert.Equal(1, session.Season.LifeJob!.MagicFoodTimes[1001801]);
                long cooldown = session.Combat.ItemCds[1001801];
                Assert.True(cooldown > 0);
                Assert.Equal(cooldown, session.Profile.BagState.Info.ItemCds!.Data[1001801]);
            }
            // On the loop of the session's map, as the client's request is: the hooks run there in place (stage E1).
            using (character.StateChanged.Subscribe(Observe))
                await _app.Services.GetRequiredService<GameLoop>().OnSessionAsync(session,
                    s => character.UseItemAsync(s, new ItemUseReq { ItemGuid = guid, ItemCount = 1 }));
            Assert.True(calls >= 2);
        });
    }

    private async Task Gm(string line)
    {
        using var client = new HttpClient();
        using var response = await client.PostAsync($"{_http}/ro3emu/gm?account=alice", Operator.Command(line));
        response.EnsureSuccessStatusCode();
    }
}
