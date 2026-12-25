using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// Delegation Capability administration and metadata (CARD-0398, CARD-2125).
/// Issue, rotate and revoke require the operator credential. Issue and rotate return the raw token once.
/// </summary>
public static class DelegationCapabilityEndpoints
{
    public static void MapDelegationCapabilityEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/delegation-capabilities").WithTags("Delegation Capabilities");

        group.MapPost("/", async (
            IssueDelegationCapabilityRequest request,
            DelegationCapabilityService service,
            CancellationToken cancellationToken) =>
        {
            var created = await service.IssueAsync(request, cancellationToken);
            return Results.Created($"/api/delegation-capabilities/{created.Id}", created);
        }).WithMetadata(new DelegationCapabilityWriteEndpoint());

        group.MapGet("/", async (
            DelegationCapabilityService service,
            CancellationToken cancellationToken) =>
            Results.Ok(await service.ListAsync(cancellationToken)));

        group.MapGet("/{id:guid}", async (
            Guid id,
            DelegationCapabilityService service,
            CancellationToken cancellationToken) =>
            Results.Ok(await service.GetAsync(id, cancellationToken)));

        group.MapPost("/{id:guid}/rotate", async (
            Guid id,
            DelegationCapabilityService service,
            CancellationToken cancellationToken) =>
            Results.Ok(await service.RotateAsync(id, cancellationToken)))
            .WithMetadata(new DelegationCapabilityWriteEndpoint());

        group.MapPost("/{id:guid}/revoke", async (
            Guid id,
            DelegationCapabilityService service,
            CancellationToken cancellationToken) =>
            Results.Ok(await service.RevokeAsync(id, cancellationToken)))
            .WithMetadata(new DelegationCapabilityWriteEndpoint());
    }
}
