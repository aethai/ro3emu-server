using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

public sealed partial class BuffService
{
    /// <summary>A cooked food's BuffConfig _kLogicData [childGroup, childId, min, max] (groups 9823-9849 in the data)
    /// names a hidden child whose _kChangeAttri gives the stat with a zero placeholder (Chili Beast Steak 982601 →
    /// 985301, buff_def 1053). Draw once from the inclusive tooltip range (inferred distribution). The amount is
    /// carried on the visible food rather than as the hidden child buff (inferred), so refresh, expiry and the offline
    /// snapshot own the same stat and its lifetime.</summary>
    private (long Attr, double Value)? CookedFoodAttribute(BuffConfig parent)
    {
        if (parent.LogicData is not [var group, var childId, var min, var max]
            || min <= 0 || max < min || max >= int.MaxValue
            || BuffConfig.Get(_data, childId) is not { } child || child.BuffId != group || child.ShowIcon != 0
            || child.Time != parent.Time || child.Offline != parent.Offline
            || child.ChangeAttri is not [[var stat, 0]] || stat <= 0) return null;
        return (stat, Random.Shared.NextInt64(min, max + 1));
    }
}
