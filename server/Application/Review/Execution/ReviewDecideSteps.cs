using Antiphon.Server.Application.Interfaces;
using System.Text.Json;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Execution;

public sealed record RouteOutput(int Blocking, IReadOnlyList<string> BlockingKeys, int BotOnlyRounds, int Limit)
{
    /// <summary>
    /// GitHub #200: the still-open findings from earlier rounds, with whether each blocks and its fix verdict (those that block are in
    /// <see cref="BlockingKeys"/> too); null in outputs stored before it existed.
    /// </summary>
    public IReadOnlyList<ReviewCarriedFinding>? Carried { get; init; }

    /// <summary>GitHub #200: the <c>Rounds:CarryForward</c> rule the route counted by; null in outputs stored before it existed.</summary>
    public string? CarryForward { get; init; }
}

/// <summary>The approval question's answer; <see cref="PolicySource"/> is <c>instance</c> or the <c>Review:Policy:Repos</c> entry that applied.</summary>
public sealed record ApprovalVerdict(bool Required, IReadOnlyList<string> Reasons, IReadOnlyList<string> NotChecked, string PolicySource = "instance")
{
    /// <summary>GitHub #117: why no person is needed, rendered from the rule's or policy's template; null when none is configured or a person is needed.</summary>
    public string? Rationale { get; init; }

    /// <summary>GitHub #117: the facts the rationale and <c>RequireFacts</c> read; null when the change has none.</summary>
    public ReviewFactSet? Facts { get; init; }

    /// <summary>
    /// GitHub #198: each human-gate rule that was evaluated and did not fire, with why (<c>contract 2 &lt; 4</c>, <c>size M not in
    /// LargeSizes</c>); null in outputs stored before it existed.
    /// </summary>
    public IReadOnlyList<string>? Evaluated { get; init; }

    /// <summary>GitHub #227: <see cref="Reasons"/> as data (a check reason with its id, title and severity); null in older outputs.</summary>
    public IReadOnlyList<ReviewGateReason>? ReasonDetails { get; init; }

    /// <summary>
    /// GitHub #389: the lines added since the last reviewed head that no reviewer saw, each linked in the pull request's files view when
    /// the host has one; null when the change was covered (or in older outputs).
    /// </summary>
    public IReadOnlyList<ReviewCoverageHunk>? Unreviewed { get; init; }
}

/// <summary>An approval: the SHA it covers and the base it was reviewed against (design 4.10).</summary>
public sealed record ApprovalRecord(string ApprovedSha, string? ReviewedBase, string By, IReadOnlyList<string> NotChecked)
{
    /// <summary>Bot approval on the code host. Null for a human gate and for records written before CARD-2556.</summary>
    public string? BotApproval { get; init; }

    /// <summary>GitHub #117: the rationale the bot approval carried, from needs-human-approval.</summary>
    public string? Rationale { get; init; }

    /// <summary>
    /// GitHub #343: what a person's gate approval posted on the code host under <c>Review:Policy:GateApprovePostsReview</c> <c>review</c>:
    /// <c>posted</c> (an approving review naming the person), or why not. Null when the policy posts none, or the code host decided it.
    /// </summary>
    public string? GateReview { get; init; }
}

public sealed record GateOutput(Guid GateId, IReadOnlyList<string> Reasons)
{
    /// <summary>GitHub #227: <see cref="Reasons"/> as data (a check reason with its id, title and severity); null in older outputs.</summary>
    public IReadOnlyList<ReviewGateReason>? ReasonDetails { get; init; }

    /// <summary>GitHub #135: the round summary was posted (or, on a dry run, recorded) when the gate opened, so it is not posted again.</summary>
    public bool SummaryPosted { get; init; }

    /// <summary>GitHub #334: a person's approval on the code host the gate saw when it opened, and what it did.</summary>
    public ReviewHostApprovalNote? HostApproval { get; init; }

    /// <summary>GitHub #371: what became of a person's approval of an earlier head.</summary>
    public ReviewEarlierApprovalNote? EarlierApproval { get; init; }
}

/// <summary>An optional gate passed without a person: <c>Review:Policy:GatesOff</c> lists <see cref="Repo"/> for it.</summary>
public sealed record GateSkipped(string NodeId, string Repo);

public sealed record WaitOutput(IReadOnlyList<string> Awaits)
{
    /// <summary>GitHub #373: the run waits because a person stopped its round.</summary>
    public ReviewStoppedRoundDto? Stopped { get; init; }
}

public sealed record DriftRecord(string? From, string To);

/// <summary>The decide section (design 4.10, section 5): route, the approval question and approvals, gates and waits.</summary>
public static class ReviewDecideSteps
{
    /// <summary>Iteration triggers that start a round; a recheck or base re-review is the same round.</summary>
    public static readonly IReadOnlyList<string> RoundTriggers = ["opened", "manual", "push", "another-round"];
    private const string ApproveOutcome = ReviewGateRule.ApproveOutcome;

    /// <summary>
    /// Route (design 3.3, 5): counts this round as bot-only (a human response or decision resets the
    /// counter), then <c>findings</c> when an open finding still clears its bar, or
    /// <c>bot-round-limit</c> once the bot-only limit is reached; otherwise <c>clean</c>. GitHub #200: a finding from an earlier
    /// round keeps that round's bar (<c>Rounds:CarryForward raisedRound</c>, the default), and the summary lists every carried
    /// finding with its fix verdict, by the same rule the gate summary and bot approval use.
    /// </summary>
    public static async Task<NodeResult> RouteAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var run = walk.Run;
        var policy = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy;
        var counted = walk.Run.Nodes.Any(n => n.NodeId == node.Id && n.Iteration == walk.Iteration.Iteration && n.Id != execution.Id
            && n.Status == ReviewNodeStatus.Succeeded);
        if (!counted && RoundTriggers.Contains(walk.Iteration.Trigger))
            run.BotOnlyRounds += 1;

