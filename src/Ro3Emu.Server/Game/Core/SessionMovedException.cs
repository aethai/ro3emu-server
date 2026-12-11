namespace Ro3Emu.Server.Game;

/// <summary>
/// A session's following runtime work (<see cref="GameLoop.TrackRuntimeDetachedFollowing"/>) reached the session's
/// character gate after the session moved to another loop: the work starts over there (stage E1.4, the Moving step).
/// </summary>
public sealed class SessionMovedException : OperationCanceledException
{
    public SessionMovedException() : base("The session moved to another loop while its work waited at its gate.") { }
    public SessionMovedException(string message) : base(message) { }
    public SessionMovedException(string message, Exception innerException) : base(message, innerException) { }
}
