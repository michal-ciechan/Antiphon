using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Learn;

/// <summary>
/// GitHub #192: the learn cases on disk: one eval case per PR in <c>Review:EvalSuitesPath/&lt;Review:Learn:Eval:CaseSuite&gt;/</c>, created or
/// updated from classified learn signals (<see cref="ReviewLearnCases"/>) at the base and head the finding was reviewed at.
/// </summary>
public sealed class ReviewLearnCaseStore(IReviewLearnCaseReadStore store, IOptions<ReviewSettings> settings, IOptions<ReviewPolicySettings>? policy = null)
{
    /// <summary>
    /// Creates or updates the case of each signal's PR, in signal order (a later reading of a finding replaces an earlier one); returns
    /// the cases written and why a signal gave none. Nothing is written without <c>Review:EvalSuitesPath</c>.
    /// </summary>
    public async Task<(IReadOnlyList<string> Cases, IReadOnlyList<string> Problems)> EnsureAsync(IReadOnlyList<ReviewLearnSignal> signals, CancellationToken ct)
    {
        var problems = new List<string>();
        var root = settings.Value.EvalSuitesPath;
        var suite = (settings.Value.Learn?.Eval ?? new ReviewLearnEvalSettings()).CaseSuite.Trim();
        if (string.IsNullOrWhiteSpace(root))
            return ([], ["Review:EvalSuitesPath is not set, so no learn case was written."]);
        if (!ReviewEvals.IsSlug(suite))
            return ([], [$"Review:Learn:Eval:CaseSuite '{suite}' is not a folder name."]);
        if (signals.Count == 0)
            return ([], []);

        var findingIds = signals.Select(s => s.FindingId).Distinct().ToList();
        var findings = await store.FindingsByIdAsync(findingIds, ct);
        var runIds = signals.Select(s => s.RunId).Distinct().ToList();
        var runs = await store.RunsWithIterationsAsync(runIds, ct);
        var folder = Path.Combine(root, suite);
        var written = new Dictionary<string, (ReviewEvalCase Case, string Header)>(StringComparer.Ordinal);
        foreach (var signal in signals.OrderBy(s => s.CreatedAt))
        {
            if (!findings.TryGetValue(signal.FindingId, out var finding) || !runs.TryGetValue(signal.RunId, out var run))
            {
                problems.Add($"Signal {signal.Id}: its finding or run is gone; no case.");
                continue;
            }

            // The iteration the finding was raised in: its reviewed base and head.
            var iteration = run.Iterations.Where(i => i.Round == finding.RoundRaised && i.HeadSha != null).OrderBy(i => i.Iteration).FirstOrDefault()
                ?? run.Iterations.Where(i => i.HeadSha != null).OrderBy(i => i.Iteration).FirstOrDefault();
            var input = new ReviewLearnCaseInput(run.Subject.Host, run.Subject.Repo, run.Subject.PrNumber, iteration?.BaseSha ?? run.Subject.BaseSha,
                iteration?.HeadSha ?? run.Subject.HeadSha, run.Id, finding.Key, finding.FilePath, finding.LineStart, finding.Severity, finding.Title,
                finding.Suggestion, finding.Body ?? "", signal.Outcome, signal.StandingInstruction, signal.Instruction);
            var name = ReviewLearnCases.CaseName(input.Host, input.Repo, input.PrNumber, input.HeadSha);
            if (!written.TryGetValue(name, out var entry))
            {
                var path = Path.Combine(folder, name + ".yaml");
                entry = (File.Exists(path) ? ReviewEvals.Parse(await File.ReadAllTextAsync(path, ct)) : null!, ReviewLearnCases.Header(input));
            }

            var updated = ReviewLearnCases.Update(entry.Case, input, out var problem);
            if (problem is not null)
                problems.Add($"{name}: {problem}");
            // GitHub #212: the header names the base and head the case is pinned at, which an earlier signal may have set.
            written[name] = (updated, ReviewLearnCases.Header(input with { BaseSha = updated.BaseSha ?? input.BaseSha, HeadSha = updated.HeadSha ?? input.HeadSha }));
        }

        Directory.CreateDirectory(folder);
        foreach (var (name, (c, header)) in written)
            await File.WriteAllTextAsync(Path.Combine(folder, name + ".yaml"), ReviewEvals.Write(c, header), ct);
        return (written.Keys.ToList(), problems);
    }

