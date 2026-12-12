using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Infrastructure.Review;

public sealed class OidcSignInClient : IOidcSignIn, IDisposable
{
    public const int MaxClaimLength = 183;
    public static readonly TimeSpan HttpTimeout = TimeSpan.Zero;
    public static readonly TimeSpan MinimumRefreshInterval = TimeSpan.Zero;
    public static readonly TimeSpan AutomaticRefreshInterval = TimeSpan.Zero;

    public OidcSignInClient(ReviewAuthSettings auth, string? secret, string? publicBaseUrl, ReviewIdentityMapper mapper,
        TimeProvider? time = null, HttpMessageHandler? handler = null)
    {
        handler?.Dispose();
    }

    public Task<OidcAuthorizeResult> BuildAuthorizeAsync(string requestOrigin, string localReturnPath, CancellationToken ct) =>
        Task.FromResult(new OidcAuthorizeResult(null, null, "not-implemented"));

    public Task<OidcSignInResult> CompleteAsync(OidcSignInAttempt attempt, string requestOrigin,
        string? code, string? state, string? error, CancellationToken ct) =>
        Task.FromResult(new OidcSignInResult(false, "not-implemented"));

    public void Dispose() { }
}
