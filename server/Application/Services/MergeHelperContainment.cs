using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2448 D-4/D-5: whether a Succeeded Merge helper may supersede its owner's pending NeedsResolution land
/// request. Supersede only when the fetched destination contains the reviewed SHA R and that publication is
/// Preserved: R itself, or a merge whose second parent is R, on the destination's first-parent history. Every
/// other answer leaves the request open. The helper's report is never read; the fetched objects decide.
/// One lease try, never a wait; the land's own <see cref="ILandingGit"/>.
/// </summary>
internal static class MergeHelperContainment
{
    internal const string UnconfirmedCode = "merge_helper_containment_unconfirmed";

    /// <summary>CARD-2583 D-5: a land child reported done, yet the target lacks R and the owner branch never moved.</summary>
    internal const string UnpublishedCode = "merge_helper_unpublished";
    private const int FirstParentWalkLimit = 1000;

    internal enum Verdict { Supersede, Uncontained, Unconfirmed }

    internal enum PushedClass { Unknown, Preserved, IndexOnly, ContentEdit }

    internal sealed record Result(Verdict Verdict, string Target, string? TargetTip = null, string? Pushed = null,
        PushedClass Class = PushedClass.Unknown, IReadOnlyList<string>? Changed = null, string? Reason = null);

    public static async Task<Result> ReadAsync(ILandingGit? git, IRepositoryMutationLease? leases, AgentTask owner,
        AgentTaskLandRequest request, CancellationToken ct)
    {
        var target = BranchName(owner.MergeTargetRef ?? "master");
        var reviewed = request.ExpectedSourceSha;
        if (!GitObjectId.IsFull(reviewed))
            return new(Verdict.Unconfirmed, target, Reason: "the request's expected source SHA is not a full object id");
        if (git is null || leases is null || string.IsNullOrWhiteSpace(owner.RepoPath))
            return new(Verdict.Unconfirmed, target, Reason: "no repository git is available to this settlement");
        var repo = owner.RepoPath!;

        await using var lease = await leases.TryAcquireAsync(repo,
            new RepositoryLeaseOwnerTag(owner.Id, RepositoryLeasePurposes.WorktreeSettlement), ct);
        if (lease is null)
            return new(Verdict.Unconfirmed, target, Reason: "the repository mutation lease is held elsewhere");

        return await ReadTargetAsync(git, repo, target, reviewed!, owner.WorktreeBranch, ct);
    }

