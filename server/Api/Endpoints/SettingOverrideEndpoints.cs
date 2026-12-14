using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Configuration;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #264: the settings catalog and the database overrides of configuration keys. Operators only: instance scope,
/// a workflow editor, and no repository-scoped BYOA key.
/// </summary>
public static class SettingOverrideEndpoints
{
    /// <summary>A write: <paramref name="Scope"/> is <c>server</c> (the default), <c>runner:*</c> (every runner) or <c>runner:&lt;id&gt;</c>.</summary>
    public sealed record SettingOverrideRequest(string? Key, string? Value, string? Reason, string? Scope = null);

    public sealed record SettingOverrideRevisionDto(int Revision, string? Value, bool Cleared, string UpdatedBy, DateTime UpdatedAt, string? Reason);

    public sealed record RunnerOverrideDto(string Scope, string Key, string Value, int Revision, string UpdatedBy, DateTime UpdatedAt, string? Reason);

    /// <summary>The runner-scope overrides and what each runner did with its set at the last push.</summary>
    public sealed record RunnerSettingsView(IReadOnlyList<RunnerOverrideDto> Overrides, IReadOnlyList<RunnerSettingsState> Runners);

    public static void MapSettingOverrideEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/settings").WithTags("Settings");
        group.MapGet("/catalog", async (SettingsCatalog catalog, ISettingOverrideStore store, ReviewReadScope reads, ReviewViewer viewer,
            CancellationToken ct) =>
        {
            RequireOperator(reads, viewer);
            return Results.Ok(catalog.Read(await store.ListAsync(SettingOverride.ServerScope, ct)));
        });
        group.MapGet("/runners", async (ISettingOverrideStore store, IServiceProvider services, ReviewReadScope reads, ReviewViewer viewer,
            CancellationToken ct) =>
        {
            RequireOperator(reads, viewer);
            return Results.Ok(await RunnerViewAsync(store, services.GetService<RunnerSettingsPushService>(), ct));
        });
        group.MapPut("/overrides", async (SettingOverrideRequest request, SettingsCatalog catalog, SettingsValidation validation,
            ISettingOverrideStore store, DatabaseSettingsReloadService reload, IServiceProvider services, ReviewReadScope reads,
            ReviewViewer viewer, TimeProvider time, CancellationToken ct) =>
        {
            RequireOperator(reads, viewer);
            var key = Key(request.Key);
            var scope = Scope(request.Scope);
            if (request.Value is null)
                throw new BadRequestException("A value is required; DELETE /api/settings/overrides?key= clears an override.");
            if ((scope == SettingOverride.ServerScope ? catalog.Check(key, request.Value) : RunnerCheck(key, request.Value)) is { } problem)
                throw new BadRequestException(problem);
            if (scope == SettingOverride.ServerScope)
                Validate(validation, key, request.Value);
            await store.WriteAsync(scope, key, request.Value, Actor(viewer), Reason(request.Reason), time.GetUtcNow().UtcDateTime, ct);
            return await AppliedAsync(scope, key, catalog, store, reload, services, ct);
        });
        group.MapDelete("/overrides", async (string? key, string? reason, string? scope, SettingsCatalog catalog, SettingsValidation validation,
            ISettingOverrideStore store, DatabaseSettingsReloadService reload, IServiceProvider services, ReviewReadScope reads,
            ReviewViewer viewer, TimeProvider time, CancellationToken ct) =>
        {
            RequireOperator(reads, viewer);
            var name = Key(key);
            var where = Scope(scope);
            if (where == SettingOverride.ServerScope && (await store.ListAsync(where, ct)).Any(o => o.Key == name))
                Validate(validation, name, null);
            if (await store.WriteAsync(where, name, null, Actor(viewer), Reason(reason), time.GetUtcNow().UtcDateTime, ct) is null)
                throw new NotFoundException("Setting override", name, $"{name} has no database override in scope {where}.");
            return await AppliedAsync(where, name, catalog, store, reload, services, ct);
        });
        group.MapGet("/overrides/history", async (string? key, string? scope, ISettingOverrideStore store, ReviewReadScope reads,
            ReviewViewer viewer, CancellationToken ct) =>
        {
            RequireOperator(reads, viewer);
            var revisions = await store.RevisionsAsync(Scope(scope), Key(key), ct);
            return Results.Ok(revisions.Select(r =>
                new SettingOverrideRevisionDto(r.Revision, r.Deleted ? null : r.Value, r.Deleted, r.UpdatedBy, r.UpdatedAt, r.Reason)));
        });
    }

    /// <summary>
    /// After a write: a server key is reloaded and answered with its catalog entry; a runner key is pushed to the connected runners at
    /// once and answered with the runner view.
    /// </summary>
    private static async Task<IResult> AppliedAsync(string scope, string key, SettingsCatalog catalog, ISettingOverrideStore store,
        DatabaseSettingsReloadService reload, IServiceProvider services, CancellationToken ct)
    {
        if (scope == SettingOverride.ServerScope)
        {
            await reload.ReloadAsync(ct);
            return Results.Ok(catalog.Entry(key, await store.ListAsync(SettingOverride.ServerScope, ct)));
        }

        var push = services.GetService<RunnerSettingsPushService>();
        if (push is not null)
            await push.PushAsync(ct);
        return Results.Ok(await RunnerViewAsync(store, push, ct));
    }

    private static async Task<RunnerSettingsView> RunnerViewAsync(ISettingOverrideStore store, RunnerSettingsPushService? push, CancellationToken ct) =>
        new((await store.ListScopesAsync(SettingOverride.RunnerScopePrefix, ct))
                .Select(o => new RunnerOverrideDto(o.Scope, o.Key, o.Value, o.Revision, o.UpdatedBy, o.UpdatedAt, o.Reason)).ToList(),
            push?.States() ?? []);

    /// <summary>
    /// A runner key is checked against the runner rules only: the server cannot see a runner's configuration, so the runner reports a
    /// key it would not set when it is pushed.
    /// </summary>
    private static string? RunnerCheck(string key, string value) =>
        SettingOverrideRules.RunnerRefusal(key) is { } refusal
            ? $"{key} cannot be overridden on a runner: it is {refusal}."
            : value.Length > SettingOverrideRules.MaxValueLength
                ? $"An override value is at most {SettingOverrideRules.MaxValueLength} characters."
                : null;

    /// <summary>Refuses a server write the settings' own options validation would fail (slice 2), naming each failure.</summary>
    private static void Validate(SettingsValidation validation, string key, string? value)
    {
        if (validation.Problems(key, value) is { Count: > 0 } problems)
            throw new BadRequestException((value is null ? $"Clearing {key}" : $"{key}={value}")
                + " fails the settings' own validation: " + string.Join("; ", problems));
    }

    private static string Scope(string? scope)
    {
        var name = string.IsNullOrWhiteSpace(scope) ? SettingOverride.ServerScope : scope.Trim();
        return SettingOverride.IsValidScope(name)
            ? name
            : throw new BadRequestException($"Unknown scope {name}: use server, runner:* (every runner) or runner:<runner id>.");
    }

    private static void RequireOperator(ReviewReadScope reads, ReviewViewer viewer)
    {
        if (!reads.IsOperator(viewer))
            throw new ForbiddenException("Only an operator can read or change the server's and runners' settings.");
    }

    private static string Key(string? key) =>
        string.IsNullOrWhiteSpace(key) ? throw new BadRequestException("A configuration key (Section:Key) is required.") : key;

    private static string? Reason(string? reason) => string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

    private static string Actor(ReviewViewer viewer) => viewer.Login is { Length: > 0 } login ? login : "api";
}
