namespace Ro3Emu.Server.Game;

/// <summary>Raising <see cref="CharacterService.StateChanged"/> for a session.</summary>
public static class CharacterStateChanged
{
    /// <summary>
    /// Runs <see cref="CharacterService.StateChanged"/>'s handlers (or <paramref name="handlers"/>, in hook order) for the
    /// session, on its loop (stage E1.5): their state is the session's (refresh marks, deadlines, probes, syncs), and a
    /// change can be committed on another loop (a world service's settlement). Raised there, they run where the session
    /// is once the role is still the one that changed.
    /// </summary>
    public static void PublishStateChanged(this CharacterService character, GameSession session,
        IEnumerable<Action<GameSession>>? handlers = null)
    {
        var loop = character.Loop;
        if (loop.OffOwnerLoop(session))
        {
            Action<GameSession>[] run = handlers == null ? [.. character.StateChanged.Handlers] : [.. handlers];
            long? role = session.Role?.Id;
            loop.PostRuntimeOn(session, () =>
            {
                if (session.Role?.Id == role) foreach (var handler in run) handler(session);
                return Task.CompletedTask;
            }, "state changed");
            return;
        }
        if (handlers == null) foreach (var handler in character.StateChanged.Handlers) handler(session);
        else foreach (var handler in handlers) handler(session);
    }

    /// <summary>The handlers of <see cref="CharacterService.StateChanged"/> in <paramref name="only"/>, in hook order (a
    /// quiet kill's).</summary>
    internal static IEnumerable<Action<GameSession>> StateChangedOnly(this CharacterService character,
        HashSet<Action<GameSession>>? only) =>
        character.StateChanged.Handlers.Where(handler => only?.Contains(handler) == true);
}
