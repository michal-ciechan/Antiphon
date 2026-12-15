using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #280: one named filter chip: its query, whether it starts on, an optional icon, and where it came from (<c>instance</c>,
/// <c>org:&lt;org&gt;</c>, <c>team:&lt;org/team&gt;</c>, or <c>mine</c> for the viewer's own saved filter).
/// </summary>
public sealed record ReviewQueueFilterDto(string Name, string Query, bool DefaultOn, string? Icon, string Source);

/// <summary>
/// GitHub #280: <c>GET /api/review-queue-filters</c>: the configured chips (instance, then the viewer's org and team layers), the viewer's
/// own saved filters, which chips the viewer toggled away from their default, and the query syntax's qualifiers for the "?" help.
/// </summary>
public sealed record ReviewQueueFiltersDto(
    IReadOnlyList<ReviewQueueFilterDto> Filters,
    IReadOnlyList<ReviewQueueFilterDto> Saved,
    IReadOnlyDictionary<string, bool> On,
    IReadOnlyList<ReviewRunQuery.QualifierHelp> Qualifiers);

/// <summary>
/// GitHub #280: <c>PUT /api/review-queue-filters</c>: the viewer's own saved filters (name, query, default) and the chips they toggled
/// (name to on or off). Either may be left out to keep what is stored.
/// </summary>
public sealed record ReviewQueueFilterPreferencesUpdate(IReadOnlyList<ReviewQueueFilterSettings>? Saved = null, IReadOnlyDictionary<string, bool>? On = null);

/// <summary>
/// GitHub #280: reads a review list query (<c>q=</c> on <c>GET /api/review-runs</c> and <c>GET /api/review-queue</c>) into a match over
/// run summaries for the signed-in viewer. A query that does not read is a 400 <c>invalid_query</c> naming what is wrong.
/// </summary>
public sealed class ReviewRunQueryService(
    ReviewViewer viewer,
    TimeProvider time,
    IOptions<ReviewSettings>? settings = null,
    IReviewCostReportStore? teams = null)
{
    public const string InvalidQueryCode = "invalid_query";

    /// <summary>The query as a match; null when it is blank (every run matches). Throws <see cref="BadRequestException"/>.</summary>
    public async Task<Func<ReviewRunSummaryDto, bool>?> MatcherAsync(string? q, CancellationToken ct)
    {
        var query = Read(q);
        if (query.IsEmpty)
            return null;
        var context = await ContextAsync(query, ct);
        return run => query.Matches(run, context);
    }

    public static ReviewRunQuery Read(string? q)
    {
        if (q is { Length: > 2000 })
            throw new BadRequestException("A query is at most 2000 characters.", InvalidQueryCode);
        try
        {
            return ReviewRunQuery.Parse(q);
        }
        catch (ReviewQueryException ex)
        {
            throw new BadRequestException($"{ex.Message} (at character {ex.Position + 1})", InvalidQueryCode);
        }
    }

    private async Task<ReviewQueryContext> ContextAsync(ReviewRunQuery query, CancellationToken ct)
    {
        var members = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);
        if (query.NeedsTeamMembers && teams is not null)
        {
            foreach (var team in (await teams.TeamMembersAsync(ct)).GroupBy(m => ReviewRunQuery.TeamKey(m.TeamKey)))
                members[team.Key] = team.Select(m => m.Login).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        return new ReviewQueryContext(viewer.Login, viewer.Teams, members,
            settings?.Value.RunsList.EffectiveServiceAccounts ?? ReviewRunQuery.DefaultServiceAccounts, time.GetUtcNow().UtcDateTime);
    }
}

