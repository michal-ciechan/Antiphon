using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Security;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Endpoints;

public static class AgentEndpoints
{
    // CARD-2787: an agent can reach this API and must not accept the risk of a second live process for itself or its task.
    internal static void RequireOperatorToAccept(bool accepts, HttpContext http, PhoneHomeRunnerSettings settings)
    {
        if (accepts)
            OperatorCredential.Require(http, settings,
                "acceptUnverifiedRunner requires the operator token (X-Antiphon-Operator-Token).");
    }

    public static void MapAgentEndpoints(this WebApplication app)
    {
        var agents = app.MapGroup("/api/agents")
            .WithTags("Agents");

        // Every agent, as scripts and docs/ops-http.md read it. CARD-2932: ?hideStoppedWorkers=true leaves out stopped task
        // workers (stopped pool delegates), the form the list pages poll.
        agents.MapGet("/", async (
            AgentService service,
            CancellationToken cancellationToken,
            bool hideStoppedWorkers = false) =>
        {
            return Results.Ok(await service.GetAllAsync(hideStoppedWorkers, cancellationToken));
        });

        agents.MapGet("/definitions", (AgentRegistry registry) =>
        {
            var settings = registry.Settings;
            var definitions = settings.Definitions
                .OrderBy(kvp => kvp.Key)
                .Select(kvp =>
                {
                    var kind = Enum.TryParse<AgentKind>(kvp.Value.Kind, ignoreCase: true, out var parsed)
                        ? parsed
                        : AgentKind.Raw;
                    return new AgentDefinitionDto(
                        kvp.Key,
                        kind,
                        string.Equals(kvp.Key, settings.DefaultDefinition, StringComparison.Ordinal));
                })
                .ToList();

            return Results.Ok(new AgentRegistryDto(settings.DefaultDefinition, definitions));
        });

        // The channel preamble preset for the given provider — the template the UI's "Use preset"
        // button drops into the SystemPromptAppend textarea ({agentName}/{channels} placeholders
        // render at launch time).
        agents.MapGet("/preamble-preset", (string? provider) =>
        {
            var requestedProvider = provider ?? "telegram";
            var template = ChannelPreamble.PresetTemplateFor(requestedProvider);
            return template is not null
                ? Results.Ok(new PreamblePresetDto(template))
                : Results.NotFound(new { error = $"No preamble preset for provider '{provider}'." });
        });

        // The instruction bundles an operator may attach to an agent (CARD-0058 slice 6). Read-only
        // and unauthenticated-by-the-same-rules as /definitions: the catalog is CODE — markdown
        // files under server/Bundles/, embedded in this assembly and versioned by content hash — so
        // there is nothing here to write. What an operator chooses is which agent carries which key,
        // and that rides UpdateAgentRequest.BundleKeys with the rest of the agent's settings rather
        // than a second write path that could disagree with it.
        //
        // Reply-style bundles are deliberately absent: the ReplyStyle dropdown already picks one,
        // and a second control that could contradict it would give an agent two voices.
        agents.MapGet("/bundles", () =>
        {
            var catalog = InstructionBundles.Attachable
                .Select(b => new InstructionBundleDto(b.Key, b.Version, b.Stamp, b.Summary, b.Text.Length))
                .ToList();
            return Results.Ok(catalog);
        });

        agents.MapGet("/{id:guid}", async (
            Guid id,
            AgentService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.GetByIdAsync(id, cancellationToken));
        });

        agents.MapGet("/{id:guid}/sessions", async (
            Guid id, int? take, Guid? before, AgentControlService control, CancellationToken cancellationToken) =>
            Results.Ok(await control.GetSessionsAsync(id, take ?? 25, before, cancellationToken)));

        agents.MapPost("/", async (
            CreateAgentRequest request,
            AgentService service,
            CancellationToken cancellationToken) =>
        {
            var agent = await service.CreateAsync(request, cancellationToken);
            return Results.Created($"/api/agents/{agent.Id}", agent);
        });

