using System.Collections.Concurrent;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

public sealed partial class ReviewTriggerSnapshot
{
    private readonly ConcurrentDictionary<(string Repo, string Base), CacheEntry<ReviewCodeOwners.OwnerFile?>> _ownerFiles = new();
    private readonly ConcurrentDictionary<(string Repo, string Base), CacheEntry<ReviewOwnerResolution>> _ownerFallbacks = new();
    private readonly ConcurrentDictionary<(string Repo, int? Pr, string Head, string Base), CacheEntry<IReadOnlyList<CodeHostChangedFile>>> _changedFiles = new();
    private readonly ConcurrentDictionary<(Guid Id, string Key, int? Revision, string? Content), CacheEntry<ReviewTriggerPaths.Compiled[]>> _patterns = new();

    public ReviewTriggerOutcome Decide(bool enrolled, ReviewTrackedState tracked, ReviewTriggerFacts facts,
        ReviewTriggerEvent trigger, IReadOnlyList<ReviewTriggerRule> rules, bool? passesPaths = null,
        IReadOnlyList<ReviewTriggerOverride>? overrides = null) =>
        ReviewTriggerResolver.Decide(enrolled, tracked, facts, trigger, rules, passesPaths, overrides, Compile);

    private static ReviewTriggerRule RepoFileRule(string id, string repo, ReviewRepoTriggerFile file) =>
        new(Guid.Empty, new(ReviewTriggerScope.Repo, id, "repo-file", DisplayName: repo), file.Triggers!,
            ContentVersion: file.AppliedFileSha);

    private static (Guid, string, int?, string?) PatternKey(ReviewTriggerRule rule) =>
        (rule.Id, rule.Origin.Key, rule.Origin.Revision, rule.ContentVersion);

    internal void RememberPatterns(ReviewTriggerRule rule, ReviewTriggerPaths.Compiled[] compiled) =>
        _patterns.TryAdd(PatternKey(rule), new(time.GetUtcNow().AddDays(1), new(() => Task.FromResult(compiled))));

    private ReviewTriggerPaths.Compiled[] Compile(ReviewTriggerRule rule) =>
        _patterns.GetOrAdd(PatternKey(rule), _ => new(time.GetUtcNow().AddDays(1),
            new(() => Task.FromResult(ReviewTriggerPaths.CompileRule(rule))))).Value.Value.GetAwaiter().GetResult();

    public Task<IReadOnlyList<CodeHostChangedFile>> ChangedFilesAsync(CodeHostBinding binding, CodeHostRange range, CancellationToken ct) =>
        CachedAsync(_changedFiles, (RepositoryCacheKey(binding), binding.Target.PrNumber, range.HeadSha, range.BaseSha),
            TimeSpan.FromMinutes(30), () => binding.Host.ListChangedFilesAsync(binding.Target, range, ct));

    private Task<ReviewCodeOwners.OwnerFile?> OwnerFileAsync(CodeHostBinding binding, string baseSha, CancellationToken ct) =>
        CachedAsync(_ownerFiles, (RepositoryCacheKey(binding), baseSha), TimeSpan.FromDays(1),
            () => ReviewCodeOwners.ReadRulesAsync(binding, baseSha, store, ct));

    /// <summary>
    /// GitHub #397: the owners CODEOWNERS on the PR's base gives its changed files; null when there is no CODEOWNERS. A failed read throws
    /// (<see cref="CodeHostException"/>) and is not remembered, unlike <see cref="OwnerFileAsync"/>'s.
    /// </summary>
    internal async Task<ReviewOwnerResolution?> CodeOwnersOfAsync(CodeHostBinding binding, CodeHostPullRequest pr, CancellationToken ct)
    {
        binding = binding with { Target = binding.Target with { Repository = pr.Repository } };
        return await ReviewCodeOwners.ReadRulesStrictAsync(binding, pr.BaseSha, store, ct) is { } file
            ? file.Resolve(PathsOf(await ChangedFilesAsync(binding, new(pr.BaseSha, pr.HeadSha), ct)))
            : null;
    }

