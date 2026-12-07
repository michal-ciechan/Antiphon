using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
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
            ScheduleService schedules,
            CancellationToken ct) =>
        {
            Guid? resolvedCardId = null;
            if (!string.IsNullOrWhiteSpace(cardId))
                resolvedCardId = await schedules.ResolveCardIdForScheduleAsync(cardId, ct);
            return Results.Ok(new ScheduleListDto(
                await schedules.ListAsync(agentId, resolvedCardId, boardId, enabled, ct)));
        });

        group.MapGet("/{id:guid}", async (
            Guid id,
            ScheduleService schedules,
            CancellationToken ct) =>
            Results.Ok(await schedules.GetAsync(id, ct)));

        group.MapPost("/", async (
            CreateScheduleRequest request,
            ScheduleService schedules,
            CancellationToken ct) =>
            Results.Ok(await schedules.CreateAsync(request, ct)));

        group.MapPost("/preview", async (
            CreateScheduleRequest request,
            ScheduleService schedules,
            CancellationToken ct) =>
            Results.Ok(await schedules.PreviewRequestAsync(request, ct)));

        group.MapGet("/{id:guid}/preview", async (
            Guid id,
            ScheduleService schedules,
            CancellationToken ct) =>
            Results.Ok(await schedules.PreviewExistingAsync(id, ct)));

        group.MapPatch("/{id:guid}", async (
            Guid id,
            JsonElement body,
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
            return Results.Ok(await schedules.PatchAsync(id, request, hasOnlyDisableFields, ct));
        }).Accepts<PatchScheduleRequest>("application/json");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            ScheduleService schedules,
            CancellationToken ct) =>
        {
            await schedules.DeleteAsync(id, ct);
            return Results.NoContent();
        });

        group.MapPost("/{id:guid}/fire-now", async (
            Guid id,
            ScheduleService schedules,
            CancellationToken ct) =>
        {
            await schedules.FireNowAsync(id, ct);
            return Results.Accepted();
        });
    }
}
