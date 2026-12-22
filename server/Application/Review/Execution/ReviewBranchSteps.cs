using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Execution;

public sealed record BaseCheck(string ReviewedBase, string MergeBase, string Tip, int BehindBy, bool KeepUpToDate);

public sealed record BaseDriftOutput(
    string ComparedBase,
    string Tip,
    IReadOnlyList<string> BaseFiles,
    IReadOnlyList<string> Overlap,
    double? Probability,
    string Verdict,
    string? Steer);

public sealed record BranchUpdateOutput(string Origin, string FromHead, string? NewHead, string Result, string? Message);

/// <summary>What <c>merge</c> did: <c>merged</c>, <c>refused</c> or <c>unsupported</c>, at which head and how.</summary>
public sealed record MergeOutput(string Result, string HeadSha, string Method, string? MergeSha, string? Message);

/// <summary>Branch maintenance (design 4.12, 4.13): base-moved, base-drift, update-branch and merge.</summary>
public static class ReviewBranchSteps
{
    public const string BaseDriftQuestion = "base_change_affects_pr";

    /// <summary>
    /// Base moved (design 4.12, D-37 option B), no model call: with <c>keepUpToDate</c> the branch's
    /// merge base is compared with the base tip, so <c>moved</c> (the base moved since the reviewed
    /// base) and <c>behind</c> (it did not, but the branch lacks base commits) are told apart;
    /// without it the reviewed base is compared with the tip.
    /// </summary>
    public static async Task<NodeResult> CheckBaseMovedAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var keep = walk.Policy.KeepUpToDate;
        var reviewed = walk.Iteration.BaseSha ?? walk.Run.Subject.BaseSha;
        var state = await walk.Host.GetBranchStateAsync(walk.Binding.Target, walk.Run.Subject.BaseRef, walk.HeadSha, ct);
        walk.Run.BaseTipSha = state.BaseTipSha;
        var tip = state.BaseTipSha;
        string outcome;
        if (keep)
            outcome = Same(state.MergeBaseSha, tip) ? "unchanged" : !Same(reviewed, tip) ? "moved" : "behind";
        else
            outcome = Same(reviewed, tip) ? "unchanged" : "moved";
        var summary = outcome switch
        {
            "unchanged" => $"The base tip {ReviewIntake.Short(tip)} is the {(keep ? "merge base" : "reviewed base")}: nothing to update",
            "moved" => $"The base moved {ReviewIntake.Short(reviewed)} -> {ReviewIntake.Short(tip)} since the review ({state.BehindBy} commits behind)",
            _ => $"The base has not moved since the review, but the branch is {state.BehindBy} commits behind {ReviewIntake.Short(tip)}",
        };
        return NodeResult.Ok(outcome, summary, new BaseCheck(reviewed, state.MergeBaseSha, tip, state.BehindBy, keep));
    }

    /// <summary>
    /// Base drift (design 4.13): a code-only prefilter (do the base commits touch the PR's files or a
    /// contract glob?) and, only on overlap, one yes/no decision; <c>affected</c> at or above
    /// <c>baseDrift.affectedThreshold</c>. An affected verdict withdraws the approval (D-38) and
    /// carries a rebase steer into the re-review.
    /// </summary>
    public static async Task<NodeResult> BaseDriftAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        if (ReviewWalk.Output<ApprovalStep<BaseDriftOutput>>(execution) is { Output: not null } saved)
            return await walk.CompleteApprovalAsync(execution, saved, ct);

        var policy = walk.Policy;
        var reviewed = walk.Iteration.BaseSha ?? walk.Run.Subject.BaseSha;
        var state = await walk.Host.GetBranchStateAsync(walk.Binding.Target, walk.Run.Subject.BaseRef, walk.HeadSha, ct);
        var compared = policy.KeepUpToDate && state.MergeBaseSha.Length > 0 ? state.MergeBaseSha : reviewed;
        walk.Run.BaseTipSha = state.BaseTipSha;
        var tip = state.BaseTipSha;
        if (Same(compared, tip))
            return NodeResult.Ok("unaffected", "The base has no commits the branch lacks", new BaseDriftOutput(compared, tip, [], [], null, "unaffected", null));

        var comparison = await walk.Host.CompareAsync(walk.Binding.Target, compared, tip, ct);
        var baseFiles = comparison.Files.Select(f => f.Path).Distinct(StringComparer.Ordinal).ToList();
        var prFiles = (await walk.Host.ListChangedFilesAsync(walk.Binding.Target, walk.WholeRange, ct)).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var contracts = new Matcher(StringComparison.OrdinalIgnoreCase);
        contracts.AddIncludePatterns(policy.EffectiveContractGlobs);
        var overlap = baseFiles.Where(f => prFiles.Contains(f) || contracts.Match(f).HasMatches).ToList();
        var range = $"{ReviewIntake.Short(compared)}..{ReviewIntake.Short(tip)}";
        if (overlap.Count == 0)
        {
            return NodeResult.Ok("unaffected", $"Base {range} touches {baseFiles.Count} files, none of the PR's or a contract path: unaffected, no model call",
                new BaseDriftOutput(compared, tip, baseFiles, [], null, "unaffected", null));
        }

        var stateText = new StringBuilder()
            .Append("PR: ").AppendLine(walk.Run.Subject.Title)
            .AppendLine("Files the PR changes:").AppendLine(string.Join('\n', prFiles.Order(StringComparer.Ordinal)))
            .Append("Base commits ").Append(range).AppendLine(" change these files that overlap the PR or a contract path:")
            .AppendLine(string.Join('\n', overlap))
            .AppendLine("All files the base commits change:").AppendLine(string.Join('\n', baseFiles))
            .ToString();
        var decided = await walk.Services.GetRequiredService<DecisionChain>().DecideAsync(
            walk.ChainName(node),
            new DecisionRequest(stateText, [DecisionQuestion.Noul(BaseDriftQuestion, "Could these base changes affect this PR?")]), ct);
        var usage = NodeUsage.From(decided);
        if (!decided.Answers.TryGetValue(BaseDriftQuestion, out var answer) || answer.Refused)
            return NodeResult.Fail($"Every entry refused '{BaseDriftQuestion}'.", usage);
        var p = ReviewIntakeSteps.YesProbability(answer);
        var affected = p >= policy.BaseDriftAffectedThreshold;
        string? steer = null;
        if (affected)
        {
            steer = $"Base moved {range}: review as if rebased onto the new base; check interactions with these files: {string.Join(", ", overlap)}.";
        }

        var outcome = affected ? "affected" : "unaffected";
        var summary = $"Base {range}: {overlap.Count} overlapping files; p(affects)={p:0.00} vs {policy.BaseDriftAffectedThreshold:0.00}: {outcome}";
        var output = new BaseDriftOutput(compared, tip, baseFiles, overlap, p, outcome, steer);
        if (!affected)
            return NodeResult.Ok(outcome, summary, output, usage);
        return await walk.CompleteApprovalAsync(execution, new ApprovalStep<BaseDriftOutput>(walk.HeadSha, CodeHostStatusState.Pending,
            $"Base moved {range}; re-reviewing before approval", outcome, summary, output, usage), ct);
    }

    /// <summary>
    /// Update branch (design 4.12): after <c>base-drift</c> (outcome <c>approved</c>) or an author
    /// opt-in from <c>await-fixes</c> (outcome <c>open</c>). With <c>keepUpToDate</c> the base is
    /// merged in through the code host; when the host reports the new head at once, the run accepts
    /// it as a base-only update and an approval carries forward to it. Without <c>keepUpToDate</c>
    /// it records <c>not-needed</c>; the clean-merge check comes later.
    /// </summary>
    public static async Task<NodeResult> UpdateBranchAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        if (ReviewWalk.Output<ApprovalStep<BranchUpdateOutput>>(execution) is { Output: not null } saved)
            return await walk.CompleteApprovalAsync(execution, saved, ct);

        var before = walk.Before(execution);
        var origin = before?.NodeId is { } previous && walk.Workflow.Node(previous)?.Kind == ReviewNodeKind.Wait ? "open" : "approved";
        var fromHead = walk.HeadSha;
        if (!walk.Policy.KeepUpToDate)
            return NodeResult.Ok(origin, "keepUpToDate is off: not-needed (the clean-merge check comes later)",
                new BranchUpdateOutput(origin, fromHead, null, "not-needed", null));
        if (!walk.Host.Capabilities.CanUpdateBranch || walk.Run.Subject.PrNumber is null)
            return NodeResult.Ok(origin, "The code host cannot update branches; the branch is left as it is",
                new BranchUpdateOutput(origin, fromHead, null, "unsupported", null));

        var update = await walk.Host.UpdateBranchAsync(walk.Binding.Target, fromHead, ct);
        var summary = new StringBuilder($"Asked the code host to bring {ReviewIntake.Short(fromHead)} up to date with the base"
            + (string.IsNullOrWhiteSpace(update.Message) ? "" : $" ({update.Message.Trim().TrimEnd('.')})"));
        if (update.NewHeadSha is { Length: > 0 } newHead && !Same(newHead, fromHead))
        {
            walk.Run.Subject.HeadSha = newHead;
            summary.Append($"; new head {ReviewIntake.Short(newHead)} (base-only)");
            if (origin == "approved")
            {
                summary.Append("; approval carried forward");
                return await walk.CompleteApprovalAsync(execution, new ApprovalStep<BranchUpdateOutput>(newHead,
                    CodeHostStatusState.Success, "Approval carried forward (base-only update)", origin, summary.ToString(),
                    new BranchUpdateOutput(origin, fromHead, newHead, "updated", update.Message)), ct);
            }
        }
        else if (update.NewHeadSha is null)
        {
            summary.Append("; the update is asynchronous, so its push is seen on the next Refresh");
        }

        return NodeResult.Ok(origin, summary.ToString(), new BranchUpdateOutput(origin, fromHead, update.NewHeadSha, "updated", update.Message));
    }

    /// <summary>
    /// Merge (design 4.12): reached once the merge gate passed (a person said merge, or the gate is off
    /// for the repo) and the branch is up to date. Asks the code host to merge the PR at the approved
    /// head with <c>Review:Policy:MergeMethod</c>; the host refuses a head that moved. The run then goes
    /// on to <c>await-merge</c>, which the code host's merged event closes. A refused merge fails the
    /// step and, with <c>onFailure: continue</c>, still parks the PR for a person to merge.
    /// </summary>
    public static async Task<NodeResult> MergeAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var head = walk.HeadSha;
        var method = walk.Policy.MergeMethod;
        if (!walk.Host.Capabilities.CanMerge || walk.Run.Subject.PrNumber is null)
            return NodeResult.Ok(null, "The code host cannot merge; left to the author", new MergeOutput("unsupported", head, method, null, null));

        // GitHub #337: under watch every awaited check must pass on the fresh merge read.
        var checks = ReviewChecksWait.For(walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy);
        if (checks.Mode == ReviewChecksWait.Watch && !walk.Run.DryRun)
        {
            var state = await ReviewChecksWait.ReadStateAsync(walk.Host, walk.Binding.Target, walk.Run.Subject.BaseRef, head, checks, ct);
            if (state.Verdict != ReviewChecksWait.Verdict.Passed)
                return NodeResult.Fail($"Not merging {ReviewIntake.Short(head)}: the awaited checks have not all passed ({state.Summary}). "
                    + "Under WaitForChecks watch, merge the PR once they pass.",
                    output: new MergeOutput("checks-not-passed", head, method, null, state.Summary));
        }

        CodeHostMerge merge;
        try
        {
            merge = await walk.Host.MergeAsync(walk.Binding.Target, head, method, ct);
        }
        catch (CodeHostException ex) when (ReviewGateApprovalReview.NeedsApprovingReview(ex.Message))
        {
            return await NeedsApprovingReviewAsync(walk, head, method, ex.Message, ct);
        }

        if (walk.Run.DryRun)
            return NodeResult.Ok(null, $"Dry run: would merge {ReviewIntake.Short(head)} by {method}; not sent (GitHub #88)",
                new MergeOutput("dry-run", head, method, null, merge.Message));
        if (!merge.Merged && ReviewGateApprovalReview.NeedsApprovingReview(merge.Message))
            return await NeedsApprovingReviewAsync(walk, head, method, merge.Message!, ct);
        if (!merge.Merged)
            return NodeResult.Fail($"The code host did not merge {ReviewIntake.Short(head)}: {merge.Message ?? "no reason given"}",
                output: new MergeOutput("refused", head, method, merge.MergeSha, merge.Message));
        return NodeResult.Ok(null,
            $"Merged {ReviewIntake.Short(head)} by {method}{(merge.MergeSha is { Length: > 0 } sha ? $" as {ReviewIntake.Short(sha)}" : "")}",
            new MergeOutput("merged", head, method, merge.MergeSha, merge.Message));
    }

    /// <summary>
    /// GitHub #343: a merge the code host refused because the PR lacks a required approving review. The reason is a run warning and a PR
    /// comment (not only the step's failure), and the step fails so <c>onFailure: continue</c> parks the PR for a person.
    /// </summary>
    private static async Task<NodeResult> NeedsApprovingReviewAsync(ReviewWalk walk, string head, string method, string detail, CancellationToken ct)
    {
        var why = ReviewGateApprovalReview.MergeRefusal(walk.Run.Subject.Host.ToString(), detail);
        walk.Warnings.Add(why);
        var url = ReviewRunUrl.Create(walk.Services.GetRequiredService<IOptions<ReviewSettings>>().Value.PublicBaseUrl, walk.Run.Id);
        await ReviewGateSummary.PostAsync(walk, ReviewGateSummary.MergeRefusedBody(why, url), "The merge refusal note", ct);
        return NodeResult.Fail($"Not merged {ReviewIntake.Short(head)}: {why}", output: new MergeOutput("needs-approving-review", head, method, null, detail));
    }

    private static bool Same(string? a, string? b) => !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
