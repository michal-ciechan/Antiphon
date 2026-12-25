using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>The simple-change step's output: which rules matched, or what broke them, and the policy source.</summary>
public sealed record SimpleChangeOutput(bool Simple, string PolicySource, IReadOnlyList<string> RuleIds, IReadOnlyList<SimpleChangeFile> Files, string? Broken,
    IReadOnlyList<SimpleChangeMismatch>? Mismatches = null)
{
    /// <summary>
    /// GitHub #365: the check ids the matched rules' lanes name, when the step answered <c>lane</c>; select takes exactly these. Null for
    /// a <c>simple</c> or <c>normal</c> answer.
    /// </summary>
    public IReadOnlyList<string>? Lane { get; init; }
}

/// <summary>The intake section's code and decision nodes: intake, delta and categorise (design 4.1 to 4.3).</summary>
public static class ReviewIntakeSteps
{
    /// <summary>A yes/no <c>still_present</c> answer below this marks the finding fixed (design 4.2 step 3).</summary>
    public const double StillPresentThreshold = 0.5;

    /// <summary>An another-round or executor-started iteration's intake: re-reads the PR and pins its SHAs.</summary>
    public static async Task<NodeResult> IntakeAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        // GitHub #212: an eval run pinned to a range (its case's baseSha/headSha) re-reads that range, not the PR's current head.
        var pin = ReviewIntake.PinnedRange(walk.Run.Nodes);
        var snapshot = await walk.Services.GetRequiredService<ReviewIntake>().ReadAsync(walk.Run.Subject, ct, pin: pin);
        if (walk.Run.Subject.Host == ReviewHost.GitHub && snapshot.PullRequest.Title.Length > 0)
            walk.Run.Subject.Title = snapshot.PullRequest.Title;
        // GitHub #346: each round's read of the PR resolves a service account's pull request's author again when it moved.
        if (pin is null && walk.Services.GetService<ReviewAuthorResolver>() is { } authors)
            await authors.ApplyAsync(walk.Run.Subject, snapshot.PullRequest, walk.Run.Id, ct);
        ReviewIntake.Apply(walk.Run.Subject, walk.Iteration, execution, snapshot, execution.StartedAt ?? walk.Now());
        walk.Run.BaseTipSha = snapshot.PullRequest.BaseSha;
        if (ReviewIntake.EndedStatus(snapshot.PullRequest) is { } ended && walk.Run.Subject.PrNumber is not null && pin is null)
        {
            var outcome = ended == ReviewRunStatus.Merged ? "merged" : "closed";
            return NodeResult.Stop(ended, outcome, $"PR is {outcome}.");
        }

