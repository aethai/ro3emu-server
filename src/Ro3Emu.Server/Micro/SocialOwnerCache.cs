using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Ownership;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Ro3Emu.Server.Micro;

/// <summary>Loop-owned detached projections. An offline role has the same owner and revision checks as an attached role.</summary>
public sealed class SocialOwnerCache(AccountStore accounts, OwnerRegistry owners, GameLoop loop)
{
    // The map loops read them as well as the world's (a quest's or an achievement's friend count), each on its own thread
    // with Loops:Threads. A snapshot never changes, and a role's is replaced only under its key.
    private readonly ConcurrentDictionary<long, SocialSnapshot> _social = [];
    private readonly ConcurrentDictionary<long, ProfileSnapshot> _profiles = [];
    private long _socialSnapshotLoads;
    internal long SocialSnapshotLoads => Interlocked.Read(ref _socialSnapshotLoads);

    internal SocialSnapshot? Social(long role)
    {
        AssertLoop();
        return _social.TryGetValue(role, out var value) && Current(value.Vector, RevisionStore.FriendRelation)
            ? value : null;
    }

    internal async Task<IReadOnlyDictionary<long, SocialSnapshot?>> LoadSocialAsync(IEnumerable<long> roles, bool force = false)
    {
        AssertLoop();
        var ids = roles.Distinct().ToArray();
        // Each is judged once: a gift committed on a map's loop outdates a snapshot at any time, and the second look would
        // take an existing role for a missing one. The caller judges again under the keys it changes them with.
        var judged = ids.ToDictionary(id => id, id => force ? null : Social(id));
        if (judged.Values.Any(snapshot => snapshot is null))
        {
            // This staging scope ends before command admission. Take the whole requested reader set
            // together so a cold snapshot cannot observe SQL commit ahead of its owner's Apply.
            using var scope = await owners.EnterAsync("social/snapshot",
                [.. ids.Select(id => ReservationKey.Role(id))]);
            foreach (long id in ids) judged[id] = force ? null : Social(id);
            long[] missing = [.. ids.Where(id => judged[id] is null)];
            if (missing.Length == 0) return judged;
            Interlocked.Increment(ref _socialSnapshotLoads);
            var loaded = await accounts.ReadAsync<Dictionary<long, SocialSnapshot?>>(new SocialSnapshotReadPlan(missing));
            // Publish the complete reader cut only after every owner has passed its lifecycle and revision checks.
            foreach (var snapshot in loaded.Values.OfType<SocialSnapshot>())
            {
                var owner = owners.GetOrRegister(snapshot.Vector);
                if (!Matches(owner, snapshot.Vector, RevisionStore.FriendRelation))
                    throw new OwnerRevisionConflictException();
            }
            foreach (var (id, snapshot) in loaded)
            {
                if (snapshot is null) _social.TryRemove(id, out _);
                else _social[id] = snapshot;
                judged[id] = snapshot;
            }
        }
        return judged;
    }

    internal ProfileSnapshot? Profile(long role)
    {
        AssertLoop();
        return _profiles.TryGetValue(role, out var value) && Current(value.Vector,
            RevisionStore.Identity, RevisionStore.Progress, "wardrobe", "guild_info", "personal", "personal_upvote", "popularity",
            "social_outfit", RevisionStore.GuildMembership)
            ? value : null;
    }

    internal async Task<IReadOnlyDictionary<long, ProfileSnapshot?>> LoadProfilesAsync(IEnumerable<long> roles,
        IReadOnlyDictionary<long, GuildStamp> currentGuilds)
        => await TryProfilesAsync(roles, currentGuilds) ?? throw new OwnerRevisionConflictException();

