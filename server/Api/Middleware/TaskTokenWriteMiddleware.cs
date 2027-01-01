using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Api.Middleware;

/// <summary>
/// Some writes (including reply and land) accept manual callers and never resolve a delegate.
/// Check the token's current owner here, independently of the target task. Late reports arrive
/// through transcript ingestion and a continued process can transfer its token to a new task.
/// </summary>
public sealed class TaskTokenWriteMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.Path.StartsWithSegments("/api")
            && !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) && !HttpMethods.IsOptions(request.Method)
            && request.Headers[AgentTaskEndpoints.TokenHeader].FirstOrDefault() is { } token
            && !string.IsNullOrWhiteSpace(token))
        {
            var store = context.RequestServices.GetRequiredService<IAgentTaskStore>();
            var ct = context.RequestAborted;
            var hash = AgentTaskTokens.Hash(token);
            var assignment = await store.ReadAssignmentByTokenHashAsync(hash, ct);
            if (assignment is not null)
            {
                if (AgentTaskService.IsSettled(assignment.Status))
                    throw new ForbiddenException("The calling task has ended.", "task_ended");
            }
            // Retry replaces the hash. An unbound token must not fall through as a manual write.
            // The same header also carries session and named capability credentials.
            else if (!await store.DelegationHashMatchesSessionAsync(hash, ct)
                && await store.FindCapabilityByTokenHashAsync(hash, ct) is not { RevokedAt: null })
                throw new ForbiddenException("Delegation token is not recognised.");
        }

        await next(context);
    }
}
