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
    /// <summary>The most keys one batch write takes (CARD-2543).</summary>
    public const int MaxBatchSize = 100;

    /// <summary>
    /// A write: <paramref name="Scope"/> is <c>server</c> (the default), <c>runner:*</c> (every runner) or <c>runner:&lt;id&gt;</c>. Either
    /// <paramref name="Key"/> and <paramref name="Value"/>, or (CARD-2543) <paramref name="Overrides"/>: a batch of keys of that scope,
    /// checked together and stored in one transaction, where a null value clears the key.
    /// </summary>
    public sealed record SettingOverrideRequest(string? Key, string? Value, string? Reason, string? Scope = null,
        IReadOnlyList<SettingOverrideItem>? Overrides = null);

    /// <summary>One key of a batch write; a null <paramref name="Value"/> clears it.</summary>
    public sealed record SettingOverrideItem(string? Key, string? Value);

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
            if (request.Overrides is not null)
                return await BatchAsync(request, catalog, validation, store, reload, services, viewer, time, ct);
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
    /// CARD-2543: a batch write. A list row whose fields are only valid together (a queue filter's Name and Query, a guard's Path and
    /// bound) cannot be written one key at a time, because each single-key write leaves the row incomplete and fails the settings' own
    /// validation; so every key is checked as a single write would be, the server scope's validation runs once with all of them
    /// applied, and the batch is stored in one transaction. A clear of a key with no override is skipped; a batch that changes nothing
    /// is 404. Answers the catalog entry of each key, in the batch's order (server), or the runner view (runner scopes, after pushing).
    /// </summary>
    private static async Task<IResult> BatchAsync(SettingOverrideRequest request, SettingsCatalog catalog, SettingsValidation validation,
        ISettingOverrideStore store, DatabaseSettingsReloadService reload, IServiceProvider services, ReviewViewer viewer, TimeProvider time,
        CancellationToken ct)
    {
        if (request.Key is not null || request.Value is not null)
            throw new BadRequestException("Give either key and value, or overrides; not both.");
        var items = request.Overrides!;
        if (items.Count == 0)
            throw new BadRequestException("A batch write needs at least one override.");
        if (items.Count > MaxBatchSize)
            throw new BadRequestException($"A batch write takes at most {MaxBatchSize} overrides.");
        for (var i = 0; i < items.Count; i++)
        {
            // Review a36f95a7 D-2: a null item is a bad request, not a server fault.
            if (items[i] is null)
                throw new BadRequestException($"Each override of a batch is an object with a key and a value; item {i + 1} is null.");
        }

        var scope = Scope(request.Scope);
        var values = items.Select(i => new KeyValuePair<string, string?>(Key(i.Key), i.Value)).ToList();
        if (values.GroupBy(v => v.Key, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } repeated)
            throw new BadRequestException($"{repeated.Key} appears more than once in the batch.");
        var problems = values.Where(v => v.Value is not null)
            .Select(v => scope == SettingOverride.ServerScope ? catalog.Check(v.Key, v.Value!) : RunnerCheck(v.Key, v.Value!))
            .OfType<string>()
            .ToList();
        if (problems.Count > 0)
            throw new BadRequestException(string.Join(" ", problems));
        if (scope == SettingOverride.ServerScope && validation.Problems(values) is { Count: > 0 } invalid)
            throw new BadRequestException("The batch (" + string.Join(", ", values.Select(v => v.Value is null ? $"clearing {v.Key}" : $"{v.Key}={v.Value}"))
                + ") fails the settings' own validation: " + string.Join("; ", invalid));
        var written = await store.WriteManyAsync(scope, values, Actor(viewer), Reason(request.Reason), time.GetUtcNow().UtcDateTime, ct);
        if (written.Count == 0)
            throw new NotFoundException("Setting override", values[0].Key, $"None of the batch's keys has a database override in scope {scope} to clear.");
        if (scope != SettingOverride.ServerScope)
            return await AppliedAsync(scope, values[0].Key, catalog, store, reload, services, ct);

        await reload.ReloadAsync(ct);
        var overrides = await store.ListAsync(SettingOverride.ServerScope, ct);
        return Results.Ok(values.Select(v => catalog.Entry(v.Key, overrides)).ToList());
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