    /// <summary>
    /// GitHub #387: creates or updates a <c>replyIntent</c> case for each reply whose reading a person corrected (the latest correction counts), in
    /// <c>Review:Learn:Eval:ReplyIntentSuite</c>; returns why a correction gave none. A case that already says so is left alone, so
    /// what a person edited in it stays.
    /// </summary>
    public async Task<IReadOnlyList<string>> EnsureReplyCasesAsync(IReadOnlyList<ReviewLearnSignal> signals, CancellationToken ct)
    {
        var root = settings.Value.EvalSuitesPath;
        var suite = (settings.Value.Learn?.Eval ?? new ReviewLearnEvalSettings()).ReplyIntentSuite?.Trim() ?? "";
        var corrections = signals.Where(s => s is { Kind: ReviewReplyIntents.CorrectionKind, FindingEventId: not null })
            .GroupBy(s => s.FindingEventId!.Value).Select(g => g.OrderByDescending(s => s.CreatedAt).First()).OrderBy(s => s.CreatedAt).ToList();
        if (string.IsNullOrWhiteSpace(root) || suite.Length == 0 || corrections.Count == 0)
            return [];
        if (!ReviewEvals.IsSlug(suite))
            return [$"Review:Learn:Eval:ReplyIntentSuite '{suite}' is not a folder name."];

        var problems = new List<string>();
        var findings = await store.FindingsByIdAsync(corrections.Select(s => s.FindingId).Distinct().ToList(), ct);
        var runs = await store.RunsWithIterationsAsync(corrections.Select(s => s.RunId).Distinct().ToList(), ct);
        var events = await store.EventsByIdAsync(corrections.Select(s => s.FindingEventId!.Value).ToList(), ct);
        var folder = Path.Combine(root, suite);
        foreach (var correction in corrections)
        {
            if (!findings.TryGetValue(correction.FindingId, out var finding) || !runs.TryGetValue(correction.RunId, out var run)
                || !events.TryGetValue(correction.FindingEventId!.Value, out var evt) || string.IsNullOrWhiteSpace(evt.Text))
            {
                problems.Add($"Correction {correction.Id}: its reply, finding or run is gone; no reply-intent case.");
                continue;
            }

            var intents = (ReviewPolicyLayering.LayeredPolicyOf(run.EffectivePolicy) ?? policy?.Value ?? new ReviewPolicySettings())
                .ForRepo(run.Subject.Repo).Policy.ReplyIntent ?? new ReviewReplyIntentSettings();
            var body = ReviewThreadSync.CommentIdOf(evt.Text) is { } comment ? ReviewThreadSync.ReplyBody(evt.Text, comment) : evt.Text;
            var name = ReviewReplyIntentEvals.CaseName(correction.Repo, correction.PrNumber, evt.Id);
            var path = Path.Combine(folder, name + ".yaml");
            var text = File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null;
            var before = text is null ? null : ReviewEvals.Parse(text);
            var was = before is null ? null : ReviewEvals.Write(before, "");
            var updated = ReviewReplyIntentEvals.FromCorrection(before, correction, run.Subject.Host, finding, body, evt.ActorLogin,
                ReviewReplyClaims.RoleOf(evt.ActorLogin, intents, login => ReviewDisputes.IsAuthor(run, login)));
            if (ReviewEvals.Write(updated, "") == was)
                continue;
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(path, ReviewEvals.Write(updated,
                $"# Reply-intent case (GitHub #387): what a reply on {correction.FindingKey} of {correction.Repo}{(correction.PrNumber is { } n ? $"#{n}" : "")} means, as a person corrected it.\n"
                + "# A later correction of the same reply updates its expectations. Set textJudgeable: false when the text alone does not say it.\n"), ct);
        }

        return problems;
    }
}