    private static string RepositoryCacheKey(CodeHostBinding binding) =>
        binding.Target.Repository?.Key ?? $"{binding.Target.HostId}:{binding.Target.Repo}";

    public async Task<ReviewTriggerFacts> WithFilePolicyFactsAsync(CodeHostBinding binding, CodeHostPullRequest pr,
        ReviewTriggerFacts facts, CancellationToken ct)
    {
        binding = binding with { Target = binding.Target with { Repository = pr.Repository, PrNumber = pr.Number ?? binding.Target.PrNumber } };
        var files = await ChangedFilesAsync(binding, new(pr.BaseSha, pr.HeadSha), ct);
        var paths = PathsOf(files.Take(ReviewTriggerPaths.PathLimit)).Distinct(StringComparer.Ordinal).ToArray();
        var owners = new Dictionary<string, ReviewTriggerFileOwners>(StringComparer.Ordinal);
        if (paths.Length > 0)
        {
            var codeOwners = await OwnerFileAsync(binding, pr.BaseSha, ct);
            ReviewOwnerResolution? fallback = null;
            foreach (var file in paths)
            {
                var resolved = codeOwners?.Resolve([file]);
                if (resolved is not { Any: true })
                {
                    fallback ??= await OwnerFallbackAsync(binding, pr.BaseSha, codeOwners?.Location, ct);
                    owners[file] = new(fallback.Teams, fallback.Users, fallback.Source);
                    continue;
                }
                // GitHub #271: the primary owner is the first owner on the file's last matching CODEOWNERS line. Fallback owners
                // have no order, so ownerPosition: first never matches them.
                owners[file] = new(resolved.Teams, resolved.Users, resolved.Source,
                    PrimaryOwner(ReviewCodeOwners.OwnersOf(codeOwners!.Rules, file)));
            }
        }
        var fileCount = Math.Max(files.Count, pr.ChangedFileCount ?? 0);
        return facts with
        {
            ChangedPaths = PathsOf(files).ToArray(), FilePolicyPaths = paths, FileOwners = owners, ChangedFileCount = fileCount,
            ChangedLineCount = files.Sum(file => (long)file.Additions + file.Deletions) is var lines && lines < int.MaxValue ? (int)lines : int.MaxValue,
            FilesCutShort = fileCount > ReviewTriggerPaths.PathLimit,
        };
    }

    private async Task<ReviewOwnerResolution> OwnerFallbackAsync(CodeHostBinding binding, string baseSha, string? codeOwnersPath,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var repo = binding.Target.Repo;
        var settings = scope.ServiceProvider.GetRequiredService<IOptions<ReviewSettings>>().Value.Owners;
        if (!settings.UsesExtensions(repo))
            return await CachedAsync(_ownerFallbacks, (RepositoryCacheKey(binding), baseSha), TimeSpan.FromDays(1),
                () => ReviewCodeOwners.ResolveFallbackAsync(binding, repo, baseSha, codeOwnersPath, settings, null, ct));

        // Each snapshot rechecks registry admission. The registry owns result caching for extensions.
        var registry = scope.ServiceProvider.GetRequiredService<IReviewExtensionRegistry>();
        var result = await ReviewCodeOwners.ResolveFallbackAsync(binding, repo, baseSha, codeOwnersPath, settings, registry, ct);
        if (result.ExtensionCalls is { } calls)
            foreach (var call in calls)
                call.Log(logger);
        return result;
    }

    public static IEnumerable<string> PathsOf(IEnumerable<CodeHostChangedFile> files) =>
        files.SelectMany(file => file.PreviousPath is { } previous ? [file.Path, previous] : new[] { file.Path });

    /// <summary>GitHub #271: the first owner, as a team (<c>@org/team</c>) or a login; null when it is an e-mail address or there is none.</summary>
    internal static string? PrimaryOwner(IReadOnlyList<string> owners) =>
        owners.Select(owner => owner.Trim()).FirstOrDefault(owner => owner.Length > 0) is { } first
            ? ReviewCodeOwners.Split([first]) switch { ([var team], _) => team, (_, [var user]) => user, _ => null }
            : null;

