using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// Review runs, findings, gates and the human queue (docs/features/012-review-engine/api.md). Every
/// mutation publishes <c>ReviewRunChanged</c> and records the <see cref="ReviewViewer"/> as the actor.
/// Responses are stored with sync state Pending; the executor's next pass posts them to the code
/// host (<see cref="ReviewFindingSync"/>). Refresh turns code-host state into workflow events, and a
/// gate decision on an executor-walked run hands it back to the executor.
/// </summary>
public sealed partial class ReviewService(
    IReviewServiceStore work,
    IUnitOfWork unit,
    IReviewStore store,
    IEventBus events,
    ReviewViewer viewer,
    ReviewReadScope reads,
    IOptions<ReviewSettings> settings,
    TimeProvider time,
    ReviewWorkflowService workflows,
    ReviewIntake intake,
    ReviewExecutorSignal executor,
    CodeHostRouter router,
    IOptions<ReviewPolicySettings> policy,
    IReviewTaskGateway reviewTasks,
    ReviewCredentialResolver credentialResolver,
    ReviewPublications publications,
    IReviewRepoAccess? repoAccess = null,
    Decisions.DecisionChain? decisions = null,
    CliReviewAgentRunner? cliReviewers = null,
    IOptions<ReviewKafkaEventSettings>? kafkaEvents = null,
    ReviewConfigEvents? configEvents = null,
    IReviewExtensionRegistry? extensions = null,
    ILogger<ReviewService>? logger = null,
    IOptions<ReviewTraceViewerSettings>? traceViewer = null,
    ReviewTriggerSnapshot? triggerSnapshot = null,
    IOptionsMonitor<ReviewCredentialSettings>? credentials = null,
    ReviewCredentialKeys? credentialKeys = null,
    IReviewStoredCredentialStore? storedCredentials = null,
    ReviewPolicyResolver? policyResolver = null,
    Layers.ReviewLayerResolver? layerResolver = null,
    Decisions.CompletionChain? completions = null,
    IOptions<ReviewAgentSettings>? reviewAgents = null,
    IReviewAgentRunner? reviewers = null,
    IReviewLayerMergeAgent? overlayMergeAgent = null,
    IOptions<ReviewLayerSettings>? overlayLayers = null,
    ReviewActivationEvalGate? activation = null,
    ReviewActivationEvalContext? activationInputs = null,
    ReviewPoller? poller = null,
    IOptions<ReviewPollingSettings>? polling = null,
    IReviewIgnoreStore? ignores = null,
    IOptions<ReviewQueueSettings>? queueSettings = null,
    ReviewAuthorResolver? authors = null,
    IReviewVisitStore? visits = null)
{
    public const string RunChangedEvent = "ReviewRunChanged";

    private readonly Dictionary<Guid, ReviewPolicySettings?> _runPolicies = [];

    /// <summary>
    /// GitHub #160: the policy a run reads: its stamped layered policy when a layer above the instance applied at intake, else
    /// the instance policy (exactly as before).
    /// </summary>
    private ReviewPolicySettings PolicyFor(ReviewRun run)
    {
        if (!_runPolicies.TryGetValue(run.Id, out var layered))
            _runPolicies[run.Id] = layered = ReviewPolicyLayering.LayeredPolicyOf(run.EffectivePolicy);
        return layered ?? policy.Value;
    }

    private readonly ReviewWorkflowOverlayReMerge _overlayRemerge = new(
        new DbWorkflowOverlayLedger(work.OverlayStore, unit, workflows),
        overlayMergeAgent,
        overlayLayers?.Value ?? settings.Value.Layers,
        viewer,
        time,
        workflows,
        settings,
        activation: activation);

    private OverlayIntake? _instanceIntake;
    private ReviewRunScope Scope => reads.ScopeFor(viewer);

    /// <summary>Working minutes after which a queue item warns, and is breached (design 11.3).</summary>
    public const int SlaWarnWorkingMinutes = 240;

    public const int SlaBreachWorkingMinutes = 480;

    private static readonly ReviewFindingStatus[] OpenStatuses =
        [ReviewFindingStatus.Open, ReviewFindingStatus.WillFix, ReviewFindingStatus.Disputed];

    private static readonly ReviewRunStatus[] ActiveStatuses =
        [ReviewRunStatus.Queued, ReviewRunStatus.Running, ReviewRunStatus.AwaitingFixes, ReviewRunStatus.AtGate, ReviewRunStatus.AwaitingChecks];

    private static readonly ReviewFindingStatus[] AcceptedStatuses =
        [ReviewFindingStatus.Accepted, ReviewFindingStatus.WillFix, ReviewFindingStatus.Fixed];

    private static readonly JsonSerializerOptions GraphJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public ReviewViewerDto GetViewer() => viewer.ToDto() with
    {
        MaySaveInstanceWorkflow = reads.HasInstanceScope(viewer) && reads.IsWorkflowEditor(viewer),
        TraceViewerUrl = traceViewer?.Value.NormalizedViewerUrl,
    };

    // ---- Runs ----

    /// <summary>
    /// GitHub #116: the runs list. <paramref name="statuses"/> (empty: any) and the other filters apply in the query; with
    /// <paramref name="activeOnly"/> the finished runs (<see cref="ReviewRunActivityRule"/>) are left out there too, before
    /// anything is loaded. One count query gives how many finished runs match the other filters.
    /// </summary>
    /// <param name="eval">GitHub #165: only eval case runs with these labels (eval id, suite, case, variant); null: any run.</param>
    /// <param name="author">GitHub #236: only PRs by this login; <c>me</c> is the viewer.</param>
    /// <param name="match">
    /// GitHub #280: a review list query (<see cref="ReviewRunQueryService"/>), applied to the summaries; the finished count then counts the
    /// finished runs it matches, read only for that count when <paramref name="activeOnly"/> leaves them out of the list.
    /// </param>
    public async Task<ReviewRunListDto> ListRunsAsync(
        IReadOnlyCollection<ReviewRunStatus>? statuses, string? repo, ReviewStage? stage, string? q, ReviewGateKind? gate, bool activeOnly,
        CancellationToken ct, ReviewRunEvalFilter? eval = null, string? author = null, Func<ReviewRunSummaryDto, bool>? match = null)
    {
        var days = settings.Value.RunsList.FailedActiveDays;
        var filter = new ReviewRunFilter(gate, null, stage, repo, q, statuses, FailedActiveSince: FailedActiveSince(days))
        {
            Eval = eval,
            Author = string.Equals(author?.Trim(), "me", StringComparison.OrdinalIgnoreCase) ? viewer.Login : author,
        };
        var runs = await store.ListRunsAsync(Scope, activeOnly ? filter with { Activity = ReviewRunActivity.Active } : filter, ct);
        var summaries = await SummariesAsync(runs, ct);
        await SetViewerTeamsAsync(summaries, ct);
        int finished;
        if (match is null)
        {
            finished = await store.CountRunsAsync(Scope, filter with { Activity = ReviewRunActivity.Finished }, ct);
        }
        else
        {
            summaries = summaries.Where(match).ToList();
            var isFinished = ReviewRunActivityRule.Finished(filter.FailedActiveSince ?? DateTime.MinValue).Compile();
            if (activeOnly)
            {
                var finishedRuns = await store.ListRunsAsync(Scope, filter with { Activity = ReviewRunActivity.Finished }, ct);
                var finishedSummaries = await SummariesAsync(finishedRuns, ct);
                await SetViewerTeamsAsync(finishedSummaries, ct);
                finished = finishedSummaries.Count(match);
            }
            else
            {
                var finishedIds = runs.Where(isFinished).Select(r => r.Id).ToHashSet();
                finished = summaries.Count(s => finishedIds.Contains(s.Id));
            }
        }

        return new ReviewRunListDto(summaries, summaries.Count, activeOnly, finished, activeOnly ? finished : 0, days);
    }

    /// <summary>GitHub #236: run summaries (as the runs list shows them) for these runs the viewer may read, newest first.</summary>
    public async Task<List<ReviewRunSummaryDto>> RunSummariesAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct)
    {
        if (runIds.Count == 0)
            return [];
        var runs = await store.RunsAsync(Scope, runIds, ct);
        return await SummariesAsync(runs.OrderByDescending(r => r.UpdatedAt).ToList(), ct);
    }

    /// <summary>GitHub #116: a failed run last updated before this counts as finished.</summary>
    private DateTime FailedActiveSince(int days) => Now().AddDays(-Math.Max(0, days));

    /// <summary>
    /// GitHub #226: for each run waiting on a person, the owner teams the viewer belongs to. The viewer's configured teams
    /// (<c>Review:Viewers</c>, the ones the review queue uses) answer first; a team they do not list is asked of the code host when
    /// it can read team membership (cached). When neither can answer, <see cref="ReviewRunSummaryDto.ViewerTeams"/> stays null.
    /// </summary>
    private async Task SetViewerTeamsAsync(List<ReviewRunSummaryDto> summaries, CancellationToken ct)
    {
        var configured = viewer.Teams.Select(t => ReviewTriggerSnapshot.NormalizeTeam(t) ?? t.Trim().TrimStart('@').ToLowerInvariant()).ToList();
        foreach (var summary in summaries)
        {
            var owners = summary.Subject.Owners.Where(o => o.Kind == "Team").Select(o => o.Name).ToList();
            var waitsOnHuman = summary.Status is not (ReviewRunStatus.Merged or ReviewRunStatus.Closed or ReviewRunStatus.Failed or ReviewRunStatus.SkippedBudget)
                && (summary.OpenGate is not null || summary.WaitingOn == ReviewWaitingOn.Humans);
            if (owners.Count == 0 || !waitsOnHuman)
                continue;
            var known = configured.Count > 0;
            var mine = new List<string>();
            foreach (var owner in owners)
            {
                var slug = ReviewTriggerSnapshot.NormalizeTeam(owner);
                var shortName = (slug ?? owner.TrimStart('@')).Split('/')[^1].ToLowerInvariant();
                if (configured.Any(t => t == slug || t == shortName))
                {
                    mine.Add(owner);
                    continue;
                }

                if (slug is null || triggerSnapshot is null || !CanReadTeams(summary.Subject))
                    continue;
                try
                {
                    if (await triggerSnapshot.IsTeamMemberAsync(new ReviewPollingRepo { Host = summary.Subject.Host, Repo = summary.Subject.Repo }, slug,
                            viewer.Login, ct))
                        mine.Add(owner);
                    // A returned read answered, including "not a member". A throw did not, so known stays as the configured teams left it.
                    known = true;
                }
                catch (CodeHostException ex)
                {
                    logger?.LogWarning(ex, "Could not read whether {Login} is in {Team}", viewer.Login, slug);
                }
            }

            summary.ViewerTeams = known ? mine : null;
        }
    }

    private bool CanReadTeams(ReviewSubjectDto subject)
    {
        try
        {
            return router.Resolve(subject.Host, subject.Repo, subject.PrNumber, null, null).Host.Capabilities.CanReadTeamMembership;
        }
        catch (Exception ex) when (ex is CodeHostException or InvalidOperationException)
        {
            return false;
        }
    }

    public async Task<ReviewListDto<ReviewRunSummaryDto>> GetSummariesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var runs = await store.RunsAsync(Scope, ids, ct);
        var summaries = await SummariesAsync(runs, ct);
        return new ReviewListDto<ReviewRunSummaryDto>(summaries, summaries.Count);
    }

    public Task<ReviewRunDetailDto> GetRunAsync(Guid id, CancellationToken ct) => GetRunDetailAsync(id, ct);

    private async Task<ReviewRunDetailDto> GetRunDetailAsync(Guid id, CancellationToken ct, bool existing = false)
    {
        var run = await store.FindRunAsync(Scope, id, ReviewRunGraph.Detail, tracked: false, ct)
            ?? throw reads.RunNotFound(id);
        var counts = await FindingCountsAsync([id], ct);
        var costs = await CostsAsync([id], ct);
        var others = await work.CountFindingsWithFlagAsync(id, ReviewThreadSync.ExternalFlag, ct);
        var workflow = run.Gates.Count == 0 ? workflows.Default : await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
        var gateSubject = run.Gates.Count == 0
            ? GateAuthor(run.Subject.Repo, run.Subject.AuthorLogin)
            : await GateSubjectAsync(run.Subject.Host, run.Subject.Repo, run.Subject.AuthorLogin, ct);
        var iteration = run.Iterations.MaxBy(i => i.Iteration)?.Iteration;
        var live = await ReadLiveExecutionsAsync(IsExecuting(run) ? run.Nodes.Where(n => n.Iteration == iteration) : [], includeUsage: true, ct);
        var paused = (await PausesAsync([run], ct)).GetValueOrDefault(run.Id);
        var detail = ToDetail(run, counts.GetValueOrDefault(id), costs.GetValueOrDefault(id), workflow, existing, gateSubject, live, others, paused,
            await UsualRoundSecondsAsync(run, ct));
        await SetQueueAsync([detail], ct);
        await SetIgnoresAsync([detail], ct);
        return detail;
    }

    /// <summary>
    /// GitHub #344: the viewer ignores the run's pull request (<paramref name="ignore"/>) or stops ignoring it, for them alone; a new round or
    /// run of the same pull request stays ignored. Ignoring again restarts the ignore (its time and what <c>IgnoreUntil</c> compares with).
    /// Returns the run as the lists show it.
    /// </summary>
    public async Task<ReviewRunSummaryDto> SetIgnoredAsync(Guid runId, bool ignore, CancellationToken ct)
    {
        if (ignores is null)
            throw new InvalidOperationException("The review ignore store is not registered.");
        if (string.IsNullOrWhiteSpace(viewer.Login))
            throw new BadRequestException("Ignoring a pull request needs a signed-in review viewer.");
        var summary = (await GetSummariesAsync([runId], ct)).Items.FirstOrDefault() ?? throw reads.RunNotFound(runId);
        if (ignore)
            await ignores.SetAsync(ReviewIgnores.Snapshot(summary, viewer.Login, viewer.DisplayName, Now()), ct);
        else
            await ignores.RemoveAsync(ReviewIgnores.KeyOf(summary.Subject), ReviewIgnores.LoginKey(viewer.Login), ct);
        await SetIgnoresAsync([summary], ct);
        return summary;
    }

    /// <summary>Seen again within this time, it is still the same visit: a reload or a short look elsewhere does not lose what is new.</summary>
    public static readonly TimeSpan SameVisit = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The viewer has the run's review open now. Returns when their visit before this one ended (any run of the same pull request), or null the
    /// first time. The page calls it on opening and while it stays visible.
    /// </summary>
    public async Task<ReviewVisitDto> VisitAsync(Guid runId, CancellationToken ct)
    {
        if (visits is null)
            throw new InvalidOperationException("The review visit store is not registered.");
        if (string.IsNullOrWhiteSpace(viewer.Login))
            throw new BadRequestException("Remembering a visit needs a signed-in review viewer.");
        var summary = (await GetSummariesAsync([runId], ct)).Items.FirstOrDefault() ?? throw reads.RunNotFound(runId);
        return new ReviewVisitDto(
            await visits.SeenAsync(ReviewIgnores.KeyOf(summary.Subject), ReviewIgnores.LoginKey(viewer.Login), Now(), SameVisit, ct));
    }

    /// <summary>GitHub #344: who ignores each run's pull request, whether the viewer does, and why the viewer's own ignore came back.</summary>
    private async Task SetIgnoresAsync(IReadOnlyList<ReviewRunSummaryDto> summaries, CancellationToken ct)
    {
        if (ignores is null || summaries.Count == 0)
            return;
        var rows = await ignores.ForPrsAsync(summaries.Select(s => ReviewIgnores.KeyOf(s.Subject)).Distinct().ToList(), ct);
        ReviewIgnores.Apply(summaries, rows, viewer.Login, queueSettings?.Value.IgnoreMode ?? ReviewQueueSettings.Gate);
    }

    /// <summary>
    /// Manual intake (design 4.1): resolves the subject through its code host, pins the base and head
    /// SHAs, records the intake node with the changed files and size bucket, and queues the run for
    /// the workflow executor. A local review takes <c>baseSha</c> and <c>headSha</c> as
    /// refs or commits (head defaults to <c>HEAD</c>).
    /// </summary>
    public Task<ReviewRunDetailDto> CreateRunAsync(CreateReviewRunRequest request, CancellationToken ct) =>
        CreateRunAsync(request, "manual", null, ct);

    /// <summary>
    /// Intake as above, with the first iteration's <paramref name="trigger"/> (<c>manual</c>,
    /// <c>opened</c> when polling found the PR, or <c>comment:&lt;id&gt;</c> for a PR comment command,
    /// which also dedupes the command) and an optional steer prompt for round 1.
    /// </summary>
    public Task<ReviewRunDetailDto> CreateRunAsync(CreateReviewRunRequest request, string trigger, string? steerPrompt, CancellationToken ct) =>
        CreateRunAsync(request, trigger, steerPrompt, repositoryKey: null, ct);

    /// <param name="triggerSource">GitHub #157: <c>polling</c>, <c>kafka</c>, <c>comment</c> or <c>schedule</c> for a run a trigger
    /// starts, whose <c>Review:Credentials:Triggers</c> profile applies when the request names none; null for a manual or eval run.</param>
    /// <param name="evalLabel">GitHub #165: an eval case run's labels and its variant's run overrides (check set, chains, reviewer routing).</param>
    /// <param name="runOverrides">GitHub #68: run overrides for a run that is not an eval case (the check set a layer re-merge pull request is
    /// reviewed with); an eval label's overrides win.</param>
    /// <summary>GitHub #210: the most check ids one run's <c>enableChecks</c> names.</summary>
    public const int MaxEnableChecks = 50;

    internal async Task<ReviewRunDetailDto> CreateRunAsync(
        CreateReviewRunRequest request, string trigger, string? steerPrompt, string? repositoryKey, CancellationToken ct, ReviewTemplateSnapshot? templateCandidate = null,
        CodeHostPullRequest? fresh = null, string? triggerSource = null, ReviewRunEvalLabel? evalLabel = null, ReviewRunOverrides? runOverrides = null)
    {
        var steer = Steer(steerPrompt);
        if (string.IsNullOrWhiteSpace(request.Repo))
            throw new ValidationException("repo", "A repo (owner/name) is required.");
        if (request.Host == ReviewHost.GitHub && request.PrNumber is null)
            throw new ValidationException("prNumber", "A GitHub review needs a PR number.");
        if (request.PrNumber is <= 0)
            throw new ValidationException("prNumber", "A PR number is positive.");
        if (request.Host == ReviewHost.Local && string.IsNullOrWhiteSpace(request.BaseSha))
            throw new ValidationException("baseSha", "A local review needs a base commit or ref.");
        // GitHub #120: a run-level CLI profile must be one that can run a read-only reviewer.
        string? cliProfile = null;
        if (!string.IsNullOrWhiteSpace(request.CliProfile))
        {
            try
            {
                cliProfile = ReviewCliProfiles.RequireReadOnly(request.CliProfile).Name;
            }
            catch (CliProfileRefusedException ex)
            {
                throw new ValidationException("cliProfile", ex.Message);
            }
        }

        // GitHub #118: use (the default), refresh or bypass; anything else is refused before the run exists.
        string? modelCache;
        try
        {
            modelCache = ReviewModelCacheDirectives.Normalize(request.ModelCache);
        }
        catch (ArgumentException ex)
        {
            throw new ValidationException("modelCache", ex.Message);
        }

        var repo = request.Repo.Trim();
        // GitHub #157: the request's credential profile, else the trigger source's, the repo's or the instance's; a profile that
        // is not configured, or not allowed for this repo, is refused before the run exists.
        var credentialProfile = SelectCredentialProfile(credentials?.CurrentValue, policy.Value, request.CredentialProfile, triggerSource, repo);
        // GitHub #159: who started the run (a person, or a comment command's author; null for polling, Kafka and schedules), and a
        // stored credential checked against the store: active, allowed for this repo, usable by whoever chose it.
        var startedBy = triggerSource is null || string.Equals(triggerSource, "comment", StringComparison.OrdinalIgnoreCase) ? viewer.Login : null;
        await CheckStoredCredentialAsync(credentialProfile, repo, startedBy, !string.IsNullOrWhiteSpace(request.CredentialProfile), ct);
        var restricted = !reads.HasInstanceScope(viewer);
        var grantedKey = restricted ? await reads.GrantedRepositoryKeyAsync(viewer, request.Host, repo, ct) : repositoryKey;
        if (restricted && grantedKey is null)
            throw new ForbiddenException("You need access to the repository to start a review run.", "review_run_repo_scope");
        // GitHub #175: the run's own layer choices. Another team, or a facet left out, can narrow what the run reviews, so it is a
        // policy admin's choice; forcing a facet only adds to it.
        if (request.LayerSelection is { IsEmpty: false } layerSelection)
        {
            if (layerSelection.Problem() is { } selectionProblem)
                throw new ValidationException("layerSelection", selectionProblem);
            if (layerSelection.NarrowsReview && !ReviewPolicyService.IsPolicyAdmin(reads, viewer))
                throw new ForbiddenException("Choosing the team or excluding facets for a run needs policy admin rights.", "review_layer_selection_forbidden");
        }

        // GitHub #81 follow-up: the run layer's own workflow overlay, the last layer of the stack. It can skip, remove or change nodes, so it
        // is a policy admin's choice, and it overlays the effective default, not a named revision.
        var runOverlay = string.IsNullOrWhiteSpace(request.WorkflowOverlay) ? null : request.WorkflowOverlay;
        if (runOverlay is not null)
        {
            if (runOverlay.Length > Layers.ReviewBundleReader.MaxFileChars)
                throw new ValidationException("workflowOverlay", $"A run's workflow overlay is at most {Layers.ReviewBundleReader.MaxFileChars} characters.");
            if (request.WorkflowRevisionId is not null)
                throw new ValidationException("workflowOverlay", "A run's workflow overlay applies to the effective default graph; leave out workflowRevisionId.");
            if (!ReviewPolicyService.IsPolicyAdmin(reads, viewer))
                throw new ForbiddenException("A run's own workflow overlay needs policy admin rights.", "review_workflow_overlay_forbidden");
        }

        // GitHub #210: enableChecks force-enables named checks for this one run, and only on a dry run (nothing it finds is sent).
        var enableChecks = request.EnableChecks?.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (enableChecks is { Count: > 0 })
        {
            if (!request.DryRun)
                throw new ValidationException("enableChecks", "enableChecks needs dryRun: true; a live run reviews only the checks its layers enable.");
            if (enableChecks.Count > MaxEnableChecks)
                throw new ValidationException("enableChecks", $"A run enables at most {MaxEnableChecks} checks.");
        }

        // GitHub #212: an eval case on a GitHub pull request that pins headSha (and optionally baseSha) reviews that range, not the PR's
        // current head, so the case keeps its meaning after the author pushes; the intake records the PR's own head beside it.
        var pin = evalLabel is not null && request.Host == ReviewHost.GitHub && request.PrNumber is not null && !string.IsNullOrWhiteSpace(request.HeadSha)
            ? new CodeHostRange(request.BaseSha?.Trim() ?? "", request.HeadSha.Trim())
            : null;
        var snapshot = await ReadIntakeAsync(
            () => intake.ReadAsync(request.Host, repo, request.PrNumber, request.BaseSha?.Trim(), request.HeadSha?.Trim(), grantedKey, ct, fresh, pin));
        var pr = snapshot.PullRequest;

        // One open run per pull request (GH-56 D-2): after the grant check and the intake read, an
        // open run for the captured repository identity and PR number is returned unchanged.
        // GitHub #88/#94: a dry run is never the PR's open run, so it neither blocks nor replaces a live review.
        // GitHub #145: a repo's ShadowUntil keeps its runs dry until that moment, then they start live on their own.
        var dryRun = request.DryRun || policy.Value.ForRepo(repo).Policy.IsDryRunAt(Now());
        var openKey = request.Host == ReviewHost.GitHub && !dryRun ? pr.Repository?.Key : null;
        var openNumber = openKey is null ? null : request.PrNumber;
        if (openKey is not null && await work.FindOpenRunAsync(openKey, openNumber!.Value, ct) is { } open)
            return await GetRunDetailAsync(open, ct, existing: true);

        // GitHub #209: a run of the same repo, PR and head that is open or finished with a posted outcome (a published dry run counts; for a
        // dry run, any earlier dry run) blocks a second one unless the request says newRun. A trigger (polling, Kafka, a schedule, a layer
        // re-merge) gets that run back with existing: true; a person or a comment command gets 409 naming it. Eval case runs repeat by design.
        if (request.PrNumber is { } prNumber && !request.NewRun && evalLabel is null && pr.HeadSha.Length > 0
            && ReviewHeadRunRule.Blocking((await work.RunsAtHeadAsync(request.Host, repo, pr.Repository?.Key, prNumber, pr.HeadSha, ct))
                .Select(hit => new ReviewHeadRunRow(hit.Id, hit.DryRun, hit.Status, hit.DryRunWrites, hit.StartedAt)), dryRun) is { } earlier)
        {
            if (triggerSource is "polling" or "kafka" or "schedule" || trigger == Layers.ReviewLayerMergeReviewer.Trigger)
                return await GetRunDetailAsync(earlier.Id, ct, existing: true);
            var outcome = ReviewHeadRunRule.Outcome(earlier);
            throw new ConflictException(
                $"Review run {earlier.Id:D} already ran on {repo} #{prNumber} at head {ReviewIntake.Short(pr.HeadSha)} ({outcome}). "
                + "Start a new run anyway with newRun: true.", ReviewHeadRunRule.ErrorCode,
                new Dictionary<string, object?>
                {
                    ["existingRunId"] = earlier.Id,
                    ["existingStatus"] = earlier.Status.ToString(),
                    ["existingDryRun"] = earlier.DryRun,
                    ["existingOutcome"] = outcome,
                    ["headSha"] = pr.HeadSha,
                });
        }

        var now = Now();
        var local = request.Host == ReviewHost.Local;
        // GitHub #174: the layer bundles (org, team, facets, the repo's at the base SHA, an eval variant's candidates), resolved now
        // and stamped on the run; with none configured nothing is read and the run is configured exactly as before.
        var layers = layerResolver is null ? Layers.ReviewResolvedLayers.None
            : await layerResolver.ResolveAsync(new Layers.ReviewLayerResolver.Context(request.Host, repo, pr.Repository?.Key, request.PrNumber,
                request.BaseSha?.Trim(), request.HeadSha?.Trim(), pr.BaseSha, snapshot.Files.Select(f => f.Path).ToList(),
                Overrides: evalLabel?.Overrides?.Bundles, Selection: request.LayerSelection, VariantSelection: evalLabel?.Overrides?.LayerSelection,
                Files: evalLabel?.Overrides?.Files), ct);
        var workflowNotes = new List<string>();
        // GitHub #177: each layer's workflow overlay checked against its lock at intake (hash comparison only) and stamped as an item.
        var workflowItems = new List<Layers.ReviewLayerItemState>();
        // GitHub #179: the guards of the instance and every layer the run reads; each change one refuses is stamped with the guard and layers.
        var guards = Layers.ReviewGuardSet.From(settings.Value.Layers, layers.Bundles, policy.Value.Guards);
        var guardDecisions = new List<Layers.ReviewGuardDecision>();
        if (request.WorkflowRevisionId is not null && layers.WorkflowOverlays.Count > 0)
            workflowNotes.Add($"The layers' workflow overlays ({string.Join(", ", layers.WorkflowOverlays.Select(o => o.Layer))}) were not applied: "
                + "the run was started on a named revision.");
        // GitHub #81 follow-up: the run's own overlay goes last in the stack (layer "run", under every layer's guards), and every node an
        // applied overlay skipped is recorded on the run with its layer.
        IReadOnlyList<(string Layer, string Yaml)> overlays = runOverlay is null
            ? layers.WorkflowOverlays
            : [.. layers.WorkflowOverlays, (Layers.ReviewGuardSet.RunLayer, runOverlay)];
        var skippedNodes = new List<WorkflowSkippedNode>();
        var workflow = request.WorkflowRevisionId is { } chosen
            ? await NamedRevisionAsync(chosen, pr.Repository?.Key, ct, guards)
            : await SelectIntakeRevisionAsync(pr.Repository?.Key, ct, overlays, workflowNotes, layers.Locks, workflowItems, guards, guardDecisions, skippedNodes);
        var stamped = layers.Stamp is { } layerStamp ? (layerStamp with { Workflow = workflowNotes }).WithItems(workflowItems)
            : runOverlay is not null ? Layers.ReviewConfigBundleStamp.ForGuards() with { Workflow = workflowNotes }
            : null;
        if (skippedNodes.Count > 0)
            stamped = (stamped ?? Layers.ReviewConfigBundleStamp.ForGuards()) with { SkippedNodes = skippedNodes };
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(),
            Host = request.Host,
            Repo = repo,
            ProviderRepositoryKey = pr.Repository?.Key,
            PrNumber = request.PrNumber,
            Title = !string.IsNullOrWhiteSpace(request.Title) ? request.Title.Trim()
                : pr.Title.Length > 0 ? pr.Title
                : request.PrNumber is { } number ? $"{repo} #{number}" : $"{repo} local review",
            AuthorLogin = local ? viewer.Login : pr.AuthorLogin,
            AuthorDisplayName = local ? viewer.DisplayName : pr.AuthorDisplayName,
            OpenedByLogin = local ? viewer.Login : pr.AuthorLogin,
            CreatedAt = now,
        };
        // GitHub #346: a pull request a service account opened is attributed to the person behind it (design 11.5).
        if (!local && authors is not null)
            await authors.ApplyAsync(subject, pr, null, ct);
        // GitHub #160: the layered review policy (org, team, workflow graph, the repo file at the base SHA, run overrides) resolved
        // now and stamped on the run. A refused override stops intake here: 400, or 403 for a gate lowered without permission.
        ReviewResolvedPolicy? resolvedPolicy = null;
        if (policyResolver is not null)
        {
            resolvedPolicy = await policyResolver.ResolveAsync(new ReviewPolicyResolver.Context(request.Host, repo, pr.Repository?.Key,
                request.PrNumber, request.BaseSha?.Trim(), request.HeadSha?.Trim(), pr.BaseSha, snapshot.Files.Select(f => f.Path).ToList(),
                workflow.Name, workflow.Id, request.PolicyOverrides, ReviewPolicyService.IsPolicyAdmin(reads, viewer),
                // GitHub #175: the stored team policy layer is the same team the run's team bundle came from.
                // GitHub #196: the PR's labels, which instance label rules map to a risk tier.
                Team: layers.Stamp?.Team, Bundles: layers.Bundles.Count == 0 ? null : layers.Bundles, Labels: pr.Labels), ct);
            // A layer can make the run dry (never live when the request or the instance made it dry); a dry run is never the PR's open run.
            if (!dryRun && resolvedPolicy.Layered && ReviewPolicyLayering.ToSettings(resolvedPolicy.Policy).IsDryRunAt(now))
            {
                dryRun = true;
                openKey = null;
                openNumber = null;
            }
        }
        else if (request.PolicyOverrides is { Count: > 0 })
        {
            throw new BadRequestException("Policy overrides are not available on this server.", "review_policy_rejected");
        }

        // GitHub #179: a pull request that changes review configuration (the repo's .antiphon/review, or a configured bundle's folder) is
        // checked against the guards now: its own run reads the base, so each change a guard would refuse once merged is flagged.
        if (!guards.IsEmpty)
            guardDecisions.AddRange(await Layers.ReviewGuardAudit.PullRequestAsync(router, settings.Value.Layers, guards, layers.Bundles, policyResolver,
                new Layers.ReviewGuardAudit.Context(request.Host, repo, pr.Repository?.Key, request.PrNumber, request.BaseSha?.Trim(), request.HeadSha?.Trim(),
                    pr.BaseSha, pr.HeadSha, snapshot.Files.Select(f => f.Path).ToList()), reviewAgents?.Value ?? new ReviewAgentSettings(), ct));
        guardDecisions.AddRange(resolvedPolicy?.Guards ?? []);
        if (guardDecisions.Count > 0)
            stamped = (stamped ?? Layers.ReviewConfigBundleStamp.ForGuards()).WithGuards(guardDecisions);

        var run = new ReviewRun
        {
            Id = Guid.NewGuid(),
            SubjectId = subject.Id,
            Subject = subject,
            GitHubRepositoryKey = openKey,
            GitHubPrNumber = openNumber,
            Status = ReviewRunStatus.Queued,
            Stage = ReviewStage.Intake,
            Round = 1,
            WaitingOn = ReviewWaitingOn.Bot,
            WorkflowName = workflow.Name,
            WorkflowHash = workflow.Hash,
            WorkflowRevisionId = workflow.Id,
            TemplateSnapshotJson = templateCandidate is null ? null : ReviewWalk.ToJson(templateCandidate),
            SteerPrompt = steer,
            StartedAt = now,
            UpdatedAt = now,
            DryRun = dryRun,
            CliProfile = cliProfile,
            ModelCache = modelCache,
            // GitHub #294 follow-up: the engine build, for an eval start's cache preview.
            EngineVersion = Cache.ReviewEngineVersion.Current,
            CredentialProfile = credentialProfile,
            StartedBy = startedBy,
            PolicyHash = resolvedPolicy?.Hash,
            EffectivePolicy = resolvedPolicy is null ? null : ReviewPolicyLayering.StampOf(resolvedPolicy),
            EvalId = evalLabel?.EvalId,
            EvalSuite = evalLabel?.Suite,
            EvalCase = evalLabel?.Case,
            EvalVariant = evalLabel?.Variant,
            EvalRepeat = evalLabel?.Repeat,
            EvalCaseSnapshot = evalLabel?.CaseSnapshot,
            EvalCaseHash = evalLabel?.CaseHash,
            RunOverrides = (enableChecks is { Count: > 0 } ? (evalLabel?.Overrides ?? runOverrides ?? new()) with { EnableChecks = enableChecks }
                : evalLabel?.Overrides ?? runOverrides) is { IsEmpty: false } overrides ? overrides.ToJson() : null,
            ConfigBundles = stamped?.ToJson(),
        };
        var iteration = new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Round = 1, Trigger = trigger, StartedAt = now };
        var intakeNode = PendingIntake(run.Id, 1, 1);
        ReviewIntake.Apply(subject, iteration, intakeNode, snapshot, now);
        // GitHub #175: the intake step says which team and facets the run's layers use, and which facets do not apply, and why.
        if (layers.Stamp?.Explain() is { Length: > 0 } layersExplained)
            intakeNode.Summary = $"{intakeNode.Summary} {layersExplained}";
        // GitHub #177: the run shows each overlay it keeps at the last merged graph or leaves out (the last good graph), and why.
        if (stamped?.DriftLine() is { Length: > 0 } driftLine)
            intakeNode.Summary = $"{intakeNode.Summary}\n{driftLine}";
        // GitHub #179: each change a guard refused at intake (a workflow overlay operation, a policy value) and each one this PR's own
        // review configuration change would make, with the guard and the layers.
        if (stamped?.GuardLine() is { Length: > 0 } guardLine)
            intakeNode.Summary = $"{intakeNode.Summary}\n{guardLine}";
        // GitHub #81 follow-up: each node an overlay skipped (a soft remove), with the layer that skipped it.
        if (stamped?.SkippedLine() is { Length: > 0 } skippedLine)
            intakeNode.Summary = $"{intakeNode.Summary}\n{skippedLine}";
        run.BaseTipSha = pr.BaseSha;
        // GitHub #212: a pinned range is reviewed whether or not the PR has since merged or closed.
        if (ReviewIntake.EndedStatus(pr) is { } ended && request.PrNumber is not null && pin is null)
        {
            intakeNode.Outcome = ended == ReviewRunStatus.Merged ? "merged" : "closed";
            intakeNode.Summary = $"PR is {intakeNode.Outcome}.";
            ReviewWorkflowExecutor.Finish(run, ended, now);
        }
        run.Iterations.Add(iteration);
        run.Nodes.Add(intakeNode);
        for (var conflicts = 0; ; conflicts++)
        {
            // A concurrent intake inserted the PR's open run first. Inside a caller's transaction (a
            // polling claim) PostgreSQL has aborted it, so the whole claim rolls back and the next
            // pass finds the open run (GH-56 D-9). Outside one, the open-run unique index is captured,
            // the tracker is cleared, and the winner is returned.
            if (await work.TryInsertOpenRunAsync(subject, run, openKey is not null, ct))
                break;
            if (await work.FindOpenRunAsync(openKey!, openNumber!.Value, ct) is { } winner)
                return await GetRunDetailAsync(winner, ct, existing: true);
            if (conflicts == 2)
                throw new ConflictException("The open review run changed during intake. Retry the request.", "review_run_changed");
        }

        if (openKey is not null && !unit.InTransaction)
            triggerSnapshot?.TrackingChanged();
        await PublishAsync(run.Id, ct);
        executor.Wake();
        return await GetRunAsync(run.Id, ct);
    }

    /// <summary>
    /// GitHub #157: the credential profile a new run of <paramref name="repo"/> uses (null: <c>Default</c>), most specific first:
    /// the request, the trigger source, the repo policy, the instance policy. Throws <see cref="ValidationException"/> for a
    /// profile that is not configured or not allowed for the repo.
    /// </summary>
    public static string? SelectCredentialProfile(ReviewCredentialSettings? credentials, ReviewPolicySettings policy, string? requested,
        string? triggerSource, string repo)
    {
        credentials ??= new ReviewCredentialSettings();
        var effective = policy.ForRepo(repo);
        var (name, source) = credentials.Select(requested, triggerSource, effective.Policy.CredentialProfile, effective.Source);
        if (credentials.Problem(name, repo) is { } problem)
            throw new ValidationException("credentialProfile", source == "run" ? problem : $"{problem} (chosen by {source})");
        return name;
    }

    /// <summary>
    /// GitHub #157: every credential profile (configured ones, <c>Default</c>, and any name still on recorded executions) with its
    /// repos, cap and the cost of the node executions that ran under it. Instance-wide access only: profiles are admin configuration.
    /// </summary>
    public async Task<IReadOnlyList<ReviewCredentialProfileDto>> ListCredentialProfilesAsync(CancellationToken ct)
    {
        if (!reads.HasInstanceScope(viewer))
            throw new ForbiddenException("Credential profiles need instance-wide review access.", "review_instance_scope_required");
        var options = credentials?.CurrentValue ?? new ReviewCredentialSettings();
        var rows = await work.CredentialUsageAsync(ct);
        var names = new List<string> { ReviewCredentialSettings.DefaultProfile };
        names.AddRange(options.Profiles.Keys.Where(k => !ReviewCredentialScope.IsDefault(k)));
        names.AddRange(rows.Select(r => r.Profile).OfType<string>().Where(p => !names.Contains(p, StringComparer.OrdinalIgnoreCase)));
        // GitHub #158: each profile's keys, read now, with their fingerprints and last-changed times (never a value).
        var keys = credentialKeys?.Status() ?? [];
        var result = new List<ReviewCredentialProfileDto>();
        foreach (var name in names)
        {
            var key = ReviewCredentialScope.IsDefault(name) ? null : name;
            var row = rows.FirstOrDefault(r => string.Equals(r.Profile, key, StringComparison.OrdinalIgnoreCase));
            var profile = options.Find(key ?? ReviewCredentialSettings.DefaultProfile);
            var window = profile?.SpendCapUsd is null ? row?.Cost ?? 0m
                : await work.SpentAsync(key, profile.SpendCapDays, Now(), ct);
            result.Add(new ReviewCredentialProfileDto(name, profile is not null || key is null, profile?.AllowedRepos ?? [], profile?.SpendCapUsd,
                profile?.SpendCapDays, profile?.FallbackToDefault ?? false, row?.Cost ?? 0m, window, row?.Input ?? 0, row?.Output ?? 0,
                row?.Count ?? 0, profile?.SpendCapUsd is { } cap && window >= cap)
            {
                Keys = keys.Where(k => string.Equals(k.Profile, name, StringComparison.OrdinalIgnoreCase)).ToList(),
                NotifyAtPercent = profile?.NotifyAtPercent ?? [],
                NotifyAtUsd = profile?.NotifyAtUsd,
                Notify = profile?.Notify,
            });
        }
        return result;
    }

    /// <summary>
    /// GitHub #158: <c>GET /api/admin/credentials</c>: every key the credential profiles (and the providers' own configuration
    /// keys calls have read) name, with fingerprint and last-changed time, never a value. Instance administrators only.
    /// </summary>
    public IReadOnlyList<ReviewCredentialKeyDto> ListCredentialKeys()
    {
        RequireCredentialAdmin();
        return credentialKeys?.Status() ?? [];
    }

    /// <summary>
    /// GitHub #158: <c>POST /api/admin/credentials/reload</c>: drops the cached key files, reloads the configuration sources and
    /// reads every key again now (each change is logged with its fingerprint). Calls already sent keep their key; the next call
    /// uses the new one. Instance administrators only.
    /// </summary>
    public IReadOnlyList<ReviewCredentialKeyDto> ReloadCredentials()
    {
        RequireCredentialAdmin();
        if (credentialKeys is null)
            return [];
        var keys = credentialKeys.Reload();
        logger?.LogInformation("Credential keys reloaded by {Login}: {Count} key(s), {Changed} changed in the last minute",
            viewer.Login, keys.Count, keys.Count(k => k.LastChangedAt >= Now().AddMinutes(-1)));
        return keys;
    }

    /// <summary>
    /// GitHub #158: the credential admin endpoints take an instance administrator: instance-wide review access, on
    /// <c>Review:WorkflowEditors</c> when that list is set, and signed in (not a BYOA key).
    /// </summary>
    private void RequireCredentialAdmin() => RequireCredentialAdmin(reads, viewer);

    /// <summary>GitHub #159: an instance administrator for credentials (see <see cref="RequireCredentialAdmin(ReviewReadScope, ReviewViewer)"/>).</summary>
    public static bool IsCredentialAdmin(ReviewReadScope reads, ReviewViewer viewer) =>
        reads.HasInstanceScope(viewer) && reads.IsWorkflowEditor(viewer) && viewer.ByoaKeyId is null;

    /// <summary>
    /// GitHub #159: when <paramref name="profile"/> (the run's own choice, or the trigger's, repo's or instance's) is a stored credential, it
    /// must exist, be active, allow <paramref name="repo"/>, and be usable by whoever chose it; the eval start checks every case's repo
    /// with this before any case's run is created. Throws <see cref="ValidationException"/> on <c>credentialProfile</c>.
    /// </summary>
    public async Task CheckStoredCredentialAsync(string? profile, string repo, string? startedBy, bool chosenByRun, CancellationToken ct)
    {
        if (!ReviewStoredCredential.TryParseProfile(profile, out var id))
            return;
        if (storedCredentials is null)
            throw new ValidationException("credentialProfile", $"Stored credential {ReviewStoredCredential.Profile(id)} cannot be read on this server.");
        var credential = await storedCredentials.FindAsync(id, tracked: false, ct);
        var visible = credential is not null && (!chosenByRun || ReviewStoredCredentialRules.Manages(credential, viewer) || IsCredentialAdmin(reads, viewer));
        if (credential is null || !visible)
            throw new ValidationException("credentialProfile", $"Stored credential {ReviewStoredCredential.Profile(id)} does not exist.");
        if (ReviewStoredCredentialRules.IntakeProblem(credential, Now(), repo, startedBy, chosenByRun ? viewer : null, IsCredentialAdmin(reads, viewer)) is { } problem)
            throw new ValidationException("credentialProfile", problem);
    }

    public static void RequireCredentialAdmin(ReviewReadScope reads, ReviewViewer viewer)
    {
        if (!IsCredentialAdmin(reads, viewer))
            throw new ForbiddenException("Credential administration needs an instance administrator (instance-wide review access, "
                + "on Review:WorkflowEditors when that list is set, not a BYOA key).", "review_admin_required");
    }

    /// <summary>
    /// Sync from code host (design 8.5) re-reads the PR. When the trigger policy permits automatic updates,
    /// a moved head starts a new iteration (trigger <c>push</c>, the next round) and a failed run whose head has
    /// not moved is retried (trigger <c>recheck</c>, same round). An another-round iteration still
    /// waiting for intake is handed to the executor. A run never resolved through a code host (the
    /// demo data) or already finished is only re-announced. GitHub #247: a run pinned by an eval case
    /// re-reads its pinned range and is not ended by the PR being merged or closed.
    /// </summary>
    public async Task RefreshAsync(Guid id, CancellationToken ct)
    {
        using var syncGate = await EnterRunSyncAsync(id, ct);
        await RefreshAsync(id, null, ct);
    }

    private async Task<IDisposable?> EnterRunSyncAsync(Guid id, CancellationToken ct)
    {
        if (poller is null)
            return null;
        // Only discover the gate key outside the lock. The tracked walk and host snapshot must both
        // follow any check or push that wins the gate, including its behind head and notice.
        var identity = await store.FindRunAsync(Scope, id, ReviewRunGraph.Subject, tracked: false, ct)
            ?? throw reads.RunNotFound(id);
        return identity.GitHubRepositoryKey is { } key ? await poller.EnterSyncAsync(key, identity.Subject?.PrNumber, ct) : null;
    }

    /// <summary>
    /// GitHub #308: holds the run's next round for a push of <paramref name="head"/> under the update debounce, on the run (so a restart
    /// re-arms it), and returns its admission. Returns null when the run is gone or finished, or waits at the bot-round-limit gate (a push
    /// starts no round there: the refresh records it as behind, with the gate's own status). A due time at or before now means start it
    /// now (the debounce or the maximum wait has passed).
    /// </summary>
    internal async Task<ReviewPendingRoundRow?> HoldRoundAsync(Guid id, string head, DateTime pushedAt, string? pushedBy, int debounceSeconds, int? maxSeconds,
        CancellationToken ct)
    {
        var run = await store.FindRunAsync(Scope, id, ReviewRunGraph.Subject, tracked: true, ct);
        if (run is null || ReviewRunActivityRule.IsTerminal(run.Status))
            return null;
        // GitHub #308 (follow-up): a push of the head the run already took (a lagging event consumer handles it after the round on that
        // head started) holds no round, and a hold left for that head goes: nothing is pending, and no second round comes at its time.
        if (ReviewPendingRounds.Reviewed(run, head))
        {
            if (run.PendingRoundHead is not null && ReviewPendingRounds.Reviewed(run, run.PendingRoundHead))
            {
                ReviewPendingRounds.Clear(run);
                run.UpdatedAt = Now();
                await unit.SaveAsync(ct);
                await PublishAsync(id, ct);
            }
            return null;
        }
        if (run.Status == ReviewRunStatus.AtGate
            && await store.FindRunAsync(Scope, id, ReviewRunGraph.Walk, tracked: false, ct) is { } walked
            && (await work.OpenGatesTrackedAsync(id, ct)).Any(gate => IsBotRoundLimitHold(walked, gate)))
        {
            if (run.PendingRoundHead is not null)
            {
                ReviewPendingRounds.Clear(run);
                await unit.SaveAsync(ct);
                await PublishAsync(id, ct);
            }
            return null;
        }
        var before = (run.PendingRoundHead, run.PendingRoundDueAt);
        var due = ReviewPendingRounds.Hold(run, head, pushedAt, pushedBy, debounceSeconds, maxSeconds);
        if (before != (run.PendingRoundHead, run.PendingRoundDueAt))
        {
            run.UpdatedAt = Now();
            await unit.SaveAsync(ct);
            await PublishAsync(id, ct);
        }
        return new(id, run.PendingRoundHead!, due, run.PendingRoundPushes);
    }

    /// <summary>Only the callback for the current admission may start its round.</summary>
    internal async Task<bool> RoundStillPendingAsync(ReviewPendingRoundRow round, CancellationToken ct) =>
        await store.FindRunAsync(Scope, round.RunId, ReviewRunGraph.Subject, tracked: false, ct) is { } run
        && round.Matches(run) && !ReviewRunActivityRule.IsTerminal(run.Status) && !ReviewPendingRounds.Reviewed(run, round.Head);

    /// <summary>
    /// A refused, paused or failed refresh releases only its own hold. A newer push can return to the same head.
    /// </summary>
    internal async Task ReleaseRoundAsync(ReviewPendingRoundRow round, CancellationToken ct)
    {
        var run = await store.FindRunAsync(Scope, round.RunId, ReviewRunGraph.Run, tracked: true, ct);
        if (run is null || !round.Matches(run))
            return;
        ReviewPendingRounds.Clear(run);
        run.UpdatedAt = Now();
        await unit.SaveAsync(ct);
        await PublishAsync(round.RunId, ct);
    }

    /// <summary>GitHub #308: the pending rounds to re-arm when the poller starts.</summary>
    internal Task<IReadOnlyList<ReviewPendingRoundRow>> PendingRoundsAsync(CancellationToken ct) => store.PendingRoundsAsync(ct);

    /// <summary>CARD-2535: the runs waiting on checks, instance-wide, for the checks refresher.</summary>
    internal Task<IReadOnlyList<Guid>> AwaitingChecksRunIdsAsync(CancellationToken ct) => store.AwaitingChecksRunIdsAsync(ct);

    // Polling and event deliveries already hold the repository gate.
    internal async Task RefreshAsync(Guid id, Action<CodeHostPullRequest>? onChange, CancellationToken ct,
        Action<CodeHostPullRequest, DateTime, ReviewThreadSyncResult>? onSync = null,
        CodeHostPullRequest? fresh = null, bool updateOnly = false, bool baseMoved = false, TimeSpan? roundStartsIn = null,
        string? refusal = null, bool reread = false)
    {
        using var attribution = CodeHostCallContext.Refresh(id);
        var run = await store.FindRunAsync(Scope, id, ReviewRunGraph.Walk, tracked: true, ct)
            ?? throw reads.RunNotFound(id);
        // GitHub #328: the status this refresh read; a parked wait is taken only while the run still has it.
        var readStatus = run.Status;
        var current = run.Iterations.MaxBy(i => i.Iteration);
        if (current is null || ReviewRunActivityRule.IsTerminal(run.Status) || run.Iterations.All(i => i.HeadSha is null))
        {
            await PublishAsync(id, ct);
            return;
        }

        if (fresh is null && run.Nodes.Any(n => n.NodeId == ReviewIntake.NodeId && n.Iteration == current.Iteration && n.Status == ReviewNodeStatus.Pending))
        {
            executor.Wake();
            await PublishAsync(id, ct);
            return;
        }

        var snapshot = updateOnly && fresh is not null
            ? null : await ReadIntakeAsync(() => intake.ReadAsync(run.Subject, ct, fresh, ReviewIntake.PinnedRange(run.Nodes)));
        var pr = snapshot?.PullRequest ?? fresh!;
        var now = Now();
        if (run.Subject.Host == ReviewHost.GitHub && pr.Title.Length > 0)
            run.Subject.Title = pr.Title;
        // GitHub #346: a new head or an edited body resolves a service account's pull request's author again.
        if (authors is not null)
            await authors.ApplyAsync(run.Subject, pr, run.Id, ct);
        run.UpdatedAt = now;

        // GitHub #64: the PR's review threads (replies, resolved state, other reviewers' comments), before any terminal state.
        // GitHub #324: past the refresh's call budget an open pull request's sync waits for the next pass; a run that ends still syncs.
        ReviewThreadSyncResult? sync = null;
        if (pr.State == CodeHostPullRequestState.Open && CodeHostCallContext.Current.Reads is { OverBudget: true } spent)
            logger?.LogInformation("Review {RunId}: the thread sync waits for the next pass; this refresh already made {Calls} code-host calls ({Breakdown}).",
                run.Id, spent.Calls, spent.Breakdown());
        else
            sync = await SyncThreadsAsync(run, now, ct);
        void ReportSync()
        {
            if (sync is not null)
                onSync?.Invoke(pr, now, sync);
        }

        // Merged or closed on the code host: the run ends wherever it stands (design 8.5). GitHub #247: not a run pinned by an eval
        // case. It reviews its pinned range whatever the PR's state, as intake does, so a failed one is rechecked below.
        if (pr.State is CodeHostPullRequestState.Merged or CodeHostPullRequestState.Closed && ReviewIntake.Pin(run.Nodes) is null)
        {
            var merged = pr.State == CodeHostPullRequestState.Merged;
            if (Parked(run, current) is { } parked)
                Complete(parked, merged ? "merge" : "close", merged ? "merged on the code host" : "closed on the code host", now);
            await SupersedeGatesAsync(run, merged ? "the PR was merged" : "the PR was closed", now, ct);
            // GitHub #65: check the open findings against the final head, and record what is left, before the run ends.
            // CARD-2154 (D-5): other reviewers' threads are judged here too when AutoThreadVerdicts is on (never in a dry run);
            // Antiphon's own still-present replies stay reconcile-only.
            var finished = await FinishCheckAsync(run, current.HeadSha ?? run.Subject.HeadSha, pr.HeadSha, merged ? "Merged" : "Closed", now, ct,
                threadVerdicts: PolicyFor(run).ForRepo(run.Subject.Repo).Policy.AutoThreadVerdicts && !run.DryRun);
            ReviewWorkflowExecutor.Finish(run, merged ? ReviewRunStatus.Merged : ReviewRunStatus.Closed, now);
            // CARD-2220: claim, then act. The finish saves only while the run is still unfinished under its write lock, so an
            // overlapping Refresh (the Kafka close event, the poller, a click) that read the same open run saves and posts
            // nothing; the finish comment goes out after the commit, never before the save.
            if (await SaveClaimedAsync(run.Id, finished.FixCheck, requireUnfinished: true, ct))
            {
                triggerSnapshot?.TrackingChanged();
                ReportSync();
                onChange?.Invoke(pr);
                if (!run.DryRun && PolicyFor(run).ForRepo(run.Subject.Repo).Policy.FinishComment)
                    await FinishCommentAsync(run, finished, ct);
            }
            await PublishAsync(id, ct);
            return;
        }

        // The head the run accepts: the pinned head, moved forward by a base-only branch update.
        var previousHead = run.Subject.HeadSha.Length > 0 ? run.Subject.HeadSha : current.HeadSha ?? "";
        var moved = !string.Equals(pr.HeadSha, previousHead, StringComparison.OrdinalIgnoreCase);

        // CARD-2554: Sync and completed-check refreshes discover the head here. A poller supplying a
        // fresh PR has already resolved its policy. Guard both ways to consume a push, including a parked wait.
        Task<string?> RefusalAsync(ReviewTriggerEvent evt, bool retry = false) =>
            fresh is null && poller is not null && run.GitHubRepositoryKey is { } repositoryId && run.GitHubPrNumber is { } number
                ? ReadIntakeAsync(() => poller.RefreshRefusalAsync(id, repositoryId, number, router.Resolve(run.Subject), pr, evt, retry, ct))
                : Task.FromResult<string?>(null);

        if (!updateOnly && (moved || run.Status == ReviewRunStatus.Failed))
        {
            refusal = await RefusalAsync(ReviewTriggerEvent.Synchronize, retry: !moved);
            updateOnly = refusal is not null;
        }

        if (updateOnly)
        {
            var retargeted = run.Subject.BaseRef != pr.BaseRef;
            run.Subject.BaseRef = pr.BaseRef;
            run.Subject.HeadRef = pr.HeadRef;
            var wasBehind = run.BehindHeadSha is not null;
            var newlyBehind = moved && !string.Equals(run.BehindHeadSha, pr.HeadSha, StringComparison.OrdinalIgnoreCase);
            // CARD-2410: the head-now reason commits in this same locked save. Saving it afterwards
            // drops one reason when two poller updates overlap.
            await using var claimed = await unit.BeginAsync(ct, joinExisting: false);
            await work.LockRunWriteAsync(id, ct);
            var claimedStatus = await work.RunStatusAsync(id, ct);
            if (ReviewRunActivityRule.IsTerminal(claimedStatus))
            {
                unit.Discard();
                return;
            }

            await DropRepeatedBotEventsAsync(ct);
            var (humanGate, held) = newlyBehind ? await RecordBehindGateAsync(run, pr.HeadSha, now, ct) : default;
            // CARD-2479 (GitHub #277): a round for the new head is already decided (the poller holds a debounced NewRound
            // refresh) or under way (the wait took the push, or the next intake has not read the head). The run is not behind:
            // the round reads the live head. Leaving BehindHeadSha alone lets a refresh that then starts no round announce it.
            var roundComing = newlyBehind && !held && (roundStartsIn is not null || RoundUnderway(run, current));
            if (!roundComing)
            {
                // GitHub #297: the commit count belongs to one behind head; a new head (or none) reads it again.
                if (newlyBehind || !moved)
                    run.BehindCommits = null;
                run.BehindHeadSha = moved ? pr.HeadSha : null;
                run.BehindSince = moved ? run.BehindSince ?? now : null;
            }
            await unit.SaveAsync(ct);
            await claimed.CommitAsync(ct);
            // GitHub #333: a run left behind the new head reads its checks again (outside the run write lock: code-host calls).
            if (moved && !roundComing)
                await SaveBehindChecksAsync(run, pr.HeadSha, now, ct);
            if (retargeted)
                triggerSnapshot?.TrackingChanged();
            ReportSync();
            if (held && BeforeHoldReasonSaveAsync is { } beforeHoldSave)
                await beforeHoldSave(id, ct);
            if (newlyBehind)
            {
                onChange?.Invoke(pr);
                // Every new head needs the pending status (a status belongs to a commit); the PR comment is
                // posted once, when the run first falls behind, so a busy PR is not flooded with one per push.
                // Only a bot-limit hold blocks a push. Other gates affect the advice when no round is coming.
                if (held)
                    await AnnounceBotRoundLimitHoldAsync(run, humanGate!, pr.HeadSha, comment: !wasBehind, ct);
                else if (roundComing)
                    await AnnounceRoundComingAsync(run, pr.HeadSha, roundStartsIn, ct);
                else
                    await AnnounceBehindAsync(run, humanGate, pr.HeadSha, comment: !wasBehind, refusal, ct);
            }
            await PublishAsync(id, ct);
            return;
        }

        // GitHub #337: a run the bot approved under WaitForChecks watch reads its checks on the approved head again (a check event, a refresh,
        // a due poll): a failure is announced once (and WatchOnFailure acts on it), and the approval's summary follows the checks.
        var watching = !moved && ReviewChecksWatch.Watching(run, pr.HeadSha) && !ReviewRunActivityRule.IsTerminal(run.Status);
        if (watching)
        {
            var watched = router.AuditWrites(router.Resolve(run.Subject), run.Id, pr.HeadSha);
            await ReviewChecksWatch.RefreshAsync(watched.Host, watched.Target, run, current.Iteration,
                ReviewChecksWait.For(PolicyFor(run).ForRepo(run.Subject.Repo).Policy), pr.HeadSha, now, ct);
        }

        // A parked wait takes the event it listens for: a push, or a base move (design 3.1, 8.5).
        if (Parked(run, current) is { Kind: ReviewNodeKind.Wait } wait)
        {
            // The run's pinned graph: a saved or overlaid wait may have an id the default lacks (GH-62 S3, D-4).
            var awaits = (await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct)).Node(wait.NodeId)?.ListParam("on") ?? [];
            string? evt = null;
            string? detail = null;
            if (moved && awaits.Contains("push"))
            {
                evt = "push";
                detail = $"head moved {ReviewIntake.Short(previousHead)} -> {ReviewIntake.Short(pr.HeadSha)}";
            }
            else if (!moved && awaits.Contains("base-moved") && (fresh is null || baseMoved))
            {
                var state = await ReadIntakeAsync(() =>
                {
                    var binding = router.Resolve(run.Subject);
                    return binding.Host.GetBranchStateAsync(binding.Target, run.Subject.BaseRef, previousHead, ct);
                });
                if (!string.Equals(state.BaseTipSha, run.BaseTipSha, StringComparison.OrdinalIgnoreCase)
                    && await RefusalAsync(ReviewTriggerEvent.BaseMoved) is null)
                {
                    evt = "base-moved";
                    detail = $"base moved {ReviewIntake.Short(run.BaseTipSha)} -> {ReviewIntake.Short(state.BaseTipSha)}";
                }
            }

            // GitHub #282: apply the wait's approval policy to the new read before considering the pending deadline.
            if (evt is null && !moved && ReviewChecksWait.IsChecksWait(awaits) && ReviewWalk.Output<ReviewChecksWait.Output>(wait) is { } checks)
                (evt, detail) = await RefreshChecksAsync(run, wait, checks, pr.HeadSha, now, ct);

            if (evt is not null)
            {
                run.BehindHeadSha = null;
                run.BehindSince = null;
                run.BehindCommits = null;
                ReviewPendingRounds.Clear(run);
                Complete(wait, evt, detail!, now);
                run.Status = ReviewRunStatus.Queued;
                run.WaitingOn = ReviewWaitingOn.Bot;
                // GitHub #328: this refresh read the run before its code-host calls. A recheck, a push or a decision that took the wait
                // meanwhile started a walk; saving here would set the walking run back to Queued. So the wait is taken only while the
                // run is still as read, else the refresh reads the run again (once) and acts on what it finds.
                if (!await SaveParkedClaimAsync(id, readStatus, current.Iteration, ct))
                {
                    if (!reread)
                        await RefreshAsync(id, onChange, ct, onSync, fresh, updateOnly, baseMoved, roundStartsIn, refusal, reread: true);
                    else
                        await PublishAsync(id, ct);
                    return;
                }

                await PublishAsync(id, ct);
                executor.Wake();
                ReportSync();
                if (moved)
                    onChange?.Invoke(pr);
                return;
            }

            if (!moved)
            {
                await unit.SaveAsync(ct);
                ReportSync();
                await PublishAsync(id, ct);
                return;
            }
        }

        // GitHub #300: a run at a person's gate reads its checks again (a check event, a refresh, a due poll) without waiting on them.
        if (!moved && !watching && run.Status == ReviewRunStatus.AtGate && Parked(run, current) is { Kind: ReviewNodeKind.Gate }
            && run.Subject.PrNumber is not null)
        {
            var binding = router.Resolve(run.Subject);
            run.ChecksJson = await ReviewGateChecks.ReadAsync(binding.Host, binding.Target, run.Subject.BaseRef, pr.HeadSha,
                ReviewChecksWait.For(PolicyFor(run).ForRepo(run.Subject.Repo).Policy), now, ct);
        }

        var trigger = moved ? "push" : fresh is null && run.Status == ReviewRunStatus.Failed ? "recheck" : null;
        string? behindNotice = null;
        List<(Guid Execution, string Handle)> stopping = [];
        await using var iterationWrite = trigger is null ? null : await unit.BeginAsync(ct, joinExisting: false);
        if (trigger is not null)
        {
            await work.LockRunWriteAsync(id, ct);
            if (await work.NewerIterationAsync(id, current.Iteration, ct))
                return;

            // CARD-2410: a push does not close an open bot-round-limit human-review gate and does not start a round.
            if (moved && await HoldBotRoundLimitHeadAsync(run, pr, now, comment: run.BehindHeadSha is null, ct))
            {
                await iterationWrite!.CommitAsync(ct);
                // GitHub #333: the held run's checks, the reviewed head's and the new head's, read again after the commit.
                await SaveBehindChecksAsync(run, pr.HeadSha, now, ct);
                ReportSync();
                onChange?.Invoke(pr);
                await PublishAsync(id, ct);
                return;
            }

            // GitHub #291: a round still queued when the head moved reviewed nothing; the new head is reviewed as that round.
            string? roundNote = null;
            if (moved)
            {
                (run.Round, roundNote) = ReviewRounds.Next(run, advance: true);
                await SupersedeGatesAsync(run, $"a push moved the head to {ReviewIntake.Short(pr.HeadSha)}", now, ct);
            }

            var number = Math.Max(run.Nodes.Select(n => n.Iteration).DefaultIfEmpty(0).Max(), current.Iteration) + 1;
            // GitHub #279: the reviewer calls the retirement supersedes are stopped once it commits, and what they spent is kept.
            stopping = ReviewerHandles(await work.OpenReviewersAsync(id, number, ct));
            await work.RetireAgentItemsBeforeAsync(id, number, now, kafkaEvents?.Value.Enabled == true, ct);

            // GH-62 S4: only a push starts the next round here; a failed run's recheck is the same round and keeps its graph.
            if (moved)
                await SwitchToPendingRevisionAsync(run, ct);
            var iteration = new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = number, Round = run.Round, Trigger = trigger, StartedAt = now };
            var intakeNode = PendingIntake(run.Id, number, NextSequence(run));
            ReviewPendingRounds.Clear(run);
            run.BehindHeadSha = null;
            run.BehindSince = null;
            run.BehindCommits = null;
            (behindNotice, run.BehindNoticeCommentId) = (run.BehindNoticeCommentId, null);
            ReviewIntake.Apply(run.Subject, iteration, intakeNode, snapshot!, now,
                moved ? $"head moved {ReviewIntake.Short(previousHead)} -> {ReviewIntake.Short(pr.HeadSha)}" + (roundNote is null ? "" : $"; {roundNote}")
                    : "recheck after a failure");
            run.BaseTipSha = pr.BaseSha;
            // Added through the context: see Apply() on client-set Guid keys.
            work.AddIteration(iteration);
            work.AddNodeExecution(intakeNode);
            run.Status = ReviewRunStatus.Queued;
            run.Stage = ReviewStage.Intake;
            run.WaitingOn = ReviewWaitingOn.Bot;
        }

        await unit.SaveAsync(ct);
        if (iterationWrite is not null)
            await iterationWrite.CommitAsync(ct);
        ReportSync();
        await EditBehindNoticeAsync(run, behindNotice, ct);
        if (moved)
            onChange?.Invoke(pr);
        await PublishAsync(id, ct);
        if (trigger is not null)
        {
            executor.Wake();
            await reviewTasks.ReconcileSupersededAsync(id, ct);
            await StopReviewersAsync(id, stopping, ct);
        }
    }

    /// <summary>GitHub #279: the runner handles stored on open reviewer fan-out items (a pending call's output holds its handle).</summary>
    private static List<(Guid Execution, string Handle)> ReviewerHandles(IEnumerable<ReviewOpenReviewerRow> rows)
    {
        var handles = new List<(Guid, string)>();
        foreach (var row in rows)
        {
            try
            {
                if (row.OutputJson is { Length: > 0 } json && JsonSerializer.Deserialize<ReviewerOutput>(json, ReviewWalk.Json)?.Handle is { Length: > 0 } handle)
                    handles.Add((row.Id, handle));
            }
            catch (JsonException)
            {
                // An output that is not a reviewer's holds no handle.
            }
        }

        return handles;
    }

    /// <summary>
    /// GitHub #279: stops the reviewer calls behind <paramref name="stopping"/>, whose executions a push superseded (or a close
    /// retired), and adds what each spent so far to its execution and the run. Each call's usage is what its stream reported, priced
    /// like a capped call; tokens with no price take the rate of a recent priced call of the same model and are flagged as an
    /// estimate. A call that had not started its model call spent nothing. Failing to record is logged; the round goes on.
    /// </summary>
    private async Task StopReviewersAsync(Guid runId, IReadOnlyList<(Guid Execution, string Handle)> stopping, CancellationToken ct)
    {
        if (stopping.Count == 0 || reviewers is null)
            return;
        var stopped = await Task.WhenAll(stopping.Select(async call => (call.Execution, Usage: await StopQuietlyAsync(runId, call.Handle, ct))));
        var spent = stopped.Where(call => call.Usage is { } usage
            && (usage.InputTokens > 0 || usage.OutputTokens > 0 || usage.CostUsd > 0 || usage.ForkBase is { CostUsd: > 0 })).ToList();
        if (spent.Count == 0)
            return;
        try
        {
            await using (var write = await unit.BeginAsync(ct, joinExisting: false))
            {
                await work.LockRunWriteAsync(runId, ct);
                foreach (var (execution, usage) in spent)
                    await work.AddStoppedUsageAsync(runId, execution, await PricedAsync(runId, usage!, ct), kafkaEvents?.Value.Enabled == true, ct);
                await unit.SaveAsync(ct);
                await write.CommitAsync(ct);
            }

            logger?.LogInformation("Review run {RunId}: recorded the usage of {Count} stopped reviewer call(s)", runId, spent.Count);
            await PublishAsync(runId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Review run {RunId}: the usage of {Count} stopped reviewer call(s) was not recorded", runId, spent.Count);
        }
    }

    private async Task<ReviewAgentUsage?> StopQuietlyAsync(Guid runId, string handle, CancellationToken ct)
    {
        try
        {
            // CARD-2316: with the run, so a call whose answer was saved before a restart is still billed at its retirement.
            return await reviewers!.StopAsync(runId, handle, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Reviewer {Handle} could not be stopped; its usage is not recorded", handle);
            return null;
        }
    }

    /// <summary>
    /// GitHub #279: a stopped call's tokens with no price, priced at a recent priced call's rate, else at
    /// <c>Review:Agents:EstimatePricePerMillionUsd</c> (<see cref="ReviewModelPricing.EstimateCost(ReviewPricedCallSample, ReviewAgentUsage)"/>),
    /// and flagged as an estimate: tokens spent never record $0.
    /// </summary>
    private async Task<ReviewAgentUsage> PricedAsync(Guid runId, ReviewAgentUsage usage, CancellationToken ct)
    {
        if (usage.CostUsd > 0 || (usage.InputTokens <= 0 && usage.OutputTokens <= 0))
            return usage;
        var cost = usage.Model is { Length: > 0 } model && await work.LatestPricedCallAsync(runId, model, ct) is { } sample
            ? ReviewModelPricing.EstimateCost(sample, usage)
            : 0m;
        if (cost <= 0)
            cost = ReviewModelPricing.EstimateCost((reviewAgents?.Value ?? new ReviewAgentSettings()).EstimatePricePerMillionUsd, usage);
        return cost > 0 ? usage with { CostUsd = cost, CostSource = ReviewModelPricing.Estimate, CostTable = null } : usage;
    }

    /// <summary>
    /// CARD-2479 (Review D-1): the poller's debounced round for <paramref name="head"/> did not run (its refresh failed), so an
    /// update-only refresh inside the debounce left only a "round starts in" status. Announce the head as an update-only
    /// refresh with no round coming would: record it as the behind head, set the behind status (or the open bot-round-limit
    /// gate's own text) and post the comment when the run first falls behind. Nothing when the run has finished, already
    /// reviews or announced this head, or a round for it is under way. Reads nothing from the code host, which may be what failed.
    /// </summary>
    internal async Task AnnounceMissedRoundAsync(Guid id, string head, CancellationToken ct)
    {
        var run = await store.FindRunAsync(Scope, id, ReviewRunGraph.Walk, tracked: true, ct)
            ?? throw reads.RunNotFound(id);
        var current = run.Iterations.MaxBy(i => i.Iteration);
        if (current is null || ReviewRunActivityRule.IsTerminal(run.Status) || run.Iterations.All(i => i.HeadSha is null))
            return;
        var previousHead = run.Subject.HeadSha.Length > 0 ? run.Subject.HeadSha : current.HeadSha ?? "";
        if (string.Equals(head, previousHead, StringComparison.OrdinalIgnoreCase)
            || string.Equals(head, run.BehindHeadSha, StringComparison.OrdinalIgnoreCase) || RoundUnderway(run, current))
            return;

        var now = Now();
        var wasBehind = run.BehindHeadSha is not null;
        await using var claimed = await unit.BeginAsync(ct, joinExisting: false);
        await work.LockRunWriteAsync(id, ct);
        if (ReviewRunActivityRule.IsTerminal(await work.RunStatusAsync(id, ct)))
        {
            unit.Discard();
            return;
        }
        var (humanGate, held) = await RecordBehindGateAsync(run, head, now, ct);
        run.BehindHeadSha = head;
        run.BehindCommits = null;
        run.BehindSince ??= now;
        run.UpdatedAt = now;
        await unit.SaveAsync(ct);
        await claimed.CommitAsync(ct);
        if (held)
            await AnnounceBotRoundLimitHoldAsync(run, humanGate!, head, comment: !wasBehind, ct);
        else
            await AnnounceBehindAsync(run, humanGate, head, comment: !wasBehind, ReviewBehindNotice.RoundFailed, ct);
        await PublishAsync(id, ct);
    }

    /// <summary>
    /// CARD-2479: a round for a new head is under way without any recheck: the current iteration's latest top-level execution is a
    /// wait that took a push (the run is queued for the executor's next iteration), or the current iteration's intake has not
    /// read the head yet. Either way the next intake reads the live head.
    /// </summary>
    private static bool RoundUnderway(ReviewRun run, ReviewIteration current)
    {
        var top = run.Nodes.Where(n => n.Iteration == current.Iteration && n.ItemKey == null).ToList();
        return top.MaxBy(n => n.Sequence) is { Kind: ReviewNodeKind.Wait, Status: ReviewNodeStatus.Succeeded, Outcome: "push" }
            || top.Any(n => n.NodeId == ReviewIntake.NodeId && n.Status is ReviewNodeStatus.Pending or ReviewNodeStatus.Running);
    }

    /// <summary>
    /// GitHub #282: read the checks again under the saved policy. Keep the latest verdict even when watch admits approval
    /// with checks outstanding. Announce a newly blocking failure once while parked.
    /// </summary>
    private async Task<(string? Event, string? Detail)> RefreshChecksAsync(ReviewRun run, ReviewNodeExecution wait, ReviewChecksWait.Output checks,
        string head, DateTime now, CancellationToken ct)
    {
        var binding = router.AuditWrites(router.Resolve(run.Subject), run.Id, head);
        var state = await ReviewChecksWait.ReadStateAsync(binding.Host, binding.Target, run.Subject.BaseRef, head, checks.Spec, ct);
        run.ChecksJson = ReviewChecksWait.Record(state, checks.Spec, head, now);
        if (ReviewChecksWait.ApprovalSummary(checks.Spec, state) is { } summary)
        {
            wait.OutputJson = ReviewWalk.ToJson(checks with { State = state });
            return (ReviewChecksWait.Passed, summary);
        }
        if (state.Verdict == ReviewChecksWait.Verdict.Pending && now >= checks.Deadline)
        {
            wait.OutputJson = ReviewWalk.ToJson(checks with { State = state });
            return (ReviewChecksWait.TimedOut, $"checks still pending after {checks.Spec.TimeoutMinutes} minutes: {state.Summary}");
        }

        var reported = await ReviewChecksWait.AnnounceAsync(binding.Host, binding.Target, run, state, head, checks.Reported, ct);
        wait.Summary = state.Summary;
        wait.OutputJson = ReviewWalk.ToJson(checks with { State = state, Reported = reported });
        var park = ReviewChecksWait.Park(state);
        (run.Status, run.Stage, run.WaitingOn) = (park.Status, park.Stage, park.WaitingOn);
        return (null, null);
    }

    /// <summary>The current iteration's parked execution: its latest top-level one, when it is Waiting.</summary>
    internal static ReviewNodeExecution? Parked(ReviewRun run, ReviewIteration current) =>
        run.Nodes.Where(n => n.Iteration == current.Iteration && n.ItemKey == null).MaxBy(n => n.Sequence) is { Status: ReviewNodeStatus.Waiting } parked
            ? parked
            : null;

    private static void Complete(ReviewNodeExecution execution, string outcome, string summary, DateTime now)
    {
        execution.Status = ReviewNodeStatus.Succeeded;
        execution.Outcome = outcome;
        execution.CompletedAt = now;
        execution.Summary = $"{outcome}: {summary}";
    }

    /// <summary>Open gates of a run that moved on without them are closed with no decision, and their parked node skipped.</summary>
    private async Task SupersedeGatesAsync(ReviewRun run, string why, DateTime now, CancellationToken ct, List<ReviewGate>? open = null)
    {
        open ??= await work.OpenGatesTrackedAsync(run.Id, ct);
        foreach (var gate in open)
        {
            gate.Status = ReviewQueueItemStatus.Done;
            gate.DecidedAt = now;
            if (!gate.Reasons.Contains($"superseded: {why}"))
                gate.Reasons = [.. gate.Reasons, $"superseded: {why}"];
            foreach (var parked in run.Nodes.Where(n => n.NodeId == gate.NodeId && n.Iteration == gate.Iteration && n.Status == ReviewNodeStatus.Waiting))
            {
                parked.Status = ReviewNodeStatus.Skipped;
                parked.CompletedAt = now;
                parked.Summary = $"superseded: {why}";
            }
        }
    }

    private static int NextSequence(ReviewRun run) => run.Nodes.Select(n => n.Sequence).DefaultIfEmpty(0).Max() + 1;

    /// <summary>The longest steer prompt a round request takes.</summary>
    public const int MaxSteerPromptLength = 4000;

    public Task<ReviewRunDetailDto> RequestRoundAsync(Guid runId, string? steerPrompt, string actor, CancellationToken ct) =>
        RequestRoundFromViewerAsync(runId, steerPrompt, actor, null, ct);

    /// <summary>GitHub #310: only a person's request naming the current human gate can decide it as Another round.</summary>
    public async Task<ReviewRunDetailDto> RequestRoundFromViewerAsync(Guid runId, string? steerPrompt, string actor,
        Guid? expectedGateId, CancellationToken ct)
    {
        // Wait for any in-flight behind edit and keep the gate through the caught-up edit.
        // Poller commands and reconciliation already own this gate and call the inner overload.
        using var syncGate = await EnterRunSyncAsync(runId, ct);
        return await RequestRoundAsync(runId, steerPrompt, actor, null, ct, fresh: null, fromViewer: true, expectedGateId: expectedGateId);
    }

    /// <summary>
    /// A manual review round (<c>POST /api/review-runs/{id}/rounds</c>, or a <c>/antiphon review</c>
    /// comment), same round, carrying the steer prompt. A run parked at a wait that listens for
    /// <c>recheck</c> (<c>await-fixes</c>) completes it with <c>recheck</c>. A run at a gate is refused:
    /// the gate's another-round decision is the way there. A finished, demo or busy run is refused too.
    /// Otherwise (approved, awaiting merge or failed) a new iteration starts like Refresh's recheck,
    /// superseding the parked wait and withdrawing the approval status. <paramref name="marker"/>
    /// (<c>comment:&lt;id&gt;</c>) is the new iteration's trigger, or goes in the completed wait's
    /// summary, so the poller never acts on the same comment twice.
    /// </summary>
    public Task<ReviewRunDetailDto> RequestRoundAsync(Guid runId, string? steerPrompt, string actor, string? marker, CancellationToken ct) =>
        RequestRoundAsync(runId, steerPrompt, actor, marker, ct, fresh: null);

    internal async Task<ReviewRunDetailDto> RequestRoundAsync(Guid runId, string? steerPrompt, string actor, string? marker,
        CancellationToken ct, CodeHostPullRequest? fresh, bool reopen = false, bool fromViewer = false, Guid? expectedGateId = null)
    {
        using var attribution = CodeHostCallContext.Refresh(runId);
        var run = await store.FindRunAsync(Scope, runId, ReviewRunGraph.Walk, tracked: true, ct)
            ?? throw reads.RunNotFound(runId);
        // GitHub #328: the round starts only while the run is still as read (see SaveParkedClaimAsync).
        var readStatus = run.Status;
        if (run.Status == ReviewRunStatus.SkippedBudget)
            throw new ConflictException($"Review run {run.Id} is {run.Status}; it takes no more rounds.", "review_run_finished");
        if (reopen && run.Status != ReviewRunStatus.Closed)
            return await GetRunAsync(runId, ct);
        var steer = Steer(steerPrompt);
        var who = string.IsNullOrWhiteSpace(actor) ? viewer.Login : actor.Trim();
        if (run.Status == ReviewRunStatus.Merged || (run.Status == ReviewRunStatus.Closed && !reopen))
            throw new ConflictException($"Review run {run.Id} is {run.Status}; it takes no more rounds.", "review_run_finished");
        var current = run.Iterations.MaxBy(i => i.Iteration);
        if (current is null || run.Iterations.All(i => i.HeadSha is null))
            throw new ConflictException($"Review run {run.Id} was never read from a code host (demo data); it takes no rounds.", "review_run_not_walked");

        var parked = Parked(run, current);
        // A push can leave a human gate open. Only the person's POST may decide it, through the normal decision lock.
        var atGate = run.Status == ReviewRunStatus.AtGate || parked?.Kind == ReviewNodeKind.Gate;
        List<ReviewGate>? open = null;
        ReviewGate? gate = null;
        if (run.BehindHeadSha is not null || atGate)
        {
            open = await work.OpenGatesTrackedAsync(run.Id, ct);
            (gate, _) = HumanGate(run, open, parked, fallback: run.BehindHeadSha is null);
        }
        // Keys decide only through the explicit decision route, which requires reviews.approve.
        if (gate is not null && viewer.ByoaKeyId is not null)
            throw new ForbiddenException("Sign in to request another round at a human gate.", "byoa_key_not_allowed");
        if (fromViewer && expectedGateId != gate?.Id)
        {
            if (run.Status is ReviewRunStatus.Queued or ReviewRunStatus.Running)
                throw RoundTakenMeanwhile(run.Id);
            throw new ConflictException("The requested gate is missing or has changed. Refresh the run and check the current gate.",
                "review_gate_changed");
        }
        if (gate is not null || (atGate && run.BehindHeadSha is null))
        {
            var offersRound = gate is not null && OffersAnotherRound(gate, await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct));
            if (fromViewer && gate is not null && offersRound)
                return await DecideAsync(gate.Id, new GateDecisionRequest(ReviewGateDecision.AnotherRound, steer), ct);

            var gateNode = parked?.Kind == ReviewNodeKind.Gate ? parked.NodeId : "human";
            var advice = offersRound
                ? "A person who may decide the gate reviews the latest changes with Another round there (or Review latest changes on the run page), with an optional steer prompt."
                : "Open the gate to see the available decisions.";
            throw new ConflictException($"Review run {run.Id} is waiting at its {gateNode} gate. {advice}", "review_run_at_gate");
        }

        var now = Now();
        var source = marker is null ? $"requested by {who}" : $"requested by {who} ({marker})";
        IReadOnlyList<string> awaits = parked is { Kind: ReviewNodeKind.Wait }
            ? (await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct)).Node(parked.NodeId)?.ListParam("on") ?? []
            : [];
        // A native request pins the live PR below. The wait edge would lose its actor and reuse the old round on a moved head.
        if (parked is not null && awaits.Contains("recheck") && run.BehindHeadSha is null && !reopen
            && ReviewCommand.RequestedBy(marker) is null)
        {
            // The executor follows the wait's recheck edge into a new iteration of the same round.
            Complete(parked, "recheck", source, now);
            ReviewPendingRounds.Clear(run);
            run.SteerPrompt = steer;
            run.BotOnlyRounds = 0;
            run.Status = ReviewRunStatus.Queued;
            run.WaitingOn = ReviewWaitingOn.Bot;
            run.UpdatedAt = now;
            if (!await SaveParkedClaimAsync(run.Id, readStatus, current.Iteration, ct))
                throw RoundTakenMeanwhile(run.Id);
            await PublishAsync(run.Id, ct);
            executor.Wake();
            return await GetRunAsync(run.Id, ct);
        }

        if (run.Status is ReviewRunStatus.Queued or ReviewRunStatus.Running)
            throw new ConflictException($"Review run {run.Id} is already reviewing round {run.Round}; ask again once it waits for fixes or a merge.",
                "review_run_busy");

        // Approved, awaiting merge or failed: a new iteration, as Refresh starts one for a recheck.
        var approved = run.Status is ReviewRunStatus.Approved or ReviewRunStatus.AwaitingMerge;
        // GitHub #212: an eval run pinned to a range keeps it.
        var snapshot = await ReadIntakeAsync(() => intake.ReadAsync(run.Subject, ct, fresh, ReviewIntake.PinnedRange(run.Nodes)));
        var pr = snapshot.PullRequest;
        if (pr.State is not CodeHostPullRequestState.Open)
            throw new ConflictException($"The PR is {pr.State} on the code host; Refresh finishes the run.", "review_run_finished");
        if (run.Subject.Host == ReviewHost.GitHub && pr.Title.Length > 0)
            run.Subject.Title = pr.Title;
        if (authors is not null)
            await authors.ApplyAsync(run.Subject, pr, run.Id, ct);
        var previousHead = run.Subject.HeadSha.Length > 0 ? run.Subject.HeadSha : current.HeadSha ?? "";
        var moved = !string.Equals(pr.HeadSha, previousHead, StringComparison.OrdinalIgnoreCase);
        if (parked is not null)
        {
            parked.Status = ReviewNodeStatus.Skipped;
            parked.CompletedAt = now;
            parked.Summary = $"superseded: a review round was {source}";
        }

        await SupersedeGatesAsync(run, $"a review round was {source}", now, ct, open);
        // GitHub #291: a round that never started reviewed nothing, so the new one keeps its number.
        string? roundNote;
        (run.Round, roundNote) = ReviewRounds.Next(run, advance: moved || reopen);
        var trigger = marker ?? (reopen ? "reopened" : "recheck");
        var number = Math.Max(run.Nodes.Select(n => n.Iteration).DefaultIfEmpty(0).Max(), current.Iteration) + 1;
        await SwitchToPendingRevisionAsync(run, ct);
        var iteration = new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = number, Round = run.Round, Trigger = trigger, StartedAt = now };
        var intakeNode = PendingIntake(run.Id, number, NextSequence(run));
        ReviewIntake.Apply(run.Subject, iteration, intakeNode, snapshot, now,
            $"{trigger} {source}" + (moved ? $"; head moved {ReviewIntake.Short(previousHead)} -> {ReviewIntake.Short(pr.HeadSha)}" : "")
            + (roundNote is null ? "" : $"; {roundNote}"));
        run.BaseTipSha = pr.BaseSha;
        // Added through the context: see Apply() on client-set Guid keys.
        work.AddIteration(iteration);
        work.AddNodeExecution(intakeNode);
        ReviewPendingRounds.Clear(run);
        run.BehindHeadSha = null;
        run.BehindSince = null;
        run.BehindCommits = null;
        var behindNotice = run.BehindNoticeCommentId;
        run.BehindNoticeCommentId = null;
        run.SteerPrompt = steer;
        run.BotOnlyRounds = 0;
        run.Status = ReviewRunStatus.Queued;
        run.Stage = ReviewStage.Intake;
        run.WaitingOn = ReviewWaitingOn.Bot;
        run.UpdatedAt = now;
        if (!await SaveParkedClaimAsync(run.Id, readStatus, current.Iteration, ct))
            throw RoundTakenMeanwhile(run.Id);
        await EditBehindNoticeAsync(run, behindNotice, ct);
        if (approved)
            await WithdrawApprovalAsync(run, who, ct);
        if (reopen)
            triggerSnapshot?.TrackingChanged();
        await PublishAsync(run.Id, ct);
        executor.Wake();
        return await GetRunAsync(run.Id, ct);
    }

    /// <summary>The longest close reason.</summary>
    public const int MaxCloseReasonLength = 2000;

    /// <summary>The audit node a close records, outside the executable iterations (iteration 0).</summary>
    public const string CloseAuditNode = "review-run-close";

    /// <summary>
    /// An explicit close (<c>POST /api/review-runs/{id}/close</c>, GH-56 D-6). Under the run's write lock
    /// it sets Closed (stage Done, waiting on nobody), marks open gates Done with the reason, skips
    /// Pending, Running and Waiting nodes (agent items as superseded, so the retirement sweep releases
    /// their reviewers) and records a <see cref="CloseAuditNode"/> node with the actor, reason and
    /// previous status. The run's history stays. A walk in flight discards its next save, so it never
    /// overwrites the close. Closing a Closed run changes nothing; a Merged run is refused. Pending
    /// polling acknowledgements are still sent (D-5).
    /// </summary>
    public async Task<ReviewRunDetailDto> CloseAsync(Guid id, string? reason, CancellationToken ct)
    {
        var why = string.IsNullOrWhiteSpace(reason) ? $"closed by {viewer.Login}" : reason.Trim();
        if (why.Length > MaxCloseReasonLength)
            throw new ValidationException("reason", $"A close reason is at most {MaxCloseReasonLength} characters.");
        if (!await store.RunVisibleAsync(Scope, id, ct))
            throw reads.RunNotFound(id);

        var now = Now();
        List<(Guid Execution, string Handle)> stopping;
        await using (var transaction = await unit.BeginAsync(ct, joinExisting: false))
        {
            await work.LockRunWriteAsync(id, ct);
            var run = await work.GetRunTrackedAsync(id, ct);
            if (run.Status == ReviewRunStatus.Closed)
                return await GetRunAsync(id, ct);
            if (run.Status == ReviewRunStatus.Merged)
                throw new ConflictException($"Review run {id} is Merged; a merged run stays merged.", "review_run_finished");
            if (run.Status == ReviewRunStatus.SkippedBudget)
                throw new ConflictException($"Review run {id} is SkippedBudget; a spend-skipped run stays skipped.", "review_run_finished");

            var previous = run.Status;
            var gates = await work.OpenGatesTrackedAsync(id, ct);
            foreach (var gate in gates)
            {
                gate.Status = ReviewQueueItemStatus.Done;
                gate.DecidedAt = now;
                gate.Reasons = [.. gate.Reasons, $"closed: {why}"];
            }

            var closed = $"closed: {why}";
            // GitHub #279: the close stops the running reviewer calls too, and keeps what they spent.
            stopping = ReviewerHandles(await work.OpenReviewersAsync(id, null, ct));
            await work.RetireOpenNodesAsync(id, now, closed, kafkaEvents?.Value.Enabled == true, ct);
            var sequence = await work.MaxNodeSequenceAsync(id, ct);
            work.AddNodeExecution(new ReviewNodeExecution
            {
                Id = Guid.NewGuid(),
                RunId = id,
                NodeId = CloseAuditNode,
                Iteration = 0,
                Sequence = sequence + 1,
                Kind = ReviewNodeKind.Completion,
                Status = ReviewNodeStatus.Succeeded,
                Outcome = "close",
                StartedAt = now,
                CompletedAt = now,
                Summary = why,
                OutputJson = JsonSerializer.Serialize(new { actor = viewer.Login, reason = why, previousStatus = previous.ToString(), closedAt = now }),
            });
            run.Status = ReviewRunStatus.Closed;
            run.Stage = ReviewStage.Done;
            run.WaitingOn = null;
            run.UpdatedAt = now;
            await unit.SaveAsync(ct);
            await transaction.CommitAsync(ct);
        }

        triggerSnapshot?.TrackingChanged();
        await PublishAsync(id, ct);
        await reviewTasks.ReconcileSupersededAsync(id, ct);
        await StopReviewersAsync(id, stopping, ct);
        return await GetRunAsync(id, ct);
    }

    /// <summary>
    /// GH-62 S4: a revision saved for this run's next round becomes its pinned revision as the round starts (a push or a
    /// requested round), before the new iteration's intake runs; a walk in flight never switches graphs.
    /// </summary>
    private async Task SwitchToPendingRevisionAsync(ReviewRun run, CancellationToken ct)
    {
        if (run.PendingWorkflowRevisionId is not { } pending)
            return;
        var revision = await work.FindRevisionRefAsync(pending, ct);
        run.PendingWorkflowRevisionId = null;
        if (revision is null)
            return;
        (run.WorkflowRevisionId, run.WorkflowName, run.WorkflowHash) = (revision.Id, revision.Name, revision.Hash);
    }

    public const string FinishReportNode = "review-run-finish";
    public const string ReconcileNode = "review-run-reconcile";

    /// <summary>
    /// GitHub #88: "publish now" for a dry run. Posts the dry run's last recorded review (and, with
    /// <paramref name="approve"/>, its recorded approval) to the code host as it was recorded, without re-running any
    /// model. Refused for a live run, a run the executor may still be walking (Queued or Running, 409
    /// <c>review_dry_run_in_progress</c>), when there is no recorded review (409; with <paramref name="approve"/> a recorded
    /// approval alone is enough, GitHub #145), when the PR's head moved past the
    /// recorded SHA (409 <c>review_dry_run_stale</c>), and once everything asked for is posted (409
    /// <c>review_dry_run_published</c>).
    /// CARD-2217: each post runs under the run's write lock (the lock a walk's save and a close take), so two calls never
    /// both post, and is saved before the next one starts: the review with its comment-to-finding mapping as a
    /// <c>published</c> write, then the approval as its own <c>published-approval</c> write. A failed approval keeps the
    /// posted review, and a retry with <c>approve=true</c> only approves.
    /// </summary>
    public async Task<ReviewRunDetailDto> PublishDryRunAsync(Guid id, bool approve, CancellationToken ct)
    {
        if (!await store.RunVisibleAsync(Scope, id, ct))
            throw reads.RunNotFound(id);

        await PublishRecordedAsync(id, approve, strict: true, requireOpen: false, ct);
        await PublishAsync(id, ct);
        return await GetRunAsync(id, ct);
    }

    /// <summary>
    /// The posts behind <see cref="PublishDryRunAsync"/>, <see cref="PublishDryRunsAsync"/> and <see cref="PromoteDryRunAsync"/>
    /// (GitHub #145). <paramref name="strict"/> refuses when there is nothing left to post (409
    /// <c>review_dry_run_nothing_recorded</c> or <c>review_dry_run_published</c>); without it, nothing left to post is not an
    /// error. <paramref name="requireOpen"/> refuses a merged or closed PR (409 <c>review_dry_run_pr_closed</c>). Returns what
    /// this call posted.
    /// </summary>
    private async Task<(bool Review, bool Approval)> PublishRecordedAsync(Guid id, bool approve, bool strict, bool requireOpen, CancellationToken ct)
    {
        var approval = false;
        var reviewed = false;
        await using (var transaction = await unit.BeginAsync(ct, joinExisting: false))
        {
            await work.LockRunWriteAsync(id, ct);
            var publishable = await PublishableDryRunAsync(id, strict, approve, requireOpen, ct);
            var (run, sha, binding) = (publishable.Run, publishable.Sha, publishable.Binding);
            var writes = ReviewDryRunCodeHost.Read(run);
            var reviewPosted = publishable.Review is null || writes.Any(w => w.Kind == DryRunPublished && Same(w.Sha, sha));
            approval = approve && binding.Host.Capabilities.CanApprove && publishable.Approval is not null
                && !writes.Any(w => w.Kind == DryRunPublishedApproval && Same(w.Sha, sha));
            if (strict && reviewPosted && !approval)
                throw new ConflictException($"The recorded review for {ReviewIntake.Short(sha)} was already published.", "review_dry_run_published");

            if (!reviewPosted)
            {
                var recorded = publishable.Review!;
                if (!binding.Host.Capabilities.CanPostReviews)
                    throw new ConflictException("The code host takes no reviews.", "review_host_cannot_post");
                // GitHub #135: a review is never posted with an empty body; one recorded before the guard keeps a heading.
                var body = ReviewPostGuard.IsEmpty(recorded.Body) ? $"**Antiphon review**, round {run.Round}" : recorded.Body!;
                var posted = await WriteCodeHostAsync(() =>
                    binding.Host.PostReviewAsync(binding.Target, new CodeHostReview(sha, body, recorded.Comments ?? []), ct));
                var findings = await work.FindingsWithoutExternalCommentTrackedAsync(run.Id, ct);
                foreach (var comment in posted.Comments)
                {
                    if (findings.FirstOrDefault(f => f.FilePath == comment.Path && f.LineStart == comment.Line) is not { } finding)
                        continue;
                    findings.Remove(finding);
                    finding.ExternalCommentId = comment.CommentId;
                    finding.ExternalThreadId = comment.ThreadId;
                    finding.ExternalThreadUrl = comment.Url;
                    finding.UpdatedAt = Now();
                }

                RecordPublished(run, DryRunPublished, sha, $"published review {posted.ReviewId} with {posted.Comments.Count} comments", posted.Url);
                // Saved under the lock (CancellationToken.None): once posted, the record must not be lost to a cancelled request.
                await unit.SaveAsync(CancellationToken.None);
                reviewed = true;
            }

            await transaction.CommitAsync(CancellationToken.None);
        }

        if (approval)
        {
            await using var transaction = await unit.BeginAsync(ct, joinExisting: false);
            await work.LockRunWriteAsync(id, ct);
            var publishable = await PublishableDryRunAsync(id, requireRecorded: false, approve, requireOpen, ct);
            var (run, sha, binding) = (publishable.Run, publishable.Sha, publishable.Binding);
            var writes = ReviewDryRunCodeHost.Read(run);
            if (writes.Any(w => w.Kind == DryRunPublishedApproval && Same(w.Sha, sha)))
            {
                if (!strict)
                    return (reviewed, false);
                throw new ConflictException($"The recorded approval for {ReviewIntake.Short(sha)} was already published.", "review_dry_run_published");
            }

            var recorded = publishable.Approval!;
            // GitHub #209: a head the bot already approved (a live run, another published dry run) is not approved twice; the dry run
            // records which run approved it instead, and counts its approval as published.
            var existing = await ReadIntakeAsync(() => binding.Host.FindApprovalAsync(binding.Target, sha, ct));
            if (existing is not null)
            {
                var byRun = await work.ApprovedAtHeadAsync(run.Subject.Host, run.Subject.Repo, run.Subject.ProviderRepositoryKey,
                    run.Subject.PrNumber!.Value, sha, run.Id, ct);
                RecordPublished(run, DryRunPublishedApproval, sha, ReviewDecideSteps.AlreadyApproved(sha, byRun, existing) + "; no second approval posted",
                    existing.Url);
            }
            else
            {
                await WriteCodeHostAsync(async () =>
                {
                    await binding.Host.ApproveAsync(binding.Target, sha, recorded.Body ?? "", ct);
                    return true;
                });
                RecordPublished(run, DryRunPublishedApproval, sha, "published the approval", null);
            }
            await unit.SaveAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }

        return (reviewed, approval);
    }

    /// <summary>The dry-run write that records a published review (GitHub #88).</summary>
    public const string DryRunPublished = "published";

    /// <summary>The dry-run write that records a published approval, apart from its review (CARD-2217).</summary>
    public const string DryRunPublishedApproval = "published-approval";

    /// <summary>The dry-run write that records a dry run promoted to a live run (GitHub #145).</summary>
    public const string DryRunPromoted = "promoted";

    /// <summary>
    /// A dry run checked publishable under its write lock: the run read fresh, the head its recording is for, its last
    /// non-empty recorded review and its recorded approval at that head (either may be null), the code host and the PR.
    /// </summary>
    private sealed record PublishableDryRun(ReviewRun Run, string Sha, DryRunWriteDto? Review, DryRunWriteDto? Approval, CodeHostBinding Binding,
        CodeHostPullRequest PullRequest);

    /// <summary>
    /// Under the run's write lock: the run read fresh and checked publishable: a settled dry run of a PR whose recording is
    /// for the PR's current head. <paramref name="requireRecorded"/> refuses a run with no recorded review (an approval is
    /// enough with <paramref name="approve"/>, GitHub #145); <paramref name="requireOpen"/> refuses a merged or closed PR.
    /// </summary>
    private async Task<PublishableDryRun> PublishableDryRunAsync(Guid id, bool requireRecorded, bool approve, bool requireOpen, CancellationToken ct)
    {
        var run = await work.GetRunWithSubjectTrackedAsync(id, ct);
        await work.ReloadRunAsync(run, ct);
        if (ReviewRunOverrides.Read(run.RunOverrides)?.ActivationEval == true)
            throw new ConflictException("An activation eval dry run cannot publish changes.", "review_activation_dry_run");
        if (!run.DryRun || run.Subject.PrNumber is null)
            throw new ConflictException("Only a dry run of a pull request can be published.", "review_not_a_dry_run");
        if (run.Status is ReviewRunStatus.Queued or ReviewRunStatus.Running)
            throw new ConflictException($"The dry run is still {run.Status}; publish it once it has settled.", "review_dry_run_in_progress");

        var writes = ReviewDryRunCodeHost.Read(run);
        // GitHub #135: a recorded review with no body and no comments is never posted.
        var review = writes.LastOrDefault(w => w.Kind == "review" && w.Sha is { Length: > 0 }
            && (!ReviewPostGuard.IsEmpty(w.Body) || w.Comments is { Count: > 0 }));
        var sha = review?.Sha ?? writes.LastOrDefault(w => w.Kind == "approve" && w.Sha is { Length: > 0 })?.Sha ?? run.Subject.HeadSha;
        var approval = writes.LastOrDefault(w => w.Kind == "approve" && Same(w.Sha, sha));
        if (requireRecorded && review is null && !(approve && approval is not null))
            throw new ConflictException("The dry run recorded no review to publish.", "review_dry_run_nothing_recorded");

        var binding = router.AuditWrites(router.Resolve(run.Subject), run.Id, run.Subject.HeadSha);
        var pr = await ReadIntakeAsync(() => binding.Host.GetPullRequestAsync(binding.Target, ct));
        if (requireOpen && pr.State != CodeHostPullRequestState.Open)
            throw new ConflictException($"The PR is {pr.State} on the code host, so there is nothing to publish to.", "review_dry_run_pr_closed");
        if (!Same(pr.HeadSha, sha))
            throw new ConflictException(
                $"The PR head moved from the recorded {ReviewIntake.Short(sha)} to {ReviewIntake.Short(pr.HeadSha)}; start a new dry run.",
                "review_dry_run_stale");
        return new(run, sha, review, approval, binding, pr);
    }

    private void RecordPublished(ReviewRun run, string kind, string sha, string summary, string? url)
    {
        run.DryRunWrites = [.. run.DryRunWrites, JsonSerializer.Serialize(
            new DryRunWriteDto(Now(), kind, sha, summary + $" (by {viewer.Login})", url),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))];
        run.UpdatedAt = Now();
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // ---- GitHub #145: promotion of a dry run to a live run ----

    /// <summary>The outcomes a dry run's stopping step records: a gate or wait it would wait at, or branch maintenance.</summary>
    private static readonly string[] DryRunStopOutcomes = ["would-wait", "dry-run-complete"];

    /// <summary>
    /// GitHub #145 item 3: turns a settled dry run into a live run on the same head. It refuses (409) unless the dry run
    /// stopped where a live run would park or go on (its last step's outcome is <c>would-wait</c> at a gate or wait, or
    /// <c>dry-run-complete</c> before branch maintenance; <c>review_dry_run_not_promotable</c>), the PR is open
    /// (<c>review_dry_run_pr_closed</c>) and still at the recorded head (<c>review_dry_run_stale</c>), no live run is open on the
    /// PR (<c>review_open_run_exists</c>, with <c>openRunId</c>; one open run per PR), and, when the dry run recorded an
    /// approval, <paramref name="approve"/> is set (<c>review_dry_run_approval_required</c>), because a live run that approved
    /// has posted its approval. Then it posts what the dry run recorded and is not yet published (the review, the approval, and
    /// the last recorded commit status per context at that head), makes the run live (it becomes the PR's open run), and
    /// re-queues the stopping step, so the executor runs that gate, wait or branch step live and continues the workflow from
    /// there. Earlier steps are not run again and no model is called for them. Returns the run detail.
    /// </summary>
    public async Task<ReviewRunDetailDto> PromoteDryRunAsync(Guid id, bool approve, CancellationToken ct)
    {
        if (!await store.RunVisibleAsync(Scope, id, ct))
            throw reads.RunNotFound(id);

        // Every refusal that does not need the code host comes before anything is posted.
        await PromotableAsync(id, approve, ct);
        await PublishRecordedAsync(id, approve, strict: false, requireOpen: true, ct);
        await ReplayRecordedStatusesAsync(id, ct);

        await using (var transaction = await unit.BeginAsync(ct, joinExisting: false))
        {
            await work.LockRunWriteAsync(id, ct);
            unit.Discard();
            var (run, stop, openKey) = await PromotableAsync(id, approve, ct);
            var now = Now();
            run.DryRun = false;
            run.GitHubRepositoryKey = openKey;
            run.GitHubPrNumber = openKey is null ? null : run.Subject.PrNumber;
            stop.Status = ReviewNodeStatus.Pending;
            stop.Outcome = null;
            stop.Summary = null;
            stop.Warnings = null;
            stop.OutputJson = null;
            stop.StartedAt = null;
            stop.CompletedAt = null;
            run.Status = ReviewRunStatus.Queued;
            run.WaitingOn = ReviewWaitingOn.Bot;
            RecordPublished(run, DryRunPromoted, run.Iterations.MaxBy(i => i.Iteration)?.HeadSha ?? run.Subject.HeadSha,
                $"promoted to a live run; continues at {stop.NodeId}", null);
            run.UpdatedAt = now;
            await work.SavePromotionAsync(CancellationToken.None);

            await transaction.CommitAsync(CancellationToken.None);
        }

        await PublishAsync(id, ct);
        executor.Wake();
        return await GetRunAsync(id, ct);
    }

    /// <summary>
    /// The checks of <see cref="PromoteDryRunAsync"/> that need no code host, on the tracked run: the run, its stopping step
    /// and the repository key it takes as the PR's open run (null off GitHub).
    /// </summary>
    private async Task<(ReviewRun Run, ReviewNodeExecution Stop, string? OpenKey)> PromotableAsync(Guid id, bool approve, CancellationToken ct)
    {
        var run = await work.GetRunForPromotionTrackedAsync(id, ct);
        await work.ReloadRunAsync(run, ct);
        if (ReviewRunOverrides.Read(run.RunOverrides)?.ActivationEval == true)
            throw new ConflictException("An activation eval dry run cannot become a live run.", "review_activation_dry_run");
        if (!run.DryRun || run.Subject.PrNumber is not { } number)
            throw new ConflictException("Only a dry run of a pull request can be promoted.", "review_not_a_dry_run");
        if (run.Status is ReviewRunStatus.Queued or ReviewRunStatus.Running)
            throw new ConflictException($"The dry run is still {run.Status}; promote it once it has settled.", "review_dry_run_in_progress");

        var iteration = run.Iterations.MaxBy(i => i.Iteration);
        // The walk's frontier: the newest top-level step of the last iteration.
        var stop = iteration is null ? null : run.Nodes
            .Where(n => n.Iteration == iteration.Iteration && n.ItemKey == null)
            .OrderByDescending(n => n.Sequence)
            .ThenByDescending(n => n.StartedAt ?? DateTime.MaxValue)
            .FirstOrDefault();
        if (run.Status != ReviewRunStatus.Closed || stop is null || stop.Outcome is null || !DryRunStopOutcomes.Contains(stop.Outcome))
            throw new ConflictException(
                $"The dry run ended {run.Status} at {stop?.NodeId ?? "intake"} ({stop?.Outcome ?? "no outcome"}), not at a gate, a wait or "
                + "branch maintenance, so there is nothing to continue; start a live run instead.", "review_dry_run_not_promotable");

        var head = iteration!.HeadSha ?? run.Subject.HeadSha;
        var writes = ReviewDryRunCodeHost.Read(run);
        if (!approve && writes.Any(w => w.Kind == "approve" && Same(w.Sha, head))
            && !writes.Any(w => w.Kind == DryRunPublishedApproval && Same(w.Sha, head)))
            throw new ConflictException(
                "The dry run approved the PR. A live run would have posted that approval, so promoting posts it: send approve=true.",
                "review_dry_run_approval_required");

        var openKey = run.Subject.Host == ReviewHost.GitHub ? run.Subject.ProviderRepositoryKey : null;
        if (openKey is not null && await work.FindOpenRunAsync(openKey, number, ct) is { } open && open != run.Id)
            throw new ConflictException($"Review run {open} is the PR's open run; close it before promoting this dry run.", "review_open_run_exists",
                new Dictionary<string, object?> { ["openRunId"] = open });
        return (run, stop, openKey);
    }

    /// <summary>
    /// Promotion posts the last recorded commit status of each context at the dry run's head, as the live run would have set
    /// them (best effort, as a live run's statuses are unless <c>StatusesRequired</c>).
    /// </summary>
    private async Task ReplayRecordedStatusesAsync(Guid id, CancellationToken ct)
    {
        var run = await work.GetRunForStatusReplayAsync(id, ct);
        var head = run.Iterations.MaxBy(i => i.Iteration)?.HeadSha ?? run.Subject.HeadSha;
        var statuses = ReviewDryRunCodeHost.Read(run)
            .Where(w => w.Kind == "status" && Same(w.Sha, head))
            .Select(w => ReviewDryRunCodeHost.ParseStatus(w.Summary))
            .OfType<(string Context, CodeHostStatusState State, string Description)>()
            .GroupBy(s => s.Context, StringComparer.Ordinal)
            .Select(g => g.Last())
            .ToList();
        if (statuses.Count == 0 || run.Subject.Host != ReviewHost.GitHub)
            return;

        var binding = router.AuditWrites(router.Resolve(run.Subject), run.Id, head);
        if (!binding.Host.Capabilities.SupportsCommitStatuses)
            return;
        var link = ReviewRunUrl.Create(settings.Value.PublicBaseUrl, run.Id);
        foreach (var status in statuses)
        {
            try
            {
                await binding.Host.SetCommitStatusAsync(binding.Target, head, new CodeHostCommitStatus(status.Context, status.State, status.Description, link), ct);
            }
            catch (CodeHostException ex)
            {
                if (PolicyFor(run).ForRepo(run.Subject.Repo).Policy.StatusesRequired)
                    throw CodeHostRouter.ToHttp(ex);
                logger?.LogInformation("Review run {RunId}: the recorded {Context} status was not posted on promotion: {Reason}", id, status.Context, ex.Message);
            }
        }
    }

    // ---- GitHub #145: bulk publish of dry runs ----

    /// <summary>GitHub #145: the most dry runs one bulk publish posts; the rest are reported <c>skipped-limit</c>.</summary>
    public const int MaxBulkPublish = 100;

    /// <summary>GitHub #145: the most dry runs one bulk publish reads, newest first.</summary>
    public const int MaxBulkScan = 2000;

    /// <summary>
    /// GitHub #145 item 2: publishes every settled dry run that still has something to post (its recorded review, and with
    /// <c>approve</c> its recorded approval), newest dry run per PR only, filtered by repo, age (<c>maxAgeDays</c> since it
    /// started) and outcome (<c>clean</c>: no open findings, <c>findings</c>: some). A run is posted only when its PR is open,
    /// still at the recorded head, and has no open live run. Eval runs are never published. With <c>preview</c> nothing is
    /// posted and each run that would be is reported <c>would-publish</c>. One result per run: <c>would-publish</c>,
    /// <c>published</c>, <c>skipped-stale</c>, <c>skipped-closed</c>, <c>skipped-live</c>, <c>skipped-superseded</c>,
    /// <c>skipped-limit</c> or <c>failed</c> (with the reason).
    /// </summary>
    public async Task<ReviewDryRunBulkPublishDto> PublishDryRunsAsync(ReviewDryRunBulkPublishRequest request, CancellationToken ct)
    {
        var outcome = string.IsNullOrWhiteSpace(request.Outcome) ? "any" : request.Outcome.Trim().ToLowerInvariant();
        if (outcome is not ("any" or "clean" or "findings"))
            throw new ValidationException("outcome", "outcome is any, clean or findings.");
        if (request.MaxAgeDays is <= 0)
            throw new ValidationException("maxAgeDays", "maxAgeDays is a positive number of days.");

        var dryRuns = await work.ListClosedDryRunsAsync(Scope, request.Repo, ReviewEvals.TriggerPrefix, MaxBulkScan, ct);
        var ids = dryRuns.Select(r => r.Id).ToList();
        var openFindings = await work.CountOpenFindingsAsync(ids, OpenStatuses, ct);
        DateTime? since = request.MaxAgeDays is { } days ? Now().AddDays(-days) : null;

        var items = new List<ReviewDryRunPublishItemDto>();
        foreach (var pr in dryRuns.GroupBy(r => ((r.Subject.ProviderRepositoryKey ?? r.Subject.Repo).ToLowerInvariant(), r.Subject.PrNumber!.Value)))
        {
            // Newest first: only the PR's latest dry run is published; an older one with writes left is reported superseded.
            var latest = pr.First();
            foreach (var run in pr)
            {
                var (sha, pending) = Unposted(run, request.Approve);
                var findings = openFindings.GetValueOrDefault(run.Id);
                var kind = findings > 0 ? "findings" : "clean";
                if (pending.Count == 0 || (outcome != "any" && outcome != kind) || (since is { } from && run.StartedAt < from))
                    continue;
                var item = new ReviewDryRunPublishItemDto(run.Id, run.Subject.Repo, run.Subject.PrNumber!.Value, run.Subject.Title, sha, run.StartedAt,
                    kind, findings, pending, null, null, run.Subject.Url);
                items.Add(run == latest ? item : item with { Result = BulkSkippedSuperseded, Detail = $"dry run {latest.Id} is newer on this PR" });
            }
        }

        var report = new List<ReviewDryRunPublishItemDto>(items.Count);
        var attempted = 0;
        foreach (var item in items.OrderByDescending(i => i.StartedAt))
        {
            if (item.Result is not null)
            {
                report.Add(item);
                continue;
            }

            if (attempted++ >= MaxBulkPublish)
            {
                report.Add(item with { Result = BulkSkippedLimit, Detail = $"one call publishes at most {MaxBulkPublish} dry runs; call again" });
                continue;
            }

            report.Add(await PublishOneDryRunAsync(dryRuns.First(r => r.Id == item.RunId), item, request, ct));
        }

        int Count(string result) => report.Count(i => i.Result == result);
        return new ReviewDryRunBulkPublishDto(request.Preview, request.Approve, report, Count(BulkWouldPublish), Count(BulkPublished),
            Count(BulkSkippedStale), Count(BulkSkippedClosed), report.Count(i => i.Result is BulkSkippedLive or BulkSkippedSuperseded or BulkSkippedLimit),
            Count(BulkFailed), Count(BulkSkippedLimit) > 0);
    }

    public const string BulkWouldPublish = "would-publish";
    public const string BulkPublished = "published";
    public const string BulkSkippedStale = "skipped-stale";
    public const string BulkSkippedClosed = "skipped-closed";
    public const string BulkSkippedLive = "skipped-live";
    public const string BulkSkippedSuperseded = "skipped-superseded";
    public const string BulkSkippedLimit = "skipped-limit";
    public const string BulkFailed = "failed";

    /// <summary>What a dry run recorded and has not published: the head it is for, and one line per write left to post.</summary>
    private static (string? Sha, IReadOnlyList<string> Pending) Unposted(ReviewRun run, bool approve)
    {
        var writes = ReviewDryRunCodeHost.Read(run);
        var review = writes.LastOrDefault(w => w.Kind == "review" && w.Sha is { Length: > 0 }
            && (!ReviewPostGuard.IsEmpty(w.Body) || w.Comments is { Count: > 0 }));
        var sha = review?.Sha ?? writes.LastOrDefault(w => w.Kind == "approve" && w.Sha is { Length: > 0 })?.Sha;
        var pending = new List<string>();
        if (review is not null && !writes.Any(w => w.Kind == DryRunPublished && Same(w.Sha, sha)))
            pending.Add($"review with {review.Comments?.Count ?? 0} inline comments");
        if (approve && writes.Any(w => w.Kind == "approve" && Same(w.Sha, sha))
            && !writes.Any(w => w.Kind == DryRunPublishedApproval && Same(w.Sha, sha)))
            pending.Add("approval");
        return (sha, pending);
    }

    private async Task<ReviewDryRunPublishItemDto> PublishOneDryRunAsync(ReviewRun run, ReviewDryRunPublishItemDto item,
        ReviewDryRunBulkPublishRequest request, CancellationToken ct)
    {
        try
        {
            // A repo that went live has its own review on the PR: a dry run is not posted beside it.
            if (run.Subject.Host == ReviewHost.GitHub && run.Subject.ProviderRepositoryKey is { } key
                && await work.FindOpenRunAsync(key, item.PrNumber, ct) is { } live)
                return item with { Result = BulkSkippedLive, Detail = $"live run {live} is open on this PR" };

            var binding = router.Resolve(run.Subject);
            var pr = await ReadIntakeAsync(() => binding.Host.GetPullRequestAsync(binding.Target, ct));
            if (pr.State != CodeHostPullRequestState.Open)
                return item with { Result = BulkSkippedClosed, Detail = $"the PR is {pr.State}" };
            if (!Same(pr.HeadSha, item.HeadSha))
                return item with { Result = BulkSkippedStale, Detail = $"PR moved since this dry run (now at {ReviewIntake.Short(pr.HeadSha)})" };
            if (request.Preview)
                return item with { Result = BulkWouldPublish };

            var (review, approval) = await PublishRecordedAsync(run.Id, request.Approve, strict: false, requireOpen: true, ct);
            await PublishAsync(run.Id, ct);
            var posted = new[] { review ? "review" : null, approval ? "approval" : null }.OfType<string>().ToList();
            return item with { Result = BulkPublished, Detail = posted.Count == 0 ? "already published by another call" : "posted " + string.Join(" and ", posted) };
        }
        catch (HttpException ex) when (ex.Code == "review_dry_run_stale")
        {
            return item with { Result = BulkSkippedStale, Detail = ex.Message };
        }
        catch (HttpException ex) when (ex.Code == "review_dry_run_pr_closed")
        {
            return item with { Result = BulkSkippedClosed, Detail = ex.Message };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Bulk publish: dry run {RunId} was not published", run.Id);
            return item with { Result = BulkFailed, Detail = ex.Message };
        }
        finally
        {
            unit.Discard();
        }
    }

    /// <summary>A code host write's failure as the API's answer (503 with the host's reason), not a 500.</summary>
    private static async Task<T> WriteCodeHostAsync<T>(Func<Task<T>> write)
    {
        try
        {
            return await write();
        }
        catch (CodeHostException ex)
        {
            throw CodeHostRouter.ToHttp(ex);
        }
    }

    /// <summary>
    /// GitHub #66: closes out the PR's review conversations, on any run including a Merged or Closed one: syncs the threads
    /// (#64), checks each open finding against the PR's current head (#65's rule), replies "still present" on Antiphon's
    /// threads whose line is still there (once per head), and lets finding sync post the Fixed verdicts and resolve those
    /// threads. Records a <see cref="ReconcileNode"/> node, and with <paramref name="comment"/> posts its summary on the PR.
    /// Other reviewers' threads are listed, not answered: their verdict needs a model.
    /// </summary>
    public async Task<ReviewFinishReport> ReconcileAsync(Guid id, bool comment, CancellationToken ct)
    {
        using var attribution = CodeHostCallContext.Refresh(id);
        var run = await store.FindRunAsync(Scope, id, ReviewRunGraph.Walk, tracked: true, ct)
            ?? throw reads.RunNotFound(id);
        if (run.Subject.PrNumber is null || run.DryRun)
            throw new ConflictException("Only a live pull request review can be reconciled.", "review_reconcile_not_applicable");

        var binding = router.Resolve(run.Subject);
        var pr = await ReadIntakeAsync(() => binding.Host.GetPullRequestAsync(binding.Target, ct));
        binding = router.AuditWrites(binding, run.Id, pr.HeadSha);
        var now = Now();
        await SyncThreadsAsync(run, now, ct);
        var reviewed = run.Iterations.MaxBy(i => i.Iteration)?.HeadSha ?? run.Subject.HeadSha;
        var report = await FinishCheckAsync(run, reviewed, pr.HeadSha, "Reconciled", now, ct, ReconcileNode, replyStillPresent: true, threadVerdicts: true,
            livePullRequest: pr.State == CodeHostPullRequestState.Open, baseSha: pr.State == CodeHostPullRequestState.Open ? pr.BaseSha : null);
        run.UpdatedAt = now;
        // CARD-2220: an overlapping reconcile or finish that saved first has already queued these replies.
        await SaveClaimedAsync(run.Id, report.FixCheck, requireUnfinished: false, ct);

        if (comment && binding.Host.Capabilities.CanPostConversation)
        {
            try
            {
                await binding.Host.PostConversationCommentAsync(binding.Target, "**Antiphon review reconciled**\n\n" + report.Summary(), ct);
            }
            catch (CodeHostException)
            {
                // Best effort: the run keeps the report.
            }
        }

        await PublishAsync(id, ct);
        return report;
    }

    /// <summary>
    /// GitHub #328: saves a change that takes a parked or finished-for-now run into a new walk (a wait completed, a new iteration) only while
    /// the run is as the caller read it: under its write lock its status is still <paramref name="readStatus"/> and no iteration after
    /// <paramref name="iteration"/> started. Otherwise another writer (a recheck, a push, a decision) took the run first and a walk may be
    /// under way: nothing is saved and the tracked changes are dropped. A caller's open transaction (a poller command's claim) is joined,
    /// so the lock is held until it commits.
    /// </summary>
    private async Task<bool> SaveParkedClaimAsync(Guid runId, ReviewRunStatus readStatus, int iteration, CancellationToken ct)
    {
        await using var transaction = await unit.BeginAsync(ct);
        await work.LockRunWriteAsync(runId, ct);
        if (await work.RunStatusAsync(runId, ct) != readStatus || await work.NewerIterationAsync(runId, iteration, ct))
        {
            unit.Discard();
            return false;
        }

        await unit.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    /// <summary>GitHub #328: a round request that lost its run to another writer between its read and its save.</summary>
    private static ConflictException RoundTakenMeanwhile(Guid runId) =>
        new($"Review run {runId} started a round while this request was read (a push or another request took it first); ask again once it "
            + "waits for fixes or a merge.", "review_run_busy");

    /// <summary>
    /// CARD-2220: saves a finish or a reconcile under the run's write lock (<see cref="IReviewServiceStore.LockRunWriteAsync"/>), so two
    /// that overlap commit one after the other. With <paramref name="requireUnfinished"/>, a run another caller has already
    /// merged or closed saves nothing and false is returned. A bot reply that one committed since this one read the findings is
    /// not queued again (<see cref="DropRepeatedBotEventsAsync"/>).
    /// </summary>
    private async Task<bool> SaveClaimedAsync(Guid runId, FixVerifyReport? check, bool requireUnfinished, CancellationToken ct)
    {
        await using var transaction = await unit.BeginAsync(ct, joinExisting: false);
        await work.LockRunWriteAsync(runId, ct);
        if (requireUnfinished)
        {
            var status = await work.RunStatusAsync(runId, ct);
            if (ReviewRunActivityRule.IsTerminal(status))
            {
                unit.Discard();
                return false;
            }
        }

        await DropRepeatedBotEventsAsync(ct, check);
        await unit.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// CARD-2220: under the run's write lock, the bot events about to be added are checked against what is saved now: one whose
    /// finding already has a bot event with the same repeat key (<see cref="ReviewThreadVerdicts.RepeatKey"/>), or a bot Fixed on a
    /// finding no longer open, is dropped, since finding sync would post it to the thread a second time.
    /// </summary>
    private async Task DropRepeatedBotEventsAsync(CancellationToken ct, FixVerifyReport? check = null)
    {
        var added = work.AddedBotEvents(ReviewWalk.BotLogin);
        if (added.Count == 0)
            return;
        var ids = added.Select(e => e.FindingId).Distinct().ToList();
        var savedEvents = await work.SavedFindingEventsAsync(ids, ct);
        var saved = savedEvents.Where(e => e.ActorLogin == ReviewWalk.BotLogin)
            .Select(e => (e.FindingId, Key: ReviewThreadVerdicts.RepeatKey(e.Text))).ToHashSet();
        var statuses = await work.FindingStatusesAsync(ids, ct);
        // GitHub #146: a person's unconfirmed Fixed, as saved, is not closed: the bot Fixed that confirms it must reach the thread.
        var claimed = statuses.Where(f => f.Status == ReviewFindingStatus.Fixed && ReviewRoundsPolicy.IsClaimedFixed(new ReviewFinding
            {
                Status = f.Status,
                Events = savedEvents.Where(e => e.FindingId == f.Id)
                    .Select(e => new ReviewFindingEvent { ActorLogin = e.ActorLogin, Action = e.Action, Text = e.Text, CreatedAt = e.CreatedAt }).ToList(),
            })).Select(f => f.Id).ToHashSet();
        var closed = statuses.Where(f => !ReviewRoundsPolicy.OpenStatuses.Contains(f.Status) && !claimed.Contains(f.Id)
            && !(check?.SettledClaims?.TryGetValue(f.Id, out var prior) == true && prior == f.Status)).Select(f => f.Id).ToHashSet();
        foreach (var evt in added.Where(e => saved.Contains((e.FindingId, ReviewThreadVerdicts.RepeatKey(e.Text)))
                     || e.Action == ReviewFindingAction.Fixed && closed.Contains(e.FindingId)))
        {
            work.DetachFindingEvent(evt);
        }
    }

    /// <summary>GitHub #65: the finish report as a PR comment (Review:Policy:FinishComment). Best effort.</summary>
    private async Task FinishCommentAsync(ReviewRun run, ReviewFinishReport report, CancellationToken ct)
    {
        try
        {
            var binding = router.AuditWrites(router.Resolve(run.Subject), run.Id, run.Subject.HeadSha);
            if (binding.Host.Capabilities.CanPostConversation)
                await binding.Host.PostConversationCommentAsync(binding.Target, "**Antiphon review finished**\n\n" + report.Summary(), ct);
        }
        catch (CodeHostException)
        {
            // The run keeps the report on its finish node.
        }
    }

    /// <summary>
    /// GitHub #65: asks <c>still_present</c> of the findings the anchor rule kept open, on the diff from the last reviewed head
    /// to the final one. A confident no (p below 0.5) fixes the finding with a bot Fixed event; a refusal or failure keeps it.
    /// </summary>
    private async Task<ReviewFinishReport> FinishModelCheckAsync(ReviewFinishReport report, List<ReviewFinding> findings, CodeHostBinding binding,
        ReviewPolicySettings repoPolicy, DateTime now, CancellationToken ct)
    {
        var keys = report.Verdicts.Where(v => v.Verdict == "still-present").Select(v => v.Key).ToHashSet(StringComparer.Ordinal);
        var asked = findings.Where(f => keys.Contains(f.Key) && f.Anchor.Trim().Length > 0).ToList();
        if (asked.Count == 0)
            return report;
        string? diff;
        try
        {
            diff = await binding.Host.GetDiffAsync(binding.Target, new CodeHostRange(report.ReviewedHead, report.FinalHead), ct);
        }
        catch (CodeHostException)
        {
            return report;
        }

        var questions = asked.Select(f => DecisionQuestion.Noul(ReviewIntakeSteps.StillPresentName(f.Key),
            $"Is finding {f.Key} ({f.Title}, at {f.FilePath}: `{f.Anchor.Trim()}`) still present after the change below?")).ToList();
        Decisions.DecisionChainResult decided;
        try
        {
            decided = await decisions!.DecideAsync(repoPolicy.ThreadVerdictChain,
                new DecisionRequest(ReviewIntakeSteps.StillPresentState(asked, diff, repoPolicy.DiffWindowChars), questions), ct);
        }
        catch (Decisions.DecisionChainException)
        {
            return report;
        }

        var verdicts = report.Verdicts.ToList();
        foreach (var finding in asked)
        {
            if (!decided.Answers.TryGetValue(ReviewIntakeSteps.StillPresentName(finding.Key), out var answer) || answer.Refused)
                continue;
            var p = ReviewIntakeSteps.YesProbability(answer);
            if (p >= ReviewIntakeSteps.StillPresentThreshold)
                continue;
            finding.Status = ReviewFindingStatus.Fixed;
            finding.UpdatedAt = now;
            work.AddFindingEvent(new ReviewFindingEvent
            {
                Id = Guid.NewGuid(),
                FindingId = finding.Id,
                Action = ReviewFindingAction.Fixed,
                ActorLogin = ReviewWalk.BotLogin,
                Text = $"Fixed in {ReviewIntake.Short(report.FinalHead)}: no longer present after the change (still_present p={p:0.00}).",
                SyncState = finding.ExternalCommentId is null ? ReviewSyncState.NotApplicable : ReviewSyncState.Pending,
                CreatedAt = now,
            });
            var at = verdicts.FindIndex(v => v.Key == finding.Key);
            verdicts[at] = new ReviewFinishVerdict(finding.Key, "fixed", $"model: no longer present (p={p:0.00})");
        }

        return report with { Verdicts = verdicts };
    }

    /// <summary>
    /// GitHub #115: the fix check (<see cref="ReviewFixVerifier"/>) for reconcile and the finish check, when it is on, a decision
    /// chain is registered and the head moved since the last review. Null when it did not run or the code host failed.
    /// </summary>
    private async Task<FixVerifyResult?> FixCheckAsync(ReviewRun run, string reviewedHead, string finalHead, string? baseSha, List<ReviewFinding> findings,
        CodeHostBinding? binding, Func<string, Task<string?>> readAtHead, DateTime now, CancellationToken ct, WorkflowDefinition? manual = null,
        string? steer = null)
    {
        var settings = PolicyFor(run).ForRepo(run.Subject.Repo).Policy.FixVerify;
        var extension = extensions is null || string.IsNullOrWhiteSpace(settings.Extension) ? null : settings.Extension;
        if (!settings.Enabled || (decisions is null && extension is null) || binding is null || manual is null && Same(reviewedHead, finalHead))
            return null;
        var last = run.Iterations.Where(i => i.HeadSha != null).MaxBy(i => i.Iteration);
        var scope = new FixVerifyScope(baseSha ?? last?.BaseSha ?? run.Subject.BaseSha, last?.BaseSha, finalHead, reviewedHead,
            f => ReviewFixVerifySteps.RaisedAt(run.Iterations, f, int.MaxValue))
        {
            IsAuthor = login => ReviewDisputes.IsAuthor(run, login),
            OnDemand = manual is not null,
        };
        if (manual is not null && !settings.TrustAuthorFixed && findings.Any(ReviewRoundsPolicy.IsClaimedFixed))
        {
            try
            {
                var files = await binding.Host.ListChangedFilesAsync(binding.Target, new CodeHostRange(scope.BaseSha, scope.Head), ct);
                scope = scope with { DiffPaths = FixVerifyScope.PathsOf(files) };
            }
            catch (CodeHostException)
            {
                // Like the workflow step, skip the out-of-diff shortcut if the list is unavailable.
            }
        }
        try
        {
            var cache = new ReviewExtensionCallCache();
            var context = new ReviewExtensionContext(run.GitHubRepositoryKey, run.GitHubPrNumber, scope.BaseSha, scope.Head, run.Round);
            var verifier = new ReviewFixVerifier(decisions, settings, () => now)
            {
                BlobRoot = ReviewProxyAnchor.BlobRoot(run.Subject.Url),
                Steer = steer,
                CallExtension = extension is null ? null
                    : (finding, evidence, token) => ReviewExtensionSteps.CallAsync(extensions!, cache, context, extension,
                        ReviewFixVerifier.ExtensionArguments(finding, evidence), token),
                ReadDescription = async token => (await binding.Host.GetPullRequestAsync(binding.Target, token))?.Description,
            };
            var chain = manual is null ? null : ReviewRunOverrides.Read(run.RunOverrides)?.DecisionChain is { Length: > 0 } runChain
                ? runChain : manual.Nodes.FirstOrDefault(n => n.Run == ReviewFixVerifySteps.Step)?.StringParam("chain");
            return await verifier.VerifyAsync(binding.Host, binding.Target, scope, findings, readAtHead, (_, e) => work.AddFindingEvent(e), chain, ct);
        }
        catch (CodeHostException) when (manual is null)
        {
            // The anchor rule still runs.
            return null;
        }
    }

    private static string FixDetail(FixVerdict verdict) =>
        $"fix check: {verdict.Verdict}"
        + (verdict.Commit is { } commit ? $" in {ReviewIntake.Short(commit)}" : "")
        + (verdict.Citation is { } at ? $" at {at}" : "")
        + (verdict.Confidence is { } p ? $" (p={p:0.00})" : "")
        + (verdict.Note is { } note ? $"; {note}" : "");

    /// <summary>
    /// GitHub #65: before a run ends on merge or close, its open findings are checked against the final head
    /// (<see cref="ReviewFinishCheck"/>) and a <see cref="FinishReportNode"/> node records the verdicts and what is left open.
    /// The check reads files through the code host; without file reads every open finding is reported as still open.
    /// </summary>
    private async Task<ReviewFinishReport> FinishCheckAsync(ReviewRun run, string reviewedHead, string finalHead, string outcome, DateTime now,
        CancellationToken ct, string nodeId = FinishReportNode, bool replyStillPresent = false, bool threadVerdicts = false, bool livePullRequest = false,
        string? baseSha = null)
    {
        var findings = await work.FindingsWithEventsTrackedAsync(run.Id, ct);
        var disputed = nodeId == ReconcileNode ? ReviewDisputes.DisputedInputs(findings) : null;
        CodeHostBinding? binding = null;
        try
        {
            binding = router.Resolve(run.Subject);
        }
        catch (CodeHostException)
        {
        }

        async Task<string?> ReadAsync(string path)
        {
            if (binding is null || !binding.Host.Capabilities.CanReadFiles)
                throw new CodeHostException(CodeHostFailureKind.Unsupported, "no file reads");
            return await binding.Host.ReadFileAsync(binding.Target, finalHead, path, ct);
        }

        // GitHub #115: the fix check first, on the author's own change since each open finding was raised; the anchor rule below is
        // the backup for what it could not judge (no model answer, or a confidence under the threshold).
        var fixReport = (await FixCheckAsync(run, reviewedHead, finalHead, baseSha, findings, binding, ReadAsync, now, ct))?.Report;
        var judged = (fixReport?.Verdicts ?? []).Where(v => v.Verdict is FixVerifyVerdicts.NotFixed or FixVerifyVerdicts.Partly or FixVerifyVerdicts.Exempted)
            .ToDictionary(v => v.Key, StringComparer.Ordinal);

        // GitHub #384: the last verdict stands when nothing new was judged, so the anchor rule cannot turn a partial fix into a fixed one.
        var heldOpen = findings.Count == 0 ? new HashSet<string>()
            : ReviewFixConfirmation.HeldOpen(await FixCheckNodesAsync(run.Id, await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct), ct), fixReport);

        ReviewFinishReport report;
        try
        {
            report = await ReviewFinishCheck.CheckAsync(outcome, reviewedHead, finalHead, findings.Where(f => !judged.ContainsKey(f.Key)).ToList(), ReadAsync, now,
                e => work.AddFindingEvent(e), replyStillPresent, livePullRequest,
                trustAuthor: PolicyFor(run).ForRepo(run.Subject.Repo).Policy.FixVerify.TrustAuthorFixed, heldOpen: heldOpen);
        }
        catch (CodeHostException ex)
        {
            var open = findings.Where(f => ReviewRoundsPolicy.OpenStatuses.Contains(f.Status)).ToList();
            report = new ReviewFinishReport(outcome, reviewedHead, finalHead, !string.Equals(reviewedHead, finalHead, StringComparison.OrdinalIgnoreCase),
                open.Where(f => !f.Flags.Contains(ReviewThreadSync.ExternalFlag)).Select(f => new ReviewFinishVerdict(f.Key, "still-present",
                    $"{f.FilePath}:{f.LineStart} (not checked: {ex.Message})")).ToList(),
                open.Count(f => f.Flags.Contains(ReviewThreadSync.ExternalFlag)));
        }

        if (fixReport is not null)
        {
            var decided = fixReport.Verdicts.Where(v => v.RetainedStatus is null &&
                    (v.Verdict is FixVerifyVerdicts.Fixed or FixVerifyVerdicts.Outdated || judged.ContainsKey(v.Key)))
                .Select(v => new ReviewFinishVerdict(v.Key, v.Verdict switch
                {
                    FixVerifyVerdicts.Fixed => "fixed",
                    FixVerifyVerdicts.Outdated => "outdated",
                    _ => "still-present",
                }, FixDetail(v))).ToList();
            report = report with
            {
                Verdicts = decided.Concat(report.Verdicts.Where(r => decided.All(d => d.Key != r.Key))).ToList(),
                FixCheck = fixReport,
            };
        }

        // GitHub #66: a verdict on each open thread another reviewer opened.
        if (threadVerdicts)
        {
            // CARD-2154 (D-4): the approvals are read only when the approval rule needs them.
            var verdicts = await ReviewThreadVerdicts.ApplyAsync(findings, finalHead, PolicyFor(run).ForRepo(run.Subject.Repo).Policy, decisions, ReadAsync,
                now, e => work.AddFindingEvent(e), ct, binding is { } bound ? token => bound.Host.ListApprovalsAsync(bound.Target, token) : null);
            report = report with { Verdicts = report.Verdicts.Concat(verdicts).ToList() };
        }

        // GitHub #65: a model still_present check of what the anchor rule kept open, on the change since the last review; findings
        // the fix check judged (GitHub #115) are not asked again.
        var repoPolicy = PolicyFor(run).ForRepo(run.Subject.Repo).Policy;
        if (repoPolicy.FinishModelCheck && report.HeadMoved && decisions is not null && binding is not null)
            report = await FinishModelCheckAsync(report, findings.Where(f => !judged.ContainsKey(f.Key) && !f.PartlyFixed && !heldOpen.Contains(f.Key)).ToList(), binding,
                repoPolicy, now, ct);

        if (disputed is not null)
            await ReviewDisputes.ReconcileCheckedAsync(run, disputed, () => work, ct);

        var sequence = run.Nodes.Count == 0 ? 0 : run.Nodes.Max(n => n.Sequence);
        work.AddNodeExecution(new ReviewNodeExecution
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            NodeId = nodeId,
            Iteration = 0,
            Sequence = sequence + 1,
            Kind = ReviewNodeKind.Code,
            Status = ReviewNodeStatus.Succeeded,
            Outcome = outcome.ToLowerInvariant(),
            StartedAt = now,
            CompletedAt = now,
            Summary = report.Summary(),
            OutputJson = JsonSerializer.Serialize(report),
        });
        return report;
    }

    /// <summary>
    /// GitHub #335: the reactions on Antiphon's own inline finding comments. The thread listing carries each opening comment's reaction count;
    /// a finding whose count differs from its last read reads the comment's reactions (at most <see cref="ReviewReactionSettings.MaxReadsPerSync"/>
    /// per sync), keeps them on the finding and writes a learn signal for each counted reaction seen for the first time. The sync points
    /// are those of the thread sync: every refresh (a push's round, Sync from code host, a merge or close) and polls.
    /// </summary>
    private async Task SyncReactionsAsync(ReviewRun run, List<ReviewFinding> findings, IReadOnlyList<CodeHostReviewThread> threads, CodeHostBinding binding,
        string? postingLogin, ReviewReactionSettings settings, DateTime now, CancellationToken ct)
    {
        if (!settings.Enabled || settings.MaxReadsPerSync <= 0)
            return;
        var counts = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var thread in threads.Where(t => t.Comments.Count > 0))
            counts.TryAdd(thread.Comments[0].CommentId, thread.Comments[0].Reactions);
        var reads = 0;
        foreach (var finding in findings.Where(f => f.ExternalCommentId is not null
                     && !f.Flags.Contains(ReviewThreadSync.ExternalFlag, StringComparer.OrdinalIgnoreCase)))
        {
            if (!counts.TryGetValue(finding.ExternalCommentId!, out var count) || !ReviewReactions.Due(finding.ReactionsJson, count))
                continue;
            if (reads++ >= settings.MaxReadsPerSync)
                break;
            IReadOnlyList<CodeHostReaction> read;
            try
            {
                read = await binding.Host.ListReviewCommentReactionsAsync(binding.Target, finding.ExternalCommentId!, ct);
            }
            catch (CodeHostException ex)
            {
                logger?.LogInformation("Review run {RunId}: the reactions on {Finding} were not read: {Reason}", run.Id, finding.Key, ex.Message);
                continue;
            }

            var (reactions, added, removed) = ReviewReactions.ApplyAll(finding.ReactionsJson, read, postingLogin, settings, now);
            finding.ReactionsJson = ReviewReactions.Write(reactions);
            // The PR author as intake stored it (CARD-2574 reads the pull request only when a reply needs it; a reaction does not).
            foreach (var signal in ReviewReactions.Signals(run, finding, reactions, added, removed, login => ReviewDisputes.IsAuthor(run, login),
                         settings, now))
                work.AddLearnSignal(signal);
        }
    }

    /// <summary>GitHub #64: a thread sync on its own, for a polling pass that finds nothing else to refresh; saves only on change.</summary>
    internal async Task<ReviewThreadSyncResult?> SyncRunThreadsAsync(Guid id, CancellationToken ct)
    {
        var run = await store.FindRunAsync(Scope, id, ReviewRunGraph.Subject, tracked: true, ct)
            ?? throw reads.RunNotFound(id);
        var result = await SyncThreadsAsync(run, Now(), ct);
        if (work.HasChanges)
        {
            run.UpdatedAt = Now();
            await unit.SaveAsync(ct);
            await PublishAsync(id, ct);
        }
        return result;
    }

    /// <summary>
    /// GitHub #64: reads every review thread on the PR and applies it to the run's findings (<see cref="ReviewThreadSync"/>).
    /// CARD-2412: a PR comment or submitted review body that names a finding is recorded too. An empty thread list or a failed
    /// thread read still ingests those replies after a successful posting-login read. A posting-login failure records nothing.
    /// CARD-2574: only runs with their own findings need the two listings. If either fails, keep the thread events already added.
    /// </summary>
    internal async Task<ReviewThreadSyncResult?> SyncThreadsAsync(ReviewRun run, DateTime now, CancellationToken ct)
    {
        using var attribution = CodeHostCallContext.ThreadSync(run.Id);
        if (run.Subject.PrNumber is null || run.DryRun)
            return null;
        // CARD-2219: a queued or running run is mid-walk (the poller skips it too): its publish step numbers and saves findings
        // for threads it has just posted, so a sync now would import them, or take their keys, before the walk saves.
        if (run.Status is ReviewRunStatus.Queued or ReviewRunStatus.Running)
            return null;
        CodeHostBinding binding;
        try
        {
            binding = router.Resolve(run.Subject);
        }
        catch (CodeHostException)
        {
            return null;
        }

        IReadOnlyList<CodeHostReviewThread> threads;
        var threadsListed = true;
        try
        {
            threads = await binding.Host.ListReviewThreadsAsync(binding.Target, ct);
        }
        catch (CodeHostException)
        {
            // A failed thread read is not an empty list: skip thread apply and still ingest conversation replies.
            threads = [];
            threadsListed = false;
        }

        string? postingLogin;
        try
        {
            postingLogin = await binding.Host.GetPostingLoginAsync(binding.Target, ct);
        }
        catch (CodeHostException)
        {
            // Without knowing which threads are Antiphon's, an unmapped one could be imported as another reviewer's.
            return null;
        }

        var findings = await work.FindingsWithEventsTrackedAsync(run.Id, ct);
        var repoPolicy = PolicyFor(run).ForRepo(run.Subject.Repo).Policy;
        var scope = new ReviewDisputeScope(binding, run.Subject);
        ReviewThreadSyncResult? threadResult = null;
        var commits = new ReviewPullRequestCommits(binding.Host, binding.Target, token => work.IterationsAsync(run.Id, token));
        if (threadsListed)
        {
            // GitHub #190: the new replies on Antiphon's own threads are classified first (the fast path, else one batched decision
            // call, else the regexes), then recorded with their classification and a learn signal each.
            var resolved = new List<ReviewFinding>();
            var intents = repoPolicy.ReplyIntent ?? new();
            // GitHub #385: the classifier is told who wrote each reply, and only the author's side can claim a fix.
            var pending = ReviewThreadSync.PendingReplies(findings, threads, resolved)
                .Select(p => p with { Role = ReviewReplyClaims.RoleOf(p.Comment.AuthorLogin, intents, login => ReviewDisputes.IsAuthor(run, login)) }).ToList();
            var classified = await ReviewReplyClaims.SettleAsync(pending,
                await ReviewReplyIntents.ClassifyAsync(pending, intents, decisions, completions, ct, commits: commits), intents, commits, ct);
            var outside = new HashSet<Guid>();
            foreach (var finding in resolved)
                if (await scope.InDiffAsync(finding, ct) is false)
                    outside.Add(finding.Id);
            threadResult = ReviewThreadSync.Apply(run, findings, threads, now, f => work.AddFinding(f), e => work.AddFindingEvent(e), postingLogin,
                repoPolicy.FixVerify.TrustAuthorFixed, classified, s => work.AddLearnSignal(s), repoPolicy.Disputes, repoPolicy, outside);
        }

        // GitHub #335: people's reactions on Antiphon's finding comments, read only where a comment's count changed.
        if (threadsListed)
            await SyncReactionsAsync(run, findings, threads, binding, postingLogin, repoPolicy.Reactions ?? new(), now, ct);

        await SyncConversationRepliesAsync(run, findings, binding, postingLogin, repoPolicy, commits, now, ct);

        // GitHub #228: the disputes this sync recorded (and any left unsettled) are settled now: conceded, held or escalated.
        await SettleDisputesAsync(run, findings, repoPolicy, scope, now, ct);

        return threadResult ?? new ReviewThreadSyncResult(threadsListed ? threads.Count : 0, 0, 0, 0);
    }

    private async Task SyncConversationRepliesAsync(ReviewRun run, List<ReviewFinding> findings, CodeHostBinding binding,
        string? postingLogin, ReviewPolicySettings repoPolicy, ReviewPullRequestCommits commits, DateTime now, CancellationToken ct)
    {
        // CARD-2574: a reply cannot bind to an imported thread or predate the finding it answers.
        var first = findings.Where(ReviewConversationReplies.CanReceiveReply).MinBy(f => f.CreatedAt);
        if (first is null)
            return;

        try
        {
            // GitHub's since is exclusive on update time, but creation at the finding's second is eligible.
            // Overlap one second here. Binding still checks creation time against each finding.
            var since = first.CreatedAt.Ticks >= TimeSpan.TicksPerSecond ? first.CreatedAt.AddSeconds(-1) : DateTime.MinValue;
            var comments = (await binding.Host.ListPrConversationCommentsAsync(binding.Target, since, ct))
                .Where(c => c.PrNumber == run.Subject.PrNumber).ToList();
            var reviews = await binding.Host.ListSubmittedReviewsAsync(binding.Target, ct);
            CodeHostPullRequest? pr = null;
            if (ReviewConversationReplies.NeedsPullRequestAuthor(comments, reviews, postingLogin, repoPolicy.Disputes))
            {
                try
                {
                    // GitHub #324: the author is proof, so it is read from the host after both listings, never from an earlier read
                    // of this refresh.
                    using (CodeHostCallContext.LiveReads())
                        pr = await binding.Host.GetPullRequestAsync(binding.Target, ct);
                }
                catch (CodeHostException)
                {
                    // Only the association can establish trust when the live author is unknown.
                }
            }

            await ReviewConversationReplies.ApplyAsync(run, findings, comments, reviews, postingLogin,
                pr?.AuthorLogin, pr is not null, repoPolicy.ReplyIntent ?? new(), decisions, completions, now, evt =>
                {
                    work.AddFindingEvent(evt);
                    var finding = findings.FirstOrDefault(f => f.Id == evt.FindingId);
                    if (finding is not null && !finding.Events.Contains(evt))
                        finding.Events.Add(evt);
                }, s => work.AddLearnSignal(s), ct, repoPolicy.Disputes, commits);
        }
        catch (CodeHostException)
        {
            // A comment or review listing that fails leaves thread events already added and records no conversation reply.
        }
    }

    /// <summary>
    /// GitHub #228: settles the run's pending disputes (<see cref="ReviewDisputes.SettleAsync"/>): the adjudicator concedes, holds or
    /// escalates each to the run's open DisputedFindings gate (opened on the first escalation). Not on a finished run. The caller saves.
    /// </summary>
    private async Task SettleDisputesAsync(ReviewRun run, List<ReviewFinding> findings, ReviewPolicySettings repoPolicy,
        ReviewDisputeScope scope, DateTime now, CancellationToken ct)
    {
        if (run.Status is ReviewRunStatus.Closed or ReviewRunStatus.Merged
            || !findings.Any(f => f.Events.Any(e => e.Action == ReviewFindingAction.Dispute)))
            return;
        var gate = await work.OpenDisputedFindingsGateTrackedAsync(run.Id, ct);
        var settled = await ReviewDisputes.SettleAsync(run, findings, repoPolicy.Disputes, decisions, now, gate, g => { work.Add(g); gate = g; },
            e => work.AddFindingEvent(e), s => work.AddLearnSignal(s), ReviewRunUrl.Create(settings.Value.PublicBaseUrl, run.Id), ct,
            repoPolicy.EffectiveBypassCategories, scope.InDiffAsync,
            async token => (await ReadPublishAsync(run.Id, run.WorkflowRevisionId, null, null, token)).Verification);
        foreach (var outcome in settled)
            logger?.LogInformation("Review run {RunId}: dispute on {Key} {Outcome} ({Detail})", run.Id, outcome.Key, outcome.Outcome, outcome.Detail);

        // GitHub #336: a listed finding settled another way (a command, the review page, a resolved thread, the fix check) is marked
        // settled on the gate, and a gate with nothing left to decide closes as superseded.
        if (gate is { Status: not ReviewQueueItemStatus.Done } open)
            ReviewDisputes.Reconcile(open, findings, now);
    }

    /// <summary>
    /// GitHub #336: after a response moved a disputed finding (the review page, an ask, a PR command), the run's open disputed findings
    /// gate is brought up to date at once (<see cref="ReviewDisputes.Reconcile"/>), not at the next sync. The caller saves.
    /// </summary>
    private async Task ReconcileDisputedGateAsync(Guid runId, CancellationToken ct)
    {
        if (await work.OpenDisputedFindingsGateTrackedAsync(runId, ct) is not { } gate)
            return;
        var findings = await work.FindingsWithEventsByKeysTrackedAsync(runId, ReviewDisputes.GateFindingKeys(gate), ct);
        if (ReviewDisputes.Reconcile(gate, findings, Now()) && gate.Status == ReviewQueueItemStatus.Done)
            logger?.LogInformation("Review run {RunId}: disputed findings gate {GateId} superseded: every finding on it was settled", runId, gate.Id);
    }

    internal const string BehindDescription = "New commits since the review; comment /antiphon recheck";

    /// <summary>Commit-status text while an open bot-round-limit human-review gate stays open across a push (CARD-2410).</summary>
    internal const string BotRoundLimitHoldDescription =
        "Human review is still required; a push does not close this gate";

    /// <summary>
    /// CARD-2479: commit-status text while a decided round for the new head has not started yet: <paramref name="startsIn"/> is
    /// the debounce left, or null once the round is under way. Short enough for a GitHub status (140 characters).
    /// </summary>
    /// <summary>
    /// The pending status of a head whose round starts by itself. GitHub #308: with the run's due time, the time it starts ("starts at
    /// 15:20 UTC (in 3h 12m)"; another day adds the date).
    /// </summary>
    internal static string RoundComingDescription(TimeSpan? startsIn, DateTime? dueAt = null, DateTime? now = null) => (startsIn, dueAt) switch
    {
        (null, _) => "New commits; the next review round is starting",
        ({ TotalSeconds: <= 60 }, _) => "New commits; the next review round starts in under a minute",
        ({ } left, { } due) => $"New commits; the next review round starts at {ReviewPendingRounds.At(due, now ?? due - left)} (in {ReviewPendingRounds.Remaining(left)})",
        ({ } left, null) => $"New commits; the next review round starts in about {(int)Math.Ceiling(left.TotalMinutes)} minutes",
    };

    /// <summary>CARD-2479: the pending status for a head whose round starts by itself. No PR comment: nobody needs to act.</summary>
    private async Task AnnounceRoundComingAsync(ReviewRun run, string head, TimeSpan? startsIn, CancellationToken ct)
    {
        var binding = router.AuditWrites(router.Resolve(run.Subject), run.Id, head);
        if (!binding.Host.Capabilities.SupportsCommitStatuses)
            return;
        try
        {
            var link = ReviewRunUrl.Create(settings.Value.PublicBaseUrl, run.Id);
            await binding.Host.SetCommitStatusAsync(binding.Target, head,
                new CodeHostCommitStatus(ReviewWalk.ApprovalStatusContext, CodeHostStatusState.Pending, RoundComingDescription(startsIn,
                    string.Equals(run.PendingRoundHead, head, StringComparison.OrdinalIgnoreCase) ? run.PendingRoundDueAt : null, Now()), link), ct);
        }
        catch (CodeHostException ex)
        {
            logger?.LogWarning(ex, "Could not set round-coming status for review run {RunId}", run.Id);
        }
    }

    /// <summary>
    /// GitHub #277: a round the service starts for the new commits (a push round, a recheck, a manual round) edits the "behind" notice
    /// the run posted while it waited to name that round. The caller cleared <see cref="ReviewRun.BehindNoticeCommentId"/> in its save.
    /// A round the executor starts after a wait does this in its intake (ReviewIntakeSteps). A failed edit is logged and not retried.
    /// </summary>
    private async Task EditBehindNoticeAsync(ReviewRun run, string? notice, CancellationToken ct)
    {
        if (notice is null)
            return;
        var binding = router.AuditWrites(router.Resolve(run.Subject), run.Id, run.Subject.HeadSha);
        await EditBehindNoticeAsync(binding, run.Id, notice, ReviewBehindNotice.CaughtUp(run.Round, run.Subject.HeadSha), ct);
    }

    private async Task EditBehindNoticeAsync(CodeHostBinding binding, Guid runId, string notice, string body, CancellationToken ct)
    {
        try
        {
            if (!await binding.Host.EditConversationCommentAsync(binding.Target, notice, body, ct))
                logger?.LogInformation("The code host cannot edit the behind notice {CommentId} of review run {RunId}", notice, runId);
        }
        catch (CodeHostException ex)
        {
            logger?.LogWarning(ex, "Could not edit the behind notice {CommentId} of review run {RunId}", notice, runId);
        }
    }

    /// <summary>Post once on falling behind. Subsequent pushes update the count, head and refusal on that same notice.</summary>
    private async Task AnnounceBehindAsync(ReviewRun run, ReviewGate? gate, string head, bool comment, string? refusal, CancellationToken ct)
    {
        var advice = gate is null ? null : ReviewBehindNotice.GateAdvice(OffersAnotherRound(gate,
            await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct)));
        var binding = router.AuditWrites(router.Resolve(run.Subject), run.Id, head);
        var commits = await RecordBehindCommitsAsync(run, binding, head, ct);
        if (binding.Host.Capabilities.SupportsCommitStatuses)
        {
            try
            {
                var link = ReviewRunUrl.Create(settings.Value.PublicBaseUrl, run.Id);
                // GitHub #297: on a paused PR the new head's status says paused, not only that the review is behind.
                await binding.Host.SetCommitStatusAsync(binding.Target, head, new CodeHostCommitStatus(ReviewWalk.ApprovalStatusContext,
                    CodeHostStatusState.Pending, ReviewBehindNotice.Status(refusal, advice), link), ct);
            }
            catch (CodeHostException ex)
            {
                logger?.LogWarning(ex, "Could not set behind status for review run {RunId}", run.Id);
            }
        }
        // Keep the persisted-head check as well as ordering the host writes under the PR lock.
        if (!binding.Host.Capabilities.CanPostConversation || await work.RunBehindHeadShaAsync(run.Id, ct) != head)
            return;
        var body = ReviewBehindNotice.Comment(head, refusal, commits, advice);
        if (run.BehindNoticeCommentId is { } notice)
            await EditBehindNoticeAsync(binding, run.Id, notice, body, ct);
        else if (comment)
        {
            try
            {
                var posted = await binding.Host.PostConversationCommentAsync(binding.Target, body, ct);
                if (posted.CommentId.Length is > 0 and <= 100)
                {
                    run.BehindNoticeCommentId = posted.CommentId;
                    await unit.SaveAsync(ct);
                }
            }
            catch (CodeHostException ex)
            {
                logger?.LogWarning(ex, "Could not post behind summary for review run {RunId}", run.Id);
            }
        }
    }

    /// <summary>
    /// The bot-limit hold takes priority. Otherwise only the parked node in this iteration can claim a moved head.
    /// Older runs parked without a node retain the fallback for requests on the reviewed head.
    /// </summary>
    internal static (ReviewGate? Gate, bool Held) HumanGate(ReviewRun run, IEnumerable<ReviewGate> open,
        ReviewNodeExecution? parked, bool fallback = false)
    {
        if (open.FirstOrDefault(g => IsBotRoundLimitHold(run, g)) is { } hold)
            return (hold, true);
        var gate = open.FirstOrDefault(g => g.Status != ReviewQueueItemStatus.Done
            && g.Kind is ReviewGateKind.ReviewGate or ReviewGateKind.ApprovalGate
            && (parked?.Kind == ReviewNodeKind.Gate
                ? g.NodeId == parked.NodeId && g.Iteration == parked.Iteration
                : fallback));
        return (gate, false);
    }

    internal static bool OffersAnotherRound(ReviewGate gate, WorkflowDefinition workflow) =>
        AllowedDecisions(gate, workflow).Any(rule => rule.Decision == ReviewGateDecision.AnotherRound);

    /// <summary>
    /// True only for an open <c>human-review</c> gate whose iteration routed <c>bot-round-limit</c>.
    /// The reason string and the gate title are not the predicate (CARD-2410).
    /// </summary>
    internal static bool IsBotRoundLimitHold(ReviewRun run, ReviewGate gate) =>
        gate.Status != ReviewQueueItemStatus.Done
        && gate.Kind == ReviewGateKind.ReviewGate
        && string.Equals(gate.NodeId, "human-review", StringComparison.Ordinal)
        && run.Nodes.Any(node => node.Iteration == gate.Iteration
            && node.Status == ReviewNodeStatus.Succeeded
            && node.Outcome == ReviewRoundsPolicy.RouteBotRoundLimit);

    /// <summary>
    /// Test-only seam. Runs after <see cref="DecideAsync"/> has read <c>BehindHeadSha</c> and before it
    /// takes the run write lock. Production leaves this null.
    /// </summary>
    internal static Func<Guid, CancellationToken, Task>? BeforeDecideWriteLockAsync { get; set; }

    /// <summary>
    /// Test-only seam. An update-only push calls this after the locked save that commits the behind
    /// columns and the <c>head now</c> reason, before the announcement. The full refresh calls it after
    /// the reason is appended and before its save, still inside the caller's run write lock.
    /// Production leaves this null.
    /// </summary>
    internal static Func<Guid, CancellationToken, Task>? BeforeHoldReasonSaveAsync { get; set; }

    /// <summary>
    /// Reuse the open gate read for behind guidance. Only the bot-limit hold records a reason and interrupts a full refresh.
    /// The caller holds the run write lock. Read the stored reasons under it so an overlapping push cannot drop one.
    /// </summary>
    private async Task<(ReviewGate? Gate, bool Held)> RecordBehindGateAsync(ReviewRun run, string head, DateTime now, CancellationToken ct)
    {
        var open = await work.OpenGatesTrackedAsync(run.Id, ct);
        var current = run.Iterations.MaxBy(i => i.Iteration);
        var (gate, held) = HumanGate(run, open, current is null ? null : Parked(run, current));
        if (!held || gate is null)
            return (gate, false);

        var stored = await work.GateReasonsAsync(gate.Id, ct);
        var reason = $"head now {ReviewIntake.Short(head)}";
        var merged = stored.ToList();
        if (!merged.Contains(reason))
            merged.Add(reason);
        gate.Reasons = merged;
        if (!string.Equals(run.BehindHeadSha, head, StringComparison.OrdinalIgnoreCase))
            run.BehindCommits = null;
        run.BehindHeadSha = head;
        run.BehindSince ??= now;
        run.UpdatedAt = now;
        return (gate, true);
    }

    /// <summary>
    /// GitHub #333: a behind run's checks read again (<see cref="ReviewGateChecks.ReadBehindAsync"/>: the reviewed head's while they are not
    /// settled, a <c>CI unknown</c> included, and the latest head's beside them) and saved. Polls refresh a behind run each pass, so this is
    /// also the periodic re-read, at most once per <see cref="ReviewPollingSettings.GateChecksRefreshMinutes"/>.
    /// </summary>
    private async Task SaveBehindChecksAsync(ReviewRun run, string latestHead, DateTime now, CancellationToken ct)
    {
        if (run.Subject.PrNumber is null)
            return;
        var binding = router.Resolve(run.Subject);
        var json = await ReviewGateChecks.ReadBehindAsync(binding.Host, binding.Target, run.Subject.BaseRef, run.Subject.HeadSha, latestHead,
            run.ChecksJson, run.Status == ReviewRunStatus.AtGate, ReviewChecksWait.For(PolicyFor(run).ForRepo(run.Subject.Repo).Policy), now,
            polling?.Value.GateChecksRefreshMinutes ?? 10, ct);
        if (json is null)
            return;
        run.ChecksJson = json;
        await unit.SaveAsync(ct);
    }

    /// <summary>
    /// Records the new head on an open bot-round-limit gate and leaves the gate open. Returns false when
    /// this run has no such gate, so the caller keeps today's supersede or <see cref="AnnounceBehindAsync"/>.
    /// The caller holds the run write lock. The status and the one comment are best-effort, as the behind
    /// announcement already is.
    /// </summary>
    private async Task<bool> HoldBotRoundLimitHeadAsync(ReviewRun run, CodeHostPullRequest pr, DateTime now, bool comment, CancellationToken ct)
    {
        var (gate, held) = await RecordBehindGateAsync(run, pr.HeadSha, now, ct);
        if (!held)
            return false;
        if (BeforeHoldReasonSaveAsync is { } beforeHoldSave)
            await beforeHoldSave(run.Id, ct);
        await unit.SaveAsync(ct);
        await AnnounceBotRoundLimitHoldAsync(run, gate!, pr.HeadSha, comment, ct);
        return true;
    }

    /// <summary>
    /// GitHub #297: "N new commits since the last review": the commits <paramref name="head"/> adds to the reviewed head, from the code
    /// host's compare, recorded while it is still the behind head. Best effort: a failed read leaves the count unknown.
    /// </summary>
    private async Task<int?> RecordBehindCommitsAsync(ReviewRun run, CodeHostBinding binding, string head, CancellationToken ct)
    {
        if (run.Subject.HeadSha.Length == 0 || string.Equals(run.Subject.HeadSha, head, StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var comparison = await binding.Host.CompareAsync(binding.Target, run.Subject.HeadSha, head, ct);
            if (comparison.AheadBy <= 0 || await work.SetBehindCommitsAsync(run.Id, head, comparison.AheadBy, ct) == 0)
                return null;
            await PublishAsync(run.Id, ct);
            return comparison.AheadBy;
        }
        catch (CodeHostException ex)
        {
            logger?.LogInformation("Review run {RunId}: the commits since the review were not counted: {Reason}", run.Id, ex.Message);
            return null;
        }
    }

    /// <summary>Best-effort pending status and one comment for an open bot-round-limit hold (CARD-2410).</summary>
    private async Task AnnounceBotRoundLimitHoldAsync(ReviewRun run, ReviewGate gate, string head, bool comment, CancellationToken ct)
    {
        var binding = router.AuditWrites(router.Resolve(run.Subject), run.Id, head);
        await RecordBehindCommitsAsync(run, binding, head, ct);
        if (binding.Host.Capabilities.SupportsCommitStatuses)
        {
            try
            {
                var link = ReviewRunUrl.Create(settings.Value.PublicBaseUrl, run.Id);
                await binding.Host.SetCommitStatusAsync(binding.Target, head,
                    new CodeHostCommitStatus(ReviewWalk.ApprovalStatusContext, CodeHostStatusState.Pending, BotRoundLimitHoldDescription, link), ct);
            }
            catch (CodeHostException ex)
            {
                logger?.LogWarning(ex, "Could not set bot-round-limit hold status for review run {RunId}", run.Id);
            }
        }

        if (comment && binding.Host.Capabilities.CanPostConversation)
        {
            try
            {
                var advice = OffersAnotherRound(gate, await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct))
                    ? "To review the new commits, a person who may decide the gate chooses **Another round** on it, or **Review latest changes** on the run page."
                    : ReviewBehindNotice.GateAdvice(false);
                await binding.Host.PostConversationCommentAsync(binding.Target,
                    $"**Antiphon review is waiting for a person**\n\n{BotRoundLimitHoldDescription}. {advice}", ct);
            }
            catch (CodeHostException ex)
            {
                logger?.LogWarning(ex, "Could not post bot-round-limit hold for review run {RunId}", run.Id);
            }
        }
    }

    /// <summary>A re-review returns the commit approval check to pending. The prior approving review remains on the code host.</summary>
    private Task WithdrawApprovalAsync(ReviewRun run, string who, CancellationToken ct) =>
        SetApprovalPendingAsync(run, $"Re-review requested by {who}", ct);

    private Task SetApprovalPendingAsync(ReviewRun run, string description, CancellationToken ct) =>
        SetPendingAsync(run, Execution.ReviewWalk.ApprovalStatusContext, description, ct);

    private async Task SetPendingAsync(ReviewRun run, string context, string description, CancellationToken ct)
    {
        if (run.Subject.Host != ReviewHost.GitHub || run.DryRun || run.Subject.HeadSha.Length == 0)
            return;
        try
        {
            var binding = router.AuditWrites(router.Resolve(run.Subject), run.Id, run.Subject.HeadSha);
            if (!binding.Host.Capabilities.SupportsCommitStatuses)
                return;
            // The run link Publish posts (GH-59): an absent or invalid base posts no link.
            var link = ReviewRunUrl.Create(settings.Value.PublicBaseUrl, run.Id);
            await binding.Host.SetCommitStatusAsync(binding.Target, run.Subject.HeadSha,
                new CodeHostCommitStatus(context, CodeHostStatusState.Pending, description, link), ct);
        }
        catch (CodeHostException)
        {
            // Best effort: the new round's statuses replace it.
        }
    }

    /// <summary>A steer prompt trimmed, or null when blank; longer than <see cref="MaxSteerPromptLength"/> is refused.</summary>
    private static string? Steer(string? steerPrompt)
    {
        if (string.IsNullOrWhiteSpace(steerPrompt))
            return null;
        var steer = steerPrompt.Trim();
        return steer.Length <= MaxSteerPromptLength
            ? steer
            : throw new ValidationException("steerPrompt", $"A steer prompt is at most {MaxSteerPromptLength} characters.");
    }

    /// <summary>A code host failure during a request becomes the API's error (404, 422 or 503).</summary>
    private static async Task<T> ReadIntakeAsync<T>(Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (CodeHostException ex)
        {
            throw CodeHostRouter.ToHttp(ex);
        }
    }

    // ---- Workflow revisions ----

    /// <summary>
    /// The revision a new run pins: the newest saved revision of the run's repository identity (GH-62
    /// D-1), else the newest instance-wide saved one, else the effective default (GitHub #81: the
    /// default with the instance overlay applied, the last good overlay graph while the overlay
    /// conflicts, else the embedded default).
    /// </summary>
    /// <summary>
    /// GitHub #69: a run started on a named revision: an instance or system revision, or one saved for this repository.
    /// </summary>
    private async Task<(Guid Id, string Name, string Hash)> NamedRevisionAsync(Guid id, string? repositoryKey, CancellationToken ct,
        Layers.ReviewGuardSet? guards = null)
    {
        var revision = await work.FindRevisionDetailAsync(id, ct);
        if (revision is null || (revision.AuthorLogin == ReviewActivationEvalGate.StagedAuthor && activationInputs?.Starting != true))
            throw new ValidationException("workflowRevisionId", $"Workflow revision {id} does not exist.");
        if (revision.Scope == ReviewWorkflowScope.Repository && revision.RepositoryKey != repositoryKey)
            throw new ValidationException("workflowRevisionId", $"Workflow revision {id} is saved for another repository.");
        // GitHub #179: a run's own graph may not drop a node a guard locks (the verify node, a human or merge gate).
        if (guards is { } g && workflows.MissingLockedNodes(ReviewWorkflowService.FromStoredGraph(revision.GraphJson), g, Layers.ReviewGuardSet.RunIndex)
                is { Count: > 0 } missing)
            throw new BadRequestException($"Workflow revision {revision.Name} drops {string.Join(", ", missing.Select(m =>
                $"node '{m.Target}', locked by {m.Layer} ({m.Describe()})"))}; a run cannot start on a graph without a locked node.", "review_guard_rejected");
        return (revision.Id, revision.Name, revision.Hash);
    }

    /// <param name="overlays">GitHub #174: the layers' workflow overlays, stacked in layer order over the effective default; a saved
    /// revision (a full graph, not an overlay) still wins, and <paramref name="notes"/> then says the overlays were not applied.</param>
    /// <param name="locks">GitHub #177: the bundles' locks by label; with them each overlay's drift state is added to <paramref name="items"/>.</param>
    /// <param name="guards">GitHub #179: a repository's saved revision that drops a locked node is not used (the run takes the effective
    /// default with the layers, flagged in <paramref name="decisions"/>), and the overlays' refused operations are added there.</param>
    /// <param name="skipped">GitHub #81 follow-up: gets each node the instance overlay and the applied layers skipped, with its layer. A run's
    /// own overlay (the <c>run</c> layer) that stops the stack is a 422 naming its conflicts.</param>
    private async Task<(Guid Id, string Name, string Hash)> SelectIntakeRevisionAsync(string? repositoryKey, CancellationToken ct,
        IReadOnlyList<(string Layer, string Yaml)>? overlays = null, List<string>? notes = null,
        IReadOnlyDictionary<string, Layers.ReviewLayerLock>? locks = null, List<Layers.ReviewLayerItemState>? items = null,
        Layers.ReviewGuardSet? guards = null, List<Layers.ReviewGuardDecision>? decisions = null, List<WorkflowSkippedNode>? skipped = null)
    {
        var wantGraph = guards is { LockedNodes.Count: > 0 };
        var saved = await work.NewestSavedRevisionAsync(repositoryKey, wantGraph, ct);
        if (saved is not null && saved.Scope == ReviewWorkflowScope.Repository && saved.GraphJson is { } savedGraph
            && workflows.MissingLockedNodes(ReviewWorkflowService.FromStoredGraph(savedGraph), guards, guards!.RepoIndex) is { Count: > 0 } missing)
        {
            // GitHub #179: the repository's saved graph drops a locked node: the guard refuses it and the run uses the guarded graph.
            foreach (var rule in missing)
                decisions?.Add(Layers.ReviewGuardDecision.Of(rule, $"repo saved revision {saved.Name}", rule.Target, "remove", Layers.ReviewGuardDecision.Refused,
                    $"The repository's saved workflow revision {saved.Name} drops node '{rule.Target}', which is locked by {rule.Layer} ({rule.Describe()}); "
                    + "the run uses the effective default graph with the layers instead."));
            saved = null;
        }

        if (saved is not null)
        {
            if (overlays is { Count: > 0 })
                notes?.Add($"The layers' workflow overlays ({string.Join(", ", overlays.Select(o => o.Layer))}) were not applied: "
                    + $"the run uses the saved revision {saved.Name}.");
            return (saved.Id, saved.Name, saved.Hash);
        }

        var effective = await EnsureEffectiveRevisionAsync(ct);
        WorkflowDefinition? instanceGraph;
        WorkflowOverlayResult? instanceOverlay;
        if (_instanceIntake is { } intake)
        {
            instanceGraph = intake.GraphForIntake;
            instanceOverlay = intake.Overlay;
            if (intake.RecordSkips && instanceOverlay is { Applied: true })
                skipped?.AddRange(instanceOverlay.Skipped.Select(s => s with { Layer = Layers.ReviewGuardSet.InstanceLayer }));
        }
        else
        {
            (instanceGraph, _, instanceOverlay) = workflows.ResolveEffective();
            if (instanceOverlay is { Applied: true })
                skipped?.AddRange(instanceOverlay.Skipped.Select(s => s with { Layer = Layers.ReviewGuardSet.InstanceLayer }));
        }
        if (overlays is { Count: > 0 })
        {
            var baseline = instanceGraph ?? await workflows.LoadPinnedAsync(store, effective.Id, ct);
            var layered = workflows.ResolveLayered(baseline, overlays, locks, guards);
            if (layered.StoppedAt == Layers.ReviewGuardSet.RunLayer)
                throw new ValidationException("workflowOverlay", $"The run's workflow overlay does not apply: {string.Join("; ", layered.StopConflicts)}");
            var (graph, name, layerNotes, layerItems, layerGuards) = layered;
            notes?.AddRange(layerNotes);
            items?.AddRange(layerItems);
            decisions?.AddRange(layerGuards);
            skipped?.AddRange(layered.Skipped);
            var hash = graph.Hash();
            if (hash != effective.Hash && hash != baseline.Hash())
                return (await EnsureRevisionAsync(graph, name, hash, ct), workflows.Default.Name, hash);
        }

        return (effective.Id, workflows.Default.Name, effective.Hash);
    }

    /// <summary>
    /// The effective default revision (GitHub #81): the default with the instance overlay applied, the
    /// last good overlay graph while the overlay conflicts with the current default, else the default.
    /// Only unscoped (system) revisions are considered; saved GH-62 revisions are chosen above.
    /// </summary>
    public async Task<(Guid Id, string Hash)> EnsureEffectiveRevisionAsync(CancellationToken ct)
    {
        if (activationInputs is { Starting: true, LiveOverlay: { } baseline })
        {
            _instanceIntake = OverlayIntake.FromResolved(ReviewWorkflowService.FromStoredGraph(baseline.GraphJson), null);
            return (baseline.Id, baseline.Hash);
        }

        var (workflow, name, overlay) = workflows.ResolveEffective();
        if (overlay is { Rebased: true })
        {
            var path = settings.Value.WorkflowOverlayPath;
            string? text = null;
            if (!string.IsNullOrWhiteSpace(path))
            {
                try
                {
                    text = File.ReadAllText(path.Trim());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    text = null;
                }
            }

            if (text is not null)
            {
                var taken = await _overlayRemerge.IntakeAsync(text, path, ct);
                _instanceIntake = taken;
                workflow = taken.Graph;
                if (taken.Name is { } takenName)
                    name = takenName;
            }
            else
                _instanceIntake = OverlayIntake.FromResolved(workflow, overlay);
        }
        else
        {
            if (activation is { Enabled: true } && workflow is not null && overlay is { Applied: true }
                && await activation.HoldOverlayAsync(workflow, name, overlay.BaseHash, overlay.OverlayHash, null,
                    ReviewWorkflowOverlayReMerge.MechanicalActor, automatic: true, ct) is not null)
            {
                workflow = null;
                overlay = overlay with { Effective = null, Skipped = [] };
            }
            _instanceIntake = OverlayIntake.FromResolved(workflow, overlay);
        }

        (Guid Id, string Hash) effective;
        if (overlay is null && workflow is not null)
            effective = (await EnsureDefaultRevisionAsync(ct), workflows.DefaultHash);
        else if (workflow is not null)
        {
            var hash = workflow.Hash();
            effective = (await EnsureRevisionAsync(workflow, name, hash, ct), hash);
        }
        else if (activation is { Enabled: true })
        {
            var active = await activation.FindLiveOverlayAsync(ct);
            effective = active is not null ? (active.Id, active.Hash) : (await EnsureDefaultRevisionAsync(ct), workflows.DefaultHash);
        }
        else
        {
            var prefix = workflows.OverlayRevisionPrefix + " ";
            var lastGood = await work.NewestUnscopedByPrefixAsync(prefix, ct);
            effective = lastGood is not null ? (lastGood.Id, lastGood.Hash) : (await EnsureDefaultRevisionAsync(ct), workflows.DefaultHash);
        }

        if (configEvents is { Enabled: true })
            await configEvents.ObserveAsync("review:default-workflow", "review.workflow.revision_activated", null,
                effective.Hash, new { id = effective.Id, hash = effective.Hash, scope = "Default" }, ct);
        return effective;
    }

    /// <summary>The stored revision of the default workflow, created on first use (design 3.3).</summary>
    public async Task<Guid> EnsureDefaultRevisionAsync(CancellationToken ct)
    {
        return await EnsureRevisionAsync(workflows.Default, workflows.Default.Name, workflows.DefaultHash, ct);
    }

    private Task<Guid> EnsureRevisionAsync(WorkflowDefinition workflow, string name, string hash, CancellationToken ct)
    {
        // A concurrent first use of the same hash returns that row; the new one is detached inside the store.
        var graphJson = JsonSerializer.Serialize(ReviewWorkflowService.ToDto(workflow, revisionId: null), GraphJson);
        return work.EnsureUnscopedRevisionAsync(name, hash, graphJson, Now(), ct);
    }

    public async Task<WorkflowGraphDto> GetWorkflowRevisionAsync(Guid id, CancellationToken ct)
    {
        var revision = await reads.GetRevisionAsync(id, viewer, ct);
        var graph = JsonSerializer.Deserialize<WorkflowGraphDto>(revision.GraphJson, GraphJson)
            ?? throw new InvalidOperationException($"Workflow revision {id} holds no graph.");
        return graph with { RevisionId = revision.Id, Hash = revision.Hash };
    }

    // ---- Findings ----

    // PublishExecutionsAsync returns successful top-level executions newest first. The newest assessment for each key wins.
    private async Task<(WorkflowDefinition Workflow, Dictionary<string, ReviewVerification> Verification)> ReadPublishAsync(
        Guid runId, Guid? revision, HashSet<string>? proxied, HashSet<string>? noDiff, CancellationToken ct)
    {
        var workflow = await workflows.LoadPinnedAsync(store, revision, ct);
        var publishIds = workflow.Nodes.Where(n => n.Run == "Publish").Select(n => n.Id).ToList();
        var verification = new Dictionary<string, ReviewVerification>(StringComparer.Ordinal);
        foreach (var execution in await work.PublishExecutionsAsync(runId, publishIds, ct))
        {
            PublishOutput? output;
            try
            {
                output = ReviewWalk.Output<PublishOutput>(execution);
            }
            catch (JsonException)
            {
                // A malformed historical output supplies no optional evidence.
                continue;
            }
            if (output is null)
                continue;
            if (proxied is not null)
                foreach (var line in output.Proxied ?? [])
                    proxied.Add(line.Split(' ', 2)[0]);
            noDiff?.UnionWith(output.NoDiff ?? []);
            if (output.VerificationByFinding is { } assessments)
                foreach (var (key, assessment) in assessments)
                    if (assessment is not null)
                        verification.TryAdd(key, assessment);
        }
        return (workflow, verification);
    }

    public async Task<ReviewListDto<ReviewFindingDto>> ListFindingsAsync(Guid runId, ReviewFindingStatus? status, CancellationToken ct)
    {
        await reads.RequireRunAsync(runId, viewer, ct);
        var findings = await store.FindingsAsync(Scope, runId, status, ct);
        var verification = new Dictionary<string, ReviewVerification>(StringComparer.Ordinal);
        // GitHub #167: the run's policy (its stamped layered policy, else the instance's) for each finding's round bar, and the
        // keys publish put on a proxy line, for the placement reason.
        ReviewPolicySettings? runPolicy = null;
        var round = 0;
        var proxied = new HashSet<string>(StringComparer.Ordinal);
        var noDiff = new HashSet<string>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, ReviewLatestFixVerdict> fixVerdicts = new Dictionary<string, ReviewLatestFixVerdict>();
        if (findings.Count != 0)
        {
            var header = await work.RunPolicyHeaderAsync(runId, ct);
            var revision = header.WorkflowRevisionId;
            round = header.Round;
            runPolicy = (ReviewPolicyLayering.LayeredPolicyOf(header.EffectivePolicy) ?? policy.Value).ForRepo(header.Repo).Policy;
            (var workflow, verification) = await ReadPublishAsync(runId, revision, proxied, noDiff, ct);
            fixVerdicts = await LatestFixVerdictsAsync(runId, workflow, ct);
        }

        // GitHub #190: people's corrections of reply classifications.
        var corrections = await IntentCorrectionsAsync(findings.Select(f => f.Id).ToList(), ct);
        var threshold = runPolicy?.FixVerify.Threshold ?? 0;
        var items = findings.OrderBy(f => KeyOrder(f.Key)).ThenBy(f => f.Key, StringComparer.Ordinal)
            .Select(f => ToDto(f, runPolicy, verification.GetValueOrDefault(f.Key), proxied.Contains(f.Key), corrections, noDiff.Contains(f.Key),
                ReviewFixConfirmation.Dto(f, fixVerdicts.GetValueOrDefault(f.Key), threshold)) with
            {
                BlocksMerge = runPolicy is null ? null : ReviewRoundsPolicy.IsBlocking(f, round, runPolicy),
            }).ToList();
        return new ReviewListDto<ReviewFindingDto>(items, items.Count);
    }

    /// <summary>
    /// The candidates collate and the verifier dropped, every iteration, newest first (GitHub #79): what
    /// the reviewer said, why it was dropped and, for a disproved one, the verifier's probability.
    /// </summary>
    public async Task<ReviewItemsDto<DroppedFindingDto>> ListDroppedFindingsAsync(Guid runId, CancellationToken ct)
    {
        await reads.RequireRunAsync(runId, viewer, ct);
        var revision = await work.WorkflowRevisionIdAsync(runId, ct);
        var workflow = await workflows.LoadPinnedAsync(store, revision, ct);
        var stages = workflow.Nodes
            .Where(n => n.Run is ReviewWorkflowSteps.CollateFindings or "VerifyFindings")
            .ToDictionary(n => n.Id, n => n.Run == ReviewWorkflowSteps.CollateFindings ? "collate" : "verify", StringComparer.Ordinal);
        var ids = stages.Keys.ToList();
        // Only the latest run of each node in an iteration counts: a node that ran twice would list its drops twice.
        var executions = (await work.NodeExecutionsWithOutputAsync(runId, ids, ct))
            .GroupBy(n => (n.NodeId, n.Iteration))
            .Select(g => g.MaxBy(n => n.Sequence)!)
            .OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence)
            .ToList();
        var items = new List<DroppedFindingDto>();
        foreach (var execution in executions)
        {
            var stage = stages[execution.NodeId];
            var dropped = stage == "collate"
                ? ReviewWalk.Output<CollateOutput>(execution)?.Dropped
                : ReviewWalk.Output<VerifyOutput>(execution)?.Dropped;
            foreach (var d in dropped ?? [])
                items.Add(new DroppedFindingDto(execution.Iteration, stage, d.Group, d.Check, d.File, d.Line, d.Anchor, d.Title,
                    d.Severity, d.Confidence, d.VerifierProbability, d.Reason, d.Verification));
        }

        return new ReviewItemsDto<DroppedFindingDto>(items);
    }

    /// <summary>A run's findings for scoring replays side by side (GitHub #79): posted, kept below the bar, and dropped.</summary>
    public async Task<ReviewFindingsExportDto> ExportFindingsAsync(Guid runId, CancellationToken ct)
    {
        var findings = await ListFindingsAsync(runId, null, ct);
        var dropped = await ListDroppedFindingsAsync(runId, ct);
        return new ReviewFindingsExportDto(runId, Now(),
            findings.Items.Where(f => f.Posted).ToList(),
            findings.Items.Where(f => !f.Posted).ToList(),
            dropped.Items);
    }

    /// <summary>
    /// GitHub #320: each finding's latest fix-check verdict on the run: the workflow's fix-verify nodes, manual fix checks, and the fix
    /// checks inside reconcile and finish reports.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, ReviewLatestFixVerdict>> LatestFixVerdictsAsync(Guid runId, WorkflowDefinition workflow,
        CancellationToken ct) => ReviewFixConfirmation.Latest(await FixCheckNodesAsync(runId, workflow, ct));

    private Task<List<ReviewNodeExecution>> FixCheckNodesAsync(Guid runId, WorkflowDefinition workflow, CancellationToken ct)
    {
        var nodes = workflow.Nodes.Where(n => n.Run == ReviewFixVerifySteps.Step).Select(n => n.Id)
            .Append(ReviewNodeExecution.ManualFixCheck).Append(ReconcileNode).Append(FinishReportNode).Distinct().ToList();
        return work.PublishExecutionsAsync(runId, nodes, ct);
    }

    /// <summary>
    /// GitHub #320: a person's one-click answer to a finding's unconfirmed fix-check verdict (below the bar after escalation).
    /// <c>fixed</c> (Confirm fixed) closes it as <c>Fixed</c> with the person recorded; it is not a claim, so no later fix check
    /// reopens it, and finding sync resolves the thread. <c>present</c> (Still present) records the person's reply, posted on the
    /// thread, and reopens a will-fix finding or a person's unconfirmed Fixed; an agreed or deferred finding keeps its status.
    /// </summary>
    public async Task<ReviewFindingDto> DecideFixVerdictAsync(Guid findingId, FixVerdictDecisionRequest request, CancellationToken ct)
    {
        if (request.Decision is not (ReviewFixConfirmation.Fixed or ReviewFixConfirmation.Present))
            throw new ValidationException("decision", "The decision is fixed (Confirm fixed) or present (Still present).");
        var finding = await store.FindFindingAsync(Scope, findingId, ct)
            ?? throw reads.NotFound("Review finding", findingId);
        var run = await store.FindRunAsync(Scope, finding.RunId, ReviewRunGraph.Run, tracked: true, ct)
            ?? throw reads.NotFound("Review finding", findingId);
        EnsureRespondable(run);
        var header = await work.RunPolicyHeaderAsync(run.Id, ct);
        var threshold = (ReviewPolicyLayering.LayeredPolicyOf(header.EffectivePolicy) ?? policy.Value).ForRepo(header.Repo).Policy.FixVerify.Threshold;
        var workflow = await workflows.LoadPinnedAsync(store, header.WorkflowRevisionId, ct);
        var latest = (await LatestFixVerdictsAsync(run.Id, workflow, ct)).GetValueOrDefault(finding.Key);
        if (latest is null || ReviewFixConfirmation.Dto(finding, latest, threshold) is not { CanDecide: true })
            throw new ConflictException($"{finding.Key} has no unconfirmed fix-check verdict to answer.", "review_fix_verdict_not_unconfirmed");

        var said = $"The fix check at `{ReviewIntake.Short(latest.Head)}` said {ReviewFixConfirmation.Said(latest.Verdict, threshold)}";
        if (request.Decision == ReviewFixConfirmation.Fixed)
            Apply(finding, new FindingResponseRequest(ReviewFindingAction.Fixed, Text: $"{ReviewFixConfirmation.ConfirmedPrefix}{said}."));
        else
        {
            var reopen = finding.Status == ReviewFindingStatus.WillFix || ReviewRoundsPolicy.IsClaimedFixed(finding);
            Apply(finding, new FindingResponseRequest(ReviewFindingAction.Reply,
                Text: $"{ReviewFixConfirmation.StillPresentPrefix}{said}; the code still has the problem."));
            if (reopen)
                finding.Status = ReviewFindingStatus.Open;
        }

        run.BotOnlyRounds = 0;
        run.UpdatedAt = Now();
        await unit.SaveAsync(ct);
        await PublishAsync(run.Id, ct);
        executor.Wake();
        return ToDto(finding, fixCheck: ReviewFixConfirmation.Dto(finding, latest, threshold));
    }

    public async Task<ReviewFindingDto> RespondAsync(Guid findingId, FindingResponseRequest request, CancellationToken ct)
    {
        var finding = await store.FindFindingAsync(Scope, findingId, ct)
            ?? throw reads.NotFound("Review finding", findingId);
        var run = await store.FindRunAsync(Scope, finding.RunId, ReviewRunGraph.Run, tracked: true, ct)
            ?? throw reads.NotFound("Review finding", findingId);
        EnsureRespondable(run);
        var wasDisputed = finding.Status == ReviewFindingStatus.Disputed;
        Apply(finding, request);
        if (wasDisputed && finding.Status != ReviewFindingStatus.Disputed)
            await ReconcileDisputedGateAsync(run.Id, ct);
        run.BotOnlyRounds = 0;
        run.UpdatedAt = Now();
        await unit.SaveAsync(ct);
        await PublishAsync(run.Id, ct);
        executor.Wake();
        return ToDto(finding);
    }

    /// <summary>
    /// GitHub #183 phase 3: the PR author's answer to a finding's ask (<c>/fixed</c>, <c>/wontfix</c>, <c>/dispute</c>). It is the same
    /// response as <c>POST /api/review-findings/{id}/responses</c>, and, like a reply on the PR thread (#190), it is stamped with its
    /// intent and gives a learn signal (classifier <see cref="AskClassifier"/>: the person said it, no model read it).
    /// </summary>
    public async Task<ReviewFindingDto> RespondFromAskAsync(Guid findingId, FindingResponseRequest request, ReviewReplyIntent intent, string? askLink,
        CancellationToken ct)
    {
        var finding = await store.FindFindingAsync(Scope, findingId, ct)
            ?? throw reads.NotFound("Review finding", findingId);
        var run = await store.FindRunAsync(Scope, finding.RunId, ReviewRunGraph.Run, tracked: true, ct)
            ?? throw reads.NotFound("Review finding", findingId);
        EnsureRespondable(run);
        var wasDisputed = finding.Status == ReviewFindingStatus.Disputed;
        var evt = Apply(finding, request);
        if (wasDisputed && finding.Status != ReviewFindingStatus.Disputed)
            await ReconcileDisputedGateAsync(run.Id, ct);
        var classification = new ReviewReplyClassification(intent, false, null, null, null, null, AskClassifier);
        ReviewReplyIntents.Stamp(evt, classification);
        work.AddLearnSignal(new ReviewLearnSignal
        {
            Id = Guid.NewGuid(),
            Kind = ReviewReplyIntents.SignalKind,
            RunId = run.Id,
            FindingId = finding.Id,
            FindingEventId = evt.Id,
            FindingKey = finding.Key,
            Repo = run.Subject?.Repo ?? "",
            PrNumber = run.Subject?.PrNumber,
            CheckId = finding.CheckId,
            Outcome = intent,
            SourceUrl = askLink ?? finding.ExternalThreadUrl,
            ActorLogin = viewer.Login,
            Classifier = AskClassifier,
            CreatedAt = Now(),
        });
        run.BotOnlyRounds = 0;
        run.UpdatedAt = Now();
        await unit.SaveAsync(ct);
        await PublishAsync(run.Id, ct);
        executor.Wake();
        return ToDto(finding);
    }

    /// <summary>GitHub #183 phase 3: the learn signal classifier of an answer given through an ask.</summary>
    public const string AskClassifier = "ask";

    /// <summary>GitHub #228: the learn signal classifier of an answer given by a PR comment command.</summary>
    public const string CommandClassifier = "command";

    /// <summary>
    /// GitHub #228: a PR comment command on one finding, as the viewer (the commenter), with the rules of the chat asks (#183):
    /// <c>wontfix F1 &lt;reason&gt;</c> is the PR author's call on a non-blocker and dismisses it ByDesign ("Won't fix: reason");
    /// <c>accept F1 &lt;reason&gt;</c> dismisses a non-blocker as AcceptedRisk, by the author or a trusted collaborator, and clears a
    /// blocker (NotABlocker, AcceptedRisk) only for a trusted collaborator who is not the author: a blocker keeps the NotABlocker rule
    /// (design 11.6). The response is synced to the finding's thread (which resolves it), and the reason is a learn signal. Returns the
    /// reply for the PR.
    /// </summary>
    /// <param name="pullRequestAuthor">The PR's author as the code host reports it now.</param>
    /// <param name="trusted">The commenter's association is OWNER, MEMBER or COLLABORATOR.</param>
    public async Task<string> RespondFromCommandAsync(Guid runId, string key, string verb, string reason, string? pullRequestAuthor, bool trusted,
        string? sourceUrl, CancellationToken ct)
    {
        var run = await store.FindRunAsync(Scope, runId, ReviewRunGraph.Subject, tracked: true, ct)
            ?? throw reads.RunNotFound(runId);
        EnsureRespondable(run);
        var finding = await work.FindingWithEventsTrackedAsync(runId, key, ct)
            ?? throw new NotFoundException("Review finding", key, $"This review has no finding {key}.");
        if (!OpenStatuses.Contains(finding.Status))
            throw new ConflictException($"{key} is already {finding.Status.ToString().ToLowerInvariant()}; there is nothing to {verb}.", "review_finding_settled");
        var author = string.Equals(pullRequestAuthor, viewer.Login, StringComparison.OrdinalIgnoreCase) || ReviewDisputes.IsAuthor(run, viewer.Login);
        var blocker = finding.Severity == ReviewSeverity.Blocker;
        FindingResponseRequest request;
        string done;
        if (verb == ReviewCommand.WontFix)
        {
            if (!author)
                throw new ForbiddenException(
                    $"Only the pull request's author ({pullRequestAuthor ?? run.Subject.AuthorLogin}) may wontfix {key}; a collaborator can accept it, or reply on its thread to dispute it.",
                    "review_command_wontfix_not_author");
            if (blocker)
                throw new ConflictException(
                    $"{key} is a blocker: it stays open until a round verifies a fix, or a reviewer clears it (accept {key} <reason> from a collaborator, or NotABlocker in Antiphon).",
                    "review_blocker_open");
            request = new FindingResponseRequest(ReviewFindingAction.Dismiss, ReviewReasonCategory.ByDesign, ReviewDismissScope.Instance, $"Won't fix: {reason}");
            done = $"{key} dismissed by {viewer.Login}: won't fix ({reason}).";
        }
        else if (blocker)
        {
            if (author || !trusted)
                throw new ForbiddenException(
                    $"{key} is a blocker: a reviewer other than the author clears it (accept {key} <reason> from a collaborator, or NotABlocker in Antiphon), or a round verifies a fix.",
                    "review_command_accept_blocker");
            request = new FindingResponseRequest(ReviewFindingAction.NotABlocker, ReviewReasonCategory.AcceptedRisk, null, $"Accepted risk: {reason}");
            done = $"{key} cleared by {viewer.Login}: accepted risk ({reason}).";
        }
        else
        {
            if (!author && !trusted)
                throw new ForbiddenException($"Only the pull request's author or a collaborator may accept {key}.", "review_command_accept_not_allowed");
            request = new FindingResponseRequest(ReviewFindingAction.Dismiss, ReviewReasonCategory.AcceptedRisk, ReviewDismissScope.Instance, $"Accepted: {reason}");
            done = $"{key} accepted by {viewer.Login}: {reason}.";
        }

        var wasDisputed = finding.Status == ReviewFindingStatus.Disputed;
        var evt = Apply(finding, request);
        if (wasDisputed)
            await ReconcileDisputedGateAsync(run.Id, ct);
        ReviewReplyIntents.Stamp(evt, new ReviewReplyClassification(ReviewReplyIntent.ByDesign, false, null, null, null, null, CommandClassifier));
        work.AddLearnSignal(new ReviewLearnSignal
        {
            Id = Guid.NewGuid(),
            Kind = ReviewReplyIntents.SignalKind,
            RunId = run.Id,
            FindingId = finding.Id,
            FindingEventId = evt.Id,
            FindingKey = finding.Key,
            Repo = run.Subject?.Repo ?? "",
            PrNumber = run.Subject?.PrNumber,
            CheckId = finding.CheckId,
            Outcome = ReviewReplyIntent.ByDesign,
            SourceUrl = sourceUrl ?? finding.ExternalThreadUrl,
            ActorLogin = viewer.Login,
            Classifier = CommandClassifier,
            CreatedAt = Now(),
        });
        run.BotOnlyRounds = 0;
        run.UpdatedAt = Now();
        await unit.SaveAsync(ct);
        await PublishAsync(run.Id, ct);
        executor.Wake();
        return $"{done} The reason is recorded for the learn loop.";
    }

    /// <summary>One submitted review: every response applies, or none does.</summary>
    public async Task<ReviewItemsDto<ReviewFindingDto>> RespondBatchAsync(Guid runId, BatchFindingResponsesRequest request, CancellationToken ct)
    {
        var run = await store.FindRunAsync(Scope, runId, ReviewRunGraph.Run, tracked: true, ct)
            ?? throw reads.RunNotFound(runId);
        EnsureRespondable(run);
        if (request.Responses is not { Count: > 0 })
            throw new ValidationException("responses", "A submitted review needs at least one response.");

        var ids = request.Responses.Select(r => r.FindingId).Distinct().ToList();
        var findings = await store.FindFindingsAsync(Scope, ids, ct);
        var settledDispute = false;
        foreach (var response in request.Responses)
        {
            if (!findings.TryGetValue(response.FindingId, out var finding))
                throw reads.NotFound("Review finding", response.FindingId);
            if (finding.RunId != runId)
                throw new ValidationException("responses", $"Finding {response.FindingId} belongs to another run.");
            var wasDisputed = finding.Status == ReviewFindingStatus.Disputed;
            Apply(finding, response.ToRequest());
            settledDispute |= wasDisputed && finding.Status != ReviewFindingStatus.Disputed;
        }

        if (settledDispute)
            await ReconcileDisputedGateAsync(runId, ct);

        // A submitted review is human involvement: the bot-only counter starts again (design 5).
        run.BotOnlyRounds = 0;
        run.UpdatedAt = Now();
        await unit.SaveAsync(ct);
        await PublishAsync(runId, ct);
        executor.Wake();
        return new ReviewItemsDto<ReviewFindingDto>(ids.Select(id => ToDto(findings[id])).ToList());
    }

    private ReviewFindingEvent Apply(ReviewFinding finding, FindingResponseRequest request)
    {
        var blocking = finding.Severity == ReviewSeverity.Blocker && OpenStatuses.Contains(finding.Status);
        switch (request.Action)
        {
            case ReviewFindingAction.WillFix:
                finding.Status = ReviewFindingStatus.WillFix;
                break;
            case ReviewFindingAction.Fixed:
                finding.Status = ReviewFindingStatus.Fixed;
                break;
            case ReviewFindingAction.Dispute:
                finding.Status = ReviewFindingStatus.Disputed;
                break;
            case ReviewFindingAction.Defer:
                if (blocking)
                    throw new ConflictException($"Finding {finding.Key} is an open blocker; it cannot be deferred (D-21).", "review_blocker_open");
                finding.Status = ReviewFindingStatus.Deferred;
                break;
            case ReviewFindingAction.Dismiss:
                if (request.ReasonCategory is null)
                    throw new ValidationException("reasonCategory", "A dismissal needs a reason category.");
                if (blocking)
                    throw new ConflictException($"Finding {finding.Key} is a blocker; clear it with NotABlocker (design 11.6).", "review_blocker_open");
                // Path, Repo and Team scopes record the proposal intent on the event only; the learn
                // PR or team proposal of design 11.7 comes later. The instance itself is dismissed.
                finding.Status = ReviewFindingStatus.Dismissed;
                break;
            case ReviewFindingAction.NotABlocker:
                if (finding.Severity != ReviewSeverity.Blocker)
                    throw new ConflictException($"Finding {finding.Key} is not a blocker.", "review_not_a_blocker");
                if (request.ReasonCategory is not (ReviewReasonCategory.FalsePositive or ReviewReasonCategory.ByDesign or ReviewReasonCategory.AcceptedRisk))
                    throw new ValidationException("reasonCategory", "Clearing a blocker needs FalsePositive, ByDesign or AcceptedRisk (design 11.6).");
                // TODO(review-engine trust): a clear counts alone only at or above clearBlocker trust;
                // below it the clear is pending-confirmation and the blocker stays open (design 11.6, 11.9).
                finding.Status = ReviewFindingStatus.Dismissed;
                break;
            case ReviewFindingAction.Question:
            case ReviewFindingAction.Reply:
                if (string.IsNullOrWhiteSpace(request.Text))
                    throw new ValidationException("text", $"A {request.Action} needs text.");
                break;
        }

        var now = Now();
        // Added through the context, not only the navigation: a client-set Guid key on an entity
        // discovered by DetectChanges is treated as existing (UPDATE of 0 rows), not as new.
        var evt = new ReviewFindingEvent
        {
            Id = Guid.NewGuid(),
            FindingId = finding.Id,
            Action = request.Action,
            ActorLogin = viewer.Login,
            ActorDisplayName = viewer.DisplayName,
            ViaByoaKeyId = viewer.ByoaKeyId,
            ReasonCategory = request.ReasonCategory,
            Scope = request.Action is ReviewFindingAction.Dismiss ? request.Scope ?? ReviewDismissScope.Instance : request.Scope,
            Text = string.IsNullOrWhiteSpace(request.Text) ? null : request.Text.Trim(),
            SyncState = ReviewSyncState.Pending,
            CreatedAt = now,
        };
        // The navigation first, then the context: Add's fix-up already puts evt into the loaded finding.Events, so
        // adding it to the list afterwards listed the event twice in the response (GitHub #133). Fix-up skips one already there.
        finding.Events.Add(evt);
        work.Add(evt);
        finding.SyncState = ReviewSyncState.Pending;
        finding.UpdatedAt = now;
        return evt;
    }

    private static void EnsureRespondable(ReviewRun run)
    {
        if (ReviewRunActivityRule.IsTerminal(run.Status))
            throw new ConflictException($"Review run {run.Id} is {run.Status}; it takes no more responses.", "review_run_finished");
    }

    // ---- Gates and the queue ----

    /// <summary>
    /// Mine: assigned to the viewer (or <paramref name="login"/>), plus unassigned gates of the viewer's
    /// teams. Teams: every open gate of the viewer's teams. All: every open gate (design 11.3).
    /// GitHub #288: MyPrs: open gates on the viewer's own PRs (waiting on someone else); Mine and Teams leave those out, so they hold
    /// only what the viewer can act on as a reviewer. All keeps everything.
    /// </summary>
    /// <param name="match">GitHub #280: a review list query (<see cref="ReviewRunQueryService"/>) over each item's run.</param>
    public async Task<ReviewListDto<QueueItemDto>> GetQueueAsync(string? scope, string? login, CancellationToken ct,
        Func<ReviewRunSummaryDto, bool>? match = null)
    {
        var kind = string.IsNullOrWhiteSpace(scope) ? "All" : scope.Trim();
        var me = (string.IsNullOrWhiteSpace(login) ? viewer.Login : login.Trim()).ToLower();
        // GitHub #235: the viewer's teams are Review:Viewers plus the GitHub org sync's effective memberships (manual
        // overrides win), merged into the viewer when it is resolved (design 12).
        var teams = viewer.Teams.ToList();
        var queue = kind.ToLowerInvariant() switch
        {
            "mine" => ReviewGateQueue.Mine,
            "teams" => ReviewGateQueue.Teams,
            "all" or "myprs" => ReviewGateQueue.All,
            _ => throw new ValidationException("scope", "scope must be Mine, Teams, MyPrs or All."),
        };
        // GitHub #288: whose PR the item is decides MyPrs (only the viewer's) and Mine / Teams (never the viewer's): SelectQueueAsync.
        var selected = await SelectQueueAsync(queue, me, teams, kind, ct);
        var runs = selected.Select(item => item.Run).DistinctBy(run => run.Id).ToList();
        var revisions = runs.Select(run => run.WorkflowRevisionId).OfType<Guid>().Distinct().ToArray();
        var definitions = revisions.Length == 0 ? [] : await work.RevisionGraphsAsync(revisions, ct);
        var pinned = definitions.ToDictionary(revision => revision.Id, revision => ReviewWorkflowService.FromStoredGraph(revision.GraphJson));
        var gateRuns = runs.ToDictionary(run => run.Id);
        var summaries = (await SummariesAsync(runs, ct)).ToDictionary(s => s.Id);
        // CARD-2196: each gate's canDecide carries the header-viewer permission check, asked once per repo.
        var gateSubjects = new Dictionary<Guid, GateSubject>();
        foreach (var run in runs)
            gateSubjects[run.Id] = await GateSubjectAsync(run.Subject.Host, run.Subject.Repo, run.Subject.AuthorLogin, ct);
        var items = selected.Where(item => summaries.TryGetValue(item.Run.Id, out var summary) && (match is null || match(summary))).Select(item =>
        {
            var run = gateRuns[item.Run.Id];
            var workflow = run.WorkflowRevisionId is { } revision ? pinned.GetValueOrDefault(revision, workflows.Default) : workflows.Default;
            return new QueueItemDto(ToDto(item.Gate, gateSubjects[run.Id], workflow),
                summaries[run.Id], item.Age, SlaBreachWorkingMinutes, item.Sla);
        }).ToList();
        return new ReviewListDto<QueueItemDto>(items, items.Count);
    }

    /// <summary>
    /// The queue's selection, shared by <see cref="GetQueueAsync"/> and the Needs me count (CARD-2933): the open gates of the
    /// queue the viewer may read, with their runs, less (GitHub #288) the viewer's own PRs for Mine and Teams or everyone else's
    /// for MyPrs, each with its working-minute age and SLA state, in the store's order.
    /// </summary>
    private async Task<List<(ReviewGate Gate, ReviewRun Run, int Age, string Sla)>> SelectQueueAsync(ReviewGateQueue queue, string me,
        IReadOnlyCollection<string> teams, string kind, CancellationToken ct)
    {
        Func<string, bool> authored = kind.ToLowerInvariant() switch
        {
            "myprs" => author => string.Equals(author, me, StringComparison.OrdinalIgnoreCase),
            "mine" or "teams" => author => !string.Equals(author, me, StringComparison.OrdinalIgnoreCase),
            _ => _ => true,
        };
        var gates = await store.OpenGatesAsync(Scope, queue, me, teams, ct);
        if (gates.Count == 0)
            return [];
        var runs = (await store.RunsAsync(Scope, gates.Select(g => g.RunId).Distinct().ToList(), ct)).ToDictionary(run => run.Id);
        var now = Now();
        return gates.Where(g => runs.TryGetValue(g.RunId, out var run) && authored(run.Subject.AuthorLogin)).Select(g =>
        {
            var age = WorkingMinutes(g.OpenedAt, now);
            var sla = age >= SlaBreachWorkingMinutes ? "Breached" : age >= SlaWarnWorkingMinutes ? "Warn" : "Ok";
            return (g, runs[g.RunId], age, sla);
        }).ToList();
    }

    /// <summary>CARD-2933: one gate of the viewer's Mine queue as the Needs me count needs it.</summary>
    internal sealed record QueueFact(Guid GateId, Guid RunId, string Title, DateTime OpenedAt, string SlaState);

    /// <summary>
    /// CARD-2933: the gates Needs me lists from the Mine queue, without the queue's enrichment (run summaries, costs, models,
    /// workflow graphs and the per-repository permission probe): the same gates in the same order as
    /// <see cref="GetQueueAsync"/>("Mine") returns them.
    /// </summary>
    internal async Task<List<QueueFact>> MineQueueFactsAsync(CancellationToken ct)
    {
        var me = viewer.Login.ToLower();
        return [.. (await SelectQueueAsync(ReviewGateQueue.Mine, me, viewer.Teams.ToList(), "mine", ct))
            .Select(item => new QueueFact(item.Gate.Id, item.Run.Id, item.Run.Subject.Title, item.Gate.OpenedAt, item.Sla))];
    }

    /// <summary>CARD-2933: one change waiting for fixes as the Needs me count needs it.</summary>
    internal sealed record ChangeFact(Guid RunId, string Title, DateTime UpdatedAt, int OpenFindings, int? PrNumber);

    /// <summary>
    /// CARD-2933: the runs awaiting fixes that Needs me lists as "my changes" (the viewer's own, then these linked runs newest
    /// first), as <see cref="ListRunsAsync"/> and <see cref="RunSummariesAsync"/> would list them, with their open findings but
    /// without costs, models, gates, viewer teams or finished totals.
    /// </summary>
    internal async Task<List<ChangeFact>> AwaitingFixesFactsAsync(string author, IReadOnlyCollection<Guid> linkedRunIds, CancellationToken ct)
    {
        var filter = new ReviewRunFilter(null, null, null, null, null, [ReviewRunStatus.AwaitingFixes],
            FailedActiveSince: FailedActiveSince(settings.Value.RunsList.FailedActiveDays))
        {
            Author = author,
            Activity = ReviewRunActivity.Active,
        };
        var authored = await store.ListRunsAsync(Scope, filter, ct);
        var authoredIds = authored.Select(run => run.Id).ToHashSet();
        var others = linkedRunIds.Where(id => !authoredIds.Contains(id)).ToList();
        var linked = others.Count == 0 ? [] : (await store.RunsAsync(Scope, others, ct))
            .Where(run => run.Status == ReviewRunStatus.AwaitingFixes).OrderByDescending(run => run.UpdatedAt).ToList();
        var runs = authored.Concat(linked).ToList();
        if (runs.Count == 0)
            return [];
        var counts = await FindingCountsAsync(runs.Select(run => run.Id).ToList(), ct);
        return [.. runs.Select(run => new ChangeFact(run.Id, run.Subject.Title, run.UpdatedAt, counts.GetValueOrDefault(run.Id).Open,
            run.Subject.PrNumber))];
    }

    /// <summary>GitHub #288: one open gate as a queue item (its run, age and SLA), as the viewer may see it.</summary>
    public async Task<QueueItemDto> GetQueueItemAsync(Guid gateId, CancellationToken ct) =>
        (await GetQueueAsync("All", null, ct)).Items.FirstOrDefault(item => item.Gate.Id == gateId)
        ?? throw reads.NotFound("Open review gate", gateId);

    /// <summary>
    /// Assigns a gate. With no login, picks at random from the subject's user code owners and the members of its owner
    /// teams (<see cref="OwnerTeamPoolAsync"/>), excluding the author and anyone who passed (design 11.4; load weighting
    /// comes later). When nobody remains the pick is the loud <c>review_no_eligible_reviewer</c> conflict.
    /// </summary>
    public async Task<ReviewGateDto> AssignAsync(Guid gateId, string? login, CancellationToken ct)
    {
        var gate = await OpenGateAsync(gateId, ct);
        var run = await store.FindRunAsync(Scope, gate.RunId, ReviewRunGraph.Subject, tracked: false, ct)
            ?? throw reads.NotFound("Review gate", gateId);
        var subject = run.Subject;
        var workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
        string assignee;
        if (!string.IsNullOrWhiteSpace(login))
        {
            assignee = login.Trim();
        }
        else
        {
            var excluded = new HashSet<string>(gate.Passes.Select(p => p.Login), StringComparer.OrdinalIgnoreCase) { subject.AuthorLogin };
            var members = await OwnerTeamPoolAsync(subject, ct);
            var candidates = subject.OwnerUsers.Concat(members)
                .Select(o => o.TrimStart('@'))
                .Where(o => o.Length > 0 && !excluded.Contains(o))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (candidates.Count == 0)
                throw new ConflictException("No eligible reviewer: every code owner is the author or has passed.", "review_no_eligible_reviewer");
            assignee = candidates[Random.Shared.Next(candidates.Count)];
        }

        gate.AssigneeLogin = assignee;
        gate.AssigneeDisplayName = settings.Value.Viewers.TryGetValue(assignee, out var known) ? known.DisplayName : null;
        gate.Status = ReviewQueueItemStatus.Assigned;
        await SaveGateAssignmentAsync(gate, ct);
        return ToDto(gate, await GateSubjectAsync(subject.Host, subject.Repo, subject.AuthorLogin, ct), workflow);
    }

    /// <summary>
    /// GitHub #75 / CARD-2170: the people random assignment may pick for the subject's owner teams. The stored owner handles
    /// are never rewritten. Each team is independent:
    /// <list type="bullet">
    /// <item>An <c>@org/team</c> is listed through the code host when it can read team membership. A returned list is the
    /// team's pool (an empty list is a successful read of nobody). A synced <c>TeamMembership</c> row is not the token's
    /// permission, so it is neither used before the call nor unioned with the list.</item>
    /// <item>When the host cannot list (no capability, a null list, no binding) or the call is refused or fails (401/403,
    /// rate limit, transport, timeout), the team keeps its handle and contributes its <c>Review:Viewers</c> only.</item>
    /// <item>A team token that is not <c>org/slug</c> has no org to ask: <c>Review:Viewers</c> of it plus the org sync's
    /// effective memberships of its slug (GitHub #235; a manual override wins over the synced value).</item>
    /// </list>
    /// </summary>
    private async Task<List<string>> OwnerTeamPoolAsync(ReviewSubject subject, CancellationToken ct)
    {
        var pool = new List<string>();
        var catalog = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CodeHostBinding? binding = null;
        var resolved = false;
        foreach (var owner in subject.OwnerTeams)
        {
            var team = owner.Trim().TrimStart('@');
            if (team.Length == 0)
                continue;
            if (ReviewTriggerSnapshot.NormalizeTeam(team) is not { } slug)
            {
                catalog.Add(team);
                continue;
            }

            if (!resolved)
            {
                resolved = true;
                try
                {
                    binding = router.Resolve(subject);
                }
                catch (Exception ex) when (ex is CodeHostException or InvalidOperationException)
                {
                    logger?.LogWarning(ex, "Could not resolve the code host to list owner teams for {Repo}; assigning from Review:Viewers", subject.Repo);
                }
            }

            var listed = binding is { } host && host.Host.Capabilities.CanReadTeamMembership
                ? await ListOwnerTeamAsync(host, slug, ct)
                : null;
            pool.AddRange(listed ?? ViewersOf(team));
        }

        if (catalog.Count > 0)
        {
            var slugs = catalog.Select(t => t.Contains('/') ? t[(t.LastIndexOf('/') + 1)..] : t).Select(t => t.ToLower()).ToList();
            pool.AddRange(catalog.SelectMany(ViewersOf));
            pool.AddRange(await work.EffectiveTeamMemberLoginsAsync(slugs, ct));
        }

        return pool;
    }

    /// <summary>The configured <c>Review:Viewers</c> whose teams name this owner team (a leading <c>@</c> ignored, any case).</summary>
    private IEnumerable<string> ViewersOf(string team) => settings.Value.Viewers
        .Where(v => v.Value.Teams.Any(t => string.Equals(t.Trim().TrimStart('@'), team, StringComparison.OrdinalIgnoreCase)))
        .Select(v => v.Key);

    /// <summary>
    /// CARD-2170: one <c>org/slug</c> team's member logins, or null when the host did not answer: a null list, or any
    /// <see cref="CodeHostException"/> (rejected, rate limited, unavailable, not found, unsupported) or a timeout. A cancelled
    /// request propagates; it is not a fallback.
    /// </summary>
    private async Task<IReadOnlyList<string>?> ListOwnerTeamAsync(CodeHostBinding binding, string slug, CancellationToken ct)
    {
        var parts = slug.Split('/');
        try
        {
            var members = await binding.Host.ListTeamMembersAsync(binding.Target, parts[0], parts[1], ct);
            return members?.Select(m => m.Login).ToList();
        }
        catch (Exception ex) when (ex is CodeHostException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger?.LogWarning(ex, "Could not list the members of {Team}; assigning from Review:Viewers", slug);
            return null;
        }
    }

    /// <summary>"Not me": the viewer returns the gate to the team queue with a reason and is skipped by the next pick.</summary>
    public async Task<ReviewGateDto> PassAsync(Guid gateId, string? reason, CancellationToken ct)
    {
        var gate = await OpenGateAsync(gateId, ct);
        if (string.IsNullOrWhiteSpace(reason))
            throw new ValidationException("reason", "Passing a review needs a reason.");
        var subjectOf = await store.RunHeaderAsync(Scope, gate.RunId, ct)
            ?? throw reads.NotFound("Review gate", gateId);
        var workflow = await workflows.LoadPinnedAsync(store, subjectOf.WorkflowRevisionId, ct);
        var author = await GateSubjectAsync(subjectOf.Host, subjectOf.Repo, subjectOf.AuthorLogin, ct);
        var pass = new ReviewGatePass { Id = Guid.NewGuid(), GateId = gate.Id, Login = viewer.Login, Reason = reason.Trim(), At = Now() };
        work.Add(pass); // explicit Added: see Apply() on client-set Guid keys
        gate.Passes.Add(pass);
        gate.AssigneeLogin = null;
        gate.AssigneeDisplayName = null;
        gate.Status = ReviewQueueItemStatus.Unassigned;
        await SaveGateAssignmentAsync(gate, ct);
        return ToDto(gate, author, workflow);
    }

    /// <summary>The header-viewer permission answer per host and repo, for this request (CARD-2196: one code-host call per repo).</summary>
    private readonly Dictionary<(ReviewHost Host, string Repo), string?> _permissionRefusals = [];

    private async Task<string?> HeaderPermissionRefusalAsync(ReviewHost host, string repo, CancellationToken ct)
    {
        if (_permissionRefusals.TryGetValue((host, repo), out var known))
            return known;

        var refusal = await ReviewGatePermission.RefusalAsync(host, repo, viewer.Login, settings.Value, repoAccess, ct);
        _permissionRefusals[(host, repo)] = refusal;
        return refusal;
    }

    /// <summary>The gate subject with the header-viewer permission check (CARD-2196), for canDecide and decisions alike.</summary>
    private async Task<GateSubject> GateSubjectAsync(ReviewHost host, string repo, string authorLogin, CancellationToken ct) =>
        GateAuthor(repo, authorLogin) with { PermissionRefusal = await HeaderPermissionRefusalAsync(host, repo, ct) };

    /// <summary>
    /// A human gate decision (design 3.3 gates): Approve approves the run; AnotherRound starts the next
    /// round, queued, carrying the steer prompt; Close closes the review. The author cannot decide.
    /// </summary>
    public Task<ReviewRunDetailDto> DecideAsync(Guid gateId, GateDecisionRequest request, CancellationToken ct) =>
        DecideAsync(gateId, request, null, ct);

    /// <summary>GitHub #334: <paramref name="hostApproval"/> is the approval on the code host this decision is (the viewer is its author).</summary>
    internal async Task<ReviewRunDetailDto> DecideAsync(Guid gateId, GateDecisionRequest request, ReviewHostApprovalNote? hostApproval,
        CancellationToken ct)
    {
        var gate = await OpenGateAsync(gateId, ct);
        if (request.Findings is { Count: > 0 } && gate.Kind != ReviewGateKind.DisputedFindings)
            throw new ValidationException("findings", "Only a disputed findings gate takes a decision per finding.");
        if (gate.Kind == ReviewGateKind.LearnProposal)
            return await DecideLearnProposalAsync(gate, request, ct);
        if (gate.Kind == ReviewGateKind.DisputedFindings)
            return await DecideDisputedFindingsAsync(gate, request, ct);
        var run = await store.FindRunAsync(Scope, gate.RunId, ReviewRunGraph.Walk, tracked: true, ct)
            ?? throw reads.NotFound("Review gate", gateId);
        if (ReviewRunActivityRule.IsTerminal(run.Status))
            throw new ConflictException($"Review run {run.Id} is {run.Status}.", "review_run_finished");
        var workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
        var allowed = AllowedDecisions(gate, workflow);
        var gateSubject = await GateSubjectAsync(run.Subject.Host, run.Subject.Repo, run.Subject.AuthorLogin, ct);
        if (CannotDecideReason(gate, gateSubject with { PermissionRefusal = null }, allowed.Count > 0) is { } reason)
            throw new ForbiddenException(reason, "review_gate_not_decider");
        if (gateSubject.PermissionRefusal is { } refusal)
            throw new ForbiddenException(refusal, "review_gate_repo_permission");
        if (allowed.FirstOrDefault(rule => rule.Decision == request.Decision) is not { } decision)
            throw new ConflictException($"Gate {gate.Id} does not allow {request.Decision}.", "review_gate_decision_not_allowed");
        // CARD-2410: Approve would stamp the reviewed head. Another round or close is how the new head is handled.
        if (request.Decision == ReviewGateDecision.Approve && run.BehindHeadSha is not null && IsBotRoundLimitHold(run, gate))
            throw new ConflictException(
                $"The PR head has moved to {ReviewIntake.Short(run.BehindHeadSha)}; Approve cannot accept the reviewed head. Ask for another round or close the review.",
                "review_gate_head_moved");

        // Test-only: a push-hold commits in the gap after this read and before the run write lock.
        if (BeforeDecideWriteLockAsync is { } beforeDecideLock)
            await beforeDecideLock(gate.Id, ct);

        var now = Now();
        var steer = string.IsNullOrWhiteSpace(request.SteerPrompt) ? null : request.SteerPrompt.Trim();
        gate.Status = ReviewQueueItemStatus.Done;
        gate.Decision = request.Decision;
        gate.DecidedAt = now;
        gate.DecidedBy = viewer.Login;
        gate.DecidedViaByoaKeyId = viewer.ByoaKeyId;
        gate.SteerPrompt = steer;
        if (hostApproval is not null)
            gate.HostApprovalJson = ReviewHostApproval.Serialize(hostApproval);
        var via = hostApproval is not null ? ReviewHostApproval.Via(hostApproval, run.Subject.Host.ToString()) : ReviewViewer.Via(viewer.ByoaKeyId);
        if (gate.NodeId is not null)
        {
            foreach (var waiting in run.Nodes.Where(n => n.NodeId == gate.NodeId && n.Iteration == gate.Iteration
                         && n.Status is ReviewNodeStatus.Waiting or ReviewNodeStatus.Running))
            {
                waiting.Status = ReviewNodeStatus.Succeeded;
                waiting.Outcome = decision.Outcome;
                waiting.CompletedAt = now;
                waiting.Summary = $"{request.Decision} by {viewer.Login}{via}";
            }
        }

        // A gate decision is human involvement: the bot-only counter starts again (design 5).
        run.BotOnlyRounds = 0;
        var walked = run.Iterations.Any(i => i.HeadSha != null);
        switch (decision.Transition)
        {
            case ReviewGateTransition.FollowEdge when walked:
                // The executor follows the gate's approve edge: the approval status, then base-moved.
                run.Status = ReviewRunStatus.Queued;
                run.Stage = ReviewStage.Approval;
                run.WaitingOn = ReviewWaitingOn.Bot;
                break;
            case ReviewGateTransition.FollowEdge:
                run.Status = ReviewRunStatus.Approved;
                run.Stage = ReviewStage.Approval;
                run.WaitingOn = null;
                break;
            case ReviewGateTransition.StartIteration:
                ReviewPendingRounds.Clear(run);
                run.BehindHeadSha = null;
                run.BehindSince = null;
                run.BehindCommits = null;
                run.Round += 1;
                run.BotOnlyRounds = 0;
                run.Status = ReviewRunStatus.Queued;
                run.Stage = ReviewStage.Intake;
                run.WaitingOn = ReviewWaitingOn.Bot;
                run.SteerPrompt = steer;
                var iteration = Math.Max(run.Nodes.Select(n => n.Iteration).DefaultIfEmpty(0).Max(),
                    run.Iterations.Select(i => i.Iteration).DefaultIfEmpty(0).Max()) + 1;
                work.AddIteration(new ReviewIteration
                {
                    Id = Guid.NewGuid(),
                    RunId = run.Id,
                    Iteration = iteration,
                    Round = run.Round,
                    Trigger = "another-round",
                    StartedAt = now,
                });
                var pending = PendingIntake(run.Id, iteration, NextSequence(run));
                if (ReviewWorkflowRouting.Entry(workflow) is { } entry)
                {
                    pending.NodeId = entry.Id;
                    pending.Kind = entry.Kind;
                }
                work.AddNodeExecution(pending);
                break;
            case ReviewGateTransition.Close:
                ReviewPendingRounds.Clear(run);
                run.BehindHeadSha = null;
                run.BehindSince = null;
                run.BehindCommits = null;
                run.Status = ReviewRunStatus.Closed;
                run.Stage = ReviewStage.Done;
                run.WaitingOn = null;
                break;
        }

        run.UpdatedAt = now;
        // GitHub #135: the decision commits under the run's write lock (the lock a walk's save and a close take) and only while the
        // gate is still open, so of two racing decisions one wins and the other is refused; the winner posts the decision once.
        await using (var transaction = await unit.BeginAsync(ct, joinExisting: false))
        {
            var current = await LockOpenGateAsync(gate, ct);

            // CARD-2410: the early BehindHeadSha read is stale once a hold commits in the gap before this lock.
            // The tracked gate is already staged Done; the hold predicate has to see the locked row.
            if (request.Decision == ReviewGateDecision.Approve)
            {
                var behindHead = await work.RunBehindHeadShaAsync(run.Id, ct);
                if (behindHead is not null && IsBotRoundLimitHold(run, new ReviewGate
                    {
                        Status = current,
                        Kind = gate.Kind,
                        NodeId = gate.NodeId,
                        Iteration = gate.Iteration,
                    }))
                {
                    unit.Discard();
                    throw new ConflictException(
                        $"The PR head has moved to {ReviewIntake.Short(behindHead)}; Approve cannot accept the reviewed head. Ask for another round or close the review.",
                        "review_gate_head_moved");
                }
            }

            await unit.SaveAsync(ct);
            await transaction.CommitAsync(ct);
        }

        if (walked)
            await PostGateDecisionAsync(run, gate, request.Decision, ct);
        await PublishAsync(run.Id, ct);
        if (decision.Transition == ReviewGateTransition.StartIteration || (walked && decision.Transition == ReviewGateTransition.FollowEdge))
            executor.Wake();
        return await GetRunAsync(run.Id, ct);
    }

    /// <summary>GitHub #334: what an approval (or a dismissal) on the code host did for a run, and the gate to approve when it decides one.</summary>
    internal sealed record HostApprovalPlan(string Reason, bool Changed, Guid? ApproveGate = null, ReviewHostApprovalNote? Note = null);

    /// <summary>
    /// GitHub #334: verify the submitted approval against the open gate's iteration. Only a match on its
    /// reviewed head may go to DecideAsync. Mark dismissals on the gate that took the review.
    /// </summary>
    internal async Task<HostApprovalPlan> PlanHostApprovalAsync(Guid runId, ReviewHostReviewHint hint, CancellationToken ct)
    {
        var review = $"{hint.Login}'s review {hint.ReviewId}";
        var run = await store.FindRunAsync(Scope, runId, ReviewRunGraph.Detail, tracked: true, ct);
        if (run is null || ReviewRunActivityRule.IsTerminal(run.Status))
            return new($"{review}: the run is finished", false);
        if (hint.Dismissed)
        {
            var taken = run.Gates.Select(g => (Gate: g, Note: ReviewHostApproval.Read(g.HostApprovalJson)))
                .Where(x => x.Note is { DismissedAt: null } note && note.ReviewId == hint.ReviewId)
                .OrderByDescending(x => x.Gate.OpenedAt).FirstOrDefault();
            if (taken.Gate is null)
                return new($"{review} was dismissed; no gate took it", false);
            var stands = taken.Gate.Status == ReviewQueueItemStatus.Done
                ? "It had decided this gate; the decision stands. Ask for another round to look again."
                : "The gate stays open.";
            return await FlagHostApprovalAsync(taken.Gate.Id, taken.Note! with { DismissedAt = Now() }, stands, ct);
        }

        var mode = ReviewHostApproval.Mode(PolicyFor(run).ForRepo(run.Subject.Repo).Policy.AcceptHostApproval);
        if (mode == ReviewHostApproval.Ignore)
            return new($"{review} approved; Review:Policy:AcceptHostApproval is ignore", false);
        var gate = run.Gates.Where(g => g.Status != ReviewQueueItemStatus.Done && g.NodeId is not null
                && g.Kind is ReviewGateKind.ApprovalGate or ReviewGateKind.ReviewGate)
            .OrderByDescending(g => g.OpenedAt).FirstOrDefault();
        if (gate is null)
            return new($"{review} approved `{ReviewIntake.Short(hint.CommitSha ?? "")}`; no human gate is open (a gate that opens later reads the approvals)",
                false);
        var head = run.Iterations.FirstOrDefault(i => i.Iteration == gate.Iteration)?.HeadSha;
        if (string.IsNullOrWhiteSpace(head))
            return new($"{review}: gate {gate.NodeId} has no reviewed head", false);
        var binding = router.Resolve(run.Subject);
        var note = await ReviewHostApproval.EvaluateAsync(binding.Host, binding.Target, new ReviewHostApproval.Input(mode, run.Subject.AuthorLogin,
            head, run.Subject.OwnerTeams, run.Subject.OwnerUsers, new HashSet<string>(), Now(), hint), ct);
        if (note is null)
            return new($"{review}: could not verify this review as a current, eligible approval for gate {gate.NodeId}", false);
        var hostName = run.Subject.Host.ToString();
        if (ReviewHostApproval.Decides(note))
        {
            var workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
            if (AllowedDecisions(gate, workflow).Any(rule => rule.Decision == ReviewGateDecision.Approve))
                return new($"{ReviewHostApproval.Describe(note, hostName)}: approves gate {gate.NodeId}", true, gate.Id, note);
            return await FlagHostApprovalAsync(gate.Id, note with { Action = ReviewHostApproval.Flagged },
                "This gate has no approve decision, so it stays open.", ct);
        }

        return await FlagHostApprovalAsync(gate.Id, note, !string.Equals(note.CommitSha, head, StringComparison.OrdinalIgnoreCase)
            ? "That is not the reviewed head, so the gate stays open."
            : "The gate stays open: Review:Policy:AcceptHostApproval is flag.", ct);
    }

    /// <summary>
    /// GitHub #334: shows an approval on the code host on a gate (the gate, the queue and the run page read it) and says so on the PR once;
    /// the same approval with the same outcome again changes nothing.
    /// </summary>
    internal async Task<HostApprovalPlan> FlagHostApprovalAsync(Guid gateId, ReviewHostApprovalNote note, string outcome, CancellationToken ct)
    {
        var gate = await work.GetGateTrackedAsync(gateId, ct);
        var run = await store.FindRunAsync(Scope, gate.RunId, ReviewRunGraph.Subject, tracked: true, ct)
            ?? throw reads.NotFound("Review gate", gateId);
        var hostName = run.Subject.Host.ToString();
        var said = ReviewHostApproval.Describe(note, hostName);
        if (ReviewHostApproval.Read(gate.HostApprovalJson) is { } previous && previous.ReviewId == note.ReviewId && previous.Action == note.Action
            && (previous.DismissedAt is null) == (note.DismissedAt is null))
            return new($"{said}: already shown on gate {gate.NodeId}", false);
        gate.HostApprovalJson = ReviewHostApproval.Serialize(note);
        run.UpdatedAt = Now();
        await unit.SaveAsync(ct);
        if (run.Subject.PrNumber is not null && !run.DryRun)
        {
            var body = ReviewGateSummary.HostApprovalBody(gate.Kind, $"{ReviewHostApproval.Sentence(note, hostName)} {outcome}",
                ReviewRunUrl.Create(settings.Value.PublicBaseUrl, run.Id));
            try
            {
                var binding = router.Resolve(run.Subject);
                if (binding.Host.Capabilities.CanPostConversation)
                    await binding.Host.PostConversationCommentAsync(binding.Target, body, ct);
            }
            catch (CodeHostException ex)
            {
                logger?.LogWarning("Review run {RunId}: the approval note on gate {GateId} was not posted to the code host: {Message}", run.Id, gate.Id,
                    ex.Message);
            }
        }

        await PublishAsync(run.Id, ct);
        return new($"{said}: shown on gate {gate.NodeId}. {outcome}", true);
    }

    /// <summary>
    /// GitHub #192: a person decides a learn proposal's gate (it sits on the signals' run, which may be finished; the run itself does not
    /// change). Approve merges a gated proposal's pull request once its other proposals passed or were approved; close rejects it. Who
    /// decides changes review configuration for the repo, so it is a review policy administrator.
    /// </summary>
    private async Task<ReviewRunDetailDto> DecideLearnProposalAsync(ReviewGate gate, GateDecisionRequest request, CancellationToken ct)
    {
        if (!ReviewPolicyService.IsPolicyAdmin(reads, viewer))
            throw new ForbiddenException("A learn proposal changes review configuration; a review policy administrator decides its gate.",
                "review_gate_not_decider");
        if (request.Decision is not (ReviewGateDecision.Approve or ReviewGateDecision.Close))
            throw new ConflictException($"Gate {gate.Id} does not allow {request.Decision}.", "review_gate_decision_not_allowed");
        var tracked = await work.GetGateTrackedAsync(gate.Id, ct);
        var now = Now();
        (tracked.Status, tracked.Decision, tracked.DecidedAt, tracked.DecidedBy, tracked.DecidedViaByoaKeyId) =
            (ReviewQueueItemStatus.Done, request.Decision, now, viewer.Login, viewer.ByoaKeyId);
        tracked.SteerPrompt = string.IsNullOrWhiteSpace(request.SteerPrompt) ? null : request.SteerPrompt.Trim();
        await Learn.ReviewLearnMerges.DecideAsync(work.LearnMerges, router, settings.Value, tracked, request.Decision,
            viewer.Login, now, ct);
        await unit.SaveAsync(ct);
        await PublishAsync(gate.RunId, ct);
        return await GetRunAsync(gate.RunId, ct);
    }

    /// <summary>
    /// GitHub #228: a person settles the disputes the adjudicator escalated. Approve upholds them: each listed finding still disputed is
    /// dismissed (a blocker cleared with NotABlocker) with the dispute's reason, and a learn signal records it. AnotherRound keeps the
    /// findings: they are open again. Close leaves them as they are, settled so the adjudicator does not ask again. Every finding gets a
    /// reply on its thread. The PR author may not decide (unless the repo lets authors decide gates), and the run's repo permission
    /// rule applies, as for any gate. GitHub #336: <see cref="GateDecisionRequest.Findings"/> decides listed findings one by one (the
    /// request's decision covers the rest), each decision is recorded on its finding's reason, and a finding already settled another
    /// way is left as it is and marked settled.
    /// </summary>
    private async Task<ReviewRunDetailDto> DecideDisputedFindingsAsync(ReviewGate gate, GateDecisionRequest request, CancellationToken ct)
    {
        var run = await store.FindRunAsync(Scope, gate.RunId, ReviewRunGraph.Subject, tracked: true, ct)
            ?? throw reads.NotFound("Review gate", gate.Id);
        if (run.Status is ReviewRunStatus.Closed or ReviewRunStatus.Merged)
            throw new ConflictException($"Review run {run.Id} is {run.Status}.", "review_run_finished");
        var gateSubject = await GateSubjectAsync(run.Subject.Host, run.Subject.Repo, run.Subject.AuthorLogin, ct);
        if (CannotDecideReason(gate, gateSubject with { PermissionRefusal = null }, hasDecisions: true) is { } reason)
            throw new ForbiddenException(reason, "review_gate_not_decider");
        if (gateSubject.PermissionRefusal is { } refusal)
            throw new ForbiddenException(refusal, "review_gate_repo_permission");
        if (!Enum.IsDefined(request.Decision))
            throw new ConflictException($"Gate {gate.Id} does not allow {request.Decision}.", "review_gate_decision_not_allowed");

        var tracked = await work.GetGateTrackedAsync(gate.Id, ct);
        var now = Now();
        var who = viewer.Login + ReviewViewer.Via(viewer.ByoaKeyId);
        var keys = ReviewDisputes.GateFindingKeys(tracked);
        if (request.Findings is { Count: > 0 } perFinding)
        {
            if (perFinding.Keys.FirstOrDefault(k => !keys.Contains(k, StringComparer.Ordinal)) is { } unknown)
                throw new ValidationException("findings", $"{unknown} is not listed on this disputed findings gate.");
            if (perFinding.Values.Where(d => !Enum.IsDefined(d)).Select(d => (ReviewGateDecision?)d).FirstOrDefault() is { } bad)
                throw new ConflictException($"Gate {gate.Id} does not allow {bad}.", "review_gate_decision_not_allowed");
        }

        var findings = await work.FindingsWithEventsByKeysTrackedAsync(run.Id, keys, ct);
        var waiting = ReviewDisputes.GateFindingKeys(tracked, unsettledOnly: true).ToHashSet(StringComparer.Ordinal);
        foreach (var finding in findings.Where(f => waiting.Contains(f.Key) && f.Status == ReviewFindingStatus.Disputed).OrderBy(f => f.Key))
        {
            var decision = request.Findings is not null && request.Findings.TryGetValue(finding.Key, out var chosen) ? chosen : request.Decision;
            ReviewDisputes.MarkDecided(tracked, finding.Key, decision switch
            {
                ReviewGateDecision.Approve => ReviewDisputes.Upheld,
                ReviewGateDecision.AnotherRound => ReviewDisputes.Kept,
                _ => ReviewDisputes.Closed,
            }, viewer.Login, now);
            switch (decision)
            {
                case ReviewGateDecision.Approve:
                {
                    var category = ReviewDisputes.CategoryOf(finding);
                    var dispute = ReviewDisputes.LatestDispute(finding);
                    var evt = Apply(finding, new FindingResponseRequest(
                        finding.Severity == ReviewSeverity.Blocker ? ReviewFindingAction.NotABlocker : ReviewFindingAction.Dismiss, category,
                        ReviewDismissScope.Instance,
                        $"Dispute upheld on the disputed findings gate by {who} ({ReviewDisputes.CategoryText(category)}).\n\n{ReviewDisputes.Marker(ReviewDisputes.Upheld)}"));
                    work.AddLearnSignal(new ReviewLearnSignal
                    {
                        Id = Guid.NewGuid(),
                        Kind = ReviewDisputes.SignalKind,
                        RunId = run.Id,
                        FindingId = finding.Id,
                        FindingEventId = dispute?.Id ?? evt.Id,
                        FindingKey = finding.Key,
                        Repo = run.Subject.Repo,
                        PrNumber = run.Subject.PrNumber,
                        CheckId = finding.CheckId,
                        Outcome = category == ReviewReasonCategory.FalsePositive ? ReviewReplyIntent.FalsePositive : ReviewReplyIntent.ByDesign,
                        SourceUrl = finding.ExternalThreadUrl,
                        SourceCommentId = dispute?.ImportedCommentId,
                        ActorLogin = viewer.Login,
                        Classifier = "user",
                        CreatedAt = now,
                    });
                    break;
                }
                case ReviewGateDecision.AnotherRound:
                    Apply(finding, new FindingResponseRequest(ReviewFindingAction.Reply,
                        Text: $"Kept open on the disputed findings gate by {who}: the finding stands. {ReviewDisputes.HowToAccept(finding)}\n\n{ReviewDisputes.Marker(ReviewDisputes.Kept)}"));
                    finding.Status = ReviewFindingStatus.Open;
                    break;
                default:
                    Apply(finding, new FindingResponseRequest(ReviewFindingAction.Reply,
                        Text: $"The disputed findings gate was closed by {who} with no change: the finding stays disputed. {ReviewDisputes.HowToAccept(finding)}\n\n{ReviewDisputes.Marker(ReviewDisputes.Closed)}"));
                    break;
            }
        }

        // A listed finding settled before this decision (its page, its thread, the fix check) is marked so, not decided again.
        ReviewDisputes.Reconcile(tracked, findings, now, close: false);
        (tracked.Status, tracked.Decision, tracked.DecidedAt, tracked.DecidedBy, tracked.DecidedViaByoaKeyId) =
            (ReviewQueueItemStatus.Done, request.Decision, now, viewer.Login, viewer.ByoaKeyId);
        tracked.SteerPrompt = string.IsNullOrWhiteSpace(request.SteerPrompt) ? null : request.SteerPrompt.Trim();
        // A gate decision is human involvement: the bot-only counter starts again (design 5).
        run.BotOnlyRounds = 0;
        run.UpdatedAt = now;
        await unit.SaveAsync(ct);
        await PublishAsync(run.Id, ct);
        return await GetRunAsync(run.Id, ct);
    }

    /// <summary>
    /// GitHub #135: a decided approval or review gate says so on the PR: approved by whom, another round with its steer, or closed.
    /// Called once, by the request whose decision committed (<see cref="DecideAsync"/>), so the post is once per gate decision. A
    /// dry run records it instead. Best effort: a host without conversation comments or a refused post leaves the decision as it is.
    /// </summary>
    private async Task PostGateDecisionAsync(ReviewRun run, ReviewGate gate, ReviewGateDecision decision, CancellationToken ct)
    {
        if (gate.Kind == ReviewGateKind.MergeGate || run.Subject.PrNumber is null)
            return;
        // GitHub #334: a decision an approval on the code host made says whose review, and which head it approved.
        var hostApproval = ReviewHostApproval.Read(gate.HostApprovalJson) is { } seen && ReviewHostApproval.Decides(seen)
            && string.Equals(seen.Login, gate.DecidedBy, StringComparison.OrdinalIgnoreCase) && decision == ReviewGateDecision.Approve ? seen : null;
        var hostName = run.Subject.Host.ToString();
        var body = ReviewGateSummary.DecisionBody(gate.Kind, decision, gate.DecidedBy ?? viewer.Login,
            hostApproval is not null ? ReviewHostApproval.Via(hostApproval, hostName) : ReviewViewer.Via(gate.DecidedViaByoaKeyId),
            gate.SteerPrompt, run.Round, ReviewRunUrl.Create(settings.Value.PublicBaseUrl, run.Id),
            hostApproval is null ? null : ReviewHostApproval.Sentence(hostApproval, hostName));
        if (ReviewPostGuard.SkipEmpty(body, logger, run.Id, $"decision on gate {gate.Id}"))
            return;
        try
        {
            var binding = router.Resolve(run.Subject);
            var host = run.DryRun ? new ReviewDryRunCodeHost(binding.Host, run, Now) : binding.Host;
            if (!host.Capabilities.CanPostConversation)
                return;
            await host.PostConversationCommentAsync(binding.Target, body, ct);
            if (run.DryRun)
                await unit.SaveAsync(ct);
        }
        catch (CodeHostException ex)
        {
            logger?.LogWarning("Review run {RunId}: the decision on gate {GateId} was not posted to the code host: {Message}", run.Id, gate.Id, ex.Message);
        }
    }

    private async Task<ReviewGate> OpenGateAsync(Guid gateId, CancellationToken ct)
    {
        var gate = await store.FindGateAsync(Scope, gateId, ct)
            ?? throw reads.NotFound("Review gate", gateId);
        if (gate.Status == ReviewQueueItemStatus.Done)
            throw new ConflictException($"Review gate {gateId} is already decided.", "review_gate_decided");
        return gate;
    }

    // Decisions, assignments and passes share the run lock. The executor relies on the assignee
    // recorded at decision time, so a stale queue write must never change a decided gate.
    private async Task<ReviewQueueItemStatus> LockOpenGateAsync(ReviewGate gate, CancellationToken ct)
    {
        await work.LockRunWriteAsync(gate.RunId, ct);
        var current = await work.GateStatusAsync(gate.Id, ct);
        if (current == ReviewQueueItemStatus.Done)
        {
            unit.Discard();
            throw new ConflictException($"Review gate {gate.Id} is already decided.", "review_gate_decided");
        }
        return current;
    }

    private async Task SaveGateAssignmentAsync(ReviewGate gate, CancellationToken ct)
    {
        var run = await store.FindRunAsync(Scope, gate.RunId, ReviewRunGraph.Run, tracked: true, ct)
            ?? throw reads.NotFound("Review gate", gate.Id);
        await using (var transaction = await unit.BeginAsync(ct, joinExisting: false))
        {
            await LockOpenGateAsync(gate, ct);
            run.UpdatedAt = Now();
            await unit.SaveAsync(ct);
            await transaction.CommitAsync(ct);
        }
        await PublishAsync(gate.RunId, ct);
    }

    private static IReadOnlyList<ReviewGateRule> AllowedDecisions(ReviewGate gate, WorkflowDefinition workflow)
    {
        if (gate.NodeId is { } id && workflow.Node(id) is { Kind: ReviewNodeKind.Gate } node)
            return node.Decisions.Select(ReviewGateRule.Find).OfType<ReviewGateRule>().ToArray();
        // GitHub #192: a learn proposal's gate is approved (its pull request merges) or closed (the proposal is rejected).
        if (gate.Kind == ReviewGateKind.LearnProposal)
            return ReviewGateRule.All.Where(rule => rule.Decision is ReviewGateDecision.Approve or ReviewGateDecision.Close).ToArray();
        // GitHub #228: a disputed findings gate is upheld (Approve), kept (AnotherRound) or closed with no change (Close).
        return gate.Kind is ReviewGateKind.ReviewGate or ReviewGateKind.ApprovalGate or ReviewGateKind.DisputedFindings ? ReviewGateRule.All : [];
    }

    /// <summary>Why the viewer may not decide this gate, or null (design 11.10: not the author).</summary>
    /// <summary>
    /// A gate's repo and the author it refuses: none where the policy lets the author decide
    /// (<see cref="ReviewPolicySettings.AuthorMayDecideRepos"/>).
    /// </summary>
    /// <param name="PermissionRefusal">CARD-2196: why the header-viewer permission check refuses this viewer, or null.</param>
    public readonly record struct GateSubject(string Repo, string RefusedAuthor, string? PermissionRefusal = null);

    private GateSubject GateAuthor(string repo, string authorLogin) => new(repo, policy.Value.AuthorMayDecide(repo) ? "" : authorLogin);

    private string? CannotDecideReason(ReviewGate gate, GateSubject subject, bool hasDecisions)
    {
        if (gate.Status == ReviewQueueItemStatus.Done)
            return "Already decided";
        if (RefusedViewerReason(hasDecisions ? subject : subject with { PermissionRefusal = null }) is { } refusal)
            return refusal;
        // TODO(review-engine trust): deciders must also be at or above the gate's trust threshold (design 11.9, 11.10).
        return hasDecisions ? null : "This gate's decisions are not supported yet";
    }

    /// <summary>Why this viewer may not decide on the subject at all: its author, or no permission on the repo.</summary>
    private string? RefusedViewerReason(GateSubject subject) =>
        subject.RefusedAuthor.Length > 0 && string.Equals(viewer.Login, subject.RefusedAuthor, StringComparison.OrdinalIgnoreCase)
            ? "You are the author"
            : subject.PermissionRefusal;

    // ---- KPIs ----

    public async Task<ReviewKpisDto> GetKpisAsync(CancellationToken ct)
    {
        var today = new DateTime(Now().Date.Ticks, DateTimeKind.Utc);
        var totals = await store.KpisAsync(Scope, today, ActiveStatuses, AcceptedStatuses, ct);
        return new ReviewKpisDto(
            totals.InReview,
            totals.WaitingOnHumans,
            Math.Round(totals.AverageRounds, 2),
            totals.CostToday,
            totals.Accepted == 0 ? null : Math.Round(totals.TotalCost / totals.Accepted, 4),
            totals.Usage.OrderByDescending(u => u.Calls)
                .Select(u => new ModelUsageDto(u.Model!, u.Provider ?? "", u.Transport ?? ReviewTransport.Http, u.Calls, u.Cost))
                .ToList());
    }

    // ---- Mapping ----

    private readonly record struct FindingCounts(int Open, int Blockers, int BelowBar = 0, int Advice = 0, int Majors = 0, int Minors = 0, int Nits = 0);

    private async Task<Dictionary<Guid, FindingCounts>> FindingCountsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct)
    {
        var rows = await work.OpenFindingCountsAsync(runIds, OpenStatuses, ct);
        return rows.ToDictionary(r => r.RunId, r => new FindingCounts(r.Open, r.Blockers, r.BelowBar, r.Advice, r.Majors, r.Minors, r.Nits));
    }

    /// <summary>
    /// Actual (API calls) and estimated (seat API-equivalent, D-20) cost per run, from its node executions; GitHub #279: and the part
    /// of both that superseded executions spent.
    /// </summary>
    private readonly record struct RunCosts(decimal Actual, decimal Estimated, decimal Superseded = 0m);

    private async Task<Dictionary<Guid, RunCosts>> CostsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct)
    {
        var rows = await work.RunCostsAsync(runIds, ct);
        return rows.GroupBy(r => r.RunId).ToDictionary(g => g.Key, g => new RunCosts(
            g.Where(r => !r.Estimated).Sum(r => r.Cost), g.Where(r => r.Estimated).Sum(r => r.Cost), g.Where(r => r.Superseded).Sum(r => r.Cost)));
    }

    private async Task<List<ReviewRunSummaryDto>> SummariesAsync(List<ReviewRun> runs, CancellationToken ct)
    {
        var ids = runs.Select(r => r.Id).ToList();
        var counts = await FindingCountsAsync(ids, ct);
        var costs = await CostsAsync(ids, ct);
        var models = (await work.RunModelsAsync(ids, ct))
            .GroupBy(m => m.RunId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(m => m.Model!).Order(StringComparer.Ordinal).ToList());
        var open = (await work.OpenGatesOfRunsAsync(ids, ct))
            .GroupBy(g => g.RunId).ToDictionary(g => g.Key, g => g.ToList());
        // GitHub #226: who each open gate's ask is addressed to by name, for the runs list's "Waiting for me".
        var openGateIds = open.Values.SelectMany(g => g).Select(g => g.Id.ToString("D")).ToList();
        var recipients = openGateIds.Count == 0 ? [] : await work.OpenGateAskRecipientsAsync(AskSubjectKinds.ReviewGate, openGateIds, ct);
        var addressed = recipients.GroupBy(x => x.SubjectId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(x => x.Login).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        // GitHub #361: and who it asks for themselves (assigned, a named code owner), apart from team members and the starter.
        var personally = recipients.Where(x => ReviewGateAskReasons.IsPersonal(x.Reason)).GroupBy(x => x.SubjectId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(x => x.Login).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        var gates = new Dictionary<Guid, ReviewOpenGateDto?>();
        var pinned = new Dictionary<Guid, WorkflowDefinition>();
        foreach (var run in runs.Where(r => open.ContainsKey(r.Id)))
        {
            var selected = ReviewOpenGateDto.Newest(open[run.Id])!;
            var needsRights = selected.Kind is ReviewGateKind.ReviewGate or ReviewGateKind.ApprovalGate
                && (run.BehindHeadSha is not null || ReviewPendingRounds.Dto(run, paused: false) is not null);
            WorkflowDefinition? workflow = null;
            if (needsRights || ReviewOpenGateDto.IsCustom(selected.Kind, selected.NodeId))
            {
                var key = run.WorkflowRevisionId ?? Guid.Empty;
                if (!pinned.TryGetValue(key, out workflow))
                    pinned[key] = workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
            }

            var gate = ReviewOpenGateDto.From(selected, workflow);
            if (needsRights)
            {
                var subject = await GateSubjectAsync(run.Subject.Host, run.Subject.Repo, run.Subject.AuthorLogin, ct);
                var rights = ToDto(selected, subject, workflow!);
                gate = gate with
                {
                    AllowedDecisions = rights.AllowedDecisions,
                    ViewerCanDecide = rights.ViewerCanDecide,
                    ViewerCannotDecideReason = rights.ViewerCannotDecideReason,
                };
            }
            gates[run.Id] = gate with
            {
                AddressedTo = addressed.GetValueOrDefault(gate.Id.ToString("D")) ?? [],
                AddressedPersonally = personally.GetValueOrDefault(gate.Id.ToString("D")) ?? [],
            };
        }

        var executingIds = runs.Where(IsExecuting).Select(r => r.Id).ToList();
        var liveNodes = await work.LiveNodesAsync(executingIds, ct);
        var activity = (await ReadLiveExecutionsAsync(liveNodes, includeUsage: false, ct)).Values.ToLookup(n => n.RunId);
        // GitHub #285: why each failed run failed, for the runs list's "Failed" section.
        var failedIds = runs.Where(r => r.Status == ReviewRunStatus.Failed).Select(r => r.Id).ToList();
        var failures = (await work.FailedNodesAsync(failedIds, ct)).ToLookup(n => n.RunId);
        var paused = await PausesAsync(runs, ct);
        var summaries = runs.Select(r => ToSummary(r, counts.GetValueOrDefault(r.Id), costs.GetValueOrDefault(r.Id), models.GetValueOrDefault(r.Id) ?? [],
                gates.GetValueOrDefault(r.Id), ActiveExecutions(activity[r.Id]), r.Status == ReviewRunStatus.Failed ? FailureReason(failures[r.Id]) : null,
                paused.GetValueOrDefault(r.Id)))
            .ToList();
        await SetQueueAsync(summaries, ct);
        await SetIgnoresAsync(summaries, ct);
        return summaries;
    }

    /// <summary>GitHub #293: each queued run's place in the executor's queue (read once, only when a queued run is listed).</summary>
    private async Task SetQueueAsync(IReadOnlyList<ReviewRunSummaryDto> summaries, CancellationToken ct)
    {
        if (!summaries.Any(s => s.Status == ReviewRunStatus.Queued))
            return;
        var places = ReviewRunQueue.Places(await store.QueuedRunsAsync(ct));
        foreach (var summary in summaries.Where(s => s.Status == ReviewRunStatus.Queued))
            summary.Queue = places.GetValueOrDefault(summary.Id);
    }

    /// <summary>
    /// CARD-2540 (GitHub #297): each live pull request run's pause, from its PR's active <c>updates</c> override (one query for the
    /// page). A dry run takes no automatic rounds, so it shows none.
    /// </summary>
    private async Task<Dictionary<Guid, ReviewRunPauseDto>> PausesAsync(IReadOnlyCollection<ReviewRun> runs, CancellationToken ct)
    {
        var prs = runs.Where(r => !r.DryRun && r.GitHubRepositoryKey is not null && r.GitHubPrNumber is not null)
            .Select(r => (RepositoryKey: r.GitHubRepositoryKey!, Pr: r.GitHubPrNumber!.Value)).Distinct().ToList();
        if (prs.Count == 0)
            return [];
        var pauses = (await work.ActivePausesAsync(prs, ct)).GroupBy(p => (p.RepositoryId, Pr: p.Pr!.Value))
            .ToDictionary(g => g.Key, g => ReviewRunPauseDto.Of(ReviewPause.Of(g)!));
        return runs.Where(r => !r.DryRun && r.GitHubRepositoryKey is not null && r.GitHubPrNumber is not null)
            .Select(r => (r.Id, Pause: pauses.GetValueOrDefault((r.GitHubRepositoryKey!, r.GitHubPrNumber!.Value))))
            .Where(x => x.Pause is not null).ToDictionary(x => x.Id, x => x.Pause!);
    }

    private static bool IsExecuting(ReviewRun run) => run.Status is ReviewRunStatus.Queued or ReviewRunStatus.Running;

    private sealed record LiveExecution(Guid RunId, NodeExecutionDto Execution);

    // The executor parks between polls. Resolve reviewer handles against task telemetry for the read model.
    private async Task<Dictionary<Guid, LiveExecution>> ReadLiveExecutionsAsync(
        IEnumerable<ReviewNodeExecution> nodes, bool includeUsage, CancellationToken ct)
    {
        var candidates = nodes.Where(n => n.Status == ReviewNodeStatus.Running
            || (n.ItemKey != null && n.Status == ReviewNodeStatus.Waiting))
            .ToList();
        var handles = candidates.Where(n => n.ItemKey != null)
            .ToDictionary(n => n.Id, n => ReviewWalk.Output<ReviewerOutput>(n)?.Handle);
        var taskIds = handles.Values.Select(h => Guid.TryParse(h, out var id) ? id : (Guid?)null)
            .OfType<Guid>().Distinct().ToList();
        var tasks = await work.LiveTasksAsync(taskIds, ct);
        var tasksById = tasks.ToDictionary(t => t.Id);
        var result = new Dictionary<Guid, LiveExecution>();
        var usage = work.Usage;
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var n in candidates)
        {
            var execution = ToDto(n);
            var handle = handles.GetValueOrDefault(n.Id);
            if (Guid.TryParse(handle, out var taskId) && tasksById.TryGetValue(taskId, out var task))
            {
                execution = execution with
                {
                    Status = task.Status switch
                    {
                        AgentTaskStatus.Working => ReviewNodeStatus.Running,
                        AgentTaskStatus.Queued or AgentTaskStatus.Dispatched => ReviewNodeStatus.Pending,
                        _ => ReviewNodeStatus.Waiting,
                    },
                    StartedAt = task.DispatchedAt,
                    ReviewerTaskId = task.AgentSessionId is not null ? task.Id : null,
                    Model = task.RequestedModelAlias ?? $"{task.AgentKind} {task.ModelLevel}",
                    InputTokens = task.InputTokens,
                    OutputTokens = task.OutputTokens,
                };
                if (includeUsage && task.Status == AgentTaskStatus.Working
                    && task.AgentSessionId is { } sessionId && task.DispatchedAt is { } dispatchedAt)
                {
                    var spend = await DelegationUsageRollup.ForSessionAsync(
                        usage, sessionId, task.AgentKind, dispatchedAt, now, ct);
                    execution = execution with
                    {
                        InputTokens = spend.TotalInputTokens,
                        OutputTokens = spend.OutputTokens,
                    };
                }
            }
            else if (handle?.StartsWith(CliReviewAgentRunner.HandlePrefix, StringComparison.Ordinal) == true)
            {
                var activity = cliReviewers?.GetActivity(handle);
                execution = execution with
                {
                    Status = activity?.Status ?? ReviewNodeStatus.Waiting,
                    StartedAt = activity?.StartedAt,
                    Model = activity?.Model ?? execution.Model,
                    InputTokens = activity?.InputTokens ?? execution.InputTokens,
                    OutputTokens = activity?.OutputTokens ?? execution.OutputTokens,
                };
            }
            else if (handle is null && n.ItemKey != null && n.Status == ReviewNodeStatus.Waiting)
                execution = execution with { Status = ReviewNodeStatus.Pending };

            result.Add(n.Id, new LiveExecution(n.RunId, execution));
        }
        return result;
    }

    private static IReadOnlyList<ReviewActiveExecutionDto> ActiveExecutions(IEnumerable<LiveExecution> live) =>
        live.Select(n => n.Execution).Where(n => n.Status == ReviewNodeStatus.Running)
            .DistinctBy(n => (n.NodeId, n.ItemKey))
            .OrderBy(n => n.StartedAt).ThenBy(n => n.NodeId, StringComparer.Ordinal).ThenBy(n => n.ItemKey, StringComparer.Ordinal)
            .Select(n => new ReviewActiveExecutionDto(n.NodeId, n.ItemKey, n.StartedAt)).ToList();

    /// <summary>
    /// GitHub #285: a failed run's reason in one line: the latest failed node and the first line of what it reported, at most 200
    /// characters; null when no node failed (the run failed between nodes).
    /// </summary>
    internal static string? FailureReason(IEnumerable<ReviewNodeExecution> nodes)
    {
        var failed = nodes.Where(n => n.Status == ReviewNodeStatus.Failed)
            .OrderByDescending(n => n.CompletedAt ?? n.StartedAt ?? DateTime.MinValue).ThenByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence)
            .FirstOrDefault();
        if (failed is null)
            return null;
        var line = (failed.Summary ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        var text = string.IsNullOrEmpty(line) ? failed.NodeId : $"{failed.NodeId}: {line}";
        return text.Length <= 200 ? text : text[..199] + "\u2026";
    }

    private static ReviewRunSummaryDto ToSummary(ReviewRun run, FindingCounts counts, RunCosts costs, IReadOnlyList<string> models,
        ReviewOpenGateDto? openGate, IReadOnlyList<ReviewActiveExecutionDto> activeExecutions, string? failureReason,
        ReviewRunPauseDto? paused = null) => new()
    {
        Id = run.Id,
        Subject = ToDto(run.Subject) with { OwnersSource = ReviewIntake.OwnersSource(run.Nodes) },
        Status = run.Status,
        Stage = run.Stage,
        Round = run.Round,
        BotOnlyRounds = run.BotOnlyRounds,
        NeedsHumanApproval = run.NeedsHumanApproval,
        OpenFindings = counts.Open,
        OpenBlockers = counts.Blockers,
        OpenBelowBar = counts.BelowBar,
        OpenAdvice = counts.Advice,
        OpenMajors = counts.Majors,
        OpenMinors = counts.Minors,
        OpenNits = counts.Nits,
        Models = models,
        CostUsd = costs.Actual + costs.Estimated,
        CostActualUsd = costs.Actual,
        CostEstimatedUsd = costs.Estimated,
        CostSupersededUsd = costs.Superseded,
        BlastRadius = run.BlastReach is { } reach
            ? new BlastRadiusDto(reach, run.BlastExternalContract ?? 1, run.BlastData ?? 1, run.BlastRollbackAtRelease ?? 1,
                run.BlastReversalAfterMonths ?? 1, run.BlastExposure ?? 1)
            : null,
        StartedAt = run.StartedAt,
        UpdatedAt = run.UpdatedAt,
        WaitingOn = run.WaitingOn,
        OpenGate = openGate,
        ActiveExecutions = activeExecutions,
        DryRun = run.DryRun,
        ModelCache = run.ModelCache,
        CredentialProfile = run.CredentialProfile,
        Eval = ReviewRunEvalDto.Of(run),
        FailureReason = failureReason,
        BehindHeadSha = run.BehindHeadSha,
        BehindSince = run.BehindSince,
        BehindCommits = run.BehindHeadSha is null ? null : run.BehindCommits,
        PendingRound = ReviewPendingRounds.Dto(run, paused is not null),
        TriggerPolicyReason = run.TriggerPolicyReason,
        Paused = paused,
        Checks = ReviewChecksWait.Snapshot(run.ChecksJson, run.Subject.HeadSha) is { } checks
            // GitHub #333: the latest head's checks belong to the head the run is behind now.
            ? checks.Latest is { } latest && !string.Equals(latest.HeadSha, run.BehindHeadSha, StringComparison.OrdinalIgnoreCase) ? checks with { Latest = null } : checks
            : null,
    };

    private ReviewRunDetailDto ToDetail(
        ReviewRun run, FindingCounts counts, RunCosts costs, WorkflowDefinition workflow, bool existing, GateSubject gateSubject,
        IReadOnlyDictionary<Guid, LiveExecution> live, int foundByOthers, ReviewRunPauseDto? paused,
        int? usualRoundSeconds)
    {
        var models = run.Nodes.Where(n => n.Model != null).Select(n => n.Model!).Distinct().Order(StringComparer.Ordinal).ToList();
        var summary = ToSummary(run, counts, costs, models, ReviewOpenGateDto.From(run.Gates, workflow), ActiveExecutions(live.Values),
            run.Status == ReviewRunStatus.Failed ? FailureReason(run.Nodes) : null, paused);
        var shadow = Execution.ReviewShadowReview.Of(run);
        return new ReviewRunDetailDto
        {
            Id = summary.Id,
            Subject = summary.Subject,
            Status = summary.Status,
            Stage = summary.Stage,
            Round = summary.Round,
            BotOnlyRounds = summary.BotOnlyRounds,
            NeedsHumanApproval = summary.NeedsHumanApproval,
            OpenFindings = summary.OpenFindings,
            OpenBlockers = summary.OpenBlockers,
            OpenBelowBar = summary.OpenBelowBar,
            OpenAdvice = summary.OpenAdvice,
            Models = summary.Models,
            CostUsd = summary.CostUsd,
            CostActualUsd = summary.CostActualUsd,
            CostEstimatedUsd = summary.CostEstimatedUsd,
            CostSupersededUsd = summary.CostSupersededUsd,
            BlastRadius = summary.BlastRadius,
            StartedAt = summary.StartedAt,
            UpdatedAt = summary.UpdatedAt,
            WaitingOn = summary.WaitingOn,
            OpenGate = summary.OpenGate,
            ActiveExecutions = summary.ActiveExecutions,
            DryRun = summary.DryRun,
            ModelCache = summary.ModelCache,
            CredentialProfile = summary.CredentialProfile,
            Eval = summary.Eval,
            FailureReason = summary.FailureReason,
            BehindHeadSha = summary.BehindHeadSha,
            BehindSince = summary.BehindSince,
            BehindCommits = summary.BehindCommits,
            PendingRound = summary.PendingRound,
            TriggerPolicyReason = summary.TriggerPolicyReason,
            Paused = summary.Paused,
            // GitHub #283 (found by #284's test): the run page reads the checks too.
            Checks = summary.Checks,
            CacheSavedUsd = run.Nodes.Sum(n => n.CacheSavedUsd),
            ConfigBundles = Layers.ReviewConfigBundleStamp.Read(run.ConfigBundles),
            WorkflowHash = run.WorkflowHash,
            PolicyHash = run.PolicyHash,
            DryRunWrites = ReviewDryRunCodeHost.Read(run),
            FoundByOthers = foundByOthers,
            UsualRoundSeconds = usualRoundSeconds,
            StoppedRound = StoppedRound(run),
            SmallPushLines = run.Subject.PrNumber is null ? null
                : ReviewEarlierApproval.Limit(PolicyFor(run).ForRepo(run.Subject.Repo).Policy.SmallPushLines),
            Existing = existing,
            Categories = run.Categories,
            WorkflowRevisionId = run.WorkflowRevisionId,
            PendingWorkflowRevisionId = run.PendingWorkflowRevisionId,
            Iterations = run.Iterations.OrderBy(i => i.Iteration)
                .Select(i => new ReviewIterationDto(i.Iteration, i.Round, i.Trigger, i.StartedAt, i.BaseSha, i.HeadSha)).ToList(),
            Nodes = run.Nodes.OrderBy(n => n.Iteration).ThenBy(n => n.StartedAt ?? DateTime.MaxValue).ThenBy(n => n.NodeId, StringComparer.Ordinal)
                .ThenBy(n => n.ItemKey, StringComparer.Ordinal)
                .Select(n => live.GetValueOrDefault(n.Id)?.Execution ?? ToDto(n)).ToList(),
            Gates = run.Gates.OrderBy(g => g.OpenedAt).Select(g => ToDto(g, gateSubject, workflow) with
            {
                CanUndo = RefusedViewerReason(gateSubject) is null && CannotUndoReason(run, g) is null,
            }).ToList(),
            // GitHub #201: the reviewer calls' turns and tool calls, called out at the run's effective CostTurnsWarnAt.
            ReviewerActivity = ReviewReviewerActivityDto.From(Execution.ReviewReviewerActivity.From(run),
                Execution.ReviewCostDisplay.TurnsWarnAtOf(PolicyFor(run).ForRepo(run.Subject.Repo).Policy), run.Id),
            // GitHub #233: the cost footer's headline, round bullets and run totals, as the PR bodies lay them out.
            CostFooter = Execution.ReviewRunUsage.RunPageFooter(run, workflow, Now(), PolicyFor(run).ForRepo(run.Subject.Repo).Policy),
            // GitHub #172 follow-up: the context metrics each iteration's collate recorded, so API-started runs carry them too.
            ContextMetrics = Execution.ReviewContextMetrics.Of(run),
            DiffCoverage = Execution.ReviewDiffCoverage.Of(run),
            // GitHub #210: the shadow review, kept apart from the run's findings.
            ShadowFindings = shadow.Findings,
            ShadowChecks = shadow.Checks,
        };
    }

    public static ReviewSubjectDto ToDto(ReviewSubject s) => new(
        s.Id, s.Host, s.Repo, s.ProviderRepositoryKey, s.PrNumber, s.Title, s.Url, s.AuthorLogin, s.AuthorDisplayName, s.AuthorResolvedBy,
        s.OpenedByLogin.Length > 0 ? s.OpenedByLogin : s.AuthorLogin,
        s.BaseRef, s.HeadRef, s.BaseSha, s.HeadSha,
        s.OwnerTeams.Select(t => new ReviewOwnerDto("Team", t)).Concat(s.OwnerUsers.Select(u => new ReviewOwnerDto("User", u))).ToList())
    {
        Labels = s.Labels,
        IsDraft = s.IsDraft,
        Size = s.ChangedLines is { } lines ? ReviewIntake.SizeBucket(lines) : null,
        AuthorResolution = ReviewAuthorResolutionRecord.Read(s.AuthorResolutionJson) is { } resolution
            ? new ReviewAuthorResolutionDto(resolution.By,
                resolution.Candidates.Select(c => new ReviewAuthorCandidateDto(c.Login, c.Signal, c.Evidence)).ToList(),
                resolution.ModelPick, resolution.ModelConfidence, resolution.ModelProblem, resolution.CommitsProblem, resolution.At)
            : null,
    };

    public static NodeExecutionDto ToDto(ReviewNodeExecution n)
    {
        var summary = ReviewExecutionPreview.Read(n);
        return new(
            n.Id, n.NodeId, n.Iteration, n.Kind, n.IsSuperseded ? ReviewNodeStatus.Superseded : n.Status,
            n.ItemKey, n.IsSuperseded ? null : n.Outcome, n.Provider, n.Model, n.Transport, n.InputTokens,
            n.OutputTokens, n.CostUsd, n.StartedAt, n.CompletedAt, summary.Summary, n.Warnings, NodeDecisionFields.Read(n),
            NodePromptFields.Read(n), summary.Truncated, summary.Length, n.CliName, n.CliVersion, n.CacheStatus, n.CacheKey, n.CacheSavedUsd,
            NodeApprovalFields.Read(n), ReasonDetails: ReviewGateReasons.FromOutput(n.OutputJson))
        {
            CacheReason = CacheReason(n),
            CostSource = n.CostSource,
            CostTable = n.CostTable,
            PromptCacheReadTokens = n.PromptCacheReadTokens,
            PromptCacheWriteTokens = n.PromptCacheWriteTokens,
            UncachedInputTokens = n.UncachedInputTokens,
            CredentialProfile = n.CredentialProfile,
            CredentialFingerprint = n.CredentialFingerprint,
            Cap = CapOf(n),
            ContextPlan = ReviewTraceMapper.ContextPlan(n),
            Activity = ActivityOf(n),
        };
    }

    /// <summary>GitHub #201: a reviewer's turns and tool calls, from its stored output; null for any other execution.</summary>
    public static Execution.ReviewerActivity? ActivityOf(ReviewNodeExecution n)
    {
        if (n.ItemKey is null || n.OutputJson is not { } json || !json.Contains("\"activity\"", StringComparison.Ordinal))
            return null;
        try
        {
            return ReviewWalk.Output<ReviewerOutput>(n)?.Activity;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>GitHub #164: a capped reviewer's cap and totals, from its stored output; null for any other execution.</summary>
    public static ReviewCallCap? CapOf(ReviewNodeExecution n)
    {
        if (n.Outcome != ReviewNodeExecution.CappedOutcome || n.OutputJson is null)
            return null;
        try
        {
            return ReviewWalk.Output<ReviewerOutput>(n)?.Cap;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>GitHub #136: the reason the step kept, else a fixed one for a bypass; null when the cache was not in play.</summary>
    public static string? CacheReason(ReviewNodeExecution n) => n.CacheStatus switch
    {
        null => null,
        ReviewModelCacheOutcome.Bypassed => Cache.ReviewModelCacheExplainer.BypassedReason,
        _ => Cache.ReviewModelCacheRecord.Reason(n.OutputJson),
    };

    /// <summary>A gate as the viewer sees it: which decisions it allows and whether the viewer may decide.</summary>
    private ReviewGateDto ToDto(ReviewGate g, GateSubject subject, WorkflowDefinition workflow)
    {
        var allowed = AllowedDecisions(g, workflow);
        var cannot = CannotDecideReason(g, subject, allowed.Count > 0);
        return new ReviewGateDto(
            g.Id, g.RunId, g.Kind, g.Status, g.TeamKey, g.AssigneeLogin, g.AssigneeDisplayName, g.OpenedAt, g.DecidedAt, g.DecidedBy,
            g.Decision, g.SteerPrompt, g.Reasons, allowed.Select(rule => rule.Decision).ToArray(), cannot is null, cannot,
            g.Passes.OrderBy(p => p.At).Select(p => new GatePassDto(p.Login, p.Reason, p.At)).ToList(),
            g.DecidedViaByoaKeyId is not null)
        {
            ReasonDetails = ReviewGateReasons.Read(g.ReasonDetailsJson, g.Reasons),
            HostApproval = ReviewHostApproval.Read(g.HostApprovalJson),
            EarlierApproval = ReviewEarlierApproval.Read(g.EarlierApprovalJson),
            UndoneAt = g.UndoneAt,
            UndoneBy = g.UndoneBy,
        };
    }

    /// <summary>
    /// A finding as the API shows it. GitHub #167: with the run's <paramref name="policy"/> the placement carries the round bar
    /// applied; <paramref name="verification"/> and <paramref name="proxied"/> (from the publish output) sharpen its reason.
    /// </summary>
    public static ReviewFindingDto ToDto(ReviewFinding f, ReviewPolicySettings? policy = null, ReviewVerification? verification = null,
        bool proxied = false, IReadOnlyDictionary<Guid, ReviewLearnSignal>? corrections = null, bool noDiff = false,
        ReviewFindingFixCheckDto? fixCheck = null)
    {
        var placement = ReviewFindingPlacementView.Describe(f, policy, verification, proxied, noDiff);
        var fault = f.Harm is { Length: > 0 } opening && f.Body.TrimStart().StartsWith(opening, StringComparison.Ordinal)
            ? f.Body.TrimStart()[opening.Length..].Trim() : "";
        return new(
            f.Id, f.RunId, f.Key, f.CheckId, f.CheckWhy, f.Severity, f.Flags, f.BypassesRoundBar, f.Confidence, f.FilePath,
            f.LineStart, f.LineEnd, f.Anchor, f.Title, f.Body, f.Suggestion, f.Hunk, f.Status, f.RoundRaised, f.Posted, f.SyncState,
            f.ExternalThreadUrl,
            f.Events.OrderBy(e => e.CreatedAt).Select(e => new FindingEventDto(e.Id, e.Action, e.ActorLogin, e.ActorDisplayName,
                e.ReasonCategory, e.Scope, e.Text, e.SyncState, e.CreatedAt, e.ViaByoaKeyId is not null)
            {
                Intent = IntentOf(e, corrections?.GetValueOrDefault(e.Id)),
                SyncIssue = SyncIssueOf(e),
            }).ToList())
        {
            SyncIssue = f.Events.OrderByDescending(e => e.CreatedAt).Select(SyncIssueOf).FirstOrDefault(i => i is not null && i.Operation is not null),
            AuthorMaySettle = policy is null ? null : ReviewDisputes.AuthorMaySettle(f, policy.Disputes),
            Harm = fault.Length > 0 ? f.Harm : null,
            Fault = fault.Length > 0 ? fault : null,
            Verification = verification,
            VerifierFacts = f.VerifierFacts,
            PlacedBy = f.PlacedBy,
            Placement = placement.Placement,
            PlacementReason = placement.Reason,
            RoundBar = placement.RoundBar,
            Reactions = ReviewReactions.Read(f.ReactionsJson) is { } reactions ? ReviewFindingReactionsDto.From(reactions) : null,
            FixCheck = fixCheck,
            PartlyFixed = f.PartlyFixed && ReviewRoundsPolicy.OpenStatuses.Contains(f.Status),
            Remaining = f.PartlyFixed && ReviewRoundsPolicy.OpenStatuses.Contains(f.Status) ? f.Remaining : null,
            FixRequest = ReviewReplyClaims.PendingRequest(f) is { } request
                ? new ReviewFixRequestDto(request.ActorDisplayName ?? request.ActorLogin, request.RequestedFrom, request.CreatedAt) : null,
        };
    }

    /// <summary>GitHub #190: an event's reply classification, overlaid by a person's latest correction of it.</summary>
    private static ReplyIntentDto? IntentOf(ReviewFindingEvent e, ReviewLearnSignal? correction)
    {
        if (e.Intent is not { } outcome)
            return null;
        var classified = new ReplyIntentDto(outcome, e.StandingInstruction, e.IntentConfidence, e.Instruction, e.InstructionScope, e.InstructionPath,
            e.IntentSource ?? ReviewReplyIntents.RegexClassifier)
        {
            Pick = e.IntentPick, Note = e.IntentNote, Option = e.IntentOption, OptionSet = e.IntentOptionSet,
            Judgement = ReviewReplyJudgement.Parse(e.IntentJudgementJson),
        };
        return correction is null ? classified
            : new ReplyIntentDto(correction.Outcome, correction.StandingInstruction, correction.Confidence, correction.Instruction, correction.Scope,
                correction.ScopePath, correction.Classifier)
            {
                Classified = classified,
                CorrectedBy = correction.ActorLogin,
                CorrectedAt = correction.CreatedAt,
            };
    }

    /// <summary>GitHub #190: the latest correction of each corrected reply on <paramref name="findingIds"/>, by finding event id.</summary>
    private async Task<IReadOnlyDictionary<Guid, ReviewLearnSignal>> IntentCorrectionsAsync(IReadOnlyCollection<Guid> findingIds, CancellationToken ct)
    {
        if (findingIds.Count == 0)
            return new Dictionary<Guid, ReviewLearnSignal>();
        var rows = await work.LearnSignalsAsync(findingIds, ReviewReplyIntents.CorrectionKind, ct);
        return rows.GroupBy(s => s.FindingEventId!.Value).ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.CreatedAt).First());
    }

    /// <summary>
    /// GitHub #190: a person corrects what a classified reply means. The correction is a learn signal of its own (kind
    /// <c>reply-intent-correction</c>, classifier <c>user</c>) naming the signal it corrects; the finding event and the finding's
    /// status are unchanged (a status change is a response). Allowed on finished runs: it posts nothing to the code host.
    /// </summary>
    /// <summary>GitHub #363: why an event's sync failed (or its resolve was skipped, or how it was settled); null when nothing to say.</summary>
    private static ReviewSyncIssueDto? SyncIssueOf(ReviewFindingEvent e) =>
        e.SyncError is null && e.SyncFailedOperation is null ? null
        : new(e.SyncFailedOperation, e.SyncErrorKind, e.SyncError, e.SyncAttempts, e.SyncAttemptedAt, e.SyncNextAttemptAt);

    /// <summary>GitHub #363: the run of a finding the viewer can see; 404 otherwise.</summary>
    public async Task<Guid> RequireFindingRunAsync(Guid findingId, CancellationToken ct) =>
        (await store.FindFindingAsync(Scope, findingId, ct) ?? throw reads.NotFound("Review finding", findingId)).RunId;

    /// <summary>GitHub #363: 404 unless the viewer can see the run.</summary>
    public Task RequireRunAsync(Guid runId, CancellationToken ct) => reads.RequireRunAsync(runId, viewer, ct);

    public async Task<ReviewFindingDto> CorrectReplyIntentAsync(Guid findingId, Guid eventId, ReplyIntentCorrectionRequest request, CancellationToken ct)
    {
        var finding = await store.FindFindingAsync(Scope, findingId, ct)
            ?? throw reads.NotFound("Review finding", findingId);
        var evt = finding.Events.FirstOrDefault(e => e.Id == eventId)
            ?? throw reads.NotFound("Review finding event", eventId);
        if (evt.Intent is null)
            throw new ConflictException($"Event {eventId} is not a classified reply.", "review_reply_not_classified");
        if (!Enum.IsDefined(request.Outcome) || request.Scope is { } s && !Enum.IsDefined(s))
            throw new ValidationException("outcome", "Unknown outcome or scope.");
        var run = await store.FindRunAsync(Scope, finding.RunId, ReviewRunGraph.Subject, tracked: false, ct)
            ?? throw reads.NotFound("Review finding", findingId);
        var keepsInstruction = request.StandingInstruction || request.Outcome is ReviewReplyIntent.StandingInstruction or ReviewReplyIntent.WrongDirection;
        var instruction = keepsInstruction ? request.Instruction?.Trim() is { Length: > 0 } text ? text : evt.Instruction ?? ReviewReplyIntents.InstructionText(evt.Text ?? "") : null;
        if (instruction is { Length: > 4000 })
            throw new ValidationException("instruction", "An instruction is at most 4000 characters.");
        var scope = keepsInstruction ? request.Scope ?? evt.InstructionScope ?? ReviewInstructionScope.Repo : (ReviewInstructionScope?)null;
        var scopePath = scope == ReviewInstructionScope.Path
            ? request.ScopePath?.Trim() is { Length: > 0 } glob ? glob : ReviewReplyIntents.PathGlob(finding.FilePath)
            : null;
        var corrected = await work.LatestLearnSignalIdAsync(eventId, ct);
        work.AddLearnSignal(new ReviewLearnSignal
        {
            Id = Guid.NewGuid(),
            Kind = ReviewReplyIntents.CorrectionKind,
            RunId = run.Id,
            FindingId = finding.Id,
            FindingEventId = evt.Id,
            FindingKey = finding.Key,
            Repo = run.Subject.Repo,
            PrNumber = run.Subject.PrNumber,
            CheckId = finding.CheckId,
            Outcome = request.Outcome,
            StandingInstruction = request.StandingInstruction || request.Outcome == ReviewReplyIntent.StandingInstruction,
            Instruction = instruction,
            Scope = scope,
            ScopePath = scopePath,
            SourceUrl = finding.ExternalThreadUrl,
            SourceCommentId = ReplyCommentId(evt.Text),
            ActorLogin = viewer.Login,
            Classifier = ReviewReplyIntents.UserClassifier,
            CorrectsSignalId = corrected,
            CreatedAt = Now(),
        });
        await unit.SaveAsync(ct);
        await PublishAsync(run.Id, ct);
        return ToDto(finding, corrections: await IntentCorrectionsAsync([finding.Id], ct));
    }

    // The code-host comment id in an imported reply's marker (ReviewThreadSync.Marker).
    private static string? ReplyCommentId(string? text)
    {
        const string prefix = "(code host comment ";
        var at = text?.LastIndexOf(prefix, StringComparison.Ordinal) ?? -1;
        return at < 0 || !text!.EndsWith(')') ? null : text[(at + prefix.Length)..^1];
    }

    private static ReviewNodeExecution PendingIntake(Guid runId, int iteration, int sequence) => new()
    {
        Id = Guid.NewGuid(),
        RunId = runId,
        NodeId = "intake",
        Iteration = iteration,
        Sequence = sequence,
        Kind = ReviewNodeKind.Code,
        Status = ReviewNodeStatus.Pending,
    };

    private static int KeyOrder(string key) => key.Length > 1 && int.TryParse(key.AsSpan(1), out var n) ? n : int.MaxValue;

    /// <summary>Working minutes, Monday to Friday 09:00-17:00 UTC, until work calendars exist (design 11.3).</summary>
    public static int WorkingMinutes(DateTime from, DateTime to)
    {
        if (to <= from)
            return 0;
        var minutes = 0.0;
        for (var day = from.Date; day <= to.Date; day = day.AddDays(1))
        {
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            var start = day.AddHours(9);
            var end = day.AddHours(17);
            var overlapStart = from > start ? from : start;
            var overlapEnd = to < end ? to : end;
            if (overlapEnd > overlapStart)
                minutes += (overlapEnd - overlapStart).TotalMinutes;
        }

        return (int)minutes;
    }

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    private Task PublishAsync(Guid runId, CancellationToken ct) =>
        events.PublishToAllAsync(RunChangedEvent, new ReviewRunChangedEvent(runId), ct);
}
