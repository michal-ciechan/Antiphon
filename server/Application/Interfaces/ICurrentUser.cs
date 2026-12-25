namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// The person a request acts for. Since GitHub #235 this is resolved for the whole API (not only review routes) from GitHub
/// sign-in, a BYOA key, the trusted-proxy header or <c>Review:DefaultViewerLogin</c>; with none of those it is the seeded
/// admin (the bootstrap/break-glass account). <see cref="UserName"/> is the person's code-host login.
/// </summary>
public interface ICurrentUser
{
    Guid UserId { get; }
    string UserName { get; }
    string IpAddress { get; }

    /// <summary>GitHub #235: sees fleet operations (the Fleet group in Needs me).</summary>
    bool IsOperator => false;
}
