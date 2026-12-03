using System.Diagnostics;
using Antiphon.Server.Api.Byoa;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Microsoft.AspNetCore.Authentication;
using Serilog.Context;

namespace Antiphon.Server.Api.Middleware;

/// <summary>
/// GitHub #113: the BYOA key gate. A request without <c>X-Antiphon-Api-Key</c> passes untouched. A request with one
/// must carry a valid key (else 401, never a fall back to the default viewer), its route must be open to keys and need a
/// scope the key holds (<see cref="ByoaRouteScopes"/>; else 403, fail closed), and the key must be under its per-minute
/// limit (else 429 with <c>Retry-After</c>). The request then runs as the key's owner, and every outcome (allowed,
/// scope_denied, rate_limited) is recorded against the key with its status code and, for a review run's routes, the run.
/// Runs after authentication and before <see cref="ReviewSignInGateMiddleware"/>, which admits the key's principal.
/// </summary>
public sealed class ByoaKeyMiddleware(RequestDelegate next, ILogger<ByoaKeyMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context, ByoaKeyRateLimiter limiter, IServiceScopeFactory scopes, TimeProvider time)
    {
        if (!context.Request.Headers.ContainsKey(ByoaAuth.HeaderName))
        {
            await next(context);
            return;
        }

        var auth = await context.AuthenticateAsync(ByoaAuth.Scheme);
        if (!auth.Succeeded || auth.Principal is null || context.Items[ByoaRequest.KeyItem] is not ByoaKeyIdentity key)
        {
            var code = context.Items[ByoaRequest.FailureCodeItem] as string ?? ByoaKeyService.FailureInvalid;
            throw new UnauthorizedException(auth.Failure?.Message ?? "The BYOA key was not accepted.", code);
        }

        context.User = auth.Principal;
        var method = context.Request.Method;
        var path = context.Request.Path.Value ?? "/";
        var decision = ByoaRouteScopes.Resolve(method, path);
        var started = Stopwatch.GetTimestamp();

        if (!decision.Allows(key.Scopes))
        {
            await RecordAsync(scopes, time, key, method, path, 403, decision.Scope, ByoaKeyService.OutcomeScopeDenied, started);
            var reason = decision.Reason
                         ?? $"{method} {path} needs the BYOA scope {decision.Scope}; the key '{key.Name}' holds {ByoaRequest.Describe(key.Scopes)}.";
            throw new ForbiddenException(reason, decision.Denied || !decision.Mapped ? "byoa_route_not_allowed" : "byoa_scope_required");
        }

        var (allowed, retryAfter) = limiter.TryAcquire(key.Id, key.RateLimitPerMinute);
        if (!allowed)
        {
            await RecordAsync(scopes, time, key, method, path, 429, decision.Scope, ByoaKeyService.OutcomeRateLimited, started);
            throw new TooManyRequestsException(
                $"The BYOA key '{key.Name}' is over its limit of {key.RateLimitPerMinute} requests a minute.", "byoa_rate_limited", retryAfter);
        }

        var status = 500;
        using (LogContext.PushProperty("ByoaKeyId", key.Id))
        using (LogContext.PushProperty("ByoaKeyName", key.Name))
        using (LogContext.PushProperty("ByoaKeyOwner", key.OwnerLogin))
        {
            try
            {
                await next(context);
                status = context.Response.StatusCode;
            }
            catch (HttpException http)
            {
                status = http.StatusCode;
                throw;
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                status = 499;
                throw;
            }
            finally
            {
                await RecordAsync(scopes, time, key, method, path, status, decision.Scope, ByoaKeyService.OutcomeAllowed, started);
            }
        }
    }

    private async Task RecordAsync(
        IServiceScopeFactory scopes, TimeProvider time, ByoaKeyIdentity key, string method, string path, int status, string? scope,
        string outcome, long started)
    {
        try
        {
            // Its own scope: the endpoint's DbContext may hold unsaved changes from a failed request.
            await using var scopeHandle = scopes.CreateAsyncScope();
            var service = scopeHandle.ServiceProvider.GetRequiredService<ByoaKeyService>();
            await service.RecordRequestAsync(new ByoaKeyRequestRecord(
                key.Id,
                key.OwnerLogin,
                method,
                path,
                status,
                scope,
                outcome,
                ReviewRunIdOf(path),
                time.GetUtcNow().UtcDateTime,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds), CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The audit row is lost, the request's own outcome stands. Never the key, only its id.
            logger.LogWarning(ex, "Could not record a BYOA request for key {KeyId}: {Method} {Path} {Status}", key.Id, method, path, status);
        }
    }

    /// <summary>The run id of <c>/api/review-runs/{id}</c> and everything under it.</summary>
    internal static Guid? ReviewRunIdOf(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 3
               && string.Equals(segments[0], "api", StringComparison.OrdinalIgnoreCase)
               && string.Equals(segments[1], "review-runs", StringComparison.OrdinalIgnoreCase)
               && Guid.TryParse(segments[2], out var id)
            ? id
            : null;
    }
}
