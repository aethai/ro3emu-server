using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

public sealed partial class RealmOfGodsService(DungeonService dungeons, AccountStore accounts, AwardService awards)
{
    private const uint ClaimFirstPass = DungeonService.ClaimFirstPass;

    private GameData _data => dungeons.GameData;
    private DungeonCatalog _catalog => dungeons.Catalog;
    private CharacterService _character => dungeons.Character;
    private SeasonService _seasons => dungeons.Seasons;
    private SessionRegistry _sessions => dungeons.Sessions;
    private GameLoop _loop => dungeons.Loop;
    private TimeProvider _clock => dungeons.Clock;
    private ILogger _log => dungeons.Log;
    private AccountStore _accounts => accounts;
    private AwardService _awards => awards;
    private ServerOptions _options => dungeons.Options;

    private static Attempt? Active(GameSession s) => DungeonService.Active(s);
    private int Slot(Attempt a, long role) => dungeons.Slot(a, role);
    private Task BeginFightAsync(Attempt a) => dungeons.BeginFightAsync(a);
    private static string RecordKey(DungeonCatalog.Plan plan) => DungeonService.RecordKey(plan);
    private Task SaveAsync(GameSession s, DungeonService.State state) => dungeons.SaveAsync(s, state);
    private DungeonService.State CurrentState(DungeonService.State previous) => dungeons.CurrentState(previous);
    private bool Meets(GameSession s, System.Text.Json.JsonElement row) => dungeons.Meets(s, row);
    private Task SyncAsync(GameSession s) => dungeons.SyncAsync(s);
}