/// <summary>
/// GitHub #192: the A/B eval gate on learn proposals (design 13). For a proposal in an open pull request (<c>awaiting-eval</c>) it builds the
/// cases of its signals' PRs, writes an A/B suite (<c>ab-&lt;id8&gt;</c>: the golden set and those cases), and, within the per-proposal and
/// per-day cost caps, replays it as two eval variants (#165): the current configuration, and a variant <c>learn-&lt;id8&gt;</c> whose runs read
/// the proposal's file written into its layer (<see cref="ReviewLayerFileOverride"/>), both reusing the model cache (#118) where inputs are
/// unchanged. When both are scored it decides (<see cref="ReviewLearnEvals.Decide"/>), attaches the table to the proposal's pull request,
/// and merges it without a person or routes the proposal to a <c>LearnProposal</c> gate with the diff of outcomes.
/// </summary>
public sealed class ReviewLearnEvalService(
    IReviewLearnEvalStore store,
    IUnitOfWork work,
    ReviewEvalService evals,
    ReviewLearnCaseStore cases,
    ReviewReadScope reads,
    ReviewViewer viewer,
    CodeHostRouter router,
    IOptions<ReviewSettings> settings,
    TimeProvider time,
    ILogger<ReviewLearnEvalService>? logger = null)
{
    public const string SuitePrefix = "ab-";
    public const string VariantPrefix = "learn-";

    /// <summary>The most proposals one scheduled pass starts or advances.</summary>
    public const int MaxPerPass = IReviewLearnEvalStore.MaxPerPass;

    private ReviewLearnEvalSettings Eval => settings.Value.Learn?.Eval ?? new ReviewLearnEvalSettings();

    private ReviewLearnSettings Learn => settings.Value.Learn ?? new ReviewLearnSettings();

    /// <summary><c>POST /api/review-learn/proposals/{id}/eval</c>: starts the proposal's A/B, or scores and decides it once its runs are done.</summary>
    public async Task<ReviewLearnProposalDto> EvalAsync(Guid id, CancellationToken ct)
    {
        if (!reads.HasInstanceScope(viewer))
            throw new ForbiddenException("The A/B eval gate replays the golden set; it needs instance-wide review access.", "review_instance_scope_required");
        if (!Learn.EvalEnabledAnywhere(settings.Value.Layers))
            throw new BadRequestException("The A/B eval gate is off; set Review:Learn:Eval:Enabled.", "review_learn_eval_off");
        if (ReviewLearnPrerequisites.EvalProblem(settings.Value) is { } missing)
            throw new BadRequestException($"The A/B eval gate cannot run: {missing}.", "review_learn_eval_off");
        var proposal = await store.FindTrackedProposalAsync(id, ct) ?? throw new NotFoundException("Review learn proposal", id);
        // GitHub #204: the gate is switchable per layer and repo.
        if (ReviewLearnMerges.Switches(settings.Value, proposal).EvalEnabled is { Value: false } off)
            throw new BadRequestException($"The A/B eval gate is off for this proposal ({off.From}).", "review_learn_eval_off");
        if (!Testable(proposal))
            throw new ConflictException($"Learn proposal {id} is {proposal.Status}; only an awaiting-eval or evaluating proposal, or a proposed one "
                + "not yet in a pull request (evaluated in place), is A/B tested.", "review_learn_eval_state");
        await StepAsync(proposal, ct);
        await work.SaveAsync(ct);
        return ReviewLearnProposalDto.From(proposal);
    }

    /// <summary>The scheduled pass: starts or advances the oldest awaiting-eval and evaluating proposals; returns how many changed state.</summary>
    public async Task<int> AdvanceAllAsync(CancellationToken ct)
    {
        // GitHub #204: on by default, per layer and repo too; without Review:EvalSuitesPath it is skipped (as if off).
        if (!Learn.EvalEnabledAnywhere(settings.Value.Layers) || !ReviewLearnPrerequisites.EvalReady(settings.Value))
            return 0;
        // GitHub #204: a proposal not yet in a pull request (Review:Learn:Eval:BeforePullRequest, or OpenPullRequests off) is evaluated in place.
        var candidates = await store.EvalCandidatesAsync(ct);
        var ids = candidates.Where(p => Learn.For(p.Repo, p.TargetLayer ?? p.LayerKind, p.Team, settings.Value.Layers).EvalEnabled.Value)
            .Select(p => p.Id).Take(MaxPerPass).ToList();
        var changed = 0;
        foreach (var id in ids)
        {
            var proposal = await store.GetTrackedProposalAsync(id, ct);
            var before = proposal.Status;
            try
            {
                await StepAsync(proposal, ct);
                await work.SaveAsync(ct);
                changed += proposal.Status == before ? 0 : 1;
            }
            catch (Exception ex) when (ex is HttpException or CodeHostException or IOException)
            {
                logger?.LogWarning(ex, "Review learn A/B of proposal {ProposalId} did not advance", id);
                work.Discard();
            }
        }

        return changed;
    }

    /// <summary>
    /// Whether the A/B gate takes the proposal: in its pull request (<c>awaiting-eval</c>), running (<c>evaluating</c>), or GitHub #204:
    /// written and checked but in no pull request yet (<c>proposed</c>), whose candidate layer is evaluated in place.
    /// </summary>
    public static bool Testable(ReviewLearnProposal p) => p.Status is ReviewLearnStatuses.AwaitingEval or ReviewLearnStatuses.Evaluating
        || (p.Status == ReviewLearnStatuses.Proposed && p.PullRequestNumber is null && p.FilePath is not null && p.PatchText is not null);

    private Task StepAsync(ReviewLearnProposal proposal, CancellationToken ct) => proposal.Status switch
    {
        ReviewLearnStatuses.AwaitingEval or ReviewLearnStatuses.Proposed => StartAsync(proposal, ct),
        ReviewLearnStatuses.Evaluating => AdvanceAsync(proposal, ct),
        _ => Task.CompletedTask,
    };

    /// <summary>Builds the proposal's cases and A/B suite, checks the cost caps, and starts the baseline and candidate evals.</summary>
    private async Task StartAsync(ReviewLearnProposal proposal, CancellationToken ct)
    {
        var eval = Eval;
        var now = time.GetUtcNow().UtcDateTime;
        proposal.UpdatedAt = now;
        var root = settings.Value.EvalSuitesPath;
        if (string.IsNullOrWhiteSpace(root))
        {
            proposal.Problem = "The A/B needs Review:EvalSuitesPath (the golden set and the learn cases live there).";
            return;
        }

        // GitHub #204: no pull request is needed: the candidate variant reads the proposal's file written into its layer, in place.
        if (proposal.LayerRepo is null || proposal.FilePath is null || proposal.PatchText is null)
        {
            proposal.Problem = "The A/B needs the proposal's file.";
            return;
        }

        var signals = await store.SignalsOfAsync(proposal, ct);
        var id8 = proposal.Id.ToString("N")[..8];
        var suite = SuitePrefix + id8;
        IReadOnlyList<string> built, caseProblems;
        var goldenCases = new List<string>();
        try
        {
            (built, caseProblems) = await cases.EnsureAsync(signals, ct);
            var folder = Path.Combine(root, suite);
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
            Directory.CreateDirectory(folder);
            var golden = Path.Combine(root, eval.GoldenSuite.Trim());
            if (ReviewEvals.IsSlug(eval.GoldenSuite.Trim()) && Directory.Exists(golden))
            {
                foreach (var file in Directory.GetFiles(golden)
                             .Where(f => f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)))
                {
                    // GitHub #387: a proposal's file changes reviews, not the reply classifier, so its golden cases would only cost.
                    if (IsReplyCase(await File.ReadAllTextAsync(file, ct)))
                        continue;
                    var name = Path.GetFileNameWithoutExtension(file);
                    File.Copy(file, Path.Combine(folder, name + ".yaml"), overwrite: true);
                    goldenCases.Add(name);
                }
            }

            var learnFolder = Path.Combine(root, eval.CaseSuite.Trim());
            foreach (var name in built)
                File.Copy(Path.Combine(learnFolder, name + ".yaml"), Path.Combine(folder, name + ".yaml"), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or YamlDotNet.Core.YamlException)
        {
            proposal.Problem = Cap($"The A/B suite could not be written: {ex.Message}", 2000);
            return;
        }

        (proposal.EvalSuite, proposal.EvalCases) = (suite, built.ToList());
        if (built.Count == 0)
        {
            await GateAsync(proposal, ["No eval case could be built from the proposal's signals, so the A/B cannot show the patch gives the corrected outcome.",
                .. caseProblems.Take(3)], "A/B not run: no case from the signals.", now, ct);
            return;
        }

        // The cost caps: the estimate (each case at its mean earlier run cost, two variants) against the proposal's and the day's cap.
        // GitHub #214: each earlier run's cost over all its executions, the reviewer fan-out items included.
        var names = goldenCases.Concat(built).Distinct(StringComparer.Ordinal).ToList();
        var history = (await store.CaseRunCostsAsync(names, ct))
            .GroupBy(r => r.EvalCase!).ToDictionary(g => g.Key, g => g.Average(r => r.CostUsd), StringComparer.Ordinal);
        var estimate = ReviewLearnEvals.Estimate(names, history, eval.CaseRunUsd);
        proposal.EvalEstimateUsd = estimate;
        if (estimate > eval.MaxProposalUsd)
        {
            await GateAsync(proposal, [$"The A/B would cost about ${estimate:0.00} (2 variants of {names.Count} cases), over the per-proposal cap "
                + $"Review:Learn:Eval:MaxProposalUsd ${eval.MaxProposalUsd:0.00}; it was not run."], $"A/B refused: about ${estimate:0.00}, over the per-proposal cap.", now, ct);
            return;
        }

        var dayStart = now.Date;
        var spent = await store.SpentSinceAsync(proposal, dayStart, ct);
        if (spent + estimate > eval.MaxDailyUsd)
        {
            await GateAsync(proposal, [$"The A/B would cost about ${estimate:0.00}; with ${spent:0.00} of A/B runs today that is over the per-day cap "
                + $"Review:Learn:Eval:MaxDailyUsd ${eval.MaxDailyUsd:0.00}; it was not run."], $"A/B refused: over the per-day cap (${spent:0.00} spent today).", now, ct);
            return;
        }

        // The candidate: a named variant whose runs read the proposal's file in its layer, as if merged.
        var variant = VariantPrefix + id8;
        var description = $"Learn proposal {proposal.Id} (GitHub #192): {proposal.Kind} {proposal.Target} {proposal.Summary}";
        try
        {
            await evals.SaveVariantAsync(variant, new ReviewEvalVariantRequest
            {
                Description = description.Length <= 1000 ? description : description[..1000],
                ModelCache = ReviewModelCacheDirectives.Use,
                Files = [new ReviewLayerFileOverride { Layer = ReviewLearnPullRequests.WrittenLayer(proposal), Path = BundleRelative(proposal.FilePath), Text = proposal.PatchText }],
            }, ct);
            var baseline = await evals.StartAsync(new ReviewEvalStartRequest(suite, ModelCache: ReviewModelCacheDirectives.Use), ct);
            var candidate = await evals.StartAsync(new ReviewEvalStartRequest(suite, ModelCache: ReviewModelCacheDirectives.Use, Variant: variant), ct);
            (proposal.EvalBaselineId, proposal.EvalCandidateId, proposal.EvalVariant) = (baseline.EvalId, candidate.EvalId, variant);
        }
        catch (HttpException ex)
        {
            proposal.Problem = Cap($"The A/B could not start: {ex.Message}", 2000);
            return;
        }

        (proposal.Status, proposal.EvalStartedAt, proposal.Problem) = (ReviewLearnStatuses.Evaluating, now, null);
    }

    private static bool IsReplyCase(string text)
    {
        try
        {
            return ReviewEvals.Parse(text).ReplyIntent is not null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or YamlDotNet.Core.YamlException)
        {
            // The suite's load names a file that does not read.
            return false;
        }
    }

    /// <summary>Once both evals are scored: the decision, the table on the pull request, then the merge or the gate.</summary>
    private async Task AdvanceAsync(ReviewLearnProposal proposal, CancellationToken ct)
    {
        ReviewEvalScore baseline, candidate;
        try
        {
            baseline = await evals.ScoreAsync(proposal.EvalBaselineId!, null, ct);
            candidate = await evals.ScoreAsync(proposal.EvalCandidateId!, proposal.EvalBaselineId, ct);
        }
        catch (HttpException ex)
        {
            proposal.Problem = Cap($"The A/B could not be scored: {ex.Message}", 2000);
            return;
        }

        if (baseline.Pending > 0 || candidate.Pending > 0)
            return;
        var now = time.GetUtcNow().UtcDateTime;
        var signals = await store.SignalsOfAsync(proposal, ct);
        var outcome = ReviewLearnEvals.Decide(baseline, candidate, proposal.EvalCases, signals, Eval.MinConfidence, $"`{proposal.EvalVariant}` with the patch");
        proposal.EvalJson = JsonSerializer.Serialize(outcome, ReviewWalk.Json);
        proposal.EvalResult = Cap(ReviewLearnEvals.Summary(outcome), 4000);
        proposal.EvalCostUsd = baseline.CostUsd + candidate.CostUsd;
        (proposal.EvalCompletedAt, proposal.UpdatedAt) = (now, now);
        proposal.ProvenanceJson = WithEval(proposal.ProvenanceJson, proposal.EvalResult);
        var table = ReviewLearnEvals.Table(proposal, outcome);
        await PostAsync(proposal, table, ct);
        if (outcome.Passed)
        {
            proposal.Status = ReviewLearnStatuses.Passed;
            await PassedAsync(proposal, table, now, ct);
        }
        else
        {
            var diff = outcome.Cases.SelectMany(c => c.Regressions.Select(r => $"Diff {c.Case}: regressed {r}")
                .Concat(c.Improvements.Select(i => $"Diff {c.Case}: improved {i}"))).Take(10);
            await GateAsync(proposal, [.. outcome.Reasons, .. diff], null, now, ct);
        }
    }

    /// <summary>
    /// A passing proposal. GitHub #204: one evaluated in place gets its pull request now (with <c>Review:Learn:OpenPullRequests</c>; off, the
    /// table stays on the proposal in Antiphon). Its pull request is merged without a person only with <c>Review:Learn:Eval:AutoMerge</c> and
    /// when it touches no locked or <c>requiresHuman</c> check; otherwise a <c>LearnProposal</c> gate waits for a person, whose approval merges it.
    /// </summary>
    private async Task PassedAsync(ReviewLearnProposal proposal, string table, DateTime now, CancellationToken ct)
    {
        // GitHub #204: the switches are per layer and repo.
        var switches = ReviewLearnMerges.Switches(settings.Value, proposal);
        if (proposal.PullRequestNumber is null)
        {
            if (!switches.OpenPullRequests.Value)
                return;
            var id8 = proposal.Id.ToString("N")[..8];
            await ReviewLearnPullRequests.OpenAsync(router, settings.Value, [proposal], $"antiphon/learn-p{id8}", $"learn proposal {id8}", null, now, ct);
            if (proposal.PullRequestNumber is null)
                return;
            await PostAsync(proposal, table, ct);
        }

        if (ReviewLearnMerges.AutoMergeRefusal(switches, proposal) is { } why)
        {
            proposal.GateId = await ReviewLearnMerges.OpenGateAsync(store, proposal,
                [$"The A/B passed: {proposal.EvalResult}", $"Not merged without a person: {why} Approve this gate to merge the pull request."], now, ct);
            return;
        }

        await ReviewLearnMerges.TryMergeAsync(store, router, settings.Value, proposal, now, null, ct);
    }

    /// <summary>Routes the proposal to a <c>LearnProposal</c> gate on its signals' run with <paramref name="reasons"/>.</summary>
    private async Task GateAsync(ReviewLearnProposal proposal, IReadOnlyList<string> reasons, string? result, DateTime now, CancellationToken ct)
    {
        proposal.Status = ReviewLearnStatuses.Gated;
        proposal.UpdatedAt = now;
        if (result is not null)
        {
            proposal.EvalResult = Cap(result, 4000);
            proposal.ProvenanceJson = WithEval(proposal.ProvenanceJson, proposal.EvalResult);
            await PostAsync(proposal, $"### A/B result for learn proposal `{proposal.Id.ToString("N")[..8]}` (GitHub #192)\n\n**Decision: gate.** {string.Join(" ", reasons)}\n", ct);
        }

        proposal.GateId = await ReviewLearnMerges.OpenGateAsync(store, proposal, reasons, now, ct);
        if (proposal.GateId is null)
            proposal.Problem = "The proposal has no run to hold its gate.";
    }

    /// <summary>The table as a comment on the proposal's pull request (best effort: a host without comments, or a refused post, leaves it out).</summary>
    private async Task PostAsync(ReviewLearnProposal proposal, string body, CancellationToken ct)
    {
        if (proposal.PullRequestNumber is not { } number || proposal.LayerRepo is null)
            return;
        try
        {
            var binding = router.Resolve(proposal.Host, proposal.LayerRepo, number, null, null);
            if (binding.Host.Capabilities.CanPostConversation)
                await binding.Host.PostConversationCommentAsync(binding.Target with { PrNumber = number }, body, ct);
        }
        catch (CodeHostException ex)
        {
            logger?.LogWarning("Learn proposal {ProposalId}: the A/B table was not posted on {Repo}#{Number}: {Message}", proposal.Id, proposal.LayerRepo, number, ex.Message);
        }
    }

    /// <summary>The proposal's file inside its bundle: the path after the repo layer's <c>.antiphon/review/</c> or the bundle root.</summary>
    public static string BundleRelative(string filePath)
    {
        var path = filePath.Replace('\\', '/').TrimStart('/');
        if (path.StartsWith(ReviewBundleLayout.RepoRoot + "/", StringComparison.Ordinal))
            return path[(ReviewBundleLayout.RepoRoot.Length + 1)..];
        foreach (var marker in new[] { ReviewBundleLayout.PromptsFolder, ReviewBundleLayout.ChecksFolder })
        {
            if (path.StartsWith(marker, StringComparison.Ordinal))
                return path;
            if (path.LastIndexOf("/" + marker, StringComparison.Ordinal) is var at and >= 0)
                return path[(at + 1)..];
        }

        return path.EndsWith("/" + ReviewBundleLayout.ChecksPatchFile, StringComparison.Ordinal) ? ReviewBundleLayout.ChecksPatchFile : path;
    }

    private static string WithEval(string? provenanceJson, string? result)
    {
        var node = (provenanceJson is null ? null : JsonNode.Parse(provenanceJson) as JsonObject) ?? new JsonObject();
        node["eval"] = result;
        return node.ToJsonString();
    }

    private static string? Cap(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..max];
}