        var findings = await walk.Store.TrackedFindingsAsync(run, ct);
        var blocking = findings.Where(f => ReviewRoundsPolicy.IsBlocking(f, run.Round, policy)).OrderBy(f => f.CreatedAt).ToList();
        var carried = ReviewCarriedFindings.Of(findings, run.Round, policy, ReviewFixVerifySteps.Report(walk));
        var outcome = ReviewRoundsPolicy.Route(blocking.Count, run.BotOnlyRounds, policy);
        // GitHub #155 follow-up: this round's findings shown on their facts score that the row's FactsBlock rule keeps from blocking
        // (carried ones say so in the carried list).
        var factsHeld = ReviewRoundsPolicy.FactsHeld(findings.Where(f => f.RoundRaised >= run.Round).OrderBy(f => f.CreatedAt), run.Round, policy);
        var summary = $"Round {run.Round}: {blocking.Count} open findings above the bar"
            + (blocking.Count > 0 ? $" ({string.Join(", ", blocking.Select(f => $"{f.Key} {f.Severity.ToString().ToLowerInvariant()}"))})" : "")
            + (factsHeld.Count > 0 ? $"; shown but not blocking: {string.Join("; ", factsHeld)}" : "")
            + (ReviewCarriedFindings.Describe(carried) is { } text ? $"; {text}" : "")
            + (NoBlockNote(run.EffectivePolicy, policy) is { } noBlock ? $"; {noBlock}" : "")
            + $"; bot-only rounds {run.BotOnlyRounds}/{policy.HumanGateAfterBotOnlyRounds}";
        return NodeResult.Ok(outcome, summary,
            new RouteOutput(blocking.Count, blocking.Select(f => f.Key).ToList(), run.BotOnlyRounds, policy.HumanGateAfterBotOnlyRounds)
            {
                Carried = carried.Count > 0 ? carried : null,
                CarryForward = policy.EffectiveCarryForward,
            });
    }

    /// <summary>
    /// GitHub #137: the large-PR reason, or null. The gate reads the counted size: <c>SizeExclude</c>'s classes (snapshot and
    /// generated by default) and globs do not count. <c>LargeSizes: ["none"]</c> turns the gate off. GitHub #338: files the PR deletes
    /// outright count at <c>SizeCountDeletedFiles</c>'s weight, and the reason says what they counted.
    /// </summary>
    public static string? LargeSizeReason(IReadOnlyList<CodeHostChangedFile> files, ReviewPolicySettings policy, ReviewFileClassifier? classifier)
    {
        var size = ReviewSize.Measure(files, policy, classifier);
        if (!policy.EffectiveLargeSizes.Contains(size.Bucket, StringComparer.OrdinalIgnoreCase))
            return null;
        var deleted = size.DeletedNote() is { } note ? $"; {note}" : "";
        return size.ExcludedFiles == 0 && deleted.Length == 0
            ? $"the PR is large (size {size.Bucket}, LargeSizes)"
            : $"the PR is large (size {size.Bucket}, {size.CountedLines} counted of {size.TotalLines} changed lines{deleted}, LargeSizes)";
    }

    /// <summary>
    /// GitHub #355: why categorise has not answered for the run, or null when it has (or the workflow has no categorise step): its latest
    /// execution in any round failed, failed and continued, or was skipped for an error, and no later one succeeded.
    /// </summary>
    internal static string? CategoriseMissing(ReviewWalk walk)
    {
        var latest = walk.LatestAnywhereOf("Categorise", n => n.Status is ReviewNodeStatus.Succeeded or ReviewNodeStatus.Failed
            or ReviewNodeStatus.FailedContinued);
        if (latest is null || latest.Status == ReviewNodeStatus.Succeeded)
            return null;
        var error = latest.Summary;
        if (string.IsNullOrWhiteSpace(error))
            return latest.Status == ReviewNodeStatus.FailedContinued ? "failed, continued" : "failed";
        error = error.Trim().Split('\n')[0].Trim();
        const string continued = "Failed, continued (onFailure: continue): ";
        if (error.StartsWith(continued, StringComparison.Ordinal))
            error = "failed, continued: " + error[continued.Length..];
        return error.Length > 160 ? error[..157] + "..." : error;
    }

    /// <summary>
    /// Needs human approval (design 4.10): yes when any configured rule fires, and a yes is sticky for
    /// the rest of the PR. The author-is-new rule needs author history from the code host and is not
    /// evaluated yet; it is listed as not checked.
    /// </summary>
    public static async Task<NodeResult> NeedsHumanApprovalAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var run = walk.Run;
        var (policy, source) = walk.Policy.ForRepo(run.Subject.Repo);
        var reasons = new List<string>();
        // GitHub #198: each rule that was evaluated and did not fire says why, for the approval's structured rationale.
        var evaluated = new List<string>();
        void Passed(int before, string why)
        {
            if (reasons.Count == before)
                evaluated.Add(why);
        }

        var extensions = await ApprovalExtensionsAsync(walk, policy.ApprovalExtensionCalls, ct);
        if (extensions.Blocked)
            return NodeResult.Fail(string.Join("; ", extensions.Reasons));
        reasons.AddRange(extensions.Reasons);
        if (policy.ApprovalExtensionCalls.Count > 0)
            Passed(0, $"{policy.ApprovalExtensionCalls.Count} approval extension calls asked for no person");
        var mark = reasons.Count;
        if (run.NeedsHumanApproval == true)
            reasons.Add($"{ReviewEarlierApproval.StickyReason} (sticky)");
        Passed(mark, "no earlier round needed a person");
        // GitHub #355: categorise failed (and the walk continued), so categories and blast radius are unknown: a person decides, and
        // the category, contract and reversal rules are not recorded as passed.
        if (CategoriseMissing(walk) is { } missing)
            reasons.Add($"categorise did not answer ({missing}); categories and blast radius are unknown");
        else
        {
            mark = reasons.Count;
            foreach (var category in run.Categories.Where(c => policy.EffectiveHumanRequiredCategories.Contains(c, StringComparer.OrdinalIgnoreCase)))
                reasons.Add($"risk category {category} (HumanRequiredCategories)");
            Passed(mark, "no human-required category");
            mark = reasons.Count;
            if (run.BlastExternalContract is { } contract && contract >= policy.HumanRequiredExternalContractAtLeast)
                reasons.Add($"blast radius: external contract {contract} >= {policy.HumanRequiredExternalContractAtLeast} (HumanRequiredExternalContractAtLeast)");
            Passed(mark, run.BlastExternalContract is { } scoredContract
                ? $"contract {scoredContract} < {policy.HumanRequiredExternalContractAtLeast}" : "contract not scored");
            mark = reasons.Count;
            if (run.BlastReversalAfterMonths is { } reversal && reversal >= policy.HumanRequiredReversalAtLeast)
                reasons.Add($"blast radius: reversal after months {reversal} >= {policy.HumanRequiredReversalAtLeast} (HumanRequiredReversalAtLeast)");
            Passed(mark, run.BlastReversalAfterMonths is { } scoredReversal
                ? $"reversal {scoredReversal} < {policy.HumanRequiredReversalAtLeast}" : "reversal not scored");
        }

        // GitHub #156 follow-up: a gate-driving categorise answer too near its gate's cut-off (CutoffMargin), or whose samples
        // disagreed with VarianceRoute: human, needs a person; the reason names the uncertainty. Checked only when configured.
        if (ReviewWalk.Output<CategorisationOutcome>(walk.LatestAnywhereOf("Categorise", n => n.Status == ReviewNodeStatus.Succeeded)) is
            { NeedsPerson: { } uncertain })
        {
            mark = reasons.Count;
            reasons.AddRange(uncertain);
            Passed(mark, "no gate-driving categorise answer was uncertain (CutoffMargin, VarianceRoute)");
        }

        // GitHub #99: a simple-change rule with OnPatternMismatch: human decides this by itself, whatever the model scored.
        var simple = ReviewWalk.Output<SimpleChangeOutput>(walk.LatestOf("SimpleChange"));
        foreach (var mismatch in simple?.Mismatches?.Where(m => m.RequiresHuman) ?? [])
            reasons.Add($"{mismatch.Reason} (OnPatternMismatch: human)");

        var selected = await ReviewSelectionSteps.SelectedChecksAsync(walk, ct);
        mark = reasons.Count;
        foreach (var check in selected.Where(c => c.RequiresHuman))
            reasons.Add($"check {check.Id} requires a human");
        if (selected.Count > 0)
            Passed(mark, "no selected check requires a person");
        // CARD-2280: a regex check is not selected, so a requiresHuman regex finding is read from the regex step.
        if (ReviewWalk.Output<ReviewerOutput>(walk.LatestOf(ReviewRegexChecks.Step)) is { Findings.Count: > 0 } regexFindings)
        {
            var catalogue = (await walk.ChecksAsync(ct)).Checks;
            var seen = new HashSet<string>(selected.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var id in regexFindings.Findings.Select(f => f.Check).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var check = catalogue.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
                if (check is { RequiresHuman: true } && seen.Add(check.Id))
                    reasons.Add($"check {check.Id} requires a human");
            }
        }

        var files = await walk.Host.ListChangedFilesAsync(walk.Binding.Target, walk.WholeRange, ct);
        var classifier = walk.Services.GetService<ReviewFileClassifier>();
        mark = reasons.Count;
        if (LargeSizeReason(files, policy, classifier) is { } large)
            reasons.Add(large);
        // GitHub #338: a size kept small by deleted files says what they counted.
        var measured = ReviewSize.Measure(files, policy, classifier);
        Passed(mark, policy.EffectiveLargeSizes.Count == 0 ? "size gate off (LargeSizes: none)"
            : measured.DeletedNote() is { } deletedNote
                ? $"size {measured.Bucket} not in LargeSizes ({deletedNote})"
                : $"size {measured.Bucket} not in LargeSizes");
        // GitHub #196: the policy (and its risk tier) is stamped at intake; a push since then that adds a file of a riskier tier means the
        // tier's policy no longer fits the change, so a person decides.
        if (ReviewPolicyLayering.RiskTierOf(run.EffectivePolicy) is { } tier)
        {
            mark = reasons.Count;
            if (ReviewRiskTiers.Lapsed(tier, files.Select(f => f.Path), classifier ?? ReviewFileClassifier.Default) is { } lapsed)
                reasons.Add(lapsed);
            Passed(mark, $"risk tier '{tier.Tier}' still covers every changed file");
        }

        var conceded = await walk.Store.ConcededDisputesAsync(run, ct);
        mark = reasons.Count;
        if (conceded >= policy.HumanRequiredConcededDisputesAtLeast)
            reasons.Add($"{conceded} disputes conceded (HumanRequiredConcededDisputesAtLeast)");
        Passed(mark, $"conceded disputes {conceded} < {policy.HumanRequiredConcededDisputesAtLeast}");

        // GitHub #381: with OutOfDiffFindings blockersGate, a blocker outside the diff asks a person instead of blocking.
        mark = reasons.Count;
        var outside = (await walk.Store.TrackedFindingsAsync(run, ct)).Where(ReviewOutOfDiff.WaitsForPerson).ToList();
        if (ReviewOutOfDiff.Reason(outside) is { } outsideReason)
            reasons.Add(outsideReason);
        if (outside.Count > 0)
            Passed(mark, "no open finding outside the diff waits for a person");

        // GitHub #367: a reviewer group that failed left its checks unverified; the run is never bot-approved without them.
        var collated = ReviewWalk.Output<CollateOutput>(walk.LatestOf("CollateFindings"));
        mark = reasons.Count;
        foreach (var failed in collated?.FailedReviewers ?? [])
            reasons.Add($"reviewer {failed.Group} failed, so its checks ({string.Join(", ", failed.Checks)}) were not run: {failed.Reason}");
        if (collated is not null)
            Passed(mark, "every reviewer group answered");

        if (policy.HumanRequiredWhenUnverifiedHighSeverity)
        {
            mark = reasons.Count;
            var unverified = ReviewWalk.Output<CollateOutput>(walk.LatestOf("CollateFindings"))?.UnverifiedChecks ?? [];
            foreach (var check in selected.Where(c => c.Severity >= ReviewSeverity.Major && unverified.Contains(c.Id, StringComparer.OrdinalIgnoreCase)))
                reasons.Add($"high-severity check {check.Id} was marked unverified (HumanRequiredWhenUnverifiedHighSeverity)");
            Passed(mark, "no high-severity check left unverified");
        }

        // GitHub #295: opt-in, a changed production file no reviewer saw (neither whole in a pack nor opened) needs a person.
        if (policy.HumanRequiredWhenProductionUnseen)
        {
            mark = reasons.Count;
            if (ReviewWalk.Output<CollateOutput>(walk.LatestOf("CollateFindings"))?.DiffCoverage is { ProductionUnseen: > 0 } coverage)
                reasons.Add($"{coverage.ProductionUnseen} changed production {(coverage.ProductionUnseen == 1 ? "file" : "files")} no reviewer saw "
                    + "(HumanRequiredWhenProductionUnseen)");
            Passed(mark, "every changed production file was whole in a pack or opened by a reviewer");
        }

        // GitHub #117: facts explain a no-human verdict and can gate it. A required fact that is missing or has another value
        // needs a person, and a facts source that fails leaves its facts missing, so the gate fails closed.
        var facts = await walk.FactsAsync(ct);
        mark = reasons.Count;
        var requiredFacts = policy.NoHuman?.RequireFacts?.Count ?? 0;
        if (simple is { Simple: true })
        {
            foreach (var ruleId in simple.RuleIds)
            {
                var rule = (policy.SimpleChange ?? []).FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.Ordinal));
                requiredFacts += rule?.RequireFacts?.Count ?? 0;
                if (rule is null)
                    reasons.Add($"simple-change {ruleId}: the rule is no longer in the policy, so its RequireFacts could not be read");
                else
                    reasons.AddRange(ReviewApprovalRationale.Gate(rule.RequireFacts, facts, $"simple-change {ruleId}"));
            }
        }

        reasons.AddRange(ReviewApprovalRationale.Gate(policy.NoHuman?.RequireFacts, facts, "NoHuman"));
        if (requiredFacts > 0)
            Passed(mark, $"{requiredFacts} required facts allowed (RequireFacts)");

        // GitHub #291: a change no reviewer (other than a shadow one) saw, in this round or an earlier one the delta leans on,
        // is never bot-approved: a person decides, and the reason says why.
        // GitHub #389: a round that only removed lines keeps the earlier coverage; an unreviewed round names (and links) its added lines.
        ReviewCoverageGap? gap = null;
        if (ReviewCoverage.Applies(walk))
        {
            mark = reasons.Count;
            gap = await ReviewCoverage.GapAsync(walk, ct);
            if (gap is not null)
                reasons.Add(gap.Reason);
            Passed(mark, "a reviewer that is not a shadow one reviewed the change");
        }

        var required = reasons.Count > 0;
        run.NeedsHumanApproval = required || run.NeedsHumanApproval == true;
        var rationale = required ? null
            : ReviewApprovalRationale.Compose(policy, run.Subject.Repo, simple?.Simple == true, simple?.RuleIds ?? [], simple?.Files ?? [], facts);
        var verdict = new ApprovalVerdict(required, reasons, ["author is new to the repo"], source)
        {
            Rationale = rationale,
            Facts = facts.Facts.Count > 0 || facts.Notes.Count > 0 ? facts : null,
            Evaluated = evaluated,
            ReasonDetails = ReviewGateReasons.Structure(reasons, selected),
            Unreviewed = gap is { Hunks.Count: > 0 } ? gap.Hunks : null,
        };
        var unreviewedLines = gap is { Hunks.Count: > 0 }
            ? "\nUnreviewed lines: " + string.Join("; ", gap.Hunks.Select(h => $"{h.Path} {(h.Start == h.End ? $"{h.Start}" : $"{h.Start}-{h.End}")}"
                + (h.Url is null ? "" : $" {h.Url}")))
            : "";
        var factsLine = facts.Facts.Count > 0 ? "\nFacts: " + string.Join("; ", facts.Facts.Select(f => $"{f.Key}={f.Text} ({f.Source})")) : "";
        var notesLine = facts.Notes.Count > 0 ? "\n" + string.Join("\n", facts.Notes) : "";
        return NodeResult.Ok(required ? "yes" : "no",
            (required ? $"A human must approve: {string.Join("; ", reasons)}" : "No rule needs a human") + $" (policy: {source})"
            + (rationale is null ? "" : $"\nRationale: {rationale}") + unreviewedLines + factsLine + notesLine, verdict);
    }

    /// <summary>
    /// GitHub #249: with <c>approval.blockAtLeast: none</c>, that no finding blocks approval, and the risk tier that set it when one did
    /// (<c>no finding blocks approval (approval.blockAtLeast: none, from risk tier 'tooling')</c>); null for any other bar.
    /// </summary>
    internal static string? NoBlockNote(string? stampJson, ReviewPolicySettings policy)
    {
        if (!ReviewRoundsPolicy.NoFindingBlocks(policy))
            return null;
        var tier = ReviewPolicyLayering.RiskTierOf(stampJson) is { Applied: true } applied
            && applied.Effect?.StartsWith(ReviewRiskTiers.BarEffect(ReviewRiskTiers.NoBlock), StringComparison.Ordinal) == true
            ? $", from risk tier '{applied.Tier}'"
            : "";
        return $"no finding blocks approval (approval.blockAtLeast: none{tier})";
    }

    /// <summary>
    /// Bot approval (design 4.10): only with no open blocker (D-21; GitHub #249: unless approval.blockAtLeast is none), no open finding above the bar,
    /// every assigned check accounted for (the reviewer parse enforces it) and the head still the
    /// reviewed SHA. Posts the approval and <c>antiphon/approval</c> success. CI status and open human
    /// threads are not read from the code host yet; they are recorded as not checked.
    /// </summary>
    public static async Task<NodeResult> BotApproveAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var run = walk.Run;
        var policy = walk.Policy.ForRepo(run.Subject.Repo).Policy;
        var extensions = await ApprovalExtensionsAsync(walk, policy.ApprovalExtensionCalls, ct);
        if (extensions.Blocked || extensions.Reasons.Count > 0)
            return NodeResult.Fail($"Bot approval refused: {string.Join("; ", extensions.Reasons)}.");
        var findings = await walk.Store.TrackedFindingsAsync(run, ct);
        var blocking = findings.Where(f => ReviewRoundsPolicy.IsBlocking(f, run.Round, policy)).ToList();
        if (blocking.FirstOrDefault(f => f.Severity == ReviewSeverity.Blocker) is { } blocker)
            return NodeResult.Fail($"Bot approval refused: blocker {blocker.Key} is open (D-21).");
        if (blocking.FirstOrDefault() is { } open)
            return NodeResult.Fail($"Bot approval refused: finding {open.Key} is open above the bar.");
        // GitHub #381: the approval question sends such a finding to a person; this holds for any graph that does not ask it.
        if (walk.LatestOf("NeedsHumanApproval") is null && ReviewOutOfDiff.Reason(findings) is { } outside)
            return NodeResult.Fail($"Bot approval refused: {outside}.");
        // GitHub #291: the approval question already sends an unreviewed change to a person; this holds for any graph that skips it.
        if (await ReviewCoverage.UnreviewedAsync(walk, ct) is { } unreviewed)
            return NodeResult.Fail($"Bot approval refused: {unreviewed}.");

        var pr = await walk.Host.GetPullRequestAsync(walk.Binding.Target, ct);
        if (!string.Equals(pr.HeadSha, walk.HeadSha, StringComparison.OrdinalIgnoreCase))
            return NodeResult.Fail($"Bot approval refused: the head moved from the reviewed {ReviewIntake.Short(walk.HeadSha)} to {ReviewIntake.Short(pr.HeadSha)}; Refresh starts a new iteration.");

        // GitHub #91: open findings below the approval bar are advice; the approval names them.
        var advice = findings.Where(f => ReviewRoundsPolicy.IsAdvice(f, run.Round, policy)).OrderBy(f => f.CreatedAt).ToList();
        // GitHub #155 follow-up: advice shown on its facts score that the round row's FactsBlock rule keeps from blocking, and why.
        var adviceWhy = advice.Select(f => (f.Key, Why: ReviewRoundsPolicy.FactsBlockHold(f, run.Round, policy)))
            .Where(a => a.Why is not null).ToDictionary(a => a.Key, a => a.Why!, StringComparer.Ordinal);
        var notChecked = new List<string> { "ci-green", "no-open-human-threads" };
        // GitHub #282: the await-checks wait saw every awaited check pass on this head (CARD-2534: at least one passed; CARD-2536: none
        // failed, so a FailedChecksBlock waiver keeps ci-green listed).
        var checksWait = walk.Workflow.Nodes.Where(n => n.Kind == ReviewNodeKind.Wait && ReviewChecksWait.IsChecksWait(n.ListParam("on")))
            .Select(n => walk.Latest(n.Id)).OfType<ReviewNodeExecution>().MaxBy(n => n.Sequence);
        var checks = checksWait is { Outcome: ReviewChecksWait.Passed } ? ReviewWalk.Output<ReviewChecksWait.Output>(checksWait) : null;
        if (checks is { State.Verdict: ReviewChecksWait.Verdict.Passed } && checks.State.Checks.Any(c => c.State == "passed")
            && checks.State.Failed.Count == 0)
            notChecked.Remove("ci-green");
        // GitHub #117: the rationale the approval question recorded for this iteration, when it said no person is needed.
        var verdict = ReviewWalk.Output<ApprovalVerdict>(walk.LatestOf("NeedsHumanApproval")) is { Required: false } noHuman ? noHuman : null;
        var rationale = verdict?.Rationale;
        var approved = false;
        string? already = null;
        // GitHub #209: a head the bot already approved on the code host (another run, or a published dry run) is not approved again.
        if (walk.Host.Capabilities.CanApprove && run.Subject.PrNumber is not null && !run.DryRun
            && await walk.Host.FindApprovalAsync(walk.Binding.Target, walk.HeadSha, ct) is { } existing)
        {
            already = AlreadyApproved(walk.HeadSha, await walk.Store.ApprovedAtHeadAsync(run, walk.HeadSha, ct), existing);
        }
        else if (walk.Host.Capabilities.CanApprove && run.Subject.PrNumber is not null)
        {
            // GitHub #114: with ShowCost footer the approval carries the cost line; a clean run posts no summary, so this is where it shows.
            // GitHub #135: the node's summaryTemplate places the #117 rationale ({{approval.rationale}}); an authored body gets no footer.
            // GitHub #197: each named policyPaths entry that applied says so, in the default body and the template's {{defaultBody}}.
            // GitHub #198: the structured rationale follows the #117 one, folded; RationaleDetail minimal leaves the body as it was.
            var policyPaths = ReviewSummaryRenderer.PolicyPaths(run.EffectivePolicy, "\n");
            var detail = ReviewApprovalDetail.Render(ReviewApprovalDetail.Gather(walk, verdict, advice, adviceWhy),
                ReviewApprovalDetail.Parse(policy.Approval?.RationaleDetail), walk.CheckLinks());
            var noBlock = ReviewRoundsPolicy.NoFindingBlocks(policy);
            var body = ApprovalBodyFor(walk, policy, advice, rationale, policyPaths, detail, adviceWhy, noBlock);
            if (node.Params.TryGetValue(ReviewGateSummary.TemplateField, out var template))
            {
                var url = ReviewRunUrl.Create(walk.Services.GetRequiredService<IOptions<ReviewSettings>>().Value.PublicBaseUrl, run.Id);
                body = ReviewGateSummary.RenderApproval(template, ApprovalFacts(walk, policy, advice, url),
                    ApprovalBody(run.Round, advice, policyPaths: policyPaths, detail: detail, adviceWhy: adviceWhy, noBlock: noBlock), rationale,
                    walk.Warnings, ReviewRunUsage.FooterSlots(walk, policy, "approval"),
                    ReviewWalk.Output<ApprovalVerdict>(walk.LatestOf("NeedsHumanApproval"))?.Reasons, walk.CheckLinks()) ?? body;
            }

            await walk.Host.ApproveAsync(walk.Binding.Target, walk.HeadSha, body, ct);
            approved = true;
        }

        await walk.SetStatusAsync(ReviewWalk.ApprovalStatusContext, CodeHostStatusState.Success, "Approved by Antiphon", ct);
        run.Status = ReviewRunStatus.Approved;
        // A green check can fail on a rerun. Watch the head for both posted and reused bot approvals.
        var watched = !run.DryRun && (approved || already is not null) && checks?.Spec.Mode == ReviewChecksWait.Watch;
        if (watched)
            run.ChecksJson = ReviewChecksWatch.Start(checks!.State, checks.Spec, walk.HeadSha, walk.Now());
        return NodeResult.Ok(null,
            (already is not null ? $"Approved: {already}; no second approval posted" : $"Approved {ReviewIntake.Short(walk.HeadSha)}{(approved ? "" : " (the code host takes no approvals)")}")
            + $"; not checked: {string.Join(", ", notChecked)}"
            + (watched && checks!.State.Verdict == ReviewChecksWait.Verdict.Failed ? "; CI failure waived for approval (FailedChecksBlock off)" : "")
            + (checks is not null && !watched ? $"; {checks.State.Summary}" : "")
            + (advice.Count > 0 ? $"; approved over advice: {string.Join(", ", advice.Select(f => $"{f.Key} {f.Severity.ToString().ToLowerInvariant()}"
                + (adviceWhy.GetValueOrDefault(f.Key) is { } why ? $" ({why})" : "")))}" : "")
            + (watched ? $"\n{ReviewChecksWatch.Prefix}{checks!.State.Summary}" : ""),
            new ApprovalRecord(walk.HeadSha, walk.Iteration.BaseSha, ReviewWalk.BotLogin, notChecked)
            {
                Rationale = rationale,
                BotApproval = run.DryRun ? null : approved ? "posted" : already is not null ? "existing" : "unsupported",
            });
    }

    /// <summary>
    /// GitHub #209: the note recorded instead of a second approval: <c>already approved at &lt;sha&gt; by run &lt;id&gt;</c>, or by the code host
    /// review's author when no run of this PR recorded that approval (one posted outside Antiphon's records).
    /// </summary>
    public static string AlreadyApproved(string sha, Guid? byRun, CodeHostExistingApproval approval) =>
        byRun is { } run ? $"already approved at {sha} by run {run:D}"
            : $"already approved at {sha} by {approval.Login ?? "the bot"}" + (approval.ReviewId is { Length: > 0 } id ? $" (review {id})" : "");

    private static async Task<(bool Blocked, List<string> Reasons)> ApprovalExtensionsAsync(
        ReviewWalk walk, IReadOnlyList<string> calls, CancellationToken ct)
    {
        var blocked = false;
        var reasons = new List<string>();
        foreach (var output in ReviewExtensionSteps.Evidence(walk))
            Apply(output.Extension, output.Evidence!.Decision);
        foreach (var expression in calls.Take(8))
        {
            if (!ReviewExtensionSteps.TryBind(expression, out var name, out var arguments))
            {
                reasons.Add("an approval extension call is invalid");
                continue;
            }
            try
            {
                ReviewExtensionSteps.ResolveReferences(walk, arguments);
            }
            catch (FormatException)
            {
                reasons.Add($"extension {name} references an unknown review input");
                continue;
            }
            var output = await ReviewExtensionSteps.CallAsync(walk, name, arguments, ct);
            ReviewExtensionSteps.Audit(walk, output);
            if (output.Status != "ok")
                reasons.Add($"extension {name} failed ({output.Status})");
            else if (output.Evidence?.Decision is { } decision)
                Apply(name, decision);
            else if (output.Value is { ValueKind: JsonValueKind.True })
                Apply(name, "needs-human");
            else if (output.Value is not { ValueKind: JsonValueKind.False })
                reasons.Add($"extension {name} returned no approval condition");
        }
        if (calls.Count > 8)
            reasons.Add("more than eight approval extension calls were configured");
        return (blocked, reasons);

        void Apply(string name, string? decision)
        {
            if (decision == "block")
            {
                blocked = true;
                reasons.Add($"extension {name} blocked approval");
            }
            else if (decision == "needs-human")
                reasons.Add($"extension {name} requires a human");
        }
    }

    /// <summary>
    /// The default bot approval body for the walk's run: <see cref="ApprovalBody"/> with the ShowCost footer. GitHub #278: with
    /// <c>SummaryShape</c> <c>compact</c> it is one <c>&lt;details&gt;</c> block (a ✅ line, the body inside, the cost details nested last).
    /// </summary>
    public static string ApprovalBodyFor(ReviewWalk walk, ReviewPolicySettings policy, IReadOnlyList<ReviewFinding> advice, string? rationale,
        string? policyPaths, string? detail, IReadOnlyDictionary<string, string>? adviceWhy, bool noBlock,
        ReviewSummaryLayoutSettings? layoutPreview = null)
    {
        // GitHub #278 follow-up: SummaryShape layout posts the approval in the policy's SummaryLayout (its Approval title and sections); a
        // layout preview renders the layout it is given.
        if (layoutPreview is not null || ReviewSummaryLayout.IsOn(policy))
        {
            var settings = layoutPreview ?? policy.SummaryLayout;
            var layout = ReviewSummaryLayout.For(settings, ReviewSummaryTemplateKind.Approval);
            if (ReviewSummaryLayout.TitleProblem(layout.Title, ReviewSummaryTemplateKind.Approval) is { } problem)
                walk.Warnings.Add($"Review:Policy:SummaryLayout:Approval:Title {problem} Posted the default approval body.");
            else
            {
                var parts = ApprovalParts(walk.Run.Round, advice, rationale, policyPaths, detail, adviceWhy, noBlock, inert: layout.Collapsed);
                var facts = ApprovalFacts(walk, policy, advice, ReviewRunUsage.From(walk).RunUrl) with { Emoji = settings?.Emoji };
                var title = ReviewSummaryLayout.RenderTitle(layout.Title, name => ReviewGateSummary.ApprovalSlot(name, facts));
                return ReviewSummaryLayout.Compose(layout, title, layout.Sections.Select(name => name switch
                {
                    "approval" => parts.Statement,
                    "rationale" => parts.Rationale,
                    "rationaleDetail" => parts.Detail,
                    "policyPaths" => parts.PolicyPaths,
                    "advice" => parts.Advice,
                    "cost" => ReviewRunUsage.LayoutSection(walk, policy, "approval", layout.NestCost),
                    _ => null,
                }), "\n");
            }
        }

        var footer = ReviewRunUsage.FooterFor(walk, policy, "approval");
        if (!ReviewCompactSummary.IsOn(policy))
            return ApprovalBody(walk.Run.Round, advice, rationale, footer, policyPaths, detail, adviceWhy, noBlock);
        var line = ReviewCompactSummary.Line(("✅", "approved"), walk.Run.Round, ReviewCompactSummary.Counts.Of(advice.Select(f => f.Severity)),
            ReviewRunUsage.From(walk).RunUrl, ReviewCompactSummary.Cost(walk, policy));
        return ReviewCompactSummary.Wrap(line, ApprovalBody(walk.Run.Round, advice, rationale, null, policyPaths, detail, adviceWhy, noBlock,
            inert: true), footer, "\n");
    }

    /// <summary>
    /// The approval review body; GitHub #91: it names the open advice findings the bot approved over. GitHub #117: a configured
    /// rationale follows the fixed first line; with none the body is unchanged. GitHub #114: a ShowCost footer line ends the
    /// body; with none (ShowCost off or summary) the body is unchanged. GitHub #197: <paramref name="policyPaths"/> (the named
    /// policyPaths entries that applied) follows the rationale; with none the body is unchanged. GitHub #198: <paramref name="detail"/>
    /// (the folded structured rationale, <see cref="ReviewApprovalDetail"/>) follows the configured rationale; with none (RationaleDetail
    /// minimal) the body is unchanged. GitHub #249: with <paramref name="noBlock"/> (<c>approval.blockAtLeast: none</c>) the open findings
    /// it approved over are listed under a line saying no finding blocks approval here. CARD-2487 review D-1: with <paramref name="inert"/>
    /// (the compact shape) a details tag in the model-written rationale, advice titles and paths is inert (<see cref="ReviewCompactSummary.Inert"/>).
    /// </summary>
    public static string ApprovalBody(int round, IReadOnlyList<ReviewFinding> advice, string? rationale = null, string? costFooter = null,
        string? policyPaths = null, string? detail = null, IReadOnlyDictionary<string, string>? adviceWhy = null, bool noBlock = false,
        bool inert = false)
    {
        var parts = ApprovalParts(round, advice, rationale, policyPaths, detail, adviceWhy, noBlock, inert);
        var body = parts.Statement;
        foreach (var part in new[] { parts.Rationale, parts.Detail, parts.PolicyPaths, parts.Advice })
        {
            if (part is not null)
                body += $"\n\n{part}";
        }
        return costFooter is null ? body : $"{body}\n\n{costFooter}";
    }

    /// <summary>
    /// GitHub #278 follow-up: the approval body's parts, in the default body's order; a summary layout's Approval sections name them
    /// (<c>approval</c>, <c>rationale</c>, <c>rationaleDetail</c>, <c>policyPaths</c>, <c>advice</c>). Null parts are left out.
    /// </summary>
    internal sealed record ApprovalBodyParts(string Statement, string? Rationale, string? Detail, string? PolicyPaths, string? Advice);

    internal static ApprovalBodyParts ApprovalParts(int round, IReadOnlyList<ReviewFinding> advice, string? rationale, string? policyPaths,
        string? detail, IReadOnlyDictionary<string, string>? adviceWhy, bool noBlock, bool inert)
    {
        Func<string?, string?> text = inert ? ReviewCompactSummary.Inert : value => value;
        // GitHub #155 follow-up: advice the round row's FactsBlock rule held back (shown on its facts score, not blocking) says why.
        var held = advice.Any(f => ReviewRoundsPolicy.IsOutOfDiffAdvice(f) || adviceWhy?.ContainsKey(f.Key) == true);
        var adviceText = advice.Count == 0 ? null
            : (noBlock ? "No finding blocks approval here (approval.blockAtLeast: none). Approved over these open findings (advice):\n"
                : held ? "Approved over these open findings, which do not block (advice):\n"
                : "Approved over these open findings, below the approval bar (advice, not blocking):\n")
              + string.Join("\n", advice.Select(f => $"- {f.Key} {f.Severity.ToString().ToLowerInvariant()} · `{text(f.FilePath)}:{f.LineStart}`: {text(f.Title)}"
                  + (adviceWhy?.GetValueOrDefault(f.Key) is { } why ? $" ({why})" : "")));
        return new($"Approved by Antiphon: round {round} is clean and no rule needs a human.",
            string.IsNullOrWhiteSpace(rationale) ? null : text(rationale.Trim()),
            string.IsNullOrWhiteSpace(detail) ? null : detail.Trim(),
            string.IsNullOrWhiteSpace(policyPaths) ? null : policyPaths.Trim(),
            adviceText);
    }

    /// <summary>
    /// GitHub #278 follow-up: the bot approval the run's current state would post, in <paramref name="layout"/>: the open advice, the
    /// rationale and structured detail the approval question recorded, the policy paths and the cost. For the layout preview only; nothing
    /// is checked or posted.
    /// </summary>
    internal static async Task<string> PreviewApprovalAsync(ReviewWalk walk, ReviewSummaryLayoutSettings layout, CancellationToken ct)
    {
        var run = walk.Run;
        var policy = walk.Policy.ForRepo(run.Subject.Repo).Policy;
        var findings = await walk.Store.TrackedFindingsAsync(run, ct);
        var advice = findings.Where(f => ReviewRoundsPolicy.IsAdvice(f, run.Round, policy)).OrderBy(f => f.CreatedAt).ToList();
        var adviceWhy = advice.Select(f => (f.Key, Why: ReviewRoundsPolicy.FactsBlockHold(f, run.Round, policy)))
            .Where(a => a.Why is not null).ToDictionary(a => a.Key, a => a.Why!, StringComparer.Ordinal);
        var verdict = ReviewWalk.Output<ApprovalVerdict>(walk.LatestOf("NeedsHumanApproval")) is { Required: false } noHuman ? noHuman : null;
        var detail = ReviewApprovalDetail.Render(ReviewApprovalDetail.Gather(walk, verdict, advice, adviceWhy),
            ReviewApprovalDetail.Parse(policy.Approval?.RationaleDetail), walk.CheckLinks());
        return ApprovalBodyFor(walk, policy, advice, verdict?.Rationale, ReviewSummaryRenderer.PolicyPaths(run.EffectivePolicy, "\n"), detail,
            adviceWhy, ReviewRoundsPolicy.NoFindingBlocks(policy), layout);
    }

    /// <summary>
    /// GitHub #278 follow-up: the approval gate round summary the run's current state would post, in <paramref name="layout"/>, with the
    /// reasons the approval question recorded (or the workflow's routing when it recorded none). For the layout preview only.
    /// </summary>
    internal static async Task<string> PreviewGateAsync(ReviewWalk walk, ReviewSummaryLayoutSettings layout, CancellationToken ct)
    {
        IReadOnlyList<string> reasons = ReviewWalk.Output<ApprovalVerdict>(walk.LatestOf("NeedsHumanApproval")) is { Required: true } human
            ? human.Reasons : [];
        var facts = await ReviewGateSummary.FactsAsync(walk, ReviewGateKind.ApprovalGate, reasons, walk.Run.Subject.OwnerTeams.FirstOrDefault(), ct);
        return ReviewGateSummary.Render(null, facts with { Layout = true, LayoutSettings = layout }, walk.Warnings);
    }

    /// <summary>GitHub #278: what the approval's template slots and layout title read: the run, the advice it approved over, the cost.</summary>
    internal static ApprovalSummaryFacts ApprovalFacts(ReviewWalk walk, ReviewPolicySettings policy, IReadOnlyList<ReviewFinding> advice, string? url)
    {
        var run = walk.Run;
        return new(run.Round, walk.Iteration.Iteration, run.Subject.Title,
            run.Subject.PrNumber is { } number ? $"{run.Subject.Repo} #{number}" : run.Subject.Repo, run.Subject.Repo, run.Subject.PrNumber, url,
            ReviewCompactSummary.Counts.Of(advice.Select(f => f.Severity)),
            ReviewFixVerifySteps.Report(walk)?.Verdicts.Count(v => v.Verdict == FixVerifyVerdicts.Fixed) ?? 0,
            ReviewCompactSummary.Cost(walk, policy), policy.SummaryLayout?.Emoji);
    }

    /// <summary>
    /// A gate (design 3.1, 11.3): opens a queue item with the reasons a human is needed and parks the
    /// run. The decision API completes the execution with the decision as its outcome and wakes the executor.
    /// </summary>
    public static async Task<NodeResult> GateAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var repo = walk.Run.Subject.Repo;
        if (ReviewWorkflowPolicy.GatesOff(walk.Policy, node, repo).Value)
            return NodeResult.Ok(ApproveOutcome, $"Gate off for {repo} (Review:Policy:GatesOff:{node.Id}): passed without a person", new GateSkipped(node.Id, repo));

        var kind = GateKindOf(node);
        if (CanSkipMergeGate(kind) && (!walk.Host.Capabilities.CanMerge || walk.Run.Subject.PrNumber is null))
            return NodeResult.Ok(ApproveOutcome, "Nothing for Antiphon to merge here (no PR, or the code host cannot merge): passed, the merge is left to the author",
                new GateSkipped(node.Id, repo));

        IReadOnlyList<string> reasons = kind == ReviewGateKind.MergeGate
            ? ["approved: a person confirms the merge here, or merges on the code host"]
            : GateReasons(walk, execution);
        // GitHub #343: before Merge is offered, whether the base branch still needs an approving review the PR does not have; Merge stays
        // offered, with the reason on the gate and a run warning, so nobody presses it expecting it to work.
        if (kind == ReviewGateKind.MergeGate && !walk.Run.DryRun && ReviewWalk.Output<GateOutput>(execution) is null
            && await ReviewGateApprovalReview.UnmetAsync(walk, ct) is { } unmet)
        {
            reasons = [.. reasons, unmet];
            walk.Warnings.Add(unmet);
        }
        // GitHub #227: the reasons as data, with each check's title and severity from the run's selection.
        var details = ReviewGateReasons.Structure(reasons,
            reasons.Any(r => ReviewGateReasons.CheckReason().IsMatch(r)) ? await ReviewSelectionSteps.SelectedChecksAsync(walk, ct) : null);
        if (walk.Run.DryRun)
        {
            // GitHub #135: the dry run records the pending status and the round summary a person would see; nothing is sent.
            var recorded = kind != ReviewGateKind.MergeGate
                && await AnnounceGateAsync(walk, node, execution, kind, reasons, walk.Run.Subject.OwnerTeams.FirstOrDefault(), ct);
            return NodeResult.Stop(ReviewRunStatus.Closed, "would-wait",
                $"Dry run: would wait for a person at {node.Id} ({kind}): {string.Join("; ", reasons)}",
                new GateOutput(Guid.Empty, reasons) { SummaryPosted = recorded, ReasonDetails = details });
        }

        var gate = await walk.Store.TrackedOpenGateAsync(walk.Key, new ReviewWalkNodeKey(node.Id), ct);
        var opened = gate is null;
        // GitHub #334: a person who may decide the gate may already have approved on the code host (this head, or an earlier one whose
        // later commits hold no open finding): with AcceptHostApproval approve the gate takes it instead of asking the team again; with
        // flag (the default) the round summary names it.
        var hostApproval = opened && kind is ReviewGateKind.ApprovalGate or ReviewGateKind.ReviewGate ? await HostApprovalAsync(walk, ct) : null;
        var approveRule = node.Decisions.Select(ReviewGateRule.Find).OfType<ReviewGateRule>()
            .FirstOrDefault(rule => rule.Decision == ReviewGateDecision.Approve);
        if (ReviewHostApproval.Decides(hostApproval) && (approveRule is null
            || await ReviewGatePermission.RefusalAsync(walk.Run.Subject.Host, walk.Run.Subject.Repo, hostApproval!.Login,
                walk.Services.GetRequiredService<IOptions<ReviewSettings>>().Value, walk.Services.GetService<IReviewRepoAccess>(), ct) is not null))
            hostApproval = hostApproval! with { Action = ReviewHostApproval.Flagged };
        // GitHub #371: a small push keeps the approval a person gave this run; a bigger one asks again and says why.
        var earlier = opened && kind == ReviewGateKind.ApprovalGate && approveRule is not null && !ReviewHostApproval.Decides(hostApproval)
            && walk.Before(execution) is { } asked && walk.Workflow.Node(asked.NodeId)?.Run == "NeedsHumanApproval"
            ? await ReviewEarlierApproval.EvaluateAsync(walk, reasons, ct) : null;
        if (earlier is { Action: ReviewEarlierApproval.Withdrawn })
        {
            reasons = [.. reasons, ReviewEarlierApproval.WithdrawnReason(earlier)];
            details = [.. details, .. ReviewGateReasons.Structure([reasons[^1]])];
        }

        if (gate is null)
        {
            gate = new ReviewGate
            {
                Id = Guid.NewGuid(),
                RunId = walk.Run.Id,
                Kind = kind,
                NodeId = node.Id,
                Iteration = walk.Iteration.Iteration,
                Status = ReviewQueueItemStatus.Unassigned,
                TeamKey = walk.Run.Subject.OwnerTeams.FirstOrDefault(),
                OpenedAt = walk.Now(),
                Reasons = reasons.ToList(),
                ReasonDetailsJson = ReviewGateReasons.Serialize(details),
                HostApprovalJson = hostApproval is null ? null : ReviewHostApproval.Serialize(hostApproval),
                EarlierApprovalJson = earlier is null ? null : ReviewEarlierApproval.Serialize(earlier),
            };
            walk.Store.AddGate(gate);
        }

        if (ReviewHostApproval.Decides(hostApproval))
            return await PassOnHostApprovalAsync(walk, node, gate, kind, reasons, details, hostApproval!, approveRule!, ct);
        if (earlier is { Action: ReviewEarlierApproval.Kept })
            return await PassOnEarlierApprovalAsync(walk, node, gate, kind, reasons, details, earlier, approveRule!, ct);

        var team = gate.TeamKey is { } t ? $" ({t})" : "";
        // A merge gate opens after the approval, so antiphon/approval stays the success it is.
        // GitHub #135: the pending status names the short reasons; the round summary is posted once, when the gate opens.
        var posted = ReviewWalk.Output<GateOutput>(execution)?.SummaryPosted == true;
        if (kind != ReviewGateKind.MergeGate)
        {
            if (opened && !posted)
                posted = await AnnounceGateAsync(walk, node, execution, kind, reasons, gate.TeamKey, ct, hostApproval);
            else
                await walk.SetStatusAsync(ReviewWalk.ApprovalStatusContext, CodeHostStatusState.Pending, ReviewGateSummary.StatusDescription(kind, reasons), ct);
        }

        // GitHub #300: the gate does not wait on CI, but the run reads its checks now, so a PR waiting for a person shows where CI stands.
        // GitHub #337: checks the bot approval left watched (the merge gate after a watch approval) stay watched.
        var gateChecks = ReviewChecksWait.For(walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy);
        if (ReviewChecksWatch.Watching(walk.Run, walk.HeadSha))
            await ReviewChecksWatch.RefreshAsync(walk.Host, walk.Binding.Target, walk.Run, walk.Iteration.Iteration, gateChecks, walk.HeadSha, walk.Now(), ct);
        else if (walk.Run.Subject.PrNumber is not null)
            walk.Run.ChecksJson = await ReviewGateChecks.ReadAsync(walk.Host, walk.Binding.Target, walk.Run.Subject.BaseRef, walk.HeadSha,
                gateChecks, walk.Now(), ct);
        return NodeResult.Wait($"Waiting on a human decision{team}: {string.Join("; ", reasons)}",
            new ParkState(ReviewRunStatus.AtGate, ReviewStage.HumanGate, ReviewWaitingOn.Humans),
            new GateOutput(gate.Id, reasons) { SummaryPosted = posted, ReasonDetails = details, HostApproval = hostApproval, EarlierApproval = earlier });
    }

    /// <summary>GitHub #334: the approval on the code host that applies to the gate opening now, under the run's AcceptHostApproval.</summary>
    private static async Task<ReviewHostApprovalNote?> HostApprovalAsync(ReviewWalk walk, CancellationToken ct)
    {
        var run = walk.Run;
        if (run.Subject.PrNumber is null)
            return null;
        var mode = ReviewHostApproval.Mode(walk.Policy.ForRepo(run.Subject.Repo).Policy.AcceptHostApproval);
        if (mode == ReviewHostApproval.Ignore)
            return null;
        var open = (await walk.Store.TrackedFindingsAsync(run, ct)).Where(f => ReviewRoundsPolicy.OpenStatuses.Contains(f.Status))
            .Select(f => f.FilePath).ToHashSet(StringComparer.Ordinal);
        return await ReviewHostApproval.EvaluateAsync(walk.Host, walk.Binding.Target, new ReviewHostApproval.Input(mode, run.Subject.AuthorLogin,
            walk.HeadSha, run.Subject.OwnerTeams, run.Subject.OwnerUsers, open, walk.Now()), ct);
    }

    /// <summary>
    /// GitHub #334: the gate is decided by a person's approval on the code host: it is recorded as approved by them, the PR is told so (in
    /// place of the "a human approval is still required" summary), and the run follows the approve edge.
    /// </summary>
    private static async Task<NodeResult> PassOnHostApprovalAsync(ReviewWalk walk, WorkflowNode node, ReviewGate gate, ReviewGateKind kind,
        IReadOnlyList<string> reasons, IReadOnlyList<ReviewGateReason> details, ReviewHostApprovalNote approval, ReviewGateRule rule,
        CancellationToken ct)
    {
        gate.Status = ReviewQueueItemStatus.Done;
        gate.Decision = ReviewGateDecision.Approve;
        gate.DecidedAt = walk.Now();
        gate.DecidedBy = approval.Login;
        // A gate decision is human involvement: the bot-only counter starts again (design 5).
        walk.Run.BotOnlyRounds = 0;
        var host = walk.Run.Subject.Host.ToString();
        var url = ReviewRunUrl.Create(walk.Services.GetRequiredService<IOptions<ReviewSettings>>().Value.PublicBaseUrl, walk.Run.Id);
        var body = ReviewGateSummary.DecisionBody(kind, ReviewGateDecision.Approve, approval.Login, ReviewHostApproval.Via(approval, host), null,
            walk.Run.Round, url, note: $"{ReviewHostApproval.Sentence(approval, host)} A person was needed because: {string.Join("; ", reasons)}.");
        var posted = await ReviewGateSummary.PostAsync(walk, body, $"decision for {node.Id}", ct);
        return NodeResult.Ok(rule.Outcome, $"Approved by {approval.Login}{ReviewHostApproval.Via(approval, host)}: {string.Join("; ", reasons)}",
            new GateOutput(gate.Id, reasons) { SummaryPosted = posted, ReasonDetails = details, HostApproval = approval });
    }

    /// <summary>
    /// GitHub #371: the approval a person gave an earlier head stands, because the change since is small. Nobody decided anything now, so the
    /// bot-only counter goes on.
    /// </summary>
    private static async Task<NodeResult> PassOnEarlierApprovalAsync(ReviewWalk walk, WorkflowNode node, ReviewGate gate, ReviewGateKind kind,
        IReadOnlyList<string> reasons, IReadOnlyList<ReviewGateReason> details, ReviewEarlierApprovalNote approval, ReviewGateRule rule, CancellationToken ct)
    {
        gate.Status = ReviewQueueItemStatus.Done;
        gate.Decision = ReviewGateDecision.Approve;
        gate.DecidedAt = walk.Now();
        gate.DecidedBy = approval.Login;
        var via = ReviewEarlierApproval.Via(approval);
        var url = ReviewRunUrl.Create(walk.Services.GetRequiredService<IOptions<ReviewSettings>>().Value.PublicBaseUrl, walk.Run.Id);
        var body = ReviewGateSummary.DecisionBody(kind, ReviewGateDecision.Approve, approval.Login, via, null, walk.Run.Round, url,
            note: $"The approval was not asked for again: {approval.Why}. The push itself was reviewed.");
        var posted = await ReviewGateSummary.PostAsync(walk, body, $"decision for {node.Id}", ct);
        return NodeResult.Ok(rule.Outcome, $"Approved by {approval.Login}{via}: {approval.Why}",
            new GateOutput(gate.Id, reasons) { SummaryPosted = posted, ReasonDetails = details, EarlierApproval = approval });
    }

    /// <summary>
    /// GitHub #135: a gate that waits for a person says so on the PR: <c>antiphon/approval</c> pending with the short reasons and
    /// the run link, and a round summary (outcome, reasons, who it waits on, the gate link) as a conversation comment, from the
    /// gate node's <c>summaryTemplate</c> when it has one. Returns true when the summary was posted or, on a dry run, recorded.
    /// </summary>
    private static async Task<bool> AnnounceGateAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, ReviewGateKind kind,
        IReadOnlyList<string> reasons, string? team, CancellationToken ct, ReviewHostApprovalNote? hostApproval = null)
    {
        await walk.SetStatusAsync(ReviewWalk.ApprovalStatusContext, CodeHostStatusState.Pending, ReviewGateSummary.StatusDescription(kind, reasons), ct);
        var facts = await ReviewGateSummary.FactsAsync(walk, kind, reasons, team, ct);
        node.Params.TryGetValue(ReviewGateSummary.TemplateField, out var template);
        var body = ReviewGateSummary.Render(template, facts, walk.Warnings);
        // GitHub #334: an approval the gate only shows (AcceptHostApproval flag, or an earlier head with open findings since) is named.
        if (hostApproval is not null && body.Trim().Length > 0)
            body = body.TrimEnd('\n') + $"\n\n{ReviewHostApproval.Sentence(hostApproval, walk.Run.Subject.Host.ToString())}\n";
        return await ReviewGateSummary.PostAsync(walk, body, $"round summary for {execution.NodeId}", ct);
    }

    /// <summary>The gate's kind: its <c>gateKind</c> param, else an approval gate when its id says approve.</summary>
    public static ReviewGateKind GateKindOf(WorkflowNode node) =>
        node.StringParam("gateKind") is { } named && Enum.TryParse<ReviewGateKind>(named, ignoreCase: true, out var parsed)
            ? parsed
            : node.Id.Contains("approve", StringComparison.OrdinalIgnoreCase) ? ReviewGateKind.ApprovalGate : ReviewGateKind.ReviewGate;

    /// <summary>A gate the workflow marks <c>optional: true</c>, which <c>Review:Policy:GatesOff</c> may switch off per repo.</summary>
    public static bool IsOptional(WorkflowNode node) =>
        string.Equals(node.StringParam("optional"), "true", StringComparison.OrdinalIgnoreCase);

    private static bool CanSkipMergeGate(ReviewGateKind kind) => kind == ReviewGateKind.MergeGate;

    internal static IReadOnlyList<string> GateOutcomes(WorkflowNode node) =>
        IsOptional(node) || CanSkipMergeGate(GateKindOf(node)) ? [.. node.Decisions, ApproveOutcome] : node.Decisions;

    internal static IReadOnlyList<string> GateEdgeOutcomes(WorkflowNode node) => GateOutcomes(node)
        .Where(outcome => ReviewGateRule.Find(outcome)?.Transition == ReviewGateTransition.FollowEdge).ToArray();

    internal static IReadOnlyList<string> WaitOutcomes(WorkflowNode node) => node.ListParam("on");

    /// <summary>The events a wait may list in <c>on</c>: Refresh, RequestRound and the code host deliver these.</summary>
    internal static IReadOnlyList<string> WaitEvents { get; } =
        ["push", "merge", "close", "base-moved", "recheck", "update-requested", ReviewChecksWait.Passed, ReviewChecksWait.TimedOut];

    /// <summary>
    /// A wait (design 3.1): parks the run, with no seat held, on the events in <c>on</c>. Refresh turns
    /// code-host state into those events and completes the execution with the event as its outcome.
    /// </summary>
    public static Task<NodeResult> WaitAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var awaits = WaitOutcomes(node);
        // GitHub #282: a wait on the PR's status checks decides at once when they are already done.
        if (ReviewChecksWait.IsChecksWait(awaits))
            return ReviewChecksWait.WaitAsync(walk, node, awaits, ct);
        if (walk.Run.DryRun)
            return Task.FromResult(NodeResult.Stop(ReviewRunStatus.Closed, "would-wait",
                $"Dry run: would wait at {node.Id} for {string.Join(", ", awaits)}.", new WaitOutput(awaits)));

        var park = awaits.Contains("merge")
            ? new ParkState(ReviewRunStatus.AwaitingMerge, ReviewStage.BranchMaintenance, ReviewWaitingOn.Author)
            : new ParkState(ReviewRunStatus.AwaitingFixes, ReviewStage.AwaitingFixes, ReviewWaitingOn.Author);
        return Task.FromResult(NodeResult.Wait($"Waiting for {string.Join(", ", awaits)}", park, new WaitOutput(awaits)));
    }

    /// <summary>
    /// Record drift (D-19): the base moved while fixes are awaited. Only the move is recorded: no
    /// model call, no re-review and no branch update.
    /// </summary>
    public static async Task<NodeResult> RecordBaseDriftAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var state = await walk.Host.GetBranchStateAsync(walk.Binding.Target, walk.Run.Subject.BaseRef, walk.HeadSha, ct);
        var from = walk.Run.BaseTipSha;
        walk.Run.BaseTipSha = state.BaseTipSha;
        return NodeResult.Ok(null,
            $"The base moved {ReviewIntake.Short(from)} -> {ReviewIntake.Short(state.BaseTipSha)} while fixes are awaited; recorded only (D-19)",
            new DriftRecord(from, state.BaseTipSha));
    }

    /// <summary>The executor's side effect of a gate's approve decision: <c>antiphon/approval</c> success at the head, once.</summary>
    public static async Task ApplyGateApprovalAsync(ReviewWalk walk, ReviewNodeExecution execution, CancellationToken ct)
    {
        if (ReviewWalk.Output<ApprovalRecord>(execution) is { ApprovedSha.Length: > 0 })
            return;
        var gate = await walk.Store.ApprovingGateAsync(walk.Key, execution, ct);
        var output = ReadGateOutput(execution);
        // A later submission can replace the opening flag. Only a gate passed in this walk may still be unsaved.
        var hostApproval = gate is null ? output?.HostApproval : ReviewHostApproval.Read(gate.HostApprovalJson);
        if (!ReviewHostApproval.DecidedGate(hostApproval))
            hostApproval = null;
        // GitHub #371: an approval kept from an earlier head names that head.
        var kept = (gate is null ? output?.EarlierApproval : ReviewEarlierApproval.Read(gate.EarlierApprovalJson)) is { Action: ReviewEarlierApproval.Kept } note
            ? note : null;
        var by = hostApproval?.Login ?? gate?.DecidedBy ?? kept?.Login ?? "a human";
        // GitHub #133: an approval made through a BYOA key says so on the code host too.
        var via = hostApproval is not null ? ReviewHostApproval.Via(hostApproval, walk.Run.Subject.Host.ToString())
            : kept is not null ? ReviewEarlierApproval.Via(kept) : ReviewViewer.Via(gate?.DecidedViaByoaKeyId);
        await walk.SetStatusAsync(ReviewWalk.ApprovalStatusContext, CodeHostStatusState.Success, $"Approved by {by}{via}", ct);
        walk.Run.Status = ReviewRunStatus.Approved;
        // Local decision permissions are broader than permission to cast a vote on the PR.
        string? review = null;
        if (hostApproval is null && gate is not null && gate.Id == output?.GateId
            && !string.IsNullOrWhiteSpace(gate.DecidedBy) && !ReviewDisputes.IsAuthor(walk.Run, gate.DecidedBy)
            && (string.IsNullOrWhiteSpace(gate.AssigneeLogin) || string.Equals(gate.AssigneeLogin, gate.DecidedBy, StringComparison.OrdinalIgnoreCase)))
            review = await ReviewGateApprovalReview.PostAsync(walk, gate.Kind, gate.DecidedBy, via, gate.Reasons, ct);
        else if (hostApproval is null && gate is null && kept is not null)
            review = await ReviewGateApprovalReview.PostAsync(walk, ReviewGateKind.ApprovalGate, kept.Login, via, output!.Reasons, ct);

        execution.OutputJson = ReviewWalk.ToJson(new ApprovalRecord(walk.HeadSha, walk.Iteration.BaseSha, by, []) { GateReview = review });
    }

    private static GateOutput? ReadGateOutput(ReviewNodeExecution execution)
    {
        try
        {
            return ReviewWalk.Output<GateOutput>(execution);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> GateReasons(ReviewWalk walk, ReviewNodeExecution execution)
    {
        var reasons = new List<string>(ReviewWalk.Output<GateOutput>(execution)?.Reasons ?? []);
        var before = walk.Before(execution);
        if (before is not null && walk.Workflow.Node(before.NodeId)?.Run == "NeedsHumanApproval" && ReviewWalk.Output<ApprovalVerdict>(before) is { } verdict)
            reasons.AddRange(verdict.Reasons);
        else if (before?.Outcome == ReviewRoundsPolicy.RouteBotRoundLimit)
            reasons.Add($"{walk.Run.BotOnlyRounds} bot-only rounds without a human (limit {walk.Policy.HumanGateAfterBotOnlyRounds})");
        if (reasons.Count == 0)
            reasons.Add("the workflow routes here");
        return reasons.Distinct().ToList();
    }
}
