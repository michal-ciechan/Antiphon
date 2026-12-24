using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Learn;

/// <summary>GitHub #191: <c>POST /api/review-learn/runs</c>: learn from the signals of one finding, of one repo, or (an administrator) of every repo.</summary>
public sealed record ReviewLearnRunRequest(Guid? FindingId = null, string? Repo = null);

/// <summary>GitHub #372: a rule a person wrote on a finding: when the check should stay quiet.</summary>
public sealed record ReviewLearnSuggestionRequest(Guid FindingId, string? Text);

/// <summary>GitHub #191: one learn proposal as the API shows it.</summary>
public sealed record ReviewLearnProposalDto(Guid Id, Guid LearnRunId, string Trigger, string Status, string Kind, ReviewHost Host, string Repo,
    IReadOnlyList<string> Repos, string LayerKind)
{
    public Guid? RunId { get; init; }
    public string? Team { get; init; }
    public string? CheckId { get; init; }
    public string? PathGlob { get; init; }
    public string? Layer { get; init; }
    public string? LayerRepo { get; init; }
    public string? FilePath { get; init; }
    public string? Target { get; init; }
    public string? Anchor { get; init; }
    public string NormalizedKey { get; init; } = "";
    public string? Summary { get; init; }
    public string? Why { get; init; }
    public string? Change { get; init; }
    public string? PatchText { get; init; }
    public string? Guard { get; init; }
    public Guid? GateId { get; init; }
    public string? Problem { get; init; }
    public IReadOnlyList<Guid> SignalIds { get; init; } = [];
    public IReadOnlyList<string> SourceThreads { get; init; } = [];
    public JsonElement? Provenance { get; init; }
    public string? Chain { get; init; }
    public string? Model { get; init; }
    public string? PromptVersion { get; init; }
    public decimal CostUsd { get; init; }
    public string? EvalResult { get; init; }

    /// <summary>GitHub #192: the A/B: its suite, the proposal's own cases, the two evals and the candidate variant, cost, and the outcome table.</summary>
    public string? EvalSuite { get; init; }

    public IReadOnlyList<string> EvalCases { get; init; } = [];
    public string? EvalBaselineId { get; init; }
    public string? EvalCandidateId { get; init; }
    public string? EvalVariant { get; init; }
    public decimal EvalEstimateUsd { get; init; }
    public decimal EvalCostUsd { get; init; }
    public DateTime? EvalStartedAt { get; init; }
    public DateTime? EvalCompletedAt { get; init; }
    public JsonElement? Eval { get; init; }

    /// <summary>
    /// GitHub #204: the layer the file was written to when the target sends it above <see cref="LayerKind"/> (its scope is in the file), why
    /// auto-merge never applies to it, and the A/B table as Markdown, kept on the proposal (a proposal evaluated in place has no pull request).
    /// </summary>
    public string? TargetLayer { get; init; }

    public string? AutoMergeBlock { get; init; }
    public string? EvalTable { get; init; }

    public IReadOnlyList<Guid> PromotedFrom { get; init; } = [];
    public Guid? PromotedToId { get; init; }
    public int? PullRequestNumber { get; init; }
    public string? PullRequestUrl { get; init; }
    public string? Branch { get; init; }
    public string RequestedBy { get; init; } = "";
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }

    public static ReviewLearnProposalDto From(ReviewLearnProposal p) => new(p.Id, p.LearnRunId, p.Trigger, p.Status, p.Kind, p.Host, p.Repo, p.Repos,
        p.LayerKind)
    {
        RunId = p.RunId, Team = p.Team, CheckId = p.CheckId, PathGlob = p.PathGlob, Layer = p.Layer, LayerRepo = p.LayerRepo, FilePath = p.FilePath,
        Target = p.Target, Anchor = p.Anchor, NormalizedKey = p.NormalizedKey, Summary = p.Summary, Why = p.Why, Change = p.Change, PatchText = p.PatchText,
        Guard = p.Guard, GateId = p.GateId, Problem = p.Problem, SignalIds = p.SignalIds, SourceThreads = p.SourceThreads,
        Provenance = p.ProvenanceJson is { } json ? JsonDocument.Parse(json).RootElement.Clone() : null, Chain = p.Chain, Model = p.Model,
        PromptVersion = p.PromptVersion, CostUsd = p.CostUsd, EvalResult = p.EvalResult, PromotedFrom = p.PromotedFrom, PromotedToId = p.PromotedToId,
        EvalSuite = p.EvalSuite, EvalCases = p.EvalCases, EvalBaselineId = p.EvalBaselineId, EvalCandidateId = p.EvalCandidateId, EvalVariant = p.EvalVariant,
        EvalEstimateUsd = p.EvalEstimateUsd, EvalCostUsd = p.EvalCostUsd, EvalStartedAt = p.EvalStartedAt, EvalCompletedAt = p.EvalCompletedAt,
        Eval = p.EvalJson is { } eval ? JsonDocument.Parse(eval).RootElement.Clone() : null,
        TargetLayer = p.TargetLayer, AutoMergeBlock = p.AutoMergeBlock, EvalTable = Table(p),
        PullRequestNumber = p.PullRequestNumber, PullRequestUrl = p.PullRequestUrl, Branch = p.Branch, RequestedBy = p.RequestedBy, CreatedAt = p.CreatedAt,
        UpdatedAt = p.UpdatedAt,
    };

    /// <summary>GitHub #204: the A/B table of a scored proposal, as posted on a pull request; null before it is scored.</summary>
    private static string? Table(ReviewLearnProposal p) => ReviewLearnEvals.TableOf(p);
}

/// <summary>GitHub #191: one layer's pull request of a learn pass (or why it was not opened).</summary>
public sealed record ReviewLearnPullRequestDto(string LayerKind, string? Layer, string Repo, IReadOnlyList<Guid> Proposals, int? Number, string? Url,
    string? Branch, string? Problem);