/// <summary>
/// GitHub #192: merging a learn proposal's pull request and its <c>LearnProposal</c> gate, shared by the A/B gate and the gate decision
/// (<see cref="ReviewService.DecideAsync"/>).
/// </summary>
public static class ReviewLearnMerges
{
    /// <summary>
    /// Merges the proposal's pull request when every proposal in it passed or was approved (and auto-merge is on, or a person decided);
    /// every proposal of the pull request is then <c>merged</c>. Returns why it was not merged, or null.
    /// </summary>
    /// <remarks>
    /// GitHub #204 (owner steer 2026-12-08): the merge commit carries the justification (<see cref="ReviewLearnJustification.MergeCommit"/>):
    /// a summary line with the decision as its title, then the rule that merged it without a person (or who approved it and why a person was
    /// needed) and every proposal's evidence, A/B table and patch; the decision is also kept in each proposal's provenance (<c>merge</c>).
    /// <paramref name="decidedBy"/>: the person whose approval merges it; null for the A/B gate's auto-merge.
    /// </remarks>
    public static async Task<string?> TryMergeAsync(IReviewLearnMergeStore store, CodeHostRouter router, ReviewSettings settings, ReviewLearnProposal proposal,
        DateTime now, string? decidedBy, CancellationToken ct)
    {
        var eval = settings.Learn?.Eval ?? new ReviewLearnEvalSettings();
        var switches = Switches(settings, proposal);
        if (proposal.PullRequestNumber is not { } number || proposal.LayerRepo is null)
            return "The proposal has no pull request.";
        if (decidedBy is null && AutoMergeRefusal(switches, proposal) is { } refusal)
            return refusal;
        var others = await store.TrackedPullRequestPeersAsync(proposal, number, ct);
        var all = others.Append(proposal).OrderBy(p => p.CreatedAt).ToList();
        if (all.Any(p => p.Status is not (ReviewLearnStatuses.Passed or ReviewLearnStatuses.Approved)))
            return "The pull request waits for its other proposals.";
        // GitHub #204: a pull request with any proposal that touches a guarded check (or whose auto-merge is off) is never merged without a person.
        if (decidedBy is null && all.FirstOrDefault(p => p.Status != ReviewLearnStatuses.Approved && AutoMergeRefusal(Switches(settings, p), p) is not null) is { } blocked)
            return $"Learn proposal {blocked.Id.ToString("N")[..8]} in the pull request: {AutoMergeRefusal(Switches(settings, blocked), blocked)}";
        var decision = decidedBy is null
            ? ReviewLearnJustification.AutoMergeDecision(switches, eval.MinConfidence)
            : $"merged after {decidedBy} approved the `LearnProposal` gate of learn proposal {proposal.Id.ToString("N")[..8]} "
              + $"(a person was needed: {ReviewLearnJustification.WhyPerson(proposal, switches)})";
        string? Plan(ReviewLearnProposal p) => ReviewLearnJustification.MergePlan(p, Switches(settings, p), eval.MinConfidence,
            p == proposal ? decidedBy : p.Status == ReviewLearnStatuses.Approved ? "a person" : null);
        var shortDecision = decidedBy is null
            ? $"auto-merged under rule `{ReviewLearnJustification.AutoMergeRule}`"
            : $"merged after {decidedBy} approved its gate";
        var commit = ReviewLearnJustification.MergeCommit(ReviewLearnPullRequests.WrittenLayer(proposal), proposal.Layer, all, decision, shortDecision, Plan, eval);
        string? problem;
        try
        {
            var binding = router.Resolve(proposal.Host, proposal.LayerRepo, number, null, null);
            var target = binding.Target with { PrNumber = number };
            if (!binding.Host.Capabilities.CanMerge)
                problem = $"The code host of {proposal.LayerRepo} cannot merge pull requests.";
            else
            {
                var pr = await binding.Host.GetPullRequestAsync(target, ct);
                await binding.Host.MergeAsync(target, pr.HeadSha, string.IsNullOrWhiteSpace(eval.MergeMethod) ? "squash" : eval.MergeMethod.Trim(), commit, ct);
                foreach (var p in all)
                {
                    (p.Status, p.Problem, p.UpdatedAt, p.MergedAt, p.MergedBy) = (ReviewLearnStatuses.Merged, null, now, now, decidedBy);
                    p.ProvenanceJson = WithProvenance(p.ProvenanceJson, "merge", decision.Length <= 2000 ? decision : decision[..2000]);
                }

                return null;
            }
        }
        catch (CodeHostException ex)
        {
            problem = $"The pull request was not merged: {ex.Message}";
        }

        foreach (var p in all)
            (p.Problem, p.UpdatedAt) = (problem.Length <= 2000 ? problem : problem[..2000], now);
        return problem;
    }