        await WithdrawBehindNoticeAsync(walk, ct);
        return NodeResult.Ok(null, execution.Summary ?? "");
    }

    /// <summary>
    /// GitHub #368: a run pinned to a head (an eval case's <c>headSha</c>, #212) that its reviewers cannot check out fails at the
    /// iteration's first step, before categorise and select spend: the transport fetches the head from the PR ref, then by its SHA, and
    /// only a head the code host no longer serves either way is refused. Refresh cannot bring such a head back, so the message says
    /// what can. Null when the run is not pinned, its PR still has the pinned head, it is not on GitHub, or the head is reachable.
    /// </summary>
    internal static async Task<string?> UnreachablePinnedHeadAsync(ReviewWalk walk, CancellationToken ct)
    {
        var subject = walk.Run.Subject;
        // A pinned head the PR still has is on its ref, where the reviewers fetch it as usual.
        if (subject.Host != ReviewHost.GitHub || ReviewIntake.Pin(walk.Run.Nodes) is not { Moved: true } pin)
            return null;
        var probe = ReviewAgentRequest.HeadProbe(walk.Run.Id, walk.Iteration.Iteration, walk.Run.Round, subject.Repo, subject.PrNumber, pin.HeadSha,
            subject.Host, null, walk.Overrides?.ReviewerTransport);
        return await walk.Services.GetRequiredService<IReviewAgentRunner>().TryReachHeadAsync(probe, ct) is { } problem
            ? $"The pinned head {pin.HeadSha} is no longer fetchable, so no reviewer could check it out: {problem.TrimEnd('.')}. Pin another head "
              + "(the case's headSha), or use a Local commit pair."
            : null;
    }

    /// <summary>
    /// GitHub #277: the "review is behind" notice posted while the run waited no longer applies once a round starts, so the intake of a
    /// round the executor starts after a wait edits it to name the round reviewing the new commits (a round the service starts edits it
    /// there, as its intake runs inline). A failed edit is logged and not retried.
    /// </summary>
    internal static async Task WithdrawBehindNoticeAsync(ReviewWalk walk, CancellationToken ct)
    {
        if (walk.Run.BehindNoticeCommentId is not { } comment)
            return;
        // This catch-up runs on the executor, outside the gate held by the request that queued it.
        using var syncGate = walk.Run.GitHubRepositoryKey is { } key && walk.Services.GetService<ReviewPoller>() is { } poller
            ? await poller.EnterSyncAsync(key, walk.Run.Subject.PrNumber, ct) : null;
        walk.Run.BehindNoticeCommentId = null;
        try
        {
            if (!await walk.Host.EditConversationCommentAsync(walk.Binding.Target, comment,
                ReviewBehindNotice.CaughtUp(walk.Run.Round, walk.Run.Subject.HeadSha), ct))
                walk.Services.GetService<ILogger<ReviewWalkLog>>()?.LogInformation(
                    "The code host cannot edit the behind notice {CommentId} of review run {RunId}", comment, walk.Run.Id);
        }
        catch (CodeHostException ex)
        {
            walk.Services.GetService<ILogger<ReviewWalkLog>>()?.LogWarning(ex,
                "Could not edit the behind notice {CommentId} of review run {RunId}", comment, walk.Run.Id);
        }
    }

    /// <summary>
    /// Delta (design 4.2): picks the scope, posts the pickup status, and on a recheck asks
    /// <c>still_present</c> once per open finding whose file changed (one batched call). A finding whose
    /// file was deleted is outdated; one no longer present is fixed, with a bot event that syncs a reply.
    /// GitHub #115: when the workflow has a fix-verify node and the fix check is on, that node checks the open findings instead.
    /// </summary>
    public static async Task<NodeResult> DeltaAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        if (await UnreachablePinnedHeadAsync(walk, ct) is { } unreachable)
            return NodeResult.Fail(unreachable);
        await walk.SetStatusAsync(ReviewWalk.ReviewStatusContext, CodeHostStatusState.Pending,
            $"Picked up by Antiphon (round {walk.Run.Round}, iteration {walk.Iteration.Iteration})", ct);
        var scope = await walk.ScopeAsync(ct);
        if (scope.Warning is { } warning)
            walk.Warnings.Add(warning);
        // GitHub #137: the scope's size is counted as intake's is, without the SizeExclude files, with the total beside it.
        var size = ReviewSize.Measure(scope.Files, walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy, walk.Services.GetService<ReviewFileClassifier>());
        var summary = new StringBuilder(ReviewIntake.Summary(scope.Files, scope.Description, scope.Note, size));
        NodeUsage? usage = null;
        // GitHub #291: the file count lets the approval guard see, later, that a round reviewed nothing new (ReviewCoverage). GitHub #389:
        // so does a round that only removed lines.
        var output = new Dictionary<string, object?>
        {
            ["range"] = scope.Range, ["description"] = scope.Description, ["files"] = scope.Files.Count,
            ["removesOnly"] = ReviewCoverage.RemovesOnly(scope.Files),
        };
        if (scope.Interdiff is { } interdiff)
            output["interdiff"] = interdiff;

        if (walk.LatestAnywhereOf("RecordBaseDrift", n => n.Status == ReviewNodeStatus.Succeeded) is { } drift
            && drift.Iteration == PreviousIteration(walk))
        {
            summary.Append("\nA base drift was recorded while fixes were awaited; the drift re-check in delta comes later (design 4.2 step 1).");
        }

        // GitHub #115: with a fix-verify node in the graph, it checks every open finding on every iteration (whatever the range);
        // delta's still_present recheck runs only without one, or with the fix check off.
        var checkedByFixVerify = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy.FixVerify.Enabled && walk.NodesOf(ReviewFixVerifySteps.Step).Count > 0;
        if (checkedByFixVerify && PreviousIteration(walk) is not null)
            summary.Append("\nOpen findings are checked by fix-verify against the author's own change.");
        if (scope.Range.IsIncremental && !checkedByFixVerify)
        {
            var changed = scope.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
            var open = await OpenFindingsAsync(walk, ct);
            var touched = open.Where(f => changed.ContainsKey(f.FilePath)).ToList();
            var disputed = ReviewDisputes.DisputedInputs(touched);
            var outdated = touched.Where(f => changed[f.FilePath].Status == CodeHostFileStatus.Deleted).ToList();
            foreach (var finding in outdated)
            {
                finding.Status = ReviewFindingStatus.Outdated;
                finding.UpdatedAt = walk.Now();
            }

            var asked = touched.Except(outdated).ToList();
            var fixedKeys = new List<string>();
            if (asked.Count > 0)
            {
                var diff = await walk.DiffAsync(scope, ct);
                var questions = asked.Select(f => DecisionQuestion.Noul(StillPresentName(f.Key),
                    $"Is finding {f.Key} ({f.Title}, at {f.FilePath}: `{f.Anchor.Trim()}`) still present after the change below?")).ToList();
                var state = StillPresentState(asked, diff, walk.Policy.DiffWindowChars);
                var decided = await walk.Services.GetRequiredService<DecisionChain>()
                    .DecideAsync(walk.ChainName(node), new DecisionRequest(state, questions), ct);
                usage = NodeUsage.From(decided);
                foreach (var finding in asked)
                {
                    if (!decided.Answers.TryGetValue(StillPresentName(finding.Key), out var answer) || answer.Refused
                        || YesProbability(answer) >= StillPresentThreshold)
                        continue;
                    finding.Status = ReviewFindingStatus.Fixed;
                    finding.UpdatedAt = walk.Now();
                    AddBotEvent(walk, finding, ReviewFindingAction.Fixed,
                        $"No longer present at {ReviewIntake.Short(walk.Iteration.HeadSha)} (still_present p={YesProbability(answer):0.00}).");
                    fixedKeys.Add(finding.Key);
                }
            }

            await ReviewDisputes.ReconcileCheckedAsync(walk, disputed, ct);
            summary.Append($"\nOpen findings: {open.Count}; rechecked {asked.Count}, fixed {fixedKeys.Count}, outdated {outdated.Count}.");
            output["rechecked"] = asked.Select(f => f.Key).ToList();
            output["fixed"] = fixedKeys;
            output["outdated"] = outdated.Select(f => f.Key).ToList();
        }

        // CARD-2418 D-2 (GitHub #95): delta detects the shipped bumps over the whole PR; resolving them stays with the later caller.
        // Detection is best-effort: a file-list failure adds nothing and leaves the detect unset so that caller can retry.
        try
        {
            var bumps = await walk.TemplateBumpsAsync(ct);
            if (bumps.Count > 0)
                summary.Append($"\nShipped bumps detected: {bumps.Count}.");
        }
        catch (CodeHostException)
        {
            // Best-effort: the delta result stands without the sentence.
        }

        // GitHub #163: a moved base scoped by interdiff reviews the author's change only, so it is incremental too.
        return NodeResult.Ok(scope.IsRelative ? "incremental" : "full", summary.ToString(), output, usage);
    }

    /// <summary>One batched decision call (design 4.3); later iterations only raise the blast radius and add categories.</summary>
    public static async Task<NodeResult> CategoriseAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var scope = await walk.ScopeAsync(ct);
        DiffWindow? window = null;
        var settings = walk.Services.GetRequiredService<IOptions<ReviewDecisionSettings>>()
            .Value.Categorise;
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            budget.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var policy = await walk.ReadPinnedReviewFileAsync(".antiphon/review/categorise.json", budget.Token);
                if (policy is not null)
                    settings = ReviewCategorisation.ApplyRepoPolicy(settings, policy);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
            {
                throw new TimeoutException("The categorise review policy exceeded its read deadline.");
            }
        }
        var templateUsages = new List<NodeUsage>();
        var state = await ReviewStateTemplate.BuildAsync(walk, "categorise", scope, async token =>
        {
            var pr = await walk.Host.GetPullRequestAsync(walk.Binding.Target, token);
            var diff = await walk.DiffAsync(scope, token);
            var note = diff is null ? "The code host will not render this diff (too large); judge from the file list." : null;
            window = diff is null ? null : ReviewDiffWindow.Build(diff, walk.Policy.DiffWindowChars, walk.Services.GetService<ReviewFileClassifier>());
            return ReviewCategorisation.BuildState(walk.Run.Subject.Title, pr.Description, scope.Description, scope.Files, window, note, settings);
        }, ct, templateUsages);
        var chain = walk.ChainName(node);
        var chains = walk.Services.GetRequiredService<DecisionChain>();
        var request = new DecisionRequest(state, ReviewCategorisation.BuildQuestions(settings));
        // GitHub #156 follow-up: a question sampled on the first entry alone keeps that entry's answer (no confidence escalation).
        var firstEntry = ReviewCategoriseSampling.FirstEntryQuestions(settings);
        var first = firstEntry.Count > 0
            ? await chains.DecideAsync(chain, request, firstEntry, ct)
            : await chains.DecideAsync(chain, request, ct);
        var gatePolicy = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy;
        // GitHub #156: questions configured for several samples are asked again and aggregated conservatively; none by default.
        var sampled = await ReviewCategoriseSampling.SampleAsync(chains, chain, request, first, settings,
            gatePolicy.EffectiveHumanRequiredCategories, ct);
        // GitHub #156 follow-up: each gate-driving answer's distance from its gate's cut-off is recorded; one within the
        // question's CutoffMargin is uncertain and routed (a stronger chain, or a person). No margin by default.
        var gated = await ReviewCategoriseCutoff.ApplyAsync(chains, chain, request, sampled.Result, settings, gatePolicy, ct);
        var decided = gated.Result;
        var usage = NodeUsage.From(decided);
        foreach (var extra in templateUsages)
            usage = NodeUsage.Add(usage, extra) ?? usage;
        var outcome = ReviewCategorisation.Read(decided.Answers, out var unanswered, settings);
        if (outcome is null)
            return NodeResult.Fail($"Chain '{chain}' gave no answer for {string.Join(", ", unanswered)} (refused by every entry).", usage);

        List<string> needsPerson = [.. sampled.NeedsPerson, .. gated.NeedsPerson];
        if (needsPerson.Count > 0 || ReviewCategoriseCutoff.Checks(settings))
            outcome = outcome with { NeedsPerson = needsPerson };

        var run = walk.Run;
        run.BlastReach = Raise(run.BlastReach, outcome.Reach);
        run.BlastExternalContract = Raise(run.BlastExternalContract, outcome.ExternalContract);
        run.BlastData = Raise(run.BlastData, outcome.Data);
        run.BlastRollbackAtRelease = Raise(run.BlastRollbackAtRelease, outcome.RollbackAtRelease);
        run.BlastReversalAfterMonths = Raise(run.BlastReversalAfterMonths, outcome.ReversalAfterMonths);
        run.BlastExposure = Raise(run.BlastExposure, outcome.Exposure);
        run.Categories = run.Categories.Union(outcome.Categories, StringComparer.Ordinal).ToList();
        var others = first.Calls.Where(c => c.Outcome == "ok" && c.Provider != usage.Provider).Select(c => c.Provider).Distinct().ToList();
        var summary = ReviewCategorisation.Describe(outcome) + (others.Count > 0 ? $"; escalated to {string.Join(", ", others)}" : "")
            + string.Concat(sampled.Notes.Concat(gated.Notes).Select(note => $"\n{note}"))
            + (window is { Complete: false } ? $"\nSaw {window.DescribeByClass()}" : "");
        await walk.SetStatusAsync(ReviewWalk.ReviewStatusContext, CodeHostStatusState.Pending, $"Categorised: {outcome.ChangeKind}", ct);
        return NodeResult.Ok(outcome.ChangeKind, summary, outcome, usage);
    }

    /// <summary>GitHub #365: the simple-change outcome of a rule with a lane; its edge goes to select, past categorise.</summary>
    public const string LaneOutcome = "lane";

    /// <summary>
    /// Simple change (GitHub #86): <c>simple</c> when the repo's simple-change rules explain every file
    /// the PR changes, read from the file contents at base and head with no model call; the run then
    /// skips categorise, select and review. <c>normal</c> otherwise, naming the file and key that broke
    /// the rules. Open findings from an earlier round always take the normal path. GitHub #365: <c>lane</c> when a
    /// matched rule names checks: the run skips categorise and select takes those checks only. An open or regex finding of a
    /// lane check keeps the lane.
    /// </summary>
    public static async Task<NodeResult> SimpleChangeAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var (policy, source) = walk.Policy.ForRepo(walk.Run.Subject.Repo);
        var rules = policy.SimpleChange ?? [];
        if (rules.Count == 0)
            return Normal("No simple-change rules apply to this repo", new(false, [], [], null));

        // GitHub #365: an open or regex finding of a check some rule's lane names may still take that lane; the rest decide now.
        var lanes = LaneOf(rules);
        // GitHub #362: an open ownership finding is not code to re-review; it does not force the normal review.
        var open = (await OpenFindingsAsync(walk, ct)).Where(f => !ReviewOwnershipFindings.IsOwnershipCheck(f.CheckId)).ToList();
        if (Outside(open, lanes) is { Count: > 0 } openOutside)
            return Normal($"{openOutside.Count} findings are open from an earlier round: the normal review", new(false, [], [], "open findings"));

        // GitHub #142 and CARD-2280: a file-convention or regex finding is never explained by a simple-change rule.
        var conventions = ReviewWalk.Output<ReviewerOutput>(walk.LatestOf(ReviewFileConventions.Step));
        var regex = ReviewWalk.Output<ReviewerOutput>(walk.LatestOf(ReviewRegexChecks.Step));
        if (DeterministicNormalReason(conventions, regex, lanes) is { } reason)
            return Normal(reason.Summary, new(false, [], [], reason.Broken));

        var range = walk.WholeRange;
        var files = await walk.Host.ListChangedFilesAsync(walk.Binding.Target, range, ct);
        var changes = new List<ReviewSimpleChange.FileChange>();
        foreach (var file in files)
        {
            if (!ReviewSimpleChange.InAnyRule(file.Path, rules))
            {
                changes.Add(new(file.Path, false, null, null));
                continue;
            }

            var modified = file.Status == CodeHostFileStatus.Modified;
            try
            {
                changes.Add(new(file.Path, modified,
                    modified ? await walk.Host.ReadFileAsync(walk.Binding.Target, range.BaseSha, file.Path, ct) : null,
                    modified ? await walk.Host.ReadFileAsync(walk.Binding.Target, range.HeadSha, file.Path, ct) : null));
            }
            catch (CodeHostException ex)
            {
                // Only a positive answer skips the review: an unreadable file takes the normal path.
                return Normal($"{file.Path} could not be read ({ex.Message}): the normal review", new(false, [], [], $"{file.Path}: unreadable"));
            }
        }

        var verdict = ReviewSimpleChange.Evaluate(changes, rules);
        if (!verdict.Simple)
            return Normal($"Not a simple change: {verdict.Broken}", verdict);

        // GitHub #95: a resolved migration or schema path is not a simple change. An unresolved range is not this gate.
        var shipped = ReviewShippedChanges.NormalReason(await walk.TemplateBumpRangesAsync(ct));
        if (shipped is not null)
            return Normal(shipped, verdict with { Simple = false, Broken = "shipped range" });

        // GitHub #365: the lane of the rules that matched; another rule's lane takes no finding.
        var ids = string.Join(", ", verdict.RuleIds);
        var lane = LaneOf(rules.Where(r => verdict.RuleIds.Contains(r.Id, StringComparer.Ordinal)));
        if (Outside(open, lane) is { Count: > 0 } notLane)
            return Normal($"{notLane.Count} findings are open from an earlier round: the normal review", verdict with { Simple = false, Broken = "open findings" });
        if (DeterministicNormalReason(conventions, regex, lane) is { } laneReason)
            return Normal(laneReason.Summary, verdict with { Simple = false, Broken = laneReason.Broken });
        if (lane.Count > 0)
            return await LaneAsync();

        await walk.SetStatusAsync(ReviewWalk.ReviewStatusContext, CodeHostStatusState.Success, $"Simple change ({ids}): no model review", ct);
        return NodeResult.Ok("simple", $"simple-change: {ids} ({verdict.Files.Count} files; policy: {source})",
            new SimpleChangeOutput(true, source, verdict.RuleIds, verdict.Files, null));

        async Task<NodeResult> LaneAsync()
        {
            var checks = string.Join(", ", lane);
            // A workflow without the lane's edge (an older or edited graph) reviews the change in full: more review, not less.
            if (!walk.Workflow.Edges.Any(e => e.From == node.Id && e.Labels.Contains(LaneOutcome, StringComparer.Ordinal)))
                return Normal($"simple-change {ids} names lane checks ({checks}), but the workflow has no simple-change[lane] edge: the normal review",
                    verdict with { Simple = false, Broken = "no lane edge" });
            var catalogue = (await walk.ChecksAsync(ct)).Checks;
            var missing = lane.Where(id => !catalogue.Any(c => c.IsActive && string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase))).ToList();
            if (missing.Count > 0)
                return Normal($"simple-change {ids} names lane checks that are not active checks ({string.Join(", ", missing)}): the normal review",
                    verdict with { Simple = false, Broken = "lane check missing" });
            await walk.SetStatusAsync(ReviewWalk.ReviewStatusContext, CodeHostStatusState.Pending, $"Simple change ({ids}): lane checks {checks}", ct);
            return NodeResult.Ok(LaneOutcome, $"simple-change lane: {ids} ({verdict.Files.Count} files; checks {checks}; policy: {source})",
                new SimpleChangeOutput(true, source, verdict.RuleIds, verdict.Files, null) { Lane = lane });
        }

        NodeResult Normal(string summary, SimpleChangeVerdict v) =>
            NodeResult.Ok("normal",
            $"{summary} (policy: {source})" + string.Concat(v.Mismatches.Where(m => m.RequiresHuman).Select(m => $"\nA person must approve: {m.Reason}")),
            new SimpleChangeOutput(false, source, v.RuleIds, v.Files, v.Broken, v.Mismatches));
    }

    /// <summary>GitHub #365: the distinct check ids the rules' lanes name, in rule order.</summary>
    private static List<string> LaneOf(IEnumerable<ReviewSimpleChangeRule> rules) =>
        rules.SelectMany(r => r.Checks ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>GitHub #365: the findings whose check is not in <paramref name="lane"/>.</summary>
    private static List<ReviewFinding> Outside(IEnumerable<ReviewFinding> findings, IReadOnlyCollection<string> lane) =>
        findings.Where(f => f.CheckId is not { } check || !lane.Contains(check, StringComparer.OrdinalIgnoreCase)).ToList();

    /// <summary>
    /// CARD-2280: conventions findings win and keep today's sentence. Regex-only findings name <c>regex checks</c>.
    /// Neither returns null and simple-change continues. GitHub #365: a regex finding of a check in <paramref name="lane"/> counts as
    /// neither.
    /// </summary>
    internal static (string Summary, string Broken)? DeterministicNormalReason(ReviewerOutput? conventions, ReviewerOutput? regex,
        IReadOnlyCollection<string>? lane = null)
    {
        if (conventions is { Findings.Count: > 0 })
            return (FindingSentence(conventions.Findings, "file-convention"), "file conventions");
        // GitHub #362: the ownership findings ride on the regex step's output but say nothing about the code.
        // GitHub #365: a regex check a simple-change lane names is reviewed by that lane, so its finding does not end the lane.
        var regexFindings = regex?.Findings.Where(f => !ReviewOwnershipFindings.IsOwnershipCheck(f.Check)
            && lane?.Contains(f.Check, StringComparer.OrdinalIgnoreCase) != true).ToList() ?? [];
        if (regexFindings.Count > 0)
            return (FindingSentence(regexFindings, "regex"), "regex checks");
        return null;
    }

    private static string FindingSentence(IReadOnlyList<AbfFinding> findings, string noun) =>
        $"{findings.Count} {noun} findings ("
        + string.Join(", ", findings.Select(f => $"{f.File}: {f.Title}").Take(3))
        + (findings.Count > 3 ? ", ..." : "") + "): the normal review";

    public static string StillPresentName(string key) => $"still_present_{key.ToLowerInvariant()}";

    public static double YesProbability(DecisionAnswer answer) =>
        answer.Probabilities is { } p && p.TryGetValue("yes", out var yes) ? yes : answer.Value == "yes" ? answer.Confidence ?? 1 : 0;

    /// <summary>A bot-authored finding event; it syncs to the thread like a human response.</summary>
    public static void AddBotEvent(ReviewWalk walk, ReviewFinding finding, ReviewFindingAction action, string text)
    {
        var evt = new ReviewFindingEvent
        {
            Id = Guid.NewGuid(),
            FindingId = finding.Id,
            Action = action,
            ActorLogin = ReviewWalk.BotLogin,
            ActorDisplayName = "Antiphon",
            Text = text,
            SyncState = ReviewSyncState.Pending,
            CreatedAt = walk.Now(),
        };
        walk.Store.AddFindingEvent(evt);
        finding.SyncState = ReviewSyncState.Pending;
    }

    /// <summary>The run's open findings, tracked.</summary>
    public static async Task<List<ReviewFinding>> OpenFindingsAsync(ReviewWalk walk, CancellationToken ct)
    {
        var open = ReviewRoundsPolicy.OpenStatuses.ToList();
        return await walk.Store.TrackedOpenFindingsAsync(walk.Key, open, ct);
    }

    private static int? PreviousIteration(ReviewWalk walk) =>
        walk.Run.Iterations.Where(i => i.Iteration < walk.Iteration.Iteration).Select(i => (int?)i.Iteration).Max();

    internal static string StillPresentState(IReadOnlyList<ReviewFinding> findings, string? diff, int budget)
    {
        var state = new StringBuilder("Open review findings, each anchored on one line of code:\n");
        foreach (var finding in findings)
        {
            state.Append("- ").Append(finding.Key).Append(" [").Append(finding.Severity).Append("] ").Append(finding.FilePath)
                .Append(": ").AppendLine(finding.Title)
                .Append("  anchor: ").AppendLine(finding.Anchor.Trim());
        }

        state.AppendLine().AppendLine("The change since the findings were raised:");
        state.AppendLine(diff is null ? "(the code host will not render this diff)"
            : ReviewDiffWindow.Build(diff, budget).Text);
        return state.ToString();
    }

    private static int Raise(int? current, int value) => current is { } c ? Math.Max(c, value) : value;
}
