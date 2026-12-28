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

    public async Task<HashSet<Guid>> FindPublishedAsync(IReadOnlyList<DueSettlementSyncDebt> due, CancellationToken ct)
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
                var candidates = new List<Candidate>();
                var commits = new Dictionary<string, Commit?>(StringComparer.Ordinal);
                var required = new Dictionary<string, Commit>(StringComparer.Ordinal);
                foreach (var row in group)
                {
                    try
                    {
                        var source = FindCommit(repo, commits, row.Debt.SourceSha!);
                        if (source is null) continue;
                        var receipt = row.Landings.FirstOrDefault(landingState.HasPublication);
                        var checkout = ReadCheckout(repo, row.Debt);
                        var needsHeadProof = checkout.Head is not null && (receipt is null
                            || checkout.Head != receipt.OriginalSourceSha && checkout.Head != receipt.VerifiedSourceSha
                                && checkout.Head != receipt.TargetBeforeSha && checkout.Head != receipt.ObservedRemoteTargetSha);
                        if (needsHeadProof)
                        {
                            var head = FindCommit(repo, commits, checkout.Head!);
                            if (head is null) continue;
                            required.TryAdd(head.Sha, head);
                        }
                        if (receipt is null) required.TryAdd(source.Sha, source);
                        candidates.Add(new(row.Debt.Id, receipt is null ? source.Sha : null,
                            needsHeadProof ? checkout.Head : null, checkout.Path));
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
                    if (candidate.SourceToProve is { } source && !onMaster.Contains(source)
                        || candidate.HeadToProve is { } head && !onMaster.Contains(head))
                        continue;
                    try
                    {
                        if (candidate.Checkout is { } checkout)
                        {
                            if (!cleanCheckouts.TryGetValue(checkout, out var clean))
                            {
                                cleanCheckouts[checkout] = false;
                                commonDirectory ??= await git.CommonDirectoryAsync(group.Key, ct);
                                cleanCheckouts[checkout] = clean = await git.CommonDirectoryAsync(checkout, ct) == commonDirectory
                                    && await IsCleanAsync(checkout, ct);
                            }
                            if (!clean) continue;
                        }
                        published.Add(candidate.DebtId);
                    }
                    catch (Exception ex) when (IsUnreadable(ex))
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

    private static (string? Path, string? Head) ReadCheckout(Repository repo, AgentTaskSyncDebt debt)
    {
        if (debt.WorktreePath is { Length: > 0 } path)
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

        // A removed checkout or a ref-only debt may still have a desktop branch.
        if (debt.FullRef is not { } branch || !branch.StartsWith("refs/heads/", StringComparison.Ordinal))
            throw new IOException("invalid_desktop_branch");
        var reference = repo.Refs[branch];
        if (reference is null) return (null, null);
        var sha = reference.ResolveToDirectReference()?.TargetIdentifier;
        if (!GitObjectId.IsFull(sha)) throw new IOException("unreadable_desktop_branch");
        return (null, sha);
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

    private static bool IsUnreadable(Exception ex) => ex is IOException or UnauthorizedAccessException
        or LibGit2SharpException or ArgumentException or System.ComponentModel.Win32Exception;

    private sealed record Candidate(Guid DebtId, string? SourceToProve, string? HeadToProve, string? Checkout);
}