    /// <summary>
    /// GitHub #204: why a passing proposal is not merged without a person: auto-merge is off for it (<c>Review:Learn:Eval:AutoMerge</c>, on by
    /// default since the owner steer of 2026-12-08, or its layer's or repo's override), or it touches a locked or <c>requiresHuman</c> check
    /// (<see cref="ReviewLearnProposal.AutoMergeBlock"/>); null when it may be.
    /// </summary>
    public static string? AutoMergeRefusal(ReviewLearnEffective switches, ReviewLearnProposal proposal) =>
        !switches.AutoMerge.Value ? $"auto-merge is {switches.AutoMerge.Describe()}; a person merges the pull request." : proposal.AutoMergeBlock;

    /// <summary>GitHub #204: the learn switches for <paramref name="proposal"/> (its repo, written layer and team).</summary>
    public static ReviewLearnEffective Switches(ReviewSettings settings, ReviewLearnProposal proposal) =>
        (settings.Learn ?? new ReviewLearnSettings()).For(proposal.Repo, ReviewLearnPullRequests.WrittenLayer(proposal), proposal.Team, settings.Layers);

    /// <summary>The provenance JSON with <paramref name="key"/> set to <paramref name="value"/>.</summary>
    public static string WithProvenance(string? provenanceJson, string key, string? value)
    {
        var node = (provenanceJson is null ? null : JsonNode.Parse(provenanceJson) as JsonObject) ?? new JsonObject();
        node[key] = value;
        return node.ToJsonString();
    }

