using Google.Protobuf;
using Romsg;

namespace Ro3Emu.Server.Game;

public sealed partial class SessionSeasonState
{
    // 5050 stores six copies of every node. The bytes are authoritative until the first reader
    // needs a mutable plan. Task and achievement checks can use the small projection below.
    private object? _talent;

    public DBSeasonTalent? SeasonTalent
    {
        get
        {
            while (true)
            {
                var current = Volatile.Read(ref _talent);
                if (current is not LockedPlans locked) return current as DBSeasonTalent;
                var decoded = DBSeasonTalent.Parser.ParseFrom(locked.Bytes);
                if (ReferenceEquals(Interlocked.CompareExchange(ref _talent, decoded, locked), locked)) return decoded;
            }
        }
        set => Volatile.Write(ref _talent, value);
    }

    internal sealed record LockedPlans(ByteString Bytes, (long Id, long Level)[] Active, long[] Purchased)
    {
        internal long TaskLevels => Active.Sum(n => n.Level);
        internal long AchievementLevels(long oath) => Active.Sum(n => n.Id == oath ? 0 : Math.Max(0, n.Level));
    }

    // A stats memo compares identity. It must not unpack a plan just to get its cache key.
    internal object? TalentIdentity => Volatile.Read(ref _talent);
    internal LockedPlans? Locked => TalentIdentity as LockedPlans;
    internal bool UnspentSnapshot => Locked is { Purchased.Length: 0 };

    internal void CompactUnusedTalents(SyncedViews? sent = null)
    {
        if (TalentEffectsEnabled || TalentIdentity is not DBSeasonTalent state || state.BattleOathLevel != 0
            || state.TalentNodes.Count == 0 || !state.Plan.TryGetValue(state.CurPlanId, out var active)) return;

        var paid = new HashSet<long>();
        foreach (var plan in state.Plan.Values)
            foreach (var (id, node) in plan.TalentNodes)
                if (node.CurrentLevel > 0) paid.Add(id);
        var bytes = state.ToByteString();
        // Keep a purchased plan live unless the complete, locked view was already published.
        if ((paid.Count > 0 || state.TalentNodes.Values.Any(n => n.CurrentLevel != 0))
            && sent?.SamePacked(SeasonTalentService.TalentSync, bytes) != true) return;
        var levels = active.TalentNodes.Where(n => n.Value.CurrentLevel != 0)
            .Select(n => (n.Key, n.Value.CurrentLevel)).ToArray();
        Interlocked.CompareExchange(ref _talent, new LockedPlans(bytes, levels, [.. paid]), state);
    }
}
