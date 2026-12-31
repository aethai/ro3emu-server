using Google.Protobuf;
using Romsg;

namespace Ro3Emu.Server.Game;

public sealed partial class SessionSeasonState
{
    // The full 5050 includes every configured node six times (five plans and the global view).
    // Until the feature opens an untouched role only needs its bytes. The first actual reader gets
    // one mutable, session-owned message. Replacing the role also discards an unexpanded snapshot.
    private object? _talent;

    public DBSeasonTalent? SeasonTalent
    {
        get
        {
            while (true)
            {
                var current = Volatile.Read(ref _talent);
                if (current is not ByteString bytes) return current as DBSeasonTalent;
                var decoded = DBSeasonTalent.Parser.ParseFrom(bytes);
                if (ReferenceEquals(Interlocked.CompareExchange(ref _talent, decoded, bytes), bytes)) return decoded;
            }
        }
        set => Volatile.Write(ref _talent, value);
    }

    // A stats memo compares identity. It must not unpack a plan just to get its cache key.
    internal object? TalentIdentity => _talent;
    internal bool UnspentSnapshot => _talent is ByteString;

    internal void CompactUnusedTalents()
    {
        if (TalentEffectsEnabled || _talent is not DBSeasonTalent state || state.BattleOathLevel != 0
            || state.TalentNodes.Count == 0 || !state.Plan.ContainsKey(state.CurPlanId)) return;
        foreach (var node in state.TalentNodes.Values)
            if (node.CurrentLevel != 0) return;
        foreach (var plan in state.Plan.Values)
            foreach (var node in plan.TalentNodes.Values)
                if (node.CurrentLevel != 0) return;
        Interlocked.CompareExchange(ref _talent, state.ToByteString(), state);
    }
}