    /// <summary>A <c>LearnProposal</c> gate on the proposal's run (its newest iteration) with <paramref name="reasons"/>; null without a run.</summary>
    public static async Task<Guid?> OpenGateAsync(IReviewLearnMergeStore store, ReviewLearnProposal proposal, IReadOnlyList<string> reasons, DateTime now, CancellationToken ct)
    {
        if (proposal.RunId is not { } runId)
            return null;
        var iteration = await store.NewestIterationAsync(runId, ct) ?? 1;
        var gate = new ReviewGate
        {
            Id = Guid.NewGuid(), RunId = runId, Kind = ReviewGateKind.LearnProposal, Iteration = iteration, Status = ReviewQueueItemStatus.Unassigned,
            TeamKey = proposal.Team, OpenedAt = now,
            Reasons = [$"Learn proposal {proposal.Id.ToString("N")[..8]}: {proposal.Kind} on {proposal.Target ?? proposal.CheckId}"
                + (proposal.PullRequestUrl is { } url ? $" ({url})" : ""), .. reasons.Select(r => r.Length <= 1000 ? r : r[..1000])],
        };
        store.AddGate(gate);
        return gate.Id;
    }

    /// <summary>
    /// A person's decision on a <c>LearnProposal</c> gate: approve merges a gated proposal's pull request (once its other proposals passed or
    /// were approved); close rejects the proposal. A guard-refused proposal (#191) stays refused on approve: its change is made by hand.
    /// GitHub #204: a proposal evaluated in place has no pull request yet: approval opens it (with <c>Review:Learn:OpenPullRequests</c>), then merges it.
    /// </summary>
    public static async Task DecideAsync(IReviewLearnMergeStore store, CodeHostRouter router, ReviewSettings settings, ReviewGate gate, ReviewGateDecision decision,
        string decidedBy, DateTime now, CancellationToken ct)
    {
        if (await store.TrackedProposalOfGateAsync(gate, ct) is { } proposal)
            await DecideProposalAsync(store, router, settings, proposal, decision, decidedBy, now, ct);
    }

