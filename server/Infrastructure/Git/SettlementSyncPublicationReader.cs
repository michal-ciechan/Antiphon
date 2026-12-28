using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using LibGit2Sharp;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>Read-only publication evidence for the bounded settlement sweep.</summary>
public sealed class SettlementSyncPublicationReader(ILandingGit git, ILogger<SettlementSyncPublicationReader> logger)
    : ISettlementSyncPublicationReader
{
    private const int MaxUnpublishedCommits = 4096;

    public async Task<HashSet<Guid>> FindPublishedAsync(IReadOnlyList<DueSettlementSyncDebt> due,
        TimeProvider clock, CancellationToken ct)
    {
        var published = new HashSet<Guid>();
        var landingState = new AgentTaskLandingState();
        foreach (var group in due.Where(row => !string.IsNullOrWhiteSpace(row.Debt.RepositoryPath)
            && GitObjectId.IsFull(row.Debt.SourceSha)).GroupBy(row => row.Debt.RepositoryPath!))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var repo = new Repository(group.Key);
                var stashed = StashedBranches(repo, ct);
                var candidates = new List<Candidate>();
                var commits = new Dictionary<string, Commit?>(StringComparer.Ordinal);
                var required = new Dictionary<string, Commit>(StringComparer.Ordinal);
                foreach (var row in group)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (row.Debt.FullRef is not { } branch || !branch.StartsWith("refs/heads/", StringComparison.Ordinal)
                            || stashed.Contains(branch)) continue;
                        var source = FindCommit(repo, commits, row.Debt.SourceSha!);
                        if (source is null) continue;
                        var receipt = row.Landings.FirstOrDefault(landingState.HasPublication);
                        var checkout = ReadCheckout(row.Debt.WorktreePath);
                        // A detached or switched HEAD says nothing about work left on the task branch.
                        var reference = repo.Refs[branch];
                        var tip = reference?.ResolveToDirectReference()?.TargetIdentifier;
                        if ((checkout.Path is not null || reference is not null) && !GitObjectId.IsFull(tip)) continue;
                        var toProve = new HashSet<string>(StringComparer.Ordinal);
                        if (receipt is null) toProve.Add(source.Sha);
                        foreach (var sha in new[] { checkout.Head, tip })
                        {
                            if (sha is null || receipt is not null && (sha == receipt.OriginalSourceSha
                                || sha == receipt.VerifiedSourceSha || sha == receipt.TargetBeforeSha
                                || sha == receipt.ObservedRemoteTargetSha)) continue;
                            toProve.Add(sha);
                        }
                        foreach (var sha in toProve)
                            required.TryAdd(sha, FindCommit(repo, commits, sha) ?? throw new IOException("missing_commit"));
                        candidates.Add(new(row.Debt.Id, toProve, checkout.Path));
                    }
                    catch (Exception ex) when (IsUnreadable(ex))
                    {
                        logger.LogDebug("Settlement sync debt {DebtId} publication evidence unreadable ({Type})",
                            row.Debt.Id, ex.GetType().Name);
                    }
                }

                HashSet<string> onMaster;
                try { onMaster = CommitsOnMaster(repo, required, ct); }
                catch (Exception ex) when (IsUnreadable(ex))
                {
                    logger.LogDebug("Settlement sync master ancestry unreadable ({Type})", ex.GetType().Name);
                    onMaster = [];
                }
                string? commonDirectory = null;
                var cleanCheckouts = new Dictionary<string, bool>(StringComparer.Ordinal);
                foreach (var candidate in candidates)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!candidate.ToProve.IsSubsetOf(onMaster)) continue;
                    try
                    {
                        if (candidate.Checkout is { } checkout)
                        {
                            if (!cleanCheckouts.TryGetValue(checkout, out var clean))
                            {
                                cleanCheckouts[checkout] = false;
                                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2), clock);
                                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                                commonDirectory ??= await git.CommonDirectoryAsync(group.Key, budget.Token);
                                cleanCheckouts[checkout] = clean = await git.CommonDirectoryAsync(checkout, budget.Token) == commonDirectory
                                    && await IsCleanAsync(checkout, budget.Token) && !budget.IsCancellationRequested;
                            }
                            if (!clean) continue;
                        }
                        published.Add(candidate.DebtId);
                    }
                    catch (Exception ex) when (IsUnreadable(ex) || ex is OperationCanceledException && !ct.IsCancellationRequested)
                    {
                        logger.LogDebug("Settlement sync debt {DebtId} checkout unreadable ({Type})",
                            candidate.DebtId, ex.GetType().Name);
                    }
                }
            }
            catch (Exception ex) when (IsUnreadable(ex))
            {
                logger.LogDebug("Settlement sync publication repository unreadable ({Type})", ex.GetType().Name);
            }
        }
        return published;
    }

    private static Commit? FindCommit(Repository repo, Dictionary<string, Commit?> commits, string sha) =>
        commits.TryGetValue(sha, out var commit) ? commit : commits[sha] = repo.Lookup<Commit>(new ObjectId(sha));

    private static HashSet<string> StashedBranches(Repository repo, CancellationToken ct)
    {
        var branches = new HashSet<string>(StringComparer.Ordinal);
        if (repo.Refs["refs/stash"] is null) return branches;
        foreach (var stash in repo.Stashes)
        {
            ct.ThrowIfCancellationRequested();
            // Git uses "WIP on <branch>:" or "On <branch>:" with a custom message.
            var message = stash.Message;
            var start = message.StartsWith("WIP on ", StringComparison.Ordinal) ? 7
                : message.StartsWith("On ", StringComparison.Ordinal) ? 3 : -1;
            var end = message.IndexOf(':');
            if (start < 0 || end <= start) throw new IOException("unreadable_stash");
            branches.Add("refs/heads/" + message[start..end]);
        }
        if (branches.Count == 0) throw new IOException("unreadable_stash");
        return branches;
    }

    private static (string? Path, string? Head) ReadCheckout(string? path)
    {
        if (path is { Length: > 0 })
        {
            FileAttributes? attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException) { attributes = null; }
            catch (DirectoryNotFoundException) { attributes = null; }
            if (attributes is { } existing)
            {
                if ((existing & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new IOException("invalid_desktop_checkout");
                using var checkout = new Repository(path);
                if (checkout.Info.IsBare || checkout.Info.CurrentOperation != CurrentOperation.None
                    || checkout.Head.Tip is not { } tip)
                    throw new IOException("unreadable_desktop_checkout");
                return (path, tip.Sha);
            }
        }

        return (null, null);
    }

    private static HashSet<string> CommitsOnMaster(Repository repo, Dictionary<string, Commit> required, CancellationToken ct)
    {
        if (required.Count == 0 || repo.Network.Remotes["origin"] is null
            || repo.Lookup<Commit>("refs/remotes/origin/master") is not { } master)
            return [];
        // Subtract the tracking tip once for the entire batch. A bounded or failed walk proves no
        // negative result, so absence from an incomplete walk can never clear a row.
        var outsideMaster = repo.Commits.QueryBy(new CommitFilter
        {
            IncludeReachableFrom = required.Values.ToArray(),
            ExcludeReachableFrom = master,
            SortBy = CommitSortStrategies.None,
        });
        var visited = 0;
        foreach (var commit in outsideMaster)
        {
            ct.ThrowIfCancellationRequested();
            required.Remove(commit.Sha);
            if (required.Count == 0 || ++visited > MaxUnpublishedCommits) return [];
        }
        return new(required.Keys, StringComparer.Ordinal);
    }

    private async Task<bool> IsCleanAsync(string checkout, CancellationToken ct)
    {
        var status = await git.StatusWithStandardErrorAsync(checkout,
            ["-c", "core.longpaths=true", "status", "--porcelain=v1", "--untracked-files=all",
                "--ignored=matching", "--ignore-submodules=none"], ct);
        if (!status.Succeeded || status.WroteStandardError || status.Output.Length != 0)
            return false;
        var flags = await git.RunAsync(checkout, ["ls-files", "-v", "-z"], ct);
        return flags.Succeeded && !flags.WroteStandardError
            && flags.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).All(entry => entry.StartsWith("H ", StringComparison.Ordinal));
    }

    private static bool IsUnreadable(Exception ex) => ex is IOException or TimeoutException or UnauthorizedAccessException
        or LibGit2SharpException or ArgumentException or System.ComponentModel.Win32Exception;

    private sealed record Candidate(Guid DebtId, HashSet<string> ToProve, string? Checkout);
}