    /// <summary>Under the repository lease. Only helper settlement needs to classify an uncontained branch.</summary>
    internal static async Task<Result> ReadTargetAsync(ILandingGit git, string repo, string target,
        string reviewed, string? classifyBranch, CancellationToken ct)
    {
        var tip = await FetchAsync(git, repo, target, ct);
        if (tip is null)
            return new(Verdict.Unconfirmed, target, Reason: $"fetching {target} from origin failed");
        var ancestor = await git.RunAsync(repo, ["merge-base", "--is-ancestor", reviewed, tip], ct);
        if (ancestor.ExitCode is not (0 or 1))
            return new(Verdict.Unconfirmed, target, tip, Reason: "merge-base --is-ancestor failed");

        if (ancestor.ExitCode == 0)
        {
            // Contained: find the publication on the destination's first-parent history.
            var walk = await git.RunAsync(repo,
                ["rev-list", "--first-parent", "--parents", $"--max-count={FirstParentWalkLimit}", tip], ct);
            if (!walk.Succeeded)
                return new(Verdict.Unconfirmed, target, tip, Reason: "rev-list of the destination failed");
            foreach (var line in walk.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var ids = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (IsPreserved(ids, reviewed))
                    return new(Verdict.Supersede, target, tip, ids[0], PushedClass.Preserved);
            }
            return new(Verdict.Uncontained, target, tip, Reason:
                $"{target} contains {reviewed} only through a commit that is neither {reviewed} nor a merge of it");
        }

        // Not contained: classify what the helper pushed to the owner branch against R.
        if (classifyBranch is not { Length: > 0 } branch || await FetchAsync(git, repo, branch, ct) is not { } pushed)
            return new(Verdict.Uncontained, target, tip);
        var parents = await git.RunAsync(repo, ["rev-list", "--parents", "--max-count=1", pushed], ct);
        if (parents.Succeeded && IsPreserved(parents.Output.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries), reviewed))
            return new(Verdict.Uncontained, target, tip, pushed, PushedClass.Preserved);
        var diff = await git.RunAsync(repo, ["diff", "--name-only", "-z", reviewed, pushed], ct);
        if (!diff.Succeeded)
            return new(Verdict.Uncontained, target, tip, pushed);
        var changed = diff.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return new(Verdict.Uncontained, target, tip, pushed,
            DerivedImpactIndexRegen.IsOnlyIndex(changed) ? PushedClass.IndexOnly : PushedClass.ContentEdit, changed);
    }

    /// <summary>Under the lease, after finding the publication on the target. Null means the carrier covers R.</summary>
    internal static async Task<string?> CarrierErrorAsync(ILandingGit git, string repo, string targetRef,
        string targetTip, string published, string reviewed, CancellationToken ct)
    {
        if (published == reviewed) return null;
        var missing = await MissingPatchesAsync(git, repo, targetTip, reviewed, ct);
        if (missing is null) return $"Reviewed patch evidence unreadable on {targetRef}";
        if (missing.Length > 0)
        {
            const int limit = 5;
            var suffix = missing.Length > limit ? $", ... and {missing.Length - limit} more" : "";
            return $"Reviewed commits missing from {targetRef}: {string.Join(",", missing.Take(limit))}{suffix}";
        }

        return await TreeErrorAsync(git, repo, published, reviewed, null, ct);
    }

    internal sealed record MergeTree(string Tip, string? Tree, string[] Conflicts)
    {
        public bool HasContentConflict => Conflicts.Length > 0 && Conflicts is not [DerivedImpactIndexRegen.RelativePath];
    }

    internal static async Task<MergeTree> ReadMergeTreeAsync(ILandingGit git, string repo, string tip,
        string reviewed, CancellationToken ct)
    {
        var merge = await git.RunAsync(repo,
            ["merge-tree", "--write-tree", "--name-only", "--no-messages", "-z", tip, reviewed], ct);
        var fields = merge.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (merge.ExitCode is not (0 or 1) || fields.Length == 0 || !GitObjectId.IsFull(fields[0])
            || merge.Succeeded != (fields.Length == 1))
            return new(tip, null, []);
        return new(tip, fields[0], fields[1..]);
    }

    internal static async Task<string?> TreeErrorAsync(ILandingGit git, string repo, string published,
        string reviewed, MergeTree? targetMerge, CancellationToken ct)
    {
        // A clean target merge is authoritative: merging again can conflict on adjacent edits
        // or miss a deletion made only in a merge. If the target conflicts, require the replay
        // to absorb review. A published helper has only this latter, strict proof.
        var landing = targetMerge is not null;
        var kind = landing ? "landing" : "carrier";
        var merge = targetMerge is null || targetMerge.HasContentConflict && targetMerge.Tip != published
            ? await ReadMergeTreeAsync(git, repo, published, reviewed, ct) : targetMerge;
        if (merge.Tree is null)
            return $"Merge tree evidence unreadable for {kind} {published}";
        if (merge.HasContentConflict || !landing && merge.Conflicts.Length > 0)
            return $"Reviewed {reviewed} conflicts with {kind} tree {published} in "
                + AgentTaskLandingProtocol.ConflictFileSummary(merge.Conflicts);

        var tree = await git.RunAsync(repo, ["rev-parse", "--verify", published + "^{tree}"], ct);
        var publishedTree = tree.Output.Trim();
        if (!tree.Succeeded || !GitObjectId.IsFull(publishedTree))
            return $"Published tree unreadable for {kind} {published}";
        if (merge.Tree == publishedTree) return null;

        // An index-only conflict can accompany a cleanly merged change elsewhere.
        // Compare the full result before letting landing's existing index handling proceed.
        var diff = await git.RunAsync(repo,
            ["diff", "--name-only", "--no-renames", "--ignore-submodules=none", "-z", published, merge.Tree], ct);
        var paths = diff.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (landing && diff.Succeeded && paths is [DerivedImpactIndexRegen.RelativePath])
            return null;
        var detail = diff.Succeeded && paths.Length > 0 ? ": " + AgentTaskLandingProtocol.ConflictFileSummary(paths) : "";
        return $"Reviewed {reviewed} would modify {kind} tree {published}{detail}";
    }

    /// <summary>Only the fetched target can prove the reviewed patches. Null means unreadable evidence.</summary>
    private static async Task<string[]?> MissingPatchesAsync(ILandingGit git, string repo, string target,
        string reviewed, CancellationToken ct)
    {
        // Cherry omits merges. Inventory the range first so neither a merge nor an incomplete
        // answer can be mistaken for a complete set of equivalent patches.
        var range = await git.RunAsync(repo, ["rev-list", "--parents", $"{target}..{reviewed}"], ct);
        if (!range.Succeeded) return null;
        var linear = new HashSet<string>();
        var missing = new List<string>();
        foreach (var row in range.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var ids = row.TrimEnd('\r').Split(' ');
            if (!ids.All(GitObjectId.IsFull)) return null;
            if (ids.Length > 2) missing.Add(ids[0]);
            else if (!linear.Add(ids[0])) return null;
        }
        if (linear.Count == 0) return missing.ToArray();

        var cherry = await git.RunAsync(repo, ["cherry", target, reviewed], ct);
        if (!cherry.Succeeded) return null;
        foreach (var row in cherry.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = row.TrimEnd('\r');
            if (line is not ['+' or '-', ' ', ..] || !linear.Remove(line[2..])) return null;
            if (line[0] == '+') missing.Add(line[2..]);
        }
        return linear.Count == 0 ? missing.ToArray() : null;
    }

    /// <summary>D-5 Preserved: <c>P == R</c>, or P has at least two parents and <c>P^2 == R</c>.</summary>
    internal static bool IsPreserved(IReadOnlyList<string> commitAndParents, string reviewed) =>
        commitAndParents.Count > 0 && string.Equals(commitAndParents[0], reviewed, StringComparison.OrdinalIgnoreCase)
        || commitAndParents.Count >= 3 && string.Equals(commitAndParents[2], reviewed, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// CARD-2583 D-3/D-4: a land child's done published nothing when the destination does not contain R and the owner
    /// branch is still R. Every other answer, an unconfirmed one included, is null (fail open).
    /// </summary>
    public static string? Unpublished(Result result, AgentTask helper, AgentTask owner, AgentTaskLandRequest request)
    {
        if (result.Verdict != Verdict.Uncontained
            || !string.Equals(result.Pushed, request.ExpectedSourceSha, StringComparison.OrdinalIgnoreCase))
            return null;
        var where = string.IsNullOrWhiteSpace(helper.RemoteWorktreePath)
            ? helper.WorktreePath ?? "the helper's worktree"
            : $"runner mirror {helper.RemoteWorktreePath} on {helper.RunnerId}";
        return $"{UnpublishedCode}: land resolver {DelegationReportFormatter.Short(helper.Id)} reported done, but "
            + $"{result.Target} {result.TargetTip ?? "(unread)"} does not contain reviewed {request.ExpectedSourceSha} and "
            + $"owner branch {owner.WorktreeBranch} is still at it, so nothing was published. Any resolution stays "
            + $"uncommitted in {where}; land request {request.Id:N} stays NeedsResolution.";
    }

    /// <summary>The Warning and Conflicted text when the helper succeeded but the request stays open.</summary>
    public static string Describe(Result result, AgentTask helper, AgentTask owner, AgentTaskLandRequest request)
    {
        var helperId = DelegationReportFormatter.Short(helper.Id);
        var reviewed = request.ExpectedSourceSha ?? "null";
        if (result.Verdict == Verdict.Unconfirmed)
            return $"{UnconfirmedCode}: merge helper {helperId} succeeded, but the server could not confirm that "
                + $"{result.Target} contains reviewed {reviewed} ({result.Reason}). Land request {request.Id:N} stays "
                + "NeedsResolution and the owner stays Blocked.";
        var text = $"Merge helper {helperId} succeeded, but {result.Target} {result.TargetTip ?? "(unread)"} does not "
            + $"publish reviewed {reviewed}; land request {request.Id:N} stays NeedsResolution.";
        if (result.Reason is { } reason)
            text += $" {reason}.";
        var branch = owner.WorktreeBranch ?? "the owner branch";
        // Review r1 advisory: the open request pins R, so a plain land of a successor is refused.
        var ownerId = DelegationReportFormatter.Short(owner.Id);
        var successor = result.Pushed ?? "<new-sha>";
        var recovery = $" While this request is open, a plain land {ownerId} --expected-source-sha {successor} fails with "
            + $"land_request_identity_conflict; only a recovery land (land {ownerId} --expected-source-sha {successor} "
            + "--from-task <task>, Code owners only) gets through.";
        return result.Class switch
        {
            PushedClass.IndexOnly => text + $" The helper pushed {result.Pushed} to {branch}, which differs from "
                + $"{reviewed} only in {DerivedImpactIndexRegen.RelativePath}; no new Review is required, and the land "
                + "regenerates that index itself.",
            PushedClass.ContentEdit => text + $" The helper pushed {result.Pushed} to {branch}, which changes "
                + $"{AgentTaskLandingProtocol.ConflictFileSummary(result.Changed ?? [], 1200)}; the next land needs a "
                + $"Review whose ReviewedSourceSha is {result.Pushed}.",
            _ => text + $" Publish it with a Merge-role task that merges {reviewed} into {result.Target}, or retry the helper.",
        } + recovery;
    }

    internal static async Task<string?> FetchAsync(ILandingGit git, string repo, string branch, CancellationToken ct)
    {
        branch = BranchName(branch);
        var tracking = "refs/remotes/origin/" + branch;
        var fetch = await git.RunAsync(repo,
            ["fetch", "--no-tags", "--quiet", "--no-write-fetch-head", "origin", $"+refs/heads/{branch}:{tracking}"], ct);
        if (!fetch.Succeeded) return null;
        var tip = await git.RunAsync(repo, ["rev-parse", "--verify", "--quiet", tracking + "^{commit}"], ct);
        var sha = tip.Output.Trim();
        return tip.Succeeded && GitObjectId.IsFull(sha) ? sha : null;
    }

    private static string BranchName(string reference) =>
        reference.StartsWith("refs/heads/", StringComparison.Ordinal) ? reference["refs/heads/".Length..] : reference;
}
