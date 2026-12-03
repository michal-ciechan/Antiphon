using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

public sealed class TrackerCache
{
    private readonly Dictionary<string, Task<IReadOnlyList<TrackedIssue>>> _entries = [];

    public Task<IReadOnlyList<TrackedIssue>> FetchCandidatesAsync(
        IIssueTracker tracker,
        IssueTrackerConfig config,
        CancellationToken ct) =>
        GetOrAdd(
            tracker, config, "candidates", "",
            () => tracker.FetchCandidatesAsync(config, ct));

    public Task<IReadOnlyList<TrackedIssue>> FetchByStatesAsync(
        IIssueTracker tracker,
        IssueTrackerConfig config,
        IReadOnlyList<string> states,
        CancellationToken ct) =>
        GetOrAdd(
            tracker, config, "states", SetKey(states),
            () => tracker.FetchByStatesAsync(config, states, ct));

    public Task<IReadOnlyList<TrackedIssue>> FetchByIdsAsync(
        IIssueTracker tracker,
        IssueTrackerConfig config,
        IReadOnlyList<string> externalIds,
        CancellationToken ct) =>
        GetOrAdd(
            tracker, config, "ids", SetKey(externalIds),
            () => tracker.FetchByIdsAsync(config, externalIds, ct));

    private Task<IReadOnlyList<TrackedIssue>> GetOrAdd(
        IIssueTracker tracker,
        IssueTrackerConfig config,
        string operation,
        string selection,
        Func<Task<IReadOnlyList<TrackedIssue>>> factory)
    {
        tracker.ValidateDestination(config);
        // Adapters that accept credential-bearing URLs can still read them without a cache entry.
        if (Uri.TryCreate(config.BaseUrl, UriKind.Absolute, out var uri) && uri.UserInfo.Length > 0)
            return factory();

        var key = $"{operation}:{ConfigKey(config)}:{selection}";
        if (_entries.TryGetValue(key, out var existing))
            return existing;

        var created = factory();
        _entries[key] = created;
        return created;
    }

    private static string ConfigKey(IssueTrackerConfig config) =>
        string.Join(
            "|",
            config.Kind,
            config.BaseUrl,
            config.ProjectKey,
            config.Repository,
            SetKey(config.ActiveStates),
            config.ApiKeyEnv,
            config.Jql,
            OptionsKey(config.Options),
            SetKey(config.OperatorLogins ?? []));

    private static string SetKey(IEnumerable<string> values) =>
        string.Join(
            ",",
            values
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value.Trim())
                .Order(StringComparer.OrdinalIgnoreCase));

    private static string OptionsKey(IReadOnlyDictionary<string, string> options) =>
        string.Join(
            ",",
            options
                // The chosen URL is already represented by BaseUrl. An unused alias can
                // contain user information even when the chosen URL passed validation.
                .Where(option => !string.IsNullOrWhiteSpace(option.Key) && option.Key is not ("base_url" or "endpoint"))
                .Select(option => $"{option.Key.Trim()}={option.Value.Trim()}")
                .Order(StringComparer.Ordinal));
}
