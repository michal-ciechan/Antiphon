using System.Text.Json;
using Antiphon.Server.Api.Byoa;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Endpoints;

public static class ScheduleEndpoints
{
    public static void MapScheduleEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/schedules").WithTags("Schedules");

        group.MapGet("/", async (
            Guid? agentId,
            string? cardId,
            Guid? boardId,
            bool? enabled,
            string? owner,
            ScheduleKind? kind,
            HttpContext http,
            ScheduleService schedules,
            CancellationToken ct) =>
        {
            Guid? resolvedCardId = null;
            if (!string.IsNullOrWhiteSpace(cardId))
                resolvedCardId = await schedules.ResolveCardIdForScheduleAsync(cardId, ct);
            return Results.Ok(new ScheduleListDto(
                await schedules.ListAsync(agentId, resolvedCardId, boardId, enabled, ct, await PrincipalAsync(http, ct), owner, kind)));
        });

        // GitHub #185: the events a schedule can wait for, with the fields a prompt template can use.
        group.MapGet("/triggers", () => Results.Ok(new ScheduleTriggerListDto(ScheduleTriggers.Catalogue)));

        group.MapGet("/{id:guid}", async (
            Guid id,
            HttpContext http,
            ScheduleService schedules,
            CancellationToken ct) =>
            Results.Ok(await schedules.GetAsync(id, ct, await PrincipalAsync(http, ct))));

        group.MapPost("/", async (
            CreateScheduleRequest request,
            HttpContext http,
            ScheduleService schedules,
            CancellationToken ct) =>
            Results.Ok(await schedules.CreateAsync(request, ct, await PrincipalAsync(http, ct))));

        group.MapPost("/preview", async (
            CreateScheduleRequest request,
            HttpContext http,
            ScheduleService schedules,
            CancellationToken ct) =>
            Results.Ok(await schedules.PreviewRequestAsync(request, ct, await PrincipalAsync(http, ct))));

        group.MapGet("/{id:guid}/preview", async (
            Guid id,
            HttpContext http,
            ScheduleService schedules,
            CancellationToken ct) =>
            Results.Ok(await schedules.PreviewExistingAsync(id, ct, await PrincipalAsync(http, ct))));

        group.MapPatch("/{id:guid}", async (
            Guid id,
            JsonElement body,
            HttpContext http,
            ScheduleService schedules,
            IOptions<JsonOptions> json,
            CancellationToken ct) =>
        {
            if (body.ValueKind != JsonValueKind.Object)
                throw new BadRequestException("A schedule patch object is required.");

            PatchScheduleRequest request;
            try
            {
                request = body.Deserialize<PatchScheduleRequest>(json.Value.SerializerOptions)!;
            }
            catch (JsonException ex)
            {
                throw new BadRequestException(ex.Message);
            }

            // Read field presence separately from the deserialized values.
            var fields = body.EnumerateObject().Select(property => property.Name).ToArray();
            var hasOnlyDisableFields = fields.Length == 2
                && fields.Contains("concurrencyToken", StringComparer.OrdinalIgnoreCase)
                && fields.Contains("enabled", StringComparer.OrdinalIgnoreCase);
            return Results.Ok(await schedules.PatchAsync(id, request, hasOnlyDisableFields, ct, await PrincipalAsync(http, ct)));
        }).Accepts<PatchScheduleRequest>("application/json");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            HttpContext http,
            ScheduleService schedules,
            CancellationToken ct) =>
        {
            await schedules.DeleteAsync(id, ct, await PrincipalAsync(http, ct));
            return Results.NoContent();
        });

        group.MapPost("/{id:guid}/fire-now", async (
            Guid id,
            HttpContext http,
            ScheduleService schedules,
            CancellationToken ct) =>
        {
            await schedules.FireNowAsync(id, ct, await PrincipalAsync(http, ct));
            return Results.Accepted();
        });
    }

    /// <summary>
    /// GitHub #185: who is calling. A BYOA key acts for its owner, an admin when its owner is the review engine's operator and
    /// it is not limited to some repositories. A task or session token (<c>X-Antiphon-Task-Token</c>) is an orchestrator or
    /// delegate with its own agent ("self"); a token that does not authenticate is ignored, as it was before. Anyone else
    /// is a person: an admin when they are the review operator, which every person is on an instance without sign-in.
    /// </summary>
    internal static async Task<SchedulePrincipal> PrincipalAsync(HttpContext http, CancellationToken ct)
    {
        var services = http.RequestServices;
        var viewer = services.GetService<ReviewViewer>();
        var reads = services.GetService<ReviewReadScope>();
        bool Operator() => viewer is null || reads is null || reads.HasInstanceScope(viewer) && reads.IsWorkflowEditor(viewer);

        if (ByoaRequest.Key(http) is { } key)
        {
            return new SchedulePrincipal(ScheduleCreatorKind.ByoaKey, key.OwnerLogin, Operator() && key.RepositoryKeys is null,
                ByoaKeyId: key.Id, Scopes: key.Scopes, KeyName: key.Name);
        }

        var token = http.Request.Headers[AgentTaskEndpoints.TokenHeader].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(token))
        {
            try
            {
                var caller = await services.GetRequiredService<AgentTaskService>().AuthenticateAsync(token, ct);
                var store = services.GetRequiredService<IScheduleStore>();
                var agent = caller.SessionId is Guid session ? await store.FindAgentBySessionAsync(session, ct) : null;
                return new SchedulePrincipal(ScheduleCreatorKind.Task, null, caller.IsOperator, caller.Task?.Id, caller.SessionId,
                    agent?.Id, agent?.OwnerLogin, MayDelegate: caller.MayDelegate);
            }
            catch (HttpException)
            {
                // An unusable token: the caller is treated as before tokens counted here.
            }
        }

        return new SchedulePrincipal(ScheduleCreatorKind.Person, viewer?.Login, Operator());
    }
}
