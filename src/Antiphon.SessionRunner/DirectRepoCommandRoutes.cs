using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.SessionRunner;

/// <summary>
/// GitHub #256: Command schedules on a direct-mode runner. The server reaches such a runner over loopback HTTP, not a phone-home
/// socket, so <see cref="PhoneHomeOperation.RunRepoCommand"/> and <see cref="PhoneHomeOperation.RepoCommandStatus"/> never arrive.
/// These routes take the same requests (<see cref="DirectRepoCommandWire"/>) and hand them to the same <see cref="RunnerRepoCommands"/>,
/// which still reads the definition from the runner's own checkout. They answer only on the direct listener (loopback, no forwarding
/// headers), only while phone-home is off and the operator opted in, and only with the transport secret
/// (<c>SessionRunner:WorkspaceSlotSecretPath</c>), as the direct workspace slots do. The capabilities route advertises
/// <c>scheduledCommandsV1</c> under the same conditions, so the server never offers a runner it could not reach.
/// </summary>
internal static class DirectRepoCommandRoutes
{
    internal static RunnerCapabilitiesDto WithDirectRepoCommands(HttpContext context, RunnerCapabilitiesDto capabilities) =>
        Serves(context) is { } commands && ReadSecret(context) is not null
            ? capabilities with
            {
                Features = [.. (capabilities.Features ?? []).Where(f => f != RunnerCapabilityFeatures.ScheduledCommandsV1),
                    RunnerCapabilityFeatures.ScheduledCommandsV1],
                ScheduledCommandRepos = commands.Repos,
            }
            : capabilities;

    internal static void MapDirectRepoCommands(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/" + DirectRepoCommandWire.Route);
        group.AddEndpointFilter((invocation, next) =>
        {
            var context = invocation.HttpContext;
            if (Serves(context) is null)
                return ValueTask.FromResult<object?>(Results.NotFound());
            if (!RunnerHttpCredentials.Matches(ReadSecret(context), context.Request.Headers[PhoneHomeProtocol.SecretHeader].ToString()))
                return ValueTask.FromResult<object?>(Results.Problem(statusCode: 401, type: "repo_command_unauthorized"));
            return next(invocation);
        });
        group.MapPost("", (HttpContext context, PhoneHomeRunRepoCommandRequest body) => Results.Ok(Serves(context)!.Start(body)));
        group.MapGet("/{runId:guid}", (HttpContext context, Guid runId) => Results.Ok(Serves(context)!.Status(runId)));
    }

    /// <summary>The command host when this request may use it: the direct listener, phone-home off, opted in.</summary>
    private static RunnerRepoCommands? Serves(HttpContext context)
    {
        var services = context.RequestServices;
        if (!DirectWorkspaceSlotRoutes.IsDirectListener(context)
            || services.GetService<IOptions<PhoneHomeSettings>>()?.Value.Enabled == true)
            return null;
        return services.GetService<RunnerRepoCommands>() is { Enabled: true } commands ? commands : null;
    }

    private static string? ReadSecret(HttpContext context) =>
        RunnerHttpCredentials.Read(context.RequestServices.GetService<IConfiguration>()?[RunnerHttpCredentials.WorkspaceSecretPathKey]);
}