    /// <summary>
    /// These roles' profiles from the current cached ones and one read of the rest. Needs no owner held: the read is kept
    /// only when every row matches its owner's committed revisions, and null means one did not (a commit in flight).
    /// </summary>
    internal async Task<IReadOnlyDictionary<long, ProfileSnapshot?>?> TryProfilesAsync(IEnumerable<long> roles,
        IReadOnlyDictionary<long, GuildStamp> currentGuilds)
    {
        AssertLoop();
        var ids = roles.Distinct().ToArray();
        // Each profile is judged once: a map loop may commit a role at any time (Loops:Threads), and a second look would then
        // answer an existing role as unknown.
        var profiles = ids.ToDictionary(id => id, id => Profile(id) is { } cached && cached.GuildStamp == currentGuilds[id] ? cached : null);
        var missing = ids.Where(id => profiles[id] is null).ToArray();
        if (missing.Length != 0)
        {
            var loaded = await accounts.ReadAsync<Dictionary<long, ProfileSnapshot?>>(new ProfileSnapshotReadPlan(missing));
            foreach (var snapshot in loaded.Values.OfType<ProfileSnapshot>())
            {
                var owner = owners.GetOrRegister(snapshot.Vector);
                if (!Matches(owner, snapshot.Vector, RevisionStore.Identity, RevisionStore.Progress,
                    "wardrobe", "guild_info", "personal", "personal_upvote", "popularity", "social_outfit", RevisionStore.GuildMembership))
                    return null;
            }
            foreach (var (id, snapshot) in loaded)
            {
                if (snapshot is null) _profiles.TryRemove(id, out _);
                else _profiles[id] = snapshot;
                profiles[id] = snapshot;
            }
        }
        return profiles;
    }

    internal Task<Dictionary<long, GuildStamp>> GuildStampsAsync(IEnumerable<long> roles)
    {
        AssertLoop();
        return accounts.ReadAsync<Dictionary<long, GuildStamp>>(new GuildStampReadPlan(roles));
    }

    internal Task<SocialRelationRows> TombstoneRowsAsync(long role)
    {
        AssertLoop();
        return accounts.ReadAsync<SocialRelationRows>(new TombstoneSocialReadPlan(role));
    }

    /// <summary>Publish exact post-write rows returned by the writer transaction with committed owner revisions.</summary>
    internal void ApplyRelation(IReadOnlyDictionary<long, SocialSnapshot?> participants, byte[] receipt)
    {
        AssertLoop();
        var rows = JsonSerializer.Deserialize<Dictionary<long, SocialRelationRows>>(receipt)
            ?? throw new InvalidOperationException("Friend receipt has no relation rows.");
        var updated = new Dictionary<long, SocialSnapshot>();
        foreach (var (id, value) in rows)
        {
            var before = participants[id] ?? throw new InvalidOperationException("Friend receipt lost a participant.");
            updated[id] = before with
            {
                Vector = before.Vector.WithRevision(RevisionStore.FriendRelation,
                    owners.Get(id).Revisions[RevisionStore.FriendRelation]),
                Friends = value.Friends,
                Applicants = value.Applicants,
                Blacklist = value.Blacklist,
                BlacklistedBy = value.BlacklistedBy,
                Intimacy = value.Intimacy,
            };
        }
        foreach (var (id, value) in updated) _social[id] = value;
    }

    private bool Current(RoleRevisionVector vector, params string[] parts) =>
        owners.Cached(vector.RoleId) is { } owner && Matches(owner, vector, parts);

    private static bool Matches(RoleOwner owner, RoleRevisionVector vector, params string[] parts) =>
        owner.State is not (RoleOwnerState.Deleted or RoleOwnerState.Deleting or RoleOwnerState.RecoveryRequired) &&
        owner.LifecycleEpoch == vector.Epoch && !vector.Deleted &&
        parts.All(part => owner.Revisions.TryGetValue(part, out long revision) && revision == vector.Revision(part));

    private void AssertLoop()
    {
        if (!loop.IsOnLoop) throw new InvalidOperationException("Social cache belongs to the game loop.");
    }
}
