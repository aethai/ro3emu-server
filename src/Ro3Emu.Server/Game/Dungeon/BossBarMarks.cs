using Romsg;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Two marks of a boss's bar, custom data of the boss (Lua_CustomDataDefine) that UI_Sys_Dungeon_TopInfo_HPWidgetCtrl and
/// UI_Sys_GVE_MonsterWidgetCtrl read:
/// <list type="bullet">
/// <item>Battle_IsInLockHp 4002: while it is not 0 the bar shows its lock (m_kRIMG_Lock, the Wild animator's Custom3).</item>
/// <item>Dungeon_BossWild_ListLong 73 [mark, ms]: mark 1 counts down to ms (Unix time) under word 44109
/// (_refreshBerserkMark, _onCountdownTimer, the Rage animation in the last minute); any other mark is the berserk bar
/// (m_kRIMG_Violent, word 44110).</item>
/// </list>
/// The boss keeps the marks it has, for those who see it later; its viewers get each change.
/// </summary>
internal sealed class BossBarMarks(MonsterUnit boss)
{
    internal const int LockHpData = 4002, BossWildData = 73;
    internal const long BerserkCountdownMark = 1, BerserkMark = 2;

    private bool _shownLock;
    private long _shownWild;

    /// <summary>When the berserk bar comes, on the loop's clock; 0 while no countdown runs.</summary>
    public long BerserkAtMs { get; private set; }
    private long _berserkWallMs;

    public void StartCountdown(long nowMs, DateTimeOffset wallNow, TimeSpan left) =>
        (BerserkAtMs, _berserkWallMs) = (nowMs + (long)left.TotalMilliseconds, wallNow.Add(left).ToUnixTimeMilliseconds());

    public void StopCountdown() => (BerserkAtMs, _berserkWallMs) = (0, 0);

    /// <summary>Sends what changed: the lock as given, the countdown or the berserk bar by the loop's clock.</summary>
    public async Task SyncAsync(World world, long nowMs, bool locked)
    {
        long wild = BerserkAtMs == 0 ? 0 : nowMs < BerserkAtMs ? BerserkCountdownMark : BerserkMark;
        if (locked != _shownLock)
        {
            _shownLock = locked;
            await SendAsync(world, Long(LockHpData, locked ? 1 : 0), locked);
        }
        if (wild != _shownWild)
        {
            _shownWild = wild;
            var data = new CustomData
            {
                Id = BossWildData,
                CustomParam = new CustomParam { Tp = CustomParam.Types.ParamType.ListLong, ListLongParam = { wild, _berserkWallMs } },
            };
            await SendAsync(world, data, wild != 0);
        }
    }

    private static CustomData Long(long id, long value) =>
        new() { Id = id, CustomParam = new CustomParam { Tp = CustomParam.Types.ParamType.Long, LongParam = value } };

    private async Task SendAsync(World world, CustomData value, bool keep)
    {
        boss.CustomData.RemoveAll(c => c.Id == value.Id);
        if (keep) boss.CustomData.Add(value);
        await world.ToUnitViewersAsync(boss, WorldCoreService.CustomChange, new CustomDataChange { EntityId = boss.Uid, CustomDatas = { value } });
    }
}
