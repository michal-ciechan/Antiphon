using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #302: the top-level <c>policy</c> of the org bundle and of team bundles (<c>Review:Layers</c>, GitHub #174), for the policy keys
/// read per viewer or per team rather than per run: <c>queueFilters</c> and <c>queueSections</c> (GitHub #280, #281) and <c>chasers</c>
/// (GitHub #284). A run reads its bundles at intake; these keys are read on every queue page and chaser tick, so each bundle's policy is
/// kept for <see cref="ReviewLayerSettings.PolicyCacheSeconds"/>. A bundle that cannot be read sets nothing (logged).
/// </summary>
public interface IReviewBundlePolicies
{
    /// <summary>The org bundle's <c>policy</c>; null when no org bundle is configured, it has no <c>policy.yaml</c> or it cannot be read.</summary>
    Task<JsonObject?> OrgAsync(CancellationToken ct);

    /// <summary>The <c>policy</c> of the bundle of <paramref name="team"/> (<c>org/team</c>): its own entry's, its slug's or the default template's.</summary>
    Task<JsonObject?> TeamAsync(string team, CancellationToken ct);

    /// <summary>The teams <c>Review:Layers:Teams</c> names as <c>org/team</c> (the default template and slug-only entries name no team).</summary>
    IReadOnlyList<string> NamedTeams();
}

public sealed class ReviewBundlePolicies(
    IServiceScopeFactory scopes,
    IOptions<ReviewSettings> settings,
    TimeProvider time,
    ILogger<ReviewBundlePolicies> logger) : IReviewBundlePolicies
{
    private sealed record Entry(DateTimeOffset At, string Source, JsonObject? Policy);

    private readonly ConcurrentDictionary<string, Entry> _cache = new(StringComparer.Ordinal);

    public Task<JsonObject?> OrgAsync(CancellationToken ct) =>
        settings.Value.Layers?.Org is { } org
            ? ReadAsync("org", Describe(org, ReviewBundleLayout.Root(org.Path)), (resolver, problems) => resolver.OrgBundleAsync(problems, ct), ct)
            : Task.FromResult<JsonObject?>(null);

    public Task<JsonObject?> TeamAsync(string team, CancellationToken ct) =>
        settings.Value.Layers is { } layers && ReviewTriggerSnapshot.NormalizeTeam(team) is { } key
        && ReviewLayerResolver.TeamSource(layers, key) is { } source
            ? ReadAsync("team:" + key, Describe(source, ReviewLayerResolver.Template(source.Path, team: key)),
                (resolver, problems) => resolver.TeamBundleAsync(key, problems, ct), ct)
            : Task.FromResult<JsonObject?>(null);

    public IReadOnlyList<string> NamedTeams() =>
        (settings.Value.Layers?.Teams.Keys ?? Enumerable.Empty<string>())
        .Where(key => key.Contains('/')).Select(key => ReviewTriggerSnapshot.NormalizeTeam(key)).OfType<string>()
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    /// <summary>What the cached policy was read from: a changed source (repo, folder, commit or ref) is read again at once.</summary>
    private static string Describe(ReviewBundleSourceSettings source, string root) =>
        $"{source.Host}|{source.Repo.Trim()}|{root}|{source.Sha}|{source.Ref}";

    private async Task<JsonObject?> ReadAsync(string key, string source, Func<ReviewLayerResolver, List<string>, Task<ReviewBundle?>> read,
        CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var keep = TimeSpan.FromSeconds(Math.Max(0, settings.Value.Layers?.PolicyCacheSeconds ?? 0));
        if (_cache.TryGetValue(key, out var held) && held.Source == source && now - held.At < keep)
            return Copy(held.Policy);

        var problems = new List<string>();
        JsonObject? policy = null;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var bundle = await read(scope.ServiceProvider.GetRequiredService<ReviewLayerResolver>(), problems);
            if (bundle?.File(ReviewBundleLayout.PolicyFile) is { } text)
            {
                var file = ReviewTriggerRepoFile.ParsePolicy(text);
                if (file.Problem is { } problem)
                    problems.Add($"{bundle.Label} {ReviewBundleLayout.PolicyFile} was left out: {problem}");
                policy = file.Policy;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            problems.Add($"the bundle could not be read ({ex.Message})");
        }

        foreach (var problem in problems)
            logger.LogWarning("The {Layer} bundle's policy for viewer and team lists: {Problem}", key, problem);
        _cache[key] = new Entry(now, source, policy);
        return Copy(policy);
    }

    private static JsonObject? Copy(JsonObject? policy) => policy?.DeepClone().AsObject();
}
