using System.Collections.Concurrent;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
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

    internal void InvalidateOwnerFiles(string repositoryId)
    {
        // GitHub #271: a CODEOWNERS push can change the layer team; the next refresh reads it again and reconciles selector enrollment.
        _layerTeams.TryRemove(repositoryId, out _);
        // GitHub #323: the stored copies go with the in-memory ones (the default branch's, and the repo's files at each commit).
        store?.Delete(ReviewCodeOwners.StoreNamespace, DefaultBranchOwnersKey(repositoryId));
        store?.DeletePrefix(ReviewCodeOwners.StoreNamespace, repositoryId + "@");
        foreach (var key in _ownerFiles.Keys)
            if (key.Repo == repositoryId)
                _ownerFiles.TryRemove(key, out _);
        foreach (var key in _ownerFallbacks.Keys)
            if (key.Repo == repositoryId)
                _ownerFallbacks.TryRemove(key, out _);
    }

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