    /// <summary>
    /// GitHub #271: a CODEOWNERS push can change the layer team; the next read fetches it again and reconciles selector enrollment.
    /// CARD-2575: only the default branch's copy goes (in memory and in the store); files at a commit never change, so they stay. It waits
    /// for a read in flight for the repository, so that read cannot write the old owners back after the push.
    /// </summary>
    internal async Task InvalidateOwnerFilesAsync(string repositoryId, CancellationToken ct)
    {
        var gate = OwnerGate(repositoryId);
        await gate.WaitAsync(ct);
        try
        {
            _layerTeams.TryRemove(repositoryId, out _);
            store?.Delete(ReviewCodeOwners.StoreNamespace, DefaultBranchOwnersKey(repositoryId));
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// CARD-2575: whether a push to the default branch may have changed CODEOWNERS. A listed edit (or none in a complete list) decides it;
    /// a push with commits the payload omits is compared once, <c>before...after</c>, and only a complete comparison from <c>before</c>
    /// itself with no CODEOWNERS path on either side of any change proves no change. Anything else (a missing ref or binding, a divergent,
    /// capped or failed comparison) counts as changed. A repository nothing here reads is not compared: dropping its copy costs nothing.
    /// </summary>
    internal async Task<bool> CodeOwnersChangedAsync(Snapshot snapshot, string id, string? repo, System.Text.Json.JsonElement payload,
        CancellationToken ct)
    {
        switch (ReviewWebhookEvents.CodeOwnersPushEvidence(payload))
        {
            case ReviewWebhookEvents.CodeOwnersEvidence.Touched:
                return true;
            case ReviewWebhookEvents.CodeOwnersEvidence.Untouched:
                return false;
        }
        if (repo is null || snapshot.ById(id) is null && !snapshot.HasTrackedRuns(id) && ConfiguredName(id) is null)
            return true;
        if (ReviewWebhookEvents.Str(payload, "before") is not { } before || !IsPushedSha(before)
            || ReviewWebhookEvents.Str(payload, "after") is not { } after || !IsPushedSha(after))
            return true;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var binding = scope.ServiceProvider.GetRequiredService<CodeHostRouter>().Resolve(ReviewHost.GitHub, repo, null, null, null);
            var target = binding.Target with { Repository = CodeHostRepositoryIdentity.Parse(id) };
            var comparison = await binding.Host.CompareAsync(target, before, after, ct);
            return !(comparison.FilesComplete
                && comparison.FromSha.Equals(before, StringComparison.OrdinalIgnoreCase)
                && comparison.MergeBaseSha.Equals(before, StringComparison.OrdinalIgnoreCase)
                && !PathsOf(comparison.Files).Any(ReviewCodeOwners.Locations.Contains));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not compare a push to {Repo}; its default branch's CODEOWNERS copy is dropped", repo);
            return true;
        }
    }

    private static bool IsPushedSha(string sha) => ReviewCodeOwners.IsCommitSha(sha) && sha.Any(ch => ch != '0');

    private void PruneFileCaches(Snapshot snapshot)
    {
        var now = time.GetUtcNow();
        Prune(_ownerFiles);
        Prune(_ownerFallbacks);
        Prune(_changedFiles);
        var currentPatterns = snapshot.Rules.Where(rule => !rule.Deleted && rule.Settings.Paths is { Count: > 0 })
            .Select(PatternKey).Concat(snapshot.Repositories
                .Where(repo => repo.RepoFile?.Triggers?.Paths is { Count: > 0 })
                .Select(repo => PatternKey(RepoFileRule(repo.RepositoryId, repo.FullName, repo.RepoFile!))))
            .ToHashSet();
        foreach (var pair in _patterns)
            if (pair.Value.Expires <= now && !currentPatterns.Contains(pair.Key))
                _patterns.TryRemove(pair);

        void Prune<TKey, T>(ConcurrentDictionary<TKey, CacheEntry<T>> cache) where TKey : notnull
        {
            foreach (var pair in cache)
                if (pair.Value.Expires <= now)
                    cache.TryRemove(pair);
        }
    }
}
