using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Server.Game;

public sealed partial class GenreService
{
    // A role's whole-role key already excludes every other reservation of its genre state (its seeker list rides on it).
    private static ReservationKey[] Keys(long role, long other, bool codes) =>
        [.. new[] { ReservationKey.Role(role) }
            .Concat(other > 0 ? [ReservationKey.Role(other)] : [])
            .Concat(codes ? [ReservationKey.Entity("genre-codes", "registry")] : []).Distinct()];

    /// <summary>13b: acquire the seeker, responder/donor snapshot and code index together. No gate callback
    /// may carry a detached whole-blob snapshot across another owner's reservation.</summary>
    internal Task RunOwnedAsync(GameSession session, Func<Task> command, long other = 0, bool codes = false)
    {
        if (session.Owners is not { } owners) return command();
        return OnWorldIfSharedAsync(session, other, codes, async () =>
        {
            OwnerNotices? notices = null;
            try
            {
                using var scope = await owners.EnterAsync("genre/command", Keys(session.Role!.Id, other, codes));
                PinParticipants(session, other, scope.Context);
                notices = NoticesOnWorld(scope.Context);
                try { await command(); }
                finally { notices?.Dispose(); }
            }
            // After the keys are released, and also when the command threw after its commit.
            finally { if (notices != null) await notices.FlushAsync(); }
        });
    }

    /// <summary>
    /// A command on the role's own genre stays on its loop. One that reaches another role or the code registry is the
    /// world's (stage E1.5, Q167): it runs on the world's loop, the roles' reservations and rows counted as remote, and
    /// its sends go out on each session's loop after the keys are released. Under an inherited scope it runs in place.
    /// </summary>
    private Task OnWorldIfSharedAsync(GameSession session, long other, bool codes, Func<Task> work)
    {
        var loop = character.Loop;
        if (!codes && (other <= 0 || other == session.Role?.Id) || session.Owners?.Current is { RuntimeOnly: false }
            || loop.Shards is not { } shards) return work();
        return loop.OnWorldAsync(() => shards.RunWorldFamilyAsync(work));
    }

    /// <summary>On the world's loop the command's sends are deferred to each session's loop (<see cref="OwnerNotices"/>),
    /// flushed by the caller once the keys are released; elsewhere (or nested in a scope with notices) none.</summary>
    private OwnerNotices? NoticesOnWorld(OwnerContext context) =>
        character.Loop.Shards is { Current: LoopShards.World } && context.Notices == null ? new OwnerNotices(context) : null;

    private void PinParticipants(GameSession session, long other, OwnerContext context)
    {
        context.AssertRole(session.Role!.Id);
        context.AssertRequest();
        if (session.Owner is { } owner) { context.Pin(owner); context.BindPresentation(session); }
        if (other <= 0 || other == session.Role.Id || roles.Get(other) == null) return;
        context.Pin(session.Owners!.Get(other));
        if (Online(other) is { Attachment: not null } target) context.BindPresentation(target);
    }

    internal Task RespondCodeRequestAsync(GameSession session, GenreResponseCodeReq request)
    {
        if (session.Owners is not { } owners) return RespondCodeAsync(session, request);
        return OnWorldIfSharedAsync(session, 0, codes: true, () => RespondCodeOwnedAsync(session, owners, request));
    }

    private async Task RespondCodeOwnedAsync(GameSession session, OwnerRegistry owners, GenreResponseCodeReq request)
    {
        while (true)
        {
            OwnerNotices? notices = null;
            try
            {
                long other = roles.FindGenreCode(request.Code, Now()) ?? 0;
                using var scope = await owners.EnterAsync("genre/code-response", Keys(session.Role!.Id, other, codes: true));
                // A different role may have acquired/replaced the code while the complete set was waiting.
                // Dispose and restage; never expand a held set to the newly discovered role.
                if ((roles.FindGenreCode(request.Code, Now()) ?? 0) != other) continue;
                PinParticipants(session, other, scope.Context);
                notices = NoticesOnWorld(scope.Context);
                try { await RespondCodeAsync(session, request); }
                finally { notices?.Dispose(); }
                return;
            }
            finally { if (notices != null) await notices.FlushAsync(); }
        }
    }

    private async Task SaveGenreAsync(GameSession session, DBGenre next)
    {
        var bytes = next.ToByteArray();
        if (roles.BlobUnchanged(session.Role!.Id, "genre", bytes)) { session.Profile.Genre = next; return; } // a login's normalization
        var tx = roles.NewTransaction();
        tx.RoleBlob(session.Role.Id, "genre", bytes);
        await roles.CommitAsync(tx, "cd13b/genre-state", _ => session.Profile.Genre = next);
    }

    internal Task MyRecommendationsAsync(GameSession session) => session.SendGameAsync(MyRecs,
        new GenreGetAllMyRecommendResp { MyRecommend = session.Profile.Genre!.MyRecommend?.Clone() ?? new() });

    internal async Task QueryRecommendationsAsync(GameSession session)
    {
        await session.SendGameAsync(QueryRecs, new GenreQueryAllOtherRecommendResp());
        await SyncAsync(session);
    }
}