/// <summary>
/// GitHub #280: the review queue's and runs list's named filter chips. <c>Review:Policy:QueueFilters</c> gives the instance's; the stored
/// org layer of each org the viewer has a team in, then each of the viewer's team layers, add rows or replace one of the same name (a row
/// with <c>$delete: true</c> removes it, <c>$replace</c> starts the list over). The viewer's own saved filters and toggles are kept with
/// their preferences.
/// </summary>
public sealed class ReviewQueueFilterService(
    IOptions<ReviewPolicySettings> policy,
    ReviewViewer viewer,
    IReviewUserPreferenceStore preferences,
    TimeProvider time,
    IReviewPolicyStore? layers = null,
    ILogger<ReviewQueueFilterService>? logger = null)
{
    public const int MaxSaved = 50;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<ReviewQueueFiltersDto> GetAsync(CancellationToken ct)
    {
        var configured = await ConfiguredAsync(ct);
        var stored = Stored((await preferences.FindAsync(Login(), ct))?.QueueFilters);
        return Dto(configured, stored);
    }

    /// <summary>Saves the viewer's own filters and toggles; a filter that would not work is a 400 naming it.</summary>
    public async Task<ReviewQueueFiltersDto> SetAsync(ReviewQueueFilterPreferencesUpdate update, CancellationToken ct)
    {
        var current = Stored((await preferences.FindAsync(Login(), ct))?.QueueFilters);
        var saved = update.Saved?.Select(f => new ReviewQueueFilterSettings
        {
            Name = f?.Name?.Trim() ?? "", Query = f?.Query?.Trim() ?? "", Default = string.IsNullOrWhiteSpace(f?.Default) ? ReviewQueueFilterSettings.Off : f.Default.Trim(),
            Icon = string.IsNullOrWhiteSpace(f?.Icon) ? null : f.Icon.Trim(),
        }).ToList() ?? current.Saved;
        if (saved.Count > MaxSaved)
            throw new BadRequestException($"At most {MaxSaved} saved filters.", ReviewRunQueryService.InvalidQueryCode);
        if (ReviewPolicySettingsValidator.QueueFilterProblems("saved", saved).FirstOrDefault() is { } problem)
            throw new BadRequestException(problem, ReviewRunQueryService.InvalidQueryCode);
        var on = update.On is null ? current.On
            : update.On.Where(entry => !string.IsNullOrWhiteSpace(entry.Key)).Take(200)
                .ToDictionary(entry => entry.Key.Trim(), entry => entry.Value, StringComparer.OrdinalIgnoreCase);
        var document = new StoredFilters(saved, on);
        var text = saved.Count == 0 && on.Count == 0 ? null : JsonSerializer.Serialize(document, Json);
        await preferences.SetQueueFiltersAsync(Login(), text, time.GetUtcNow().UtcDateTime, ct);
        return Dto(await ConfiguredAsync(ct), document);
    }

    /// <summary>The configured chips for the viewer, narrowest layer last.</summary>
    public async Task<IReadOnlyList<ReviewQueueFilterDto>> ConfiguredAsync(CancellationToken ct)
    {
        var rows = new List<ReviewQueueFilterDto>();
        Add(rows, policy.Value.QueueFilters is { } instance ? JsonSerializer.SerializeToNode(instance, Json) : null, ReviewPolicyLayering.InstanceLayer);
        var teams = viewer.Teams.Select(t => ReviewTriggerSnapshot.NormalizeTeam(t)).OfType<string>().Distinct().ToList();
        if (layers is null || teams.Count == 0)
            return rows;
        var stored = await layers.ListAsync(ct);
        foreach (var org in teams.Select(t => t.Split('/')[0]).Distinct())
            AddLayer(rows, stored, ReviewPolicyLayering.OrgLayer, org);
        foreach (var team in teams)
            AddLayer(rows, stored, ReviewPolicyLayering.TeamLayer, team);
        return rows;
    }

    private void AddLayer(List<ReviewQueueFilterDto> rows, IReadOnlyList<Domain.Entities.ReviewPolicyLayer> stored, string scope, string key)
    {
        var layer = stored.FirstOrDefault(l => l.Scope == scope && string.Equals(l.Key, key, StringComparison.OrdinalIgnoreCase));
        if (layer is null)
            return;
        try
        {
            Add(rows, JsonNode.Parse(layer.PolicyJson)?["queueFilters"], $"{scope}:{layer.Key}");
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(ex, "The {Scope} layer {Key} does not hold readable JSON; its queue filters are skipped", scope, layer.Key);
        }
    }

    private void Add(List<ReviewQueueFilterDto> rows, JsonNode? node, string source)
    {
        var items = node;
        if (node is JsonObject directive)
        {
            if (directive["$replace"] is JsonArray replace)
            {
                rows.Clear();
                items = replace;
            }
            else
            {
                items = directive["$merge"] ?? directive["items"];
            }
        }

        if (items is not JsonArray array)
            return;
        foreach (var item in array.OfType<JsonObject>())
        {
            var name = item["name"]?.GetValueKind() == JsonValueKind.String ? item["name"]!.GetValue<string>().Trim() : "";
            if (name.Length == 0)
                continue;
            rows.RemoveAll(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (item["$delete"]?.GetValueKind() == JsonValueKind.True)
                continue;
            ReviewQueueFilterSettings? filter;
            try
            {
                filter = item.Deserialize<ReviewQueueFilterSettings>(Json);
            }
            catch (JsonException)
            {
                filter = null;
            }

            var problem = filter is null ? "empty" : ReviewPolicySettingsValidator.QueueFilterProblems(source, [filter]).FirstOrDefault();
            if (filter is null || problem is not null)
            {
                logger?.LogWarning("The queue filter {Name} from {Source} is skipped: {Problem}", name, source, problem);
                continue;
            }

            rows.Add(ToDto(filter, source));
        }
    }

    private static ReviewQueueFiltersDto Dto(IReadOnlyList<ReviewQueueFilterDto> configured, StoredFilters stored) =>
        new(configured, stored.Saved.Select(f => ToDto(f, "mine")).ToList(), stored.On, ReviewRunQuery.Reference);

    private static ReviewQueueFilterDto ToDto(ReviewQueueFilterSettings filter, string source) =>
        new(filter.Name.Trim(), filter.Query.Trim(), filter.Default == ReviewQueueFilterSettings.On, filter.Icon, source);

    private StoredFilters Stored(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return StoredFilters.Empty;
        try
        {
            var stored = JsonSerializer.Deserialize<StoredFilters>(json, Json);
            return new StoredFilters(stored?.Saved ?? [], new Dictionary<string, bool>(stored?.On ?? [], StringComparer.OrdinalIgnoreCase));
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(ex, "The saved queue filters of {Login} do not read; they are ignored", Login());
            return StoredFilters.Empty;
        }
    }

    // The same row the other preferences use (ReviewPreferenceService).
    private string Login() => string.IsNullOrWhiteSpace(viewer.Login)
        ? throw new BadRequestException("Preferences need a signed-in review viewer.")
        : viewer.Login.Length > 200 ? viewer.Login[..200] : viewer.Login;

    private sealed record StoredFilters(List<ReviewQueueFilterSettings> Saved, Dictionary<string, bool> On)
    {
        public static StoredFilters Empty => new([], new(StringComparer.OrdinalIgnoreCase));
    }
}
