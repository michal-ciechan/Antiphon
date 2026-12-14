using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Security;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Middleware;

/// <summary>
/// With sign-in on (<c>Review:Auth:Mode</c> GitHub or Oidc), every <c>/api</c> and <c>/hubs</c> request needs a
/// session, apart from the sign-in routes, <c>/api/version</c>, the BYOA guide index and guides (GitHub #113), and the
/// credential-scoped context pack and assignment handlers. A valid BYOA key counts as a session. A repository cookie admits only explicitly scoped routes. Instance-wide
/// cookies also admit the fleet API. Unsigned requests answer 401 with
/// <c>error: sign_in_required</c>, which the UI turns into a sign-in redirect. The UI's own files stay
/// public: they carry no data. <c>/health</c> and <c>/hangfire</c> (operator credential) are outside
/// <c>/api</c>. With sign-in off, nothing changes.
/// </summary>
public sealed class ReviewSignInGateMiddleware(RequestDelegate next, IOptionsMonitor<ReviewSettings> settings)
{
    public const string ErrorCode = "sign_in_required";

    // GitHub #113: the BYOA guides carry no data, so an agent can read them before it has a key.
    private static readonly PathString[] OpenPaths = [ReviewAuthEndpoints.Prefix, "/api/version", "/api/byoa/guides"];

    private static readonly PathString ByoaIndex = "/api/byoa";

    public async Task InvokeAsync(HttpContext context)
    {
        if (settings.CurrentValue.Auth.SignInRequired && NeedsSignIn(context.Request.Path))
        {
            // GitHub #113: a BYOA key (ByoaKeyMiddleware has already refused a bad one) stands in for the session, with the
            // repository claims its owner had when the key was made.
            if (context.User.Identity is { IsAuthenticated: true, AuthenticationType: ReviewViewer.AuthScheme or ByoaAuth.Scheme })
            {
                if (!context.User.HasClaim(ReviewViewer.AllReposClaim, "true")
                    && context.GetEndpoint()?.Metadata.GetMetadata<RepositoryReviewEndpoint>() is null)
                    throw new MaskedNotFoundException("Resource", context.Request.Path);
            }
            else if (!HasDelegationCredential(context) && !HasReportCredential(context))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = ErrorCode,
                    title = "Sign in to Antiphon",
                    signInUrl = ReviewAuthEndpoints.Prefix + "/login",
                });
                return;
            }
        }

        await next(context);
    }

    private static bool HasDelegationCredential(HttpContext context)
    {
        var metadata = context.GetEndpoint()?.Metadata;
        return (metadata?.GetMetadata<ReviewerTaskPackEndpoint>() is not null
                || metadata?.GetMetadata<CurrentTaskAssignmentEndpoint>() is not null)
            && context.Request.Headers[AgentTaskEndpoints.TokenHeader].FirstOrDefault() is { Length: 64 } token
            && token.All(char.IsAsciiHexDigit);
    }

    /// <summary>
    /// GitHub #239: scripts (the nightly runner, the deploy commands) report test runs and deployments with the operator token, and
    /// GitHub's deployment webhook signs its body (the handler checks the signature and answers 404 without a secret).
    /// </summary>
    private static bool HasReportCredential(HttpContext context)
    {
        var metadata = context.GetEndpoint()?.Metadata;
        if (metadata?.GetMetadata<SignedWebhookEndpoint>() is not null)
            return true;
        return metadata?.GetMetadata<OperatorReportEndpoint>() is not null
            && context.RequestServices.GetService<IOptions<PhoneHomeRunnerSettings>>() is { } runner
            && OperatorCredential.HeaderMatches(context, runner.Value);
    }

    public static bool NeedsSignIn(PathString path) =>
        (path.StartsWithSegments("/api") || path.StartsWithSegments("/hubs")) && !OpenPaths.Any(p => path.StartsWithSegments(p))
        && !path.Equals(ByoaIndex, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A route that enforces repository grants or returns no repository data.</summary>
internal sealed class RepositoryReviewEndpoint;

/// <summary>The handler authorizes the token and returns only its own task assignment.</summary>
internal sealed class CurrentTaskAssignmentEndpoint;

/// <summary>GitHub #239: a report route a script may call with the operator token instead of a session.</summary>
internal sealed class OperatorReportEndpoint;

/// <summary>GitHub #239: a webhook route whose handler verifies the sender's signature itself.</summary>
internal sealed class SignedWebhookEndpoint;