        agents.MapPost("/draft", async (
            DraftAgentRequest request,
            AgentDraftService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.DraftAsync(request, cancellationToken));
        });

        agents.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateAgentRequest request,
            HttpContext http,
            AgentService service,
            CancellationToken cancellationToken) =>
        {
            if (request.PinClaudeImportMode is not null
                && http.Request.Headers.ContainsKey(AgentTaskEndpoints.TokenHeader))
            {
                throw new Antiphon.Server.Application.Exceptions.ForbiddenException(
                    "Only the operator can change pinClaudeImportMode.",
                    "pin_caller_mismatch");
            }

            return Results.Ok(await service.UpdateAsync(id, request, cancellationToken));
        });

        // CARD-0691 D-5: stops the agent's live session first; 409 agent_delete_session_live when it
        // is still live afterwards (the row is kept, never orphaning the process).
        agents.MapDelete("/{id:guid}", async (
            Guid id,
            AgentService service,
            CancellationToken cancellationToken) =>
        {
            await service.DeleteAsync(id, cancellationToken);
            return Results.NoContent();
        });

        agents.MapGet("/{id:guid}/incidents", async (
            Guid id,
            int? take,
            AgentService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.GetIncidentsAsync(id, take ?? 50, cancellationToken));
        });

        // Cardless start launches an idle interactive session. Details is standing-job metadata
        // (CLAUDE.md), not a first prompt — pass StartAgentRequest.Prompt or POST
        // /api/sessions/{id}/messages to give work. A card on the agent uses SpawnAsync instead,
        // which types the card description. Running does not mean a prompt was delivered (CARD-0283).
        agents.MapPost("/{id:guid}/start", async (
            HttpContext http,
            Guid id,
            StartAgentRequest request,
            IOptions<PhoneHomeRunnerSettings> settings,
            AgentControlService service,
            CancellationToken cancellationToken) =>
        {
            RequireOperatorToAccept(request.AcceptUnverifiedRunner, http, settings.Value);
            return Results.Ok(await service.StartAsync(id, request, cancellationToken));
        });

        agents.MapPost("/{id:guid}/stop", async (
            Guid id,
            AgentControlService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.StopAsync(id, cancellationToken));
        });

        // CARD-0334 S3. The stop/start an operator did by hand, without suspending supervision.
        // force skips only the idle-minutes floor and the cooldown; a working session is 409
        // session_working. Notify-lane 200 is { refreshed: false, notified: true }.
        agents.MapPost("/{id:guid}/refresh-policy", async (
            Guid id,
            RefreshPolicyRequest request,
            AgentControlService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.RefreshPolicyAsync(id, request.Force, cancellationToken));
        });

        agents.MapPost("/{id:guid}/attach-herdr", async (
            HttpContext http,
            Guid id,
            AttachHerdrPaneRequest request,
            IOptions<PhoneHomeRunnerSettings> settings,
            AgentControlService service,
            CancellationToken cancellationToken) =>
        {
            RequireOperatorToAccept(request.AcceptUnverifiedRunner, http, settings.Value);
            return Results.Ok(await service.AttachPaneAsync(id, request, cancellationToken,
                admissionWait: WorkspaceAdmissionWaitPolicy.Interactive));
        });

        // CARD-0214. Creates the agent's configured working directory (the readiness
        // panel's create-directory fix action). No body: the path is never caller-supplied.
        agents.MapPost("/{id:guid}/ensure-directory", async (
            Guid id,
            AgentService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.EnsureWorkingDirectoryAsync(id, cancellationToken));
        });

        agents.MapPost("/{id:guid}/queue", async (
            Guid id,
            AssignAgentCardRequest request,
            AgentService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.AssignCardAsync(id, request, cancellationToken));
        });

        agents.MapPatch("/{id:guid}/queue", async (
            Guid id,
            ReorderAgentQueueRequest request,
            AgentService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.ReorderQueueAsync(id, request, cancellationToken));
        });

        agents.MapDelete("/{id:guid}/queue/{cardId:guid}", async (
            Guid id,
            Guid cardId,
            AgentService service,
            CancellationToken cancellationToken) =>
        {
            await service.RemoveCardAsync(id, cardId, cancellationToken);
            return Results.NoContent();
        });
    }
}