    /// <summary>
    /// What <see cref="DecideAsync"/> does to the proposal itself; also the decision on the rule changes page, where a proposal may have no
    /// gate. Returns why an approved proposal is not merged yet, or null.
    /// </summary>
    public static async Task<string?> DecideProposalAsync(IReviewLearnMergeStore store, CodeHostRouter router, ReviewSettings settings, ReviewLearnProposal proposal,
        ReviewGateDecision decision, string decidedBy, DateTime now, CancellationToken ct)
    {
        proposal.UpdatedAt = now;
        if (decision == ReviewGateDecision.Close)
        {
            (proposal.Status, proposal.Problem) = (ReviewLearnStatuses.Rejected, $"Rejected by {decidedBy} at its gate.");
            return null;
        }

        if (proposal.Status == ReviewLearnStatuses.Refused)
        {
            proposal.Problem = $"Approved by {decidedBy}, but a guard refuses this change ({proposal.Guard}); it is not merged: make it by hand.";
            return proposal.Problem;
        }

        proposal.Status = ReviewLearnStatuses.Approved;
        if (proposal.PullRequestNumber is null && proposal.FilePath is not null && proposal.PatchText is not null)
        {
            if (Switches(settings, proposal).OpenPullRequests is { Value: false } off)
            {
                proposal.Problem = $"Approved by {decidedBy}; pull requests are {off.Describe()}, so no pull request is opened: make the change from its patch by hand.";
                return proposal.Problem;
            }

            var id8 = proposal.Id.ToString("N")[..8];
            await ReviewLearnPullRequests.OpenAsync(router, settings, [proposal], $"antiphon/learn-p{id8}", $"learn proposal {id8}, approved by {decidedBy}", null,
                now, ct, decidedBy);
            if (proposal.PullRequestNumber is null)
                return proposal.Problem;
        }

        return await TryMergeAsync(store, router, settings, proposal, now, decidedBy, ct);
    }
}
