namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #252: what kind of host this server is, for request paths that would otherwise ask a session runner. A review-only host
/// (<c>ReviewOnly:Enabled</c>, GitHub #184) has no session runner, so its runner client goes to a placeholder address and every
/// call retries for seconds before failing. Registered once by the composition; absent (tests that build services by hand) means a
/// full host.
/// </summary>
public sealed record ServerHostMode(bool ReviewOnly)
{
    public static ServerHostMode Full { get; } = new(false);
}
