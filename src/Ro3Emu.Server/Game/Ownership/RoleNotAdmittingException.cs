namespace Ro3Emu.Server.Game.Ownership;

/// <summary>
/// The role a work was for is going out (its owner quiesces for a logout or handover) or changed under it: the work is
/// refused before changing anything. Detached work that ends this way was cancelled, not failed.
/// </summary>
public sealed class RoleNotAdmittingException : OperationCanceledException
{
    public RoleNotAdmittingException() : base("The role is not admitting new mutations.") { }
    public RoleNotAdmittingException(string message) : base(message) { }
    public RoleNotAdmittingException(string message, Exception innerException) : base(message, innerException) { }
}