/// <summary>GitHub #191: what one learn pass read and made.</summary>
public sealed record ReviewLearnRunDto(Guid LearnRunId, string Trigger, int Signals, int Groups, IReadOnlyList<ReviewLearnProposalDto> Proposals,
    IReadOnlyList<ReviewLearnPullRequestDto> PullRequests, IReadOnlyList<string> Problems);

/// <summary>
/// GitHub #191: the learn workflow (design 13, "outputs"). Learn signals (#190) not yet proposed for are grouped by check, path and repo;
/// for each group a strong model (<see cref="IReviewLearnAgent"/>) proposes the smallest change that would have given the people's outcome
/// (a do-not-flag line or an Examples entry on the check, a context note, a severity change, a new candidate check). Each is written on
/// the narrowest layer that covers the signals' scope (the repo's <c>.antiphon/review</c>; the team bundle for a team-scoped instruction) as
/// an anchored patch (#176), a <c>checks.patch.yaml</c> change (#174) or a new check file, never a copied file, with its provenance (#177),
/// and checked against the layers as if merged (#178), so every guard decides (#179); a change that would weaken a locked or
/// <c>requiresHuman</c> check is refused and routed to a <c>LearnProposal</c> gate. The same normalised change in enough repos of a team
/// (teams) is proposed again on the team (org) layer. The new proposals are opened as one pull request per layer through the code host,
/// as change by prompt (#181) opens its own, and wait there for the A/B eval gate (#192, status <c>awaiting-eval</c>).
/// </summary>
public sealed partial class ReviewLearnService(
    IReviewLearnStore store,
    IUnitOfWork work,
    IReviewStore runs,
    ReviewReadScope reads,
    ReviewViewer viewer,
    ReviewEffectiveConfigService configs,
    CodeHostRouter router,
    IOptions<ReviewSettings> settings,
    IReviewLearnAgent agent,
    TimeProvider time,
    ReviewLearnCaseStore? cases = null)
{
    public const string Scheduled = "scheduled";
    public const string OnDemand = "on-demand";

    /// <summary>GitHub #372: the trigger of a rule a person wrote on a finding.</summary>
    public const string Suggested = "suggested";

    /// <summary>What one group's change is checked against: the newest run of its signals, and the layers a run of its repo would read now.</summary>
    private sealed record LearnContext(ReviewRun Run, ReviewConfigPreviewRequest Preview, ReviewEffectiveConfigDto View, ReviewFinalPromptInputs Inputs);

    /// <summary>The change to write, from the agent or from the proposals being promoted.</summary>
    private sealed record LearnChange(string Kind, string Text, string? Severity, string? NewCheckId, string? NewCheckTitle);

    /// <summary><c>POST /api/review-learn/runs</c>: a learn pass on request.</summary>
    public async Task<ReviewLearnRunDto> RunAsync(ReviewLearnRunRequest request, CancellationToken ct)
    {
        var repo = string.IsNullOrWhiteSpace(request.Repo) ? null : request.Repo.Trim();
        if (request.FindingId is { } findingId)
        {
            var runId = await store.FindingRunIdAsync(findingId, ct)
                ?? throw reads.NotFound("Review finding", findingId);
            await reads.RequireRunAsync(runId, viewer, ct);
        }
        else if (repo is not null)
        {
            if (!reads.HasInstanceScope(viewer) && await reads.GrantedRepositoryKeyAsync(viewer, ReviewHost.GitHub, repo, ct) is null)
                throw new ForbiddenException("You need access to the repository to learn from its signals.", "review_run_repo_scope");
        }
        else if (!ReviewPolicyService.IsPolicyAdmin(reads, viewer))
            throw new ForbiddenException("A learn pass over every repo needs a review policy administrator; name a findingId or a repo.",
                "review_learn_forbidden");

        RequireLayers();
        return await LearnAsync(OnDemand, request.FindingId, repo, ct);
    }

    private void RequireLayers()
    {
        if (!settings.Value.Layers.IsConfigured)
            throw new BadRequestException("A learn proposal is written as a file on a layer bundle (GitHub #174, #176), which a run reads only with "
                + "Review:Layers configured; set Review:Layers:RepoBundle: true to read the repo's .antiphon/review.", "review_layers_not_configured");
    }

    /// <summary>
    /// GitHub #372: <c>POST /api/review-learn/suggestions</c>: a rule a person wrote on a finding whose dispute they settled, as a suggested change to
    /// the finding's check in the run's repo. No model is asked. It is checked against the layers as if merged, like any proposal, and only a person
    /// merges it. The same rule suggested again returns the one that is still open.
    /// </summary>
    public async Task<ReviewLearnProposalDto> SuggestAsync(ReviewLearnSuggestionRequest request, CancellationToken ct)
    {
        var rule = (request.Text ?? "").Trim();
        if (rule.Length is 0 or > MaxSuggestionChars)
            throw new BadRequestException($"A suggested rule needs a text of at most {MaxSuggestionChars} characters.", "review_rule_change_text");
        var runId = await store.FindingRunIdAsync(request.FindingId, ct) ?? throw reads.NotFound("Review finding", request.FindingId);
        await reads.RequireRunAsync(runId, viewer, ct);
        RequireLayers();
        var finding = (await store.FindingsByIdAsync([request.FindingId], ct))[request.FindingId];
        var problems = new List<string>();
        var context = await ContextAsync(runId, [], problems, ct)
            ?? throw new ConflictException(problems.FirstOrDefault() ?? "The run of this finding could not be read.", "review_rule_change_state");
        // The file says "Do not flag: " before it.
        var text = RuleLead().Replace(rule, "$1 ");
        var repo = context.Run.Subject.Repo;
        var key = ReviewLearnProposals.NormalizedKey(ReviewLearnKinds.DoNotFlag, finding.CheckId, null, text);
        var now = time.GetUtcNow().UtcDateTime;
        if ((await store.TrackedPoolAsync([.. ReviewLearnStatuses.Open, ReviewLearnStatuses.Gated, ReviewLearnStatuses.Refused], ct)).FirstOrDefault(p =>
                p.NormalizedKey == key && string.Equals(p.Repo, repo, StringComparison.OrdinalIgnoreCase)) is { } same)
            return ReviewLearnProposalDto.From(same);

        var signals = await store.RecentSignalsAsync(DateTime.UnixEpoch, request.FindingId, null, ct);
        var proposal = New(Guid.NewGuid(), Suggested, repo, runId, ReviewLayerKinds.Repo, signals, now);
        (proposal.Kind, proposal.CheckId, proposal.Host, proposal.Team, proposal.NormalizedKey) =
            (ReviewLearnKinds.DoNotFlag, finding.CheckId, context.Run.Subject.Host, context.View.Team, key);
        (proposal.Chain, proposal.PromptVersion) = (null, null);
        proposal.Summary = Cap(rule, 1000);
        proposal.Why = Cap($"{viewer.Login} suggested it on {finding.Key}: {finding.Title}", 4000);
        await WriteAsync(proposal, new LearnChange(ReviewLearnKinds.DoNotFlag, text, null, null, null), context, signals, ct);
        if (proposal.Status == ReviewLearnStatuses.Failed)
            throw new BadRequestException(proposal.Problem ?? "The rule could not be written.", "review_rule_change_text");
        store.AddProposal(proposal);
        await work.SaveAsync(ct);
        return ReviewLearnProposalDto.From(proposal);
    }

    public const int MaxSuggestionChars = 2000;

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:do not|don't|never) (?:raise|flag) (?:this|it) (when|if)\b:?\s*", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex RuleLead();

    /// <summary><c>GET /api/review-learn/proposals</c>: the newest proposals (at most 100), for a repo (read access) or every repo (instance-wide access).</summary>
    public async Task<IReadOnlyList<ReviewLearnProposalDto>> ListAsync(string? repo, string? status, Guid? learnRunId, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(repo) ? null : repo.Trim();
        if (name is null ? !reads.HasInstanceScope(viewer)
                : !reads.HasInstanceScope(viewer) && await reads.GrantedRepositoryKeyAsync(viewer, ReviewHost.GitHub, name, ct) is null)
            throw new ForbiddenException("You need access to the repository to see its learn proposals.", "review_run_repo_scope");
        return (await store.ListProposalsAsync(name, status, learnRunId, ct)).Select(ReviewLearnProposalDto.From).ToList();
    }

    /// <summary>
    /// GitHub #204: <c>GET /api/review-learn/proposals/{id}</c>: one proposal with its A/B table (<c>evalTable</c>), for read access to its repo
    /// (or instance-wide access).
    /// </summary>
    public async Task<ReviewLearnProposalDto> GetAsync(Guid id, CancellationToken ct)
    {
        var proposal = await store.FindProposalAsync(id, ct) ?? throw reads.NotFound("Review learn proposal", id);
        if (!reads.HasInstanceScope(viewer) && await reads.GrantedRepositoryKeyAsync(viewer, ReviewHost.GitHub, proposal.Repo, ct) is null)
            throw reads.NotFound("Review learn proposal", id);
        return ReviewLearnProposalDto.From(proposal);
    }

    /// <summary>One learn pass: the signals not yet proposed for (of one finding or repo, or all), grouped, proposed, promoted and opened.</summary>
    public async Task<ReviewLearnRunDto> LearnAsync(string trigger, Guid? findingId, string? repo, CancellationToken ct)
    {
        var learn = settings.Value.Learn ?? new ReviewLearnSettings();
        var now = time.GetUtcNow().UtcDateTime;
        var learnRunId = Guid.NewGuid();
        var problems = new List<string>();
        var since = now.AddDays(-Math.Max(1, learn.LookbackDays));
        var signals = await store.RecentSignalsAsync(since, findingId, repo, ct);
        var consumed = (await store.ProposalSignalIdsAsync(ct)).SelectMany(ids => ids).ToHashSet();
        var effective = ReviewLearnProposals.Effective(signals).Where(s => !consumed.Contains(s.Id)).ToList();
        var groups = ReviewLearnProposals.Group(effective, learn.MinDismissals).Take(Math.Max(1, learn.MaxGroups)).ToList();

        // GitHub #192: each classified signal read here creates or updates the eval case of its PR (the A/B gate replays it). GitHub #204: the
        // gate is on by default (per layer and repo too); without Review:EvalSuitesPath it is skipped, as if off.
        var evalReady = ReviewLearnPrerequisites.EvalReady(settings.Value);
        if (evalReady && learn.EvalEnabledAnywhere(settings.Value.Layers) && cases is not null)
        {
            try
            {
                problems.AddRange((await cases.EnsureAsync(effective, ct)).Problems);
                // GitHub #387: a corrected reading is also a case for the reply classifier itself, whatever it was corrected to.
                problems.AddRange(await cases.EnsureReplyCasesAsync(signals, ct));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or YamlDotNet.Core.YamlException)
            {
                problems.Add($"The learn cases could not be written: {ex.Message}");
            }
        }

        var findingIds = groups.SelectMany(g => g.Signals).Select(s => s.FindingId).Distinct().ToList();
        var findings = await store.FindingsByIdAsync(findingIds, ct);
        var eventIds = groups.SelectMany(g => g.Signals).Select(s => s.FindingEventId).OfType<Guid>().Distinct().ToList();
        var replies = await store.EventTextsAsync(eventIds, ct);

        var contexts = new Dictionary<Guid, LearnContext?>();
        var created = new List<ReviewLearnProposal>();
        foreach (var group in groups)
        {
            var context = await ContextAsync(group.RunId, contexts, problems, ct);
            var proposal = New(learnRunId, trigger, group.Repo, group.RunId, group.LayerKind, group.Signals, now);
            (proposal.CheckId, proposal.PathGlob, proposal.Host, proposal.Team) = (group.CheckId, group.PathGlob,
                context?.Run.Subject.Host ?? ReviewHost.GitHub, context?.View.Team);
            created.Add(proposal);
            store.AddProposal(proposal);
            if (context is null)
            {
                proposal.Problem = "The run of these signals could not be read, so the layers they apply to are unknown.";
                continue;
            }

            var check = CheckOf(context, group.CheckId);
            var answer = await agent.ProposeAsync(new ReviewLearnAgentRequest(group.Repo, proposal.Team, group.CheckId, check?.Text,
                ReviewLearnProposals.CheckAnchors(check?.Text), check?.Severity.ToString().ToLowerInvariant(), group.PathGlob, group.LayerKind,
                group.Signals.Select(s => AgentSignal(s, findings, replies)).ToList(), learn.EffectiveChain), ct);
            (proposal.Model, proposal.CostUsd, proposal.Summary, proposal.Why) = (answer.Model, answer.CostUsd, Cap(answer.Summary, 1000), Cap(answer.Why, 4000));
            if (answer.Problem is { } problem)
            {
                proposal.Problem = Cap(problem, 2000);
                continue;
            }

            if (!ReviewLearnKinds.All.Contains(answer.Kind))
            {
                proposal.Problem = $"The learn agent answered the kind '{answer.Kind}'; one of {string.Join(", ", ReviewLearnKinds.All)} was asked for.";
                continue;
            }

            proposal.Kind = answer.Kind;
            proposal.NormalizedKey = ReviewLearnProposals.NormalizedKey(answer.Kind, answer.Kind == ReviewLearnKinds.NewCheck ? answer.NewCheckId : group.CheckId,
                answer.Normalized, answer.Text);
            await WriteAsync(proposal, new LearnChange(answer.Kind, answer.Text, answer.Severity, answer.NewCheckId, answer.NewCheckTitle), context,
                group.Signals, ct);
        }

        // Promotion by repetition: repo proposals to the team layer, then team proposals to the org layer.
        var poolStates = ReviewLearnStatuses.Open.Append(ReviewLearnStatuses.Promoted).Append(ReviewLearnStatuses.Gated).ToList();
        var pool = await store.TrackedPoolAsync(poolStates, ct);
        pool.AddRange(created.Where(p => !pool.Contains(p)));
        foreach (var (from, threshold) in new[] { (ReviewLayerKinds.Repo, learn.PromoteRepos), (ReviewLayerKinds.Team, learn.PromoteTeams) })
        {
            foreach (var promotion in ReviewLearnProposals.Promotions(pool, from, threshold))
            {
                var promoted = await PromoteAsync(promotion, learnRunId, trigger, contexts, problems, now, ct);
                created.Add(promoted);
                pool.Add(promoted);
                store.AddProposal(promoted);
            }
        }

        // GitHub #204: with Review:Learn:Eval:BeforePullRequest (the default since the owner steer of 2026-12-08) the A/B runs first, in
        // place; the pull request opens after it passes. Each proposal reads its own switches (per layer and repo).
        var run8 = learnRunId.ToString("N")[..8];
        var atOnce = created.Where(p => p.Status == ReviewLearnStatuses.Proposed
            && learn.For(p.Repo, ReviewLearnPullRequests.WrittenLayer(p), p.Team, settings.Value.Layers).OpensAtOnce(evalReady)).ToList();
        var pullRequests = atOnce.Count > 0
            ? await ReviewLearnPullRequests.OpenAsync(router, settings.Value, atOnce, $"antiphon/learn-{run8}", $"learn run {run8}", ReviewLearnStatuses.AwaitingEval,
                time.GetUtcNow().UtcDateTime, ct)
            : [];
        await work.SaveAsync(ct);
        return new ReviewLearnRunDto(learnRunId, trigger, effective.Count, groups.Count, created.Select(ReviewLearnProposalDto.From).ToList(), pullRequests,
            problems);
    }

    private ReviewLearnProposal New(Guid learnRunId, string trigger, string repo, Guid? runId, string layerKind, IReadOnlyList<ReviewLearnSignal> signals,
        DateTime now) => new()
    {
        Id = Guid.NewGuid(), LearnRunId = learnRunId, Trigger = trigger, Status = ReviewLearnStatuses.Failed, Repo = repo, Repos = [repo], RunId = runId,
        LayerKind = layerKind, SignalIds = signals.Select(s => s.Id).Distinct().ToList(),
        SourceThreads = signals.Select(s => s.SourceUrl).OfType<string>().Where(u => u.Length > 0).Distinct(StringComparer.Ordinal).ToList(),
        Chain = settings.Value.Learn.EffectiveChain, PromptVersion = agent.PromptVersion, RequestedBy = viewer.Login, CreatedAt = now, UpdatedAt = now,
    };

    private static ReviewLearnAgentSignal AgentSignal(ReviewLearnSignal s, IReadOnlyDictionary<Guid, ReviewFinding> findings,
        IReadOnlyDictionary<Guid, string?> replies)
    {
        var finding = findings.GetValueOrDefault(s.FindingId);
        return new ReviewLearnAgentSignal(ReviewLearnProposals.OutcomeName(s.Outcome), s.StandingInstruction, s.Instruction,
            s.Scope?.ToString().ToLowerInvariant(), s.ScopePath, s.FindingEventId is { } id ? replies.GetValueOrDefault(id) : null,
            finding?.Title ?? s.FindingKey, finding?.Body ?? "", finding?.FilePath ?? "", s.SourceUrl, s.ActorLogin);
    }

    private static ReviewCheck? CheckOf(LearnContext context, string? id) =>
        id is null ? null : context.Inputs.Checks.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The run's repo, base and team now: the layers a run of it would read (cached per run for the pass).</summary>
    private async Task<LearnContext?> ContextAsync(Guid runId, Dictionary<Guid, LearnContext?> cache, List<string> problems, CancellationToken ct)
    {
        if (cache.TryGetValue(runId, out var cached))
            return cached;
        LearnContext? context = null;
        var run = await runs.FindRunAsync(reads.ScopeFor(viewer), runId, ReviewRunGraph.Walk, tracked: false, ct);
        if (run is null)
            problems.Add($"Run {runId} is gone or not readable; its signals were not proposed for.");
        else
        {
            var stamp = ReviewConfigBundleStamp.Read(run.ConfigBundles);
            var iteration = run.Iterations.OrderByDescending(i => i.Iteration).FirstOrDefault();
            var preview = new ReviewConfigPreviewRequest(run.Subject.Repo, run.Subject.Host, iteration?.BaseSha ?? run.Subject.BaseSha, Team: stamp?.Team,
                PrNumber: run.Subject.PrNumber, RepositoryKey: run.Subject.ProviderRepositoryKey);
            try
            {
                var view = await configs.PreviewAsync(preview, ct, null);
                context = view.PromptInputs is { } inputs ? new LearnContext(run, preview, view, inputs) : null;
            }
            catch (Exception ex) when (ex is HttpException or CodeHostException)
            {
                problems.Add($"The layers of {run.Subject.Repo} could not be read for run {runId}: {ex.Message}");
            }
        }

        cache[runId] = context;
        return context;
    }

    /// <summary>
    /// Writes <paramref name="change"/> as a file on the proposal's layer and checks it against the layers as if merged: refused (and
    /// gated) when it would weaken a guarded check or a guard refuses the patch, failed when it does not apply, else proposed.
    /// </summary>
    private async Task WriteAsync(ReviewLearnProposal proposal, LearnChange change, LearnContext context, IReadOnlyList<ReviewLearnSignal> signals,
        CancellationToken ct)
    {
        proposal.Change = Cap(change.Kind == ReviewLearnKinds.Severity ? change.Severity : change.Text, 4000);
        var check = CheckOf(context, proposal.CheckId);
        ReviewSeverity? severity = Enum.TryParse<ReviewSeverity>(change.Severity, true, out var parsed) && Enum.IsDefined(parsed) ? parsed : null;
        if (ReviewLearnProposals.Refusal(context.Inputs.Guards, check, change.Kind, severity) is { } refusal)
        {
            await RefuseAsync(proposal, context, refusal.Guard, refusal.Why, ct);
            proposal.Target = check is null ? null : ReviewPromptTargets.Check(check.Id);
            return;
        }

        // The narrowest layer that covers the scope: the repo's own bundle (added when the repo has none yet), the team's, or the org's.
        // GitHub #204: or the target layer (Review:Learn:TargetLayer, TargetBundle, RepoTargets) when it is wider, with the signals' scope
        // recorded in the file so only runs of that scope read it.
        var target = (settings.Value.Learn ?? new ReviewLearnSettings()).TargetFor(proposal.Repo);
        var written = !target.IsNarrowest && ReviewLearnProposals.Breadth(target.Layer) > ReviewLearnProposals.Breadth(proposal.LayerKind)
            ? target.Layer : proposal.LayerKind;
        proposal.TargetLayer = written == proposal.LayerKind ? null : written;
        var scope = ReviewLearnProposals.ScopeOf(proposal, written);
        var bundle = context.Inputs.Bundles.LastOrDefault(b => b.Kind == written);
        if (bundle is null && written != ReviewLayerKinds.Repo)
        {
            proposal.Problem = $"No {written} bundle applies to {context.Preview.Repo} (Review:Layers:{(written == ReviewLayerKinds.Team ? "Teams" : "Org")}); "
                + "the change has no layer to be written to" + (proposal.TargetLayer is null ? "." : " (Review:Learn:TargetLayer or TargetBundle sends it there).");
            return;
        }

        if (target.Bundle is { } named && bundle is not null && written == target.Layer)
        {
            var namedRoot = ReviewLayerResolver.Template(named.Path, team: bundle.Kind == ReviewLayerKinds.Team ? bundle.Name : null);
            if (!string.Equals(bundle.Repo, named.Repo.Trim(), StringComparison.OrdinalIgnoreCase) || bundle.Root != namedRoot)
            {
                proposal.Problem = $"Review:Learn:TargetBundle names {named.Repo.Trim()}:{(namedRoot.Length == 0 ? "." : namedRoot)}, but runs of {context.Preview.Repo} "
                    + $"read the {written} layer from {bundle.Repo}:{(bundle.Root.Length == 0 ? "." : bundle.Root)}; a file there would not apply once merged.";
                return;
            }
        }

        if (change.Kind == ReviewLearnKinds.Severity && !scope.IsEmpty)
        {
            proposal.Problem = $"A severity change is an entry of the {written} layer's {ReviewBundleLayout.ChecksPatchFile}, which every run of that layer "
                + $"reads; it cannot be scoped to {scope.Describe()}. Keep the repo on the narrowest layer (Review:Learn:RepoTargets) to propose it there.";
            return;
        }

        if (bundle is null && context.Preview.BaseSha is not { Length: > 0 })
        {
            proposal.Problem = "The repo layer is read at the run's base SHA, and the run has none.";
            return;
        }

        var root = bundle is null || bundle.Kind == ReviewLayerKinds.Repo ? ReviewBundleLayout.RepoRoot : bundle.Root.Trim('/') is "." ? "" : bundle.Root.Trim('/');
        var baseSha = context.Preview.BaseSha ?? "";
        (proposal.LayerRepo, proposal.Layer) = (bundle?.Repo ?? context.Preview.Repo, bundle?.Label ?? $"repo@{baseSha[..Math.Min(12, baseSha.Length)]}");
        var id8 = proposal.Id.ToString("N")[..8];
        string relative, text;
        var provenance = ReviewLearnProposals.Provenance(proposal, signals);
        switch (change.Kind)
        {
            case ReviewLearnKinds.Severity:
                if (check is null || severity is null)
                {
                    proposal.Problem = check is null ? "A severity change needs the check that posted the findings." : $"'{change.Severity}' is not a severity.";
                    return;
                }

                relative = ReviewBundleLayout.ChecksPatchFile;
                text = ReviewLearnProposals.ChecksPatchText(bundle?.File(relative), check.Id, severity.Value, provenance, out var yamlProblem);
                (proposal.Target, proposal.Anchor) = (ReviewPromptTargets.Check(check.Id), null);
                if (yamlProblem is not null)
                {
                    proposal.Problem = yamlProblem;
                    return;
                }

                break;
            case ReviewLearnKinds.NewCheck:
                if (!ReviewLearnProposals.IsCheckId(change.NewCheckId) || change.Text.Trim().Length == 0)
                {
                    proposal.Problem = $"A new check needs an id (letters, digits and '-') and a prompt; the agent gave '{change.NewCheckId}'.";
                    return;
                }

                if (context.Inputs.Checks.Any(c => string.Equals(c.Id, change.NewCheckId, StringComparison.OrdinalIgnoreCase)))
                {
                    proposal.Problem = $"A check {change.NewCheckId} already exists; a new check needs a new id.";
                    return;
                }

                relative = $"{ReviewLearnProposals.NewCheckFolder}{change.NewCheckId}.md";
                text = ReviewLearnProposals.NewCheckText(change.NewCheckId!, string.IsNullOrWhiteSpace(change.NewCheckTitle) ? change.NewCheckId! : change.NewCheckTitle!,
                    severity ?? ReviewSeverity.Minor, change.Text, proposal.PathGlob, proposal.Why ?? "", provenance, scope);
                (proposal.Target, proposal.Anchor) = (ReviewPromptTargets.Check(change.NewCheckId!), null);
                proposal.Summary ??= change.NewCheckTitle;
                break;
            default:
                var (prompt, anchor, added) = ReviewLearnProposals.PromptChange(change.Kind, check?.Id, ReviewLearnProposals.CheckAnchors(check?.Text),
                    proposal.PathGlob, change.Text);
                if (change.Text.Trim().Length == 0)
                {
                    proposal.Problem = "The learn agent proposed no text to add.";
                    return;
                }

                relative = $"{ReviewBundleLayout.PromptsFolder}{ReviewLearnProposals.PatchPrefix}{id8}{ReviewPromptPatchFile.Suffix}";
                text = ReviewLearnProposals.PatchText(prompt, anchor, added, provenance, scope);
                (proposal.Target, proposal.Anchor) = (prompt, anchor);
                break;
        }

        proposal.FilePath = root.Length == 0 ? relative : $"{root}/{relative}";
        proposal.PatchText = text;
        // GitHub #204 (owner steer 2026-12-08): the quoted replies, for the pull request and merge commit only (not the file's provenance).
        var eventIds = signals.Select(s => s.FindingEventId).OfType<Guid>().Distinct().ToList();
        var texts = eventIds.Count == 0 ? new Dictionary<Guid, string?>()
            : await store.EventTextsAsync(eventIds, ct);
        provenance[ReviewLearnJustification.RepliesKey] = ReviewLearnJustification.Replies(signals, texts);
        proposal.ProvenanceJson = ReviewLearnProposals.ProvenanceJson(provenance);

        var tried = await TryAsMergedAsync(context, bundle, change.Kind, check, change.Kind == ReviewLearnKinds.NewCheck ? change.NewCheckId : null, severity,
            proposal.Target!, relative, text, ct);
        if (tried.Guard is { } guard)
        {
            await RefuseAsync(proposal, context, guard, tried.Problem!, ct);
            return;
        }

        if (tried.After is not { } after)
        {
            proposal.Problem = Cap(tried.Problem, 2000);
            return;
        }

        // GitHub #204: a change that touches a locked or requiresHuman check, even indirectly, is never merged without a person.
        proposal.AutoMergeBlock = AutoMergeBlock(context, after, proposal);
        proposal.Status = ReviewLearnStatuses.Proposed;
        proposal.Problem = null;
    }

    /// <summary>
    /// The layers with <paramref name="text"/> in place of <paramref name="relative"/> on the proposal's layer: read (<c>After</c>), refused by a
    /// guard (<c>Guard</c>, with <c>Problem</c> as why), or not applying (<c>Problem</c>). Changes nothing.
    /// </summary>
    private sealed record AsMerged(ReviewEffectiveConfigDto? After, string? Guard, string? Problem);

    private async Task<AsMerged> TryAsMergedAsync(LearnContext context, ReviewBundle? bundle, string kind, ReviewCheck? check, string? newCheckId,
        ReviewSeverity? severity, string target, string relative, string text, CancellationToken ct)
    {
        // The layers as if the change were merged: the file in its layer's bundle (a repo bundle of its own when the repo has none yet).
        IReadOnlyList<ReviewBundle> Candidate(IReadOnlyList<ReviewBundle> bundles)
        {
            var list = bundles.ToList();
            var index = bundle is null ? -1 : list.FindIndex(b => b.Label == bundle.Label);
            if (index >= 0)
                list[index] = list[index] with { Files = new Dictionary<string, string>(list[index].Files, StringComparer.Ordinal) { [relative] = text } };
            else
                list.Add(new ReviewBundle(ReviewLayerKinds.Repo, context.Preview.Repo, context.Preview.Host, context.Preview.Repo, ReviewBundleLayout.RepoRoot,
                    context.Preview.BaseSha ?? "", true, null, new Dictionary<string, string>(StringComparer.Ordinal) { [relative] = text }, [])
                    { Selected = "the repo's .antiphon/review at the base SHA" });
            return list;
        }

        ReviewEffectiveConfigDto after;
        try
        {
            after = await configs.PreviewAsync(context.Preview, ct, Candidate);
        }
        catch (Exception ex) when (ex is HttpException or CodeHostException)
        {
            return new(null, null, $"The layers could not be read with the change: {ex.Message}");
        }

        switch (kind)
        {
            case ReviewLearnKinds.Severity:
                if (after.Guards.Decisions.FirstOrDefault(d => d.Outcome == ReviewGuardDecision.Refused
                        && string.Equals(d.Target, check!.Id, StringComparison.OrdinalIgnoreCase)
                        && !context.View.Guards.Decisions.Any(b => b.Key == d.Key)) is { } refusedField)
                {
                    return new(null, refusedField.Guard + $" (set by {refusedField.GuardLayer})", refusedField.Describe());
                }

                if (after.Checks.FirstOrDefault(c => string.Equals(c.Id, check!.Id, StringComparison.OrdinalIgnoreCase)) is not { } changed
                    || (severity is { } wanted
                        ? !string.Equals(changed.Severity, wanted.ToString(), StringComparison.OrdinalIgnoreCase)
                        : string.Equals(changed.Severity, check!.Severity.ToString(), StringComparison.OrdinalIgnoreCase)))
                {
                    return new(null, null, $"The {ReviewBundleLayout.ChecksPatchFile} change does not set {check!.Id}'s severity once merged"
                        + (after.Problems.Count > 0 ? $": {string.Join("; ", after.Problems.Take(3))}" : "."));
                }

                break;
            case ReviewLearnKinds.NewCheck:
                if (!after.Checks.Any(c => string.Equals(c.Id, newCheckId, StringComparison.OrdinalIgnoreCase)))
                {
                    return new(null, null, $"The new check {newCheckId} does not read once merged"
                        + (after.Problems.Count > 0 ? $": {string.Join("; ", after.Problems.Take(3))}" : "."));
                }

                break;
            default:
                var resolved = after.Prompts.FirstOrDefault(p => ReviewPromptTargets.Same(p.Target, target));
                var records = (resolved?.Patches ?? []).Where(r => r.File == relative).ToList();
                if (records.FirstOrDefault(r => r.Outcome == ReviewPromptPatchRecord.Refused) is { } refused)
                {
                    return new(null, $"{refused.Guard ?? $"built-in lock {target}#{refused.Anchor}"} (set by {refused.GuardLayer ?? ReviewPromptAnchors.BuiltIn})",
                        $"@{refused.Op} {refused.Anchor} of {target} is locked." + (refused.Problem is { } why ? $" {why}" : ""));
                }

                if (records.FirstOrDefault(r => r.IsConflict) is { } conflict)
                {
                    return new(null, null, $"The patch does not apply: @{conflict.Op} {conflict.Anchor}: {conflict.Problem ?? conflict.Outcome}.");
                }

                var before = context.View.Prompts.FirstOrDefault(p => ReviewPromptTargets.Same(p.Target, target));
                if (resolved is null || resolved.Text == before?.Text)
                {
                    return new(null, null, $"The patch changed nothing in {target} (the layers do not read it there).");
                }

                break;
        }

        return new(after, null, null);
    }

    /// <summary>
    /// A person's own text for a proposal that is in no pull request yet. It is checked against the layers as if merged, exactly as Antiphon's own
    /// was, and refused (with the proposal left as it is) when a guard refuses it or it does not apply. It is then a new change: its A/B result is
    /// gone and it waits for a new A/B. The caller saves.
    /// </summary>
    public async Task EditAsync(ReviewLearnProposal proposal, string text, CancellationToken ct)
    {
        if (proposal.PullRequestNumber is not null || proposal.FilePath is null || proposal.PatchText is null || proposal.Target is null
            || proposal.Status is not (ReviewLearnStatuses.Proposed or ReviewLearnStatuses.Gated or ReviewLearnStatuses.Passed))
            throw new ConflictException("Only a suggested change that is not being tested and is in no pull request can be edited here; edit it on its pull request.",
                "review_rule_change_state");
        text = text.ReplaceLineEndings("\n").TrimEnd() + "\n";
        if (text.Trim().Length == 0 || text.Length > MaxEditChars)
            throw new BadRequestException($"The change needs a text of at most {MaxEditChars} characters.", "review_rule_change_text");
        var problems = new List<string>();
        var context = proposal.RunId is { } runId ? await ContextAsync(runId, [], problems, ct) : null;
        if (context is null)
            throw new ConflictException(problems.FirstOrDefault() ?? "The run of this suggestion is gone, so the change cannot be checked.", "review_rule_change_state");
        var written = ReviewLearnPullRequests.WrittenLayer(proposal);
        var bundle = context.Inputs.Bundles.LastOrDefault(b => b.Kind == written);
        var check = CheckOf(context, proposal.CheckId);
        var newCheckId = proposal.Kind == ReviewLearnKinds.NewCheck ? proposal.Target[ReviewPromptTargets.CheckPrefix.Length..] : null;
        if (proposal.Kind == ReviewLearnKinds.Severity && check is null)
            throw new ConflictException($"The check {proposal.CheckId} is gone.", "review_rule_change_state");
        var tried = await TryAsMergedAsync(context, bundle, proposal.Kind, check, newCheckId, null, proposal.Target,
            ReviewLearnEvalService.BundleRelative(proposal.FilePath), text, ct);
        if (tried.After is not { } after)
            throw new BadRequestException(tried.Guard is null ? tried.Problem! : $"A guard refuses this change ({tried.Guard}): {tried.Problem}", "review_rule_change_text");
        proposal.PatchText = text;
        proposal.AutoMergeBlock = AutoMergeBlock(context, after, proposal);
        (proposal.Status, proposal.Problem, proposal.UpdatedAt) = (ReviewLearnStatuses.Proposed, null, time.GetUtcNow().UtcDateTime);
        (proposal.EvalJson, proposal.EvalResult, proposal.EvalCompletedAt) = (null, null, null);
        proposal.ProvenanceJson = ReviewLearnMerges.WithProvenance(proposal.ProvenanceJson, "edited", $"by {viewer.Login} before its pull request was opened");
    }

    /// <summary>The longest text a person may give a suggested change.</summary>
    public const int MaxEditChars = 20_000;

    private static string? AutoMergeBlock(LearnContext context, ReviewEffectiveConfigDto after, ReviewLearnProposal proposal) =>
        proposal.Trigger == Suggested ? $"Auto-merge never applies: {proposal.RequestedBy} suggested it, so a person accepts it."
        : ReviewLearnProposals.AutoMergeBlock(context.Inputs.Guards, context.Inputs.Checks, after.PromptInputs?.Checks, proposal.CheckId, proposal.Target) is { } block
            ? Cap($"Auto-merge never applies: {block}", 1000) : null;

    /// <summary>
    /// GitHub #179: a change a guard refuses is not proposed; its signals go to a <c>LearnProposal</c> gate on the run they came from,
    /// naming the guard and the change, for a person to decide (the gate changes nothing about the run).
    /// </summary>
    private Task RefuseAsync(ReviewLearnProposal proposal, LearnContext context, string guard, string why, CancellationToken ct)
    {
        proposal.Status = ReviewLearnStatuses.Refused;
        proposal.Guard = Cap(guard, 500);
        proposal.Problem = Cap($"A guard refuses this change: {why}", 2000);
        var now = time.GetUtcNow().UtcDateTime;
        var reasons = new List<string>
        {
            Cap($"Learn proposal refused by a guard: {why}", 1000)!,
            Cap($"Proposed {proposal.Kind}{(proposal.CheckId is { } id ? $" on {id}" : "")}: {proposal.Summary ?? proposal.Change}", 1000)!,
        };
        reasons.AddRange(proposal.SourceThreads.Take(5).Select(t => $"Evidence: {t}"));
        var gate = new ReviewGate
        {
            Id = Guid.NewGuid(), RunId = context.Run.Id, Kind = ReviewGateKind.LearnProposal,
            Iteration = context.Run.Iterations.Select(i => i.Iteration).DefaultIfEmpty(1).Max(), Status = ReviewQueueItemStatus.Unassigned,
            TeamKey = proposal.Team, OpenedAt = now, Reasons = reasons,
        };
        store.AddGate(gate);
        proposal.GateId = gate.Id;
        return Task.CompletedTask;
    }

    /// <summary>A proposal one layer up from the proposals of a promotion, written and checked against the newest one's run.</summary>
    private async Task<ReviewLearnProposal> PromoteAsync(ReviewLearnPromotion promotion, Guid learnRunId, string trigger,
        Dictionary<Guid, LearnContext?> contexts, List<string> problems, DateTime now, CancellationToken ct)
    {
        var source = promotion.From[^1];
        var signalIds = promotion.From.SelectMany(p => p.SignalIds).Distinct().ToList();
        var signals = await store.SignalsByIdAsync(signalIds, ct);
        var proposal = New(learnRunId, trigger, promotion.From[0].Repo, source.RunId, promotion.ToLayer, signals, now);
        proposal.Repos = promotion.From.SelectMany(p => p.Repos).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        proposal.SourceThreads = promotion.From.SelectMany(p => p.SourceThreads).Distinct(StringComparer.Ordinal).ToList();
        (proposal.Host, proposal.Team, proposal.CheckId, proposal.Kind, proposal.NormalizedKey) =
            (source.Host, promotion.Team, source.CheckId, source.Kind, promotion.Key);
        (proposal.Model, proposal.Chain, proposal.PromptVersion, proposal.Summary) = (source.Model, source.Chain, source.PromptVersion, source.Summary);
        proposal.PromotedFrom = promotion.From.Select(p => p.Id).ToList();
        proposal.Why = Cap($"The same change was proposed in {(promotion.ToLayer == ReviewLayerKinds.Team
            ? $"{proposal.Repos.Count} repos of team {promotion.Team} ({string.Join(", ", proposal.Repos)})"
            : $"{promotion.From.Select(p => p.Team).Distinct(StringComparer.OrdinalIgnoreCase).Count()} teams ({string.Join(", ", promotion.From.Select(p => p.Team).Distinct(StringComparer.OrdinalIgnoreCase))})")}. {source.Why}", 4000);
        var context = source.RunId is { } runId ? await ContextAsync(runId, contexts, problems, ct) : null;
        if (context is null)
        {
            proposal.Problem = "The run of the newest proposal could not be read, so the layers it applies to are unknown.";
            return proposal;
        }

        var change = new LearnChange(source.Kind, source.Kind == ReviewLearnKinds.Severity ? "" : source.Change ?? "",
            source.Kind == ReviewLearnKinds.Severity ? source.Change : null,
            source.Kind == ReviewLearnKinds.NewCheck ? source.Target?[ReviewPromptTargets.CheckPrefix.Length..] : null, source.Summary);
        await WriteAsync(proposal, change, context, signals, ct);
        if (proposal.Status == ReviewLearnStatuses.Proposed)
        {
            foreach (var from in promotion.From)
            {
                from.PromotedToId = proposal.Id;
                from.UpdatedAt = now;
                if (from.Status == ReviewLearnStatuses.Proposed)
                    from.Status = ReviewLearnStatuses.Promoted;
            }
        }

        return proposal;
    }

    private static string? Cap(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..max];
}
