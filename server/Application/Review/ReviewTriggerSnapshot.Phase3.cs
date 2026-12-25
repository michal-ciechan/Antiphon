using System.Collections.Concurrent;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

public sealed partial class ReviewTriggerSnapshot
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _repoFileGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _repoFileChecks = new(StringComparer.Ordinal);

    internal async Task<Snapshot> ObserveMetadataAsync(Snapshot snapshot, ReviewTriggerRepository repository, CancellationToken ct)
    {
        if (repository.Metadata is not { } metadata)
            return snapshot;
        var prior = snapshot.ById(repository.RepositoryId)?.Metadata;
        var sameTopics = metadata.Topics is null || prior?.Topics?.SequenceEqual(metadata.Topics) == true;
        var sameProperties = metadata.CustomProperties is null || prior?.CustomProperties is { } saved
            && saved.Count == metadata.CustomProperties.Count
            && metadata.CustomProperties.All(pair => saved.GetValueOrDefault(pair.Key)?.SequenceEqual(pair.Value) == true);
        if (sameTopics && sameProperties)
            return snapshot;
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>().ObserveRepositoryAsync(repository, ct);
        return await ReloadAsync(ct);
    }

    private async Task<bool> ReconcileSelectorsAsync(IReviewTriggerStore store, IReadOnlyList<ReviewTriggerRepository> repos,
        IReadOnlyList<ReviewTriggerRule> rules, CancellationToken ct)
    {
        var enrolling = rules.Where(rule => rule.Origin.Scope == ReviewTriggerScope.Org
            && rule.Settings.EnrollBySelector == true && rule.Settings.Selector is not null)
            .ToLookup(rule => rule.Origin.Key, StringComparer.OrdinalIgnoreCase);
        if (enrolling.Count == 0 && !repos.Any(repo => repo.EnrolledBy?.StartsWith("selector:", StringComparison.Ordinal) == true))
            return false;
        var configured = ReviewPollingState.ConfiguredRepositories(polling.Value).ToArray();
        var changed = false;
        foreach (var repo in repos)
        {
            var selectorOwned = repo.EnrolledBy?.StartsWith("selector:", StringComparison.Ordinal) == true;
            if (!selectorOwned && (HasEnrollment(repo) || ConfiguredName(repo.RepositoryId) is not null
                || configured.Any(entry => entry.Host == repo.Host && entry.Repo.Trim().Equals(repo.FullName, StringComparison.OrdinalIgnoreCase))))
                continue;
            var candidates = enrolling[repo.Owner].ToArray();
            var layer = KnownLayerTeam(repo);
            // GitHub #271: until the layer team is read, a layer-team selector cannot decide; leave the repo as it is. The snapshot
            // refresh reads it (WarmEnrollmentLayerTeamsAsync) and reconciles again.
            if (layer is null && candidates.Any(rule => rule.Settings.Selector!.LayerTeam is not null))
                continue;
            var match = candidates.FirstOrDefault(rule => rule.Settings.Selector!.Matches(repo, layer?.Team));
            var actor = match is null ? null : $"selector:{match.Origin.Key}";
            if (repo.Enrolled == (actor is not null) && repo.EnrolledBy == actor)
                continue;
            changed = true;
            await store.SetSelectorEnrollmentAsync(repo with
            {
                Enrolled = actor is not null, EnrolledBy = actor,
                EnrolledAt = actor is null ? null : time.GetUtcNow(),
            }, ct);
        }
        return changed;
    }

    /// <summary>GitHub #271: for explain, the selector that enrolled the repo; null when no selector did.</summary>
    public string? SelectorEnrollment(Snapshot snapshot, string id)
    {
        if (snapshot.ById(id) is not { Enrolled: true, EnrolledBy: { } actor } repo || !actor.StartsWith("selector:", StringComparison.Ordinal))
            return null;
        var key = actor["selector:".Length..];
        var selector = snapshot.Rules.FirstOrDefault(rule => !rule.Deleted && rule.Origin.Scope == ReviewTriggerScope.Org
            && rule.Origin.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && rule.Settings.EnrollBySelector == true)?.Settings.Selector;
        if (selector is null)
            return $"Enrolled by {actor}; that org rule no longer enrolls by selector.";
        var layer = selector.LayerTeam is null ? null : KnownLayerTeam(repo);
        return $"Enrolled by the {key} org rule's selector: {selector.Describe()}."
            + (layer?.Team is { } team ? $" The repo's layer team is {team} ({(layer.Source == "explicit" ? "set on the repo" : layer.Source)})." : "");
    }

    private static bool EnrollingByLayerTeam(ReviewTriggerRule rule) =>
        !rule.Deleted && rule.Origin.Scope == ReviewTriggerScope.Org && rule.Settings.EnrollBySelector == true
        && rule.Settings.Selector?.LayerTeam is not null;

    /// <summary>GitHub #271: whether the repo's selector enrollment can depend on its layer team.</summary>
    private bool EnrollsByLayerTeam(Snapshot snapshot, ReviewTriggerRepository repo) =>
        repo.LayerTeam is null && ConfiguredName(repo.RepositoryId) is null
        && (repo.EnrolledBy?.StartsWith("selector:", StringComparison.Ordinal) == true || !HasEnrollment(repo))
        && snapshot.Rules.Any(rule => EnrollingByLayerTeam(rule) && rule.Origin.Key.Equals(repo.Owner, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// GitHub #271: reads the layer team (cached a day, dropped on a CODEOWNERS push) of every repo whose enrollment a layer-team
    /// selector decides, and returns whether any became known or changed, so the caller reloads and reconciles enrollment.
    /// </summary>
    internal async Task<bool> WarmEnrollmentLayerTeamsAsync(Snapshot snapshot, CancellationToken ct)
    {
        if (!snapshot.Rules.Any(EnrollingByLayerTeam))
            return false;
        var changed = false;
        foreach (var repo in snapshot.Repositories.Where(repo => EnrollsByLayerTeam(snapshot, repo)))
        {
            var before = CachedLayerTeam(repo.RepositoryId);
            var after = await LayerTeamAsync(snapshot, new() { Host = repo.Host, Repo = repo.FullName }, repo.RepositoryId, ct);
            changed |= before is null ? CachedLayerTeam(repo.RepositoryId) is not null : before.Team != after.Team;
        }
        return changed;
    }

    internal async Task<Snapshot> RefreshRepoFileAsync(Snapshot snapshot, ReviewPollingRepo repo, string id,
        CancellationToken ct, string? pushedBranch = null)
    {
        if ((!IsEnrolled(snapshot, id, repo) && !snapshot.HasTrackedRuns(id)) || IsFresh(snapshot))
            return snapshot;

        var gate = _repoFileGates.GetOrAdd(id, _ => new(1, 1));
        await gate.WaitAsync(ct);
        DateTimeOffset? attemptedAt = null;
        try
        {
            snapshot = await GetAsync(ct);
            if ((!IsEnrolled(snapshot, id, repo) && !snapshot.HasTrackedRuns(id)) || IsFresh(snapshot))
                return snapshot;
            var prior = snapshot.ById(id)?.RepoFile;
            var checkedAt = time.GetUtcNow();
            if (pushedBranch is null)
                attemptedAt = checkedAt;

            await using var scope = scopes.CreateAsyncScope();
            var binding = scope.ServiceProvider.GetRequiredService<CodeHostRouter>().Resolve(repo.Host, repo.Repo, null, null, null);
            if (!binding.Host.Capabilities.CanReadFiles ||
                await binding.Host.ReadTemplateEvidenceAsync(binding.Target, CodeHostTemplateEvidence.DefaultBranch, "", ct)
                    is not { Count: > 0 } branches)
                return snapshot;
            var branch = branches[0];
            if (pushedBranch is not null && pushedBranch != branch)
                return snapshot;
            attemptedAt = checkedAt;
            var identity = CodeHostRepositoryIdentity.Parse(id);
            var target = binding.Target with { Repository = identity };
            var head = (await binding.Host.GetBranchStateAsync(target, branch, branch, ct)).BaseTipSha;
            if (string.IsNullOrEmpty(head))
                return snapshot;
            ReviewTriggerPaths.Compiled[]? compiled = null;
            var file = prior?.HeadSha == head ? prior with { CheckedAt = checkedAt }
                : ReviewTriggerRepoFile.Parse(head, await binding.Host.ReadFileAsync(target, head, ReviewTriggerRepoFile.Path, ct),
                    checkedAt, prior, out compiled);
            if (compiled is not null)
                RememberPatterns(RepoFileRule(id, repo.Repo, file), compiled);
            var repository = snapshot.ById(id) ?? new(repo.Host, id, repo.Repo, Owner(repo.Repo), false);
            await scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>().SaveRepoFileAsync(repository, file, ct);
            return await ReloadAsync(ct);
        }
        catch (CodeHostException ex)
        {
            logger.LogWarning(ex, "Could not refresh review trigger policy for {Repo}", repo.Repo);
            return snapshot;
        }
        finally
        {
            if (attemptedAt is { } attempt && !ct.IsCancellationRequested)
                _repoFileChecks[id] = attempt;
            gate.Release();
        }

        bool IsFresh(Snapshot current) => pushedBranch is null
            && (time.GetUtcNow() - _repoFileChecks.GetValueOrDefault(id) < TimeSpan.FromHours(1)
                || current.ById(id)?.RepoFile is { } cached && time.GetUtcNow() - cached.CheckedAt < TimeSpan.FromHours(1));
    }
}
