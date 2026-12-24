using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #235: the person a create request acts for. An agent calling with its delegation token acts for the person who
/// owns its task (through the agent session they started); anyone else is the signed-in person (<see cref="ICurrentUser"/>).
/// </summary>
internal static class PersonRequest
{
    /// <summary>
    /// GitHub #376: the signed-in person a card change is recorded under, whatever name the request sends. Null for an agent
    /// calling with its delegation token and for a caller who is not signed in: their sent name stays, as self-reported.
    /// </summary>
    public static string? SignedInAs(HttpContext http) =>
        string.IsNullOrWhiteSpace(http.Request.Headers[AgentTaskEndpoints.TokenHeader].FirstOrDefault())
            ? http.RequestServices.GetService<ReviewViewer>()?.SignedInActor
            : null;

    public static async Task<string?> LoginAsync(HttpContext http, ICurrentUser user, AgentTaskService tasks, CancellationToken ct)
    {
        var token = http.Request.Headers[AgentTaskEndpoints.TokenHeader].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(token))
        {
            try
            {
                return (await tasks.AuthenticateAsync(token, ct)).Task?.OwnerLogin;
            }
            catch (ForbiddenException)
            {
                return null;
            }
        }

        return string.IsNullOrWhiteSpace(user.UserName) ? null : user.UserName;
    }
}
