using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Configuration;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #264: the settings catalog and the database overrides of configuration keys. Operators only: instance scope,
/// a workflow editor, and no repository-scoped BYOA key.
/// </summary>
public static class SettingOverrideEndpoints
{
    public sealed record SettingOverrideRequest(string? Key, string? Value, string? Reason);

    public sealed record SettingOverrideRevisionDto(int Revision, string? Value, bool Cleared, string UpdatedBy, DateTime UpdatedAt, string? Reason);

    public static void MapSettingOverrideEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/settings").WithTags("Settings");
        group.MapGet("/catalog", async (SettingsCatalog catalog, ISettingOverrideStore store, ReviewReadScope reads, ReviewViewer viewer,
            CancellationToken ct) =>
        {
            RequireOperator(reads, viewer);
            return Results.Ok(catalog.Read(await store.ListAsync(SettingOverride.ServerScope, ct)));
        });
        group.MapPut("/overrides", async (SettingOverrideRequest request, SettingsCatalog catalog, ISettingOverrideStore store,
            DatabaseSettingsReloadService reload, ReviewReadScope reads, ReviewViewer viewer, TimeProvider time, CancellationToken ct) =>
        {
            RequireOperator(reads, viewer);
            var key = Key(request.Key);
            if (request.Value is null)
                throw new BadRequestException("A value is required; DELETE /api/settings/overrides?key= clears an override.");
            if (catalog.Check(key, request.Value) is { } problem)
                throw new BadRequestException(problem);
            await store.WriteAsync(SettingOverride.ServerScope, key, request.Value, Actor(viewer), Reason(request.Reason),
                time.GetUtcNow().UtcDateTime, ct);
            await reload.ReloadAsync(ct);
            return Results.Ok(catalog.Entry(key, await store.ListAsync(SettingOverride.ServerScope, ct)));
        });
        group.MapDelete("/overrides", async (string? key, string? reason, SettingsCatalog catalog, ISettingOverrideStore store,
            DatabaseSettingsReloadService reload, ReviewReadScope reads, ReviewViewer viewer, TimeProvider time, CancellationToken ct) =>
        {
            RequireOperator(reads, viewer);
            var name = Key(key);
            if (await store.WriteAsync(SettingOverride.ServerScope, name, null, Actor(viewer), Reason(reason), time.GetUtcNow().UtcDateTime, ct)
                is null)
                throw new NotFoundException("Setting override", name, $"{name} has no database override.");
            await reload.ReloadAsync(ct);
            return Results.Ok(catalog.Entry(name, await store.ListAsync(SettingOverride.ServerScope, ct)));
        });
        group.MapGet("/overrides/history", async (string? key, ISettingOverrideStore store, ReviewReadScope reads, ReviewViewer viewer,
            CancellationToken ct) =>
        {
            RequireOperator(reads, viewer);
            var revisions = await store.RevisionsAsync(SettingOverride.ServerScope, Key(key), ct);
            return Results.Ok(revisions.Select(r =>
                new SettingOverrideRevisionDto(r.Revision, r.Deleted ? null : r.Value, r.Deleted, r.UpdatedBy, r.UpdatedAt, r.Reason)));
        });
    }

    private static void RequireOperator(ReviewReadScope reads, ReviewViewer viewer)
    {
        if (!reads.IsOperator(viewer))
            throw new ForbiddenException("Only an operator can read or change the server's settings.");
    }

    private static string Key(string? key) =>
        string.IsNullOrWhiteSpace(key) ? throw new BadRequestException("A configuration key (Section:Key) is required.") : key;

    private static string? Reason(string? reason) => string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

    private static string Actor(ReviewViewer viewer) => viewer.Login is { Length: > 0 } login ? login : "api";
}
