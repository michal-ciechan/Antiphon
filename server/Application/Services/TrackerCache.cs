using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

public sealed class TrackerCache
{
    private readonly Dictionary<string, Task<IReadOnlyList<TrackedIssue>>> _entries = [];
    private readonly Dictionary<string, Task<TrackedIssueLookup>> _lookups = [];

    public Task<IReadOnlyList<TrackedIssue>> FetchCandidatesAsync(
        IIssueTracker tracker,
        IssueTrackerConfig config,
        CancellationToken ct) =>
        GetOrAdd(
            _entries,
            $"candidates:{ConfigKey(config)}",
            () => tracker.FetchCandidatesAsync(config, ct));

    public Task<IReadOnlyList<TrackedIssue>> FetchByStatesAsync(
        IIssueTracker tracker,
        IssueTrackerConfig config,
        IReadOnlyList<string> states,
        CancellationToken ct) =>
        GetOrAdd(
            _entries,
            $"states:{ConfigKey(config)}:{SetKey(states)}",
            () => tracker.FetchByStatesAsync(config, states, ct));

    public async Task<IReadOnlyList<TrackedIssue>> FetchByIdsAsync(
        IIssueTracker tracker,
        IssueTrackerConfig config,
        IReadOnlyList<string> externalIds,
        CancellationToken ct) =>
        (await LookUpByIdsAsync(tracker, config, externalIds, ct)).Issues;

    public Task<TrackedIssueLookup> LookUpByIdsAsync(
        IIssueTracker tracker,
        IssueTrackerConfig config,
        IReadOnlyList<string> externalIds,
        CancellationToken ct) =>
        GetOrAdd(
            _lookups,
            $"{ConfigKey(config)}:{SetKey(externalIds)}",
            () => tracker.LookUpByIdsAsync(config, externalIds, ct));

    private static Task<T> GetOrAdd<T>(
        Dictionary<string, Task<T>> entries,
        string key,
        Func<Task<T>> factory)
    {
        if (entries.TryGetValue(key, out var existing))
            return existing;

        var created = factory();
        entries[key] = created;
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
                .Where(option => !string.IsNullOrWhiteSpace(option.Key))
                .Select(option => $"{option.Key.Trim()}={option.Value.Trim()}")
                .Order(StringComparer.Ordinal));
}
