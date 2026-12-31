using Antiphon.Server.Api.Byoa;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Endpoints;

public static class ReviewTriggerEndpoints
{
    public static void MapReviewTriggerEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/review-triggers").WithTags("Review engine")
            .WithMetadata(new RepositoryReviewEndpoint());

        group.MapGet("/repos", async (string? state, ReviewTriggerSnapshot policy, CancellationToken ct) =>
        {
            if (state is not (null or "enrolled" or "seen"))
                throw new BadRequestException("State must be enrolled or seen.");
            var snapshot = await policy.GetAsync(ct);
            await policy.DiscoverConfiguredAsync(ct);
            var repos = new List<object>();
            foreach (var r in policy.Repositories(snapshot).Where(r => r.Enrolled == (state != "seen")))
            {
                var layer = r.Enrolled ? await policy.LayerTeamAsync(snapshot, new() { Host = r.Host, Repo = r.FullName }, r.RepositoryId, ct)
                    : policy.EffectiveLayerTeam(snapshot, r.RepositoryId);
                var effective = r.Enrolled
                    ? policy.EffectiveSettings(snapshot, new() { Host = r.Host, Repo = r.FullName }, r.RepositoryId) : null;
                repos.Add(new { r.Host, r.RepositoryId, r.FullName, r.Owner, r.Enrolled, LayerTeam = layer.Team,
                    LayerTeamSource = layer.Source, r.Source, r.EnrolledBy, r.EnrolledAt, r.LastEventAt, r.PrEvents7d,
                    Start = effective?.Start, Updates = effective?.Updates, r.Metadata });
            }
            return Results.Ok(repos);
        });

        group.MapPut("/repos/{repositoryId}/enrollment", async (string repositoryId, EnrollmentRequest request,
            ReviewTriggerSnapshot policy, IReviewTriggerStore store, ReviewReadScope reads, ReviewViewer viewer,
            IOptions<ReviewSettings> settings, IReviewRepoAccess access, CodeHostRouter router, TimeProvider time, CancellationToken ct) =>
        {
            repositoryId = Uri.UnescapeDataString(repositoryId);
            if (request.Enrolled is not { } enrolled)
                throw new BadRequestException("Enrolled is required.");
            var snapshot = await policy.GetAsync(ct);
            await policy.DiscoverConfiguredAsync(ct);
            var repo = policy.Repositories(snapshot).FirstOrDefault(r => r.RepositoryId == repositoryId);
            if (repo is null && request.Repo is { } name)
            {
                RequireRepositoryName(name);
                repo = new(ReviewHost.GitHub, repositoryId, name, ReviewTriggerSnapshot.Owner(name), false);
                var binding = router.Resolve(repo.Host, name, null, null, null);
                if ((await binding.Host.GetRepositoryIdentityAsync(binding.Target, ct))?.Key != repositoryId)
                    throw new BadRequestException("Repository name and identity do not match.");
            }
            if (repo is null)
                throw new NotFoundException("Review repository", repositoryId);
            await RequireRepoWriteAsync(repo, policy, reads, viewer, settings.Value, access, ct);
            var change = repo with { Enrolled = enrolled, EnrolledBy = viewer.Login, EnrolledAt = time.GetUtcNow(), Source = "database" };
            if (enrolled)
            {
                var binding = router.Resolve(repo.Host, repo.FullName, null, null, null);
                if (await binding.Host.GetRepositoryMetadataAsync(binding.Target, ct) is { } details)
                {
                    if (details.Identity.Key != repositoryId)
                        throw new BadRequestException("Repository name and identity do not match.");
                    change = change with { Metadata = details.Metadata };
                    if (details.Metadata is { Topics: not null } or { CustomProperties: not null })
                        await store.ObserveRepositoryAsync(change, ct);
                }
            }
            await store.SetEnrollmentAsync(change, ct);
            await policy.ReloadAsync(ct);
            return Results.Ok(change);
        });

        group.MapPut("/repos/{repositoryId}/layer-team", async (string repositoryId, LayerTeamRequest request,
            ReviewTriggerSnapshot policy, IReviewTriggerStore store, ReviewReadScope reads, ReviewViewer viewer,
            IOptions<ReviewSettings> settings, IReviewRepoAccess access, CancellationToken ct) =>
        {
            repositoryId = Uri.UnescapeDataString(repositoryId);
            var snapshot = await policy.GetAsync(ct);
            await policy.DiscoverConfiguredAsync(ct);
            var repo = policy.Repositories(snapshot).FirstOrDefault(r => r.RepositoryId == repositoryId)
                ?? throw new NotFoundException("Review repository", repositoryId);
            // Assigning authority to another team requires the repository's existing write permission.
            await RequireRepoWriteAsync(repo, policy, reads, viewer, settings.Value, access, ct, allowLayerTeam: false);
            var team = request.Team is null ? null : ReviewTriggerSnapshot.NormalizeTeam(request.Team)
                ?? throw new BadRequestException("Team must be org/team or null.");
            await store.SetLayerTeamAsync(repo, team, viewer.Login, ct);
            snapshot = await policy.ReloadAsync(ct);
            var layer = await policy.LayerTeamAsync(snapshot, new() { Host = repo.Host, Repo = repo.FullName }, repositoryId, ct);
            return Results.Ok(new { repo.RepositoryId, LayerTeam = layer.Team, LayerTeamSource = layer.Source });
        });

        // GitHub #303: the open cap notices (reached caps and warnings) for the runs page and rule editor banner, each reached trigger
        // budget with the PRs it skipped today that the viewer can see.
        group.MapGet("/caps", async (Application.Review.Caps.ReviewCapService caps, ReviewReadScope reads, ReviewViewer viewer, CancellationToken ct) =>
        {
            var all = reads.HasInstanceScope(viewer);
            return Results.Ok(await caps.ActiveAsync(key => all || viewer.RepositoryKeys?.Contains(key) == true, all, ct));
        });

        // GitHub #303: "run them now": a review of each skipped PR the viewer can see, through the create-run path and its permissions.
        group.MapPost("/caps/{id:guid}/run-skipped", async (Guid id, HttpContext http, Application.Review.Caps.ReviewCapService caps,
            ReviewReadScope reads, ReviewViewer viewer, ReviewService reviews, CancellationToken ct) =>
        {
            ByoaRequest.RequireScope(http, ByoaScopes.ReviewsWrite);
            var all = reads.HasInstanceScope(viewer);
            var started = await caps.RunSkippedAsync(id, key => all || viewer.RepositoryKeys?.Contains(key) == true,
                (request, token) => reviews.CreateRunAsync(request, token), ct);
            return Results.Ok(new { started });
        });

        group.MapGet("/decisions", async (string? repositoryId, int? pr, Guid? runId, int? limit,
            IReviewTriggerStore store, ReviewReadScope reads, ReviewViewer viewer, CancellationToken ct) =>
        {
            if (pr <= 0 || limit <= 0)
                throw new BadRequestException("PR and limit must be positive.");
            if (runId is { } id)
                await reads.RequireRunAsync(id, viewer, ct);
            return Results.Ok(await store.DecisionsAsync(reads.ScopeFor(viewer), repositoryId, pr, runId,
                Math.Min(limit ?? 25, 100), ct));
        });

        group.MapGet("/rules/{scope}/{key}/inherited", async (string scope, string key,
            ReviewTriggerSnapshot policy, IReviewTriggerStore store, TimeProvider time, CancellationToken ct) =>
        {
            var ruleScope = ParseScope(scope, ref key);
            var snapshot = await policy.GetAsync(ct);
            if (ruleScope == ReviewTriggerScope.Repo)
            {
                await policy.DiscoverConfiguredAsync(ct);
                var repo = policy.Repositories(snapshot).FirstOrDefault(r => r.RepositoryId == key);
                if (repo is not null)
                {
                    var target = new ReviewPollingRepo { Host = repo.Host, Repo = repo.FullName };
                    await policy.LayerTeamAsync(snapshot, target, key, ct);
                    snapshot = await policy.RefreshRepoFileAsync(snapshot, target, key, ct);
                }
            }
            var inherited = policy.InheritedSettings(snapshot, ruleScope, key);
            var repoFile = ruleScope == ReviewTriggerScope.Repo ? snapshot.ById(key)?.RepoFile : null;
            var budgeted = ReviewTriggerBudgets.HasBudget(ruleScope);
            var day = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
            int? runsToday = budgeted ? await store.RunsTodayAsync(ruleScope.ToString(), key, day, ct) : null;
            int? roundsToday = budgeted ? await store.RoundsTodayAsync(ruleScope.ToString(), key, day, ct) : null;
            decimal? spentTodayUsd = budgeted ? await store.SpentTodayAsync(ruleScope.ToString(), key, day, ct) : null;
            return Results.Ok(new
            {
                inherited.Effective, inherited.Provenance, inherited.Locks,
                Contributions = policy.InheritedLayers(snapshot, ruleScope, key, inherited), RepoFile = repoFile, RunsToday = runsToday,
                RoundsToday = roundsToday, SpentTodayUsd = spentTodayUsd,
            });
        });

        group.MapGet("/rules/{scope}/{key}", async (string scope, string key, ReviewTriggerSnapshot policy,
            IReviewTriggerStore store, TimeProvider time, CancellationToken ct) =>
        {
            var ruleScope = ParseScope(scope, ref key);
            var snapshot = await policy.GetAsync(ct);
            if (ruleScope == ReviewTriggerScope.Repo)
                await policy.DiscoverConfiguredAsync(ct);
            var rule = snapshot.Rules.SingleOrDefault(r => r.Origin.Scope == ruleScope && r.Origin.Key == key)
                ?? policy.ConfiguredRule(ruleScope, key);
            if (rule is null)
                throw new NotFoundException("Review trigger rule", key);
            var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
            return Results.Ok(ReviewTriggerBudgets.HasBudget(ruleScope) ? rule with
            {
                RunsToday = await store.RunsTodayAsync(ruleScope.ToString(), key, today, ct),
                RoundsToday = await store.RoundsTodayAsync(ruleScope.ToString(), key, today, ct),
                SpentTodayUsd = await store.SpentTodayAsync(ruleScope.ToString(), key, today, ct),
            } : rule);
        });

        group.MapGet("/rules/{scope}/{key}/revisions", async (string scope, string key, IReviewTriggerStore store, CancellationToken ct) =>
            Results.Ok(await store.RevisionsAsync(ParseScope(scope, ref key), key, ct)));

        group.MapGet("/rules/{scope}/{key}/overrides", async (string scope, string key, IReviewTriggerStore store, CancellationToken ct) =>
            Results.Ok(await store.OverridesAsync(ParseScope(scope, ref key), key, ct)));

        group.MapPut("/rules/{scope}/{key}", async (string scope, string key, ReviewTriggerRuleSettings request,
            ReviewTriggerSnapshot policy, IReviewTriggerStore store, ReviewReadScope reads, ReviewViewer viewer,
            IOptions<ReviewSettings> settings, IReviewRepoAccess access, TimeProvider time, CancellationToken ct) =>
        {
            var ruleScope = ParseScope(scope, ref key);
            var compiledPaths = ValidateSettings(ruleScope, request);
            if (request.Selector is { LayerTeam: { } layerTeam } layerSelector)
                request = request with { Selector = layerSelector with { LayerTeam = ReviewTriggerSnapshot.NormalizeTeam(layerTeam) } };
            await RequireRuleWriteAsync(ruleScope, key, policy, reads, viewer, settings.Value, access, ct);
            if (ruleScope == ReviewTriggerScope.User && string.IsNullOrWhiteSpace(request.Reason))
                await ValidateUserReasonAsync(policy, key, request, ct);
            var rule = await store.WriteRuleAsync(ruleScope, key, request, viewer.Login, time.GetUtcNow(), ct);
            if (rule is not null && compiledPaths is not null)
                policy.RememberPatterns(rule, compiledPaths);
            await policy.ReloadAsync(ct);
            return Results.Ok(rule);
        });

        group.MapDelete("/rules/{scope}/{key}", async (string scope, string key,
            ReviewTriggerSnapshot policy, IReviewTriggerStore store, ReviewReadScope reads, ReviewViewer viewer,
            IOptions<ReviewSettings> settings, IReviewRepoAccess access, TimeProvider time, CancellationToken ct) =>
        {
            var ruleScope = ParseScope(scope, ref key);
            await RequireRuleWriteAsync(ruleScope, key, policy, reads, viewer, settings.Value, access, ct);
            if (await store.WriteRuleAsync(ruleScope, key, null, viewer.Login, time.GetUtcNow(), ct) is not null)
                await policy.ReloadAsync(ct);
            return Results.NoContent();
        });

        group.MapPost("/explain", async (ExplainRequest request, ReviewTriggerSnapshot policy,
            CodeHostRouter router, IReviewTriggerStore store, IReviewStore runs, ReviewReadScope reads, ReviewViewer viewer,
            ReviewPoller poller, TimeProvider time, CancellationToken ct) =>
        {
            RequireRepositoryName(request.Repo);
            if ((request.Pr is null) == (request.Facts is null) || request.Pr <= 0 || (request.Event is { } requestedEvent && !Enum.IsDefined(requestedEvent)))
                throw new BadRequestException("Supply either a positive PR number or hypothetical facts, and a valid event.");

            var snapshot = await policy.GetAsync(ct);
            var repo = new ReviewPollingRepo { Repo = request.Repo.Trim() };
            var known = policy.FindByName(snapshot, repo.Host, repo.Repo);
            string id = known?.RepositoryId ?? "";
            var facts = request.Facts;
            CodeHostBinding? binding = null;
            CodeHostPullRequest? pullRequest = null;
            if (request.Pr is { } pr)
            {
                binding = router.Resolve(repo.Host, repo.Repo, pr, null, null);
                pullRequest = await binding.Host.GetPullRequestAsync(binding.Target, ct);
                id = pullRequest.Repository?.Key ?? id;
                if (known is not null && known.RepositoryId != id)
                    throw new BadRequestException("The repository identity changed.");
                facts = new(pullRequest.AuthorLogin, pullRequest.IsDraft, pullRequest.BaseRef, pullRequest.Labels ?? [], pullRequest.HeadSha,
                    AuthorAssociation: pullRequest.AuthorAssociation);
            }
            if (facts!.Labels is null || string.IsNullOrWhiteSpace(facts.AuthorLogin) || string.IsNullOrWhiteSpace(facts.BaseRef)
                || string.IsNullOrWhiteSpace(facts.HeadSha))
                throw new BadRequestException("Facts require an author login, base ref, head SHA and labels.");

            var tracked = snapshot.Tracked.GetValueOrDefault((id, request.Pr ?? 0));
            var rules = await policy.RulesAsync(snapshot, repo, id, facts.AuthorLogin, ct);
            var overrides = request.Pr is { } number ? await store.ActiveOverridesAsync(id, number, ct) : [];
            var enrolled = policy.IsEnrolled(snapshot, id, repo);
            var trigger = request.Event ?? (pullRequest?.State is CodeHostPullRequestState.Closed or CodeHostPullRequestState.Merged
                ? ReviewTriggerEvent.Closed : ReviewTriggerEvent.Opened);
            if (binding is not null && pullRequest is not null && ReviewTriggerPaths.RequiresFiles(rules, enrolled, tracked))
                facts = await policy.WithFilePolicyFactsAsync(binding, pullRequest, facts, ct);
            var decision = policy.Decide(enrolled, tracked, facts, trigger, rules, overrides: overrides);
            if (decision.NeedsChangedPaths && binding is not null && pullRequest is not null)
            {
                var files = await policy.ChangedFilesAsync(binding with { Target = binding.Target with { Repository = pullRequest.Repository } },
                    new CodeHostRange(pullRequest.BaseSha, pullRequest.HeadSha), ct);
                facts = facts with { ChangedPaths = ReviewTriggerSnapshot.PathsOf(files).ToArray() };
                decision = policy.Decide(enrolled, tracked, facts, trigger, rules, overrides: overrides);
            }
            snapshot = await policy.GetAsync(ct);
            var repoFile = enrolled || tracked != ReviewTrackedState.None ? snapshot.ById(id)?.RepoFile : null;
            if (decision.Result == ReviewTriggerResult.StartRun && trigger is not (ReviewTriggerEvent.Review or ReviewTriggerEvent.Recheck))
            {
                var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
                foreach (var budget in ReviewTriggerBudgets.For(decision, id, repo.Repo))
                {
                    if (await store.BudgetReachedAsync(budget, today, run: true, ct) is { } reached)
                    {
                        decision = ReviewTriggerBudgets.Reached(decision, reached);
                        break;
                    }
                }
            }
            // GitHub #308: a tracked PR's run waiting for a debounced round says when it starts.
            ReviewTriggerPendingRound? pending = null;
            if (request.Pr is { } trackedPr && snapshot.TrackedRuns.FirstOrDefault(r => r.RepositoryId == id && r.Pr == trackedPr) is { } run
                && await runs.FindRunAsync(ReviewRunScope.Instance, run.RunId, ReviewRunGraph.Run, tracked: false, ct) is
                    { PendingRoundHead: { } head, PendingRoundDueAt: { } due } waiting)
                pending = new(head, due, waiting.PendingRoundMaxDueAt, waiting.PendingRoundDebounceSeconds ?? 0);
            var approvals = request.Pr is { } prNumber && !string.IsNullOrWhiteSpace(id)
                ? await store.ApprovalEventsAsync(reads.ScopeFor(viewer), id, prNumber, ct)
                : null;
            // GitHub #397: what a review request or a mention would do, which the webhook's decision above does not say.
            var requests = await poller.ExplainRequestsAsync(binding, repo, enrolled, tracked,
                snapshot.TrackedRuns.FirstOrDefault(r => r.RepositoryId == id && r.Pr == request.Pr)?.HeadSha, facts,
                pullRequest is null or { State: CodeHostPullRequestState.Open }, rules, overrides, ct);
            return Results.Ok(decision with
            {
                Requests = requests, RepoFile = repoFile, Enrollment = policy.SelectorEnrollment(snapshot, id), PendingRound = pending, ApprovalEvents = approvals,
            });
        });
    }

    private static void RequireRepositoryName(string? name)
    {
        if (name?.Trim().Split('/') is not [{ Length: > 0 }, { Length: > 0 }])
            throw new BadRequestException("Repository must be owner/name.");
    }

    private static ReviewTriggerScope ParseScope(string scope, ref string key)
    {
        if (!Enum.TryParse<ReviewTriggerScope>(scope, true, out var parsed) || !Enum.IsDefined(parsed)
            || !parsed.ToString().Equals(scope, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(key))
            throw new BadRequestException("Scope must be instance, org, team, repo or user, with a key.");
        key = Uri.UnescapeDataString(key);
        if (parsed == ReviewTriggerScope.Team)
            key = ReviewTriggerSnapshot.NormalizeTeam(key) ?? throw new BadRequestException("Team key must be org/team.");
        else if (parsed != ReviewTriggerScope.Repo)
            key = key.Trim().ToLowerInvariant();
        if (parsed == ReviewTriggerScope.Instance && key != "default")
            throw new BadRequestException("The instance rule key is default.");
        return parsed;
    }

    private static ReviewTriggerPaths.Compiled[]? ValidateSettings(ReviewTriggerScope scope, ReviewTriggerRuleSettings settings)
    {
        ReviewTriggerPaths.Compiled[]? compiled = null;
        try
        {
            if (settings.Paths is { } paths)
            {
                if (scope is not (ReviewTriggerScope.Org or ReviewTriggerScope.Team or ReviewTriggerScope.Repo))
                    throw new FormatException("Path rules require org, team or repo scope.");
                compiled = ReviewTriggerPaths.Compile(paths);
            }
        }
        catch (FormatException ex)
        {
            throw new BadRequestException(ex.Message);
        }

        // GitHub #303: cap warnings and their chat targets belong with a budget scope. The instance rule's are the defaults of every
        // org, team and repo scope with a cap that sets none of its own (follow-up: no repeating them on each team rule).
        if (settings.NotifyAtPercent is not null || settings.NotifyAtUsd is not null || settings.Notify is not null)
        {
            if (!ReviewTriggerBudgets.HasBudget(scope) && scope != ReviewTriggerScope.Instance)
                throw new BadRequestException("notifyAtPercent, notifyAtUsd and notify need instance, org, team or repo scope.");
            if (settings.NotifyAtPercent is { } percents && (percents.Count == 0 || percents.Any(p => p is < 1 or > 100)
                    || percents.Distinct().Count() != percents.Count))
                throw new BadRequestException("notifyAtPercent lists distinct percentages from 1 to 100.");
            if (settings.NotifyAtUsd is <= 0)
                throw new BadRequestException("notifyAtUsd must be more than 0.");
            if (settings.Notify?.Problem() is { } notifyProblem)
                throw new BadRequestException(notifyProblem);
        }

        if (settings.MaxRunsPerDay < 0 || (settings.MaxRunsPerDay is not null && !ReviewTriggerBudgets.HasBudget(scope))
            || settings.MaxRoundsPerDay < 0 || (settings.MaxRoundsPerDay is not null && !ReviewTriggerBudgets.HasBudget(scope))
            || settings.MaxUsdPerDay < 0 || (settings.MaxUsdPerDay is not null && !ReviewTriggerBudgets.HasBudget(scope))
            || (settings.EnrollBySelector is not null && scope != ReviewTriggerScope.Org)
            || (settings.EnrollBySelector == true && settings.Selector is null)
            || (settings.Selector is { } selector && (scope is not (ReviewTriggerScope.Org or ReviewTriggerScope.Team)
                || (selector.Topic is null && selector.CustomProperty is null && selector.LayerTeam is null)
                || (selector.Topic is not null && string.IsNullOrWhiteSpace(selector.Topic))
                || (selector.LayerTeam is not null && ReviewTriggerSnapshot.NormalizeTeam(selector.LayerTeam) is null)
                || (selector.CustomProperty is { } property && (string.IsNullOrWhiteSpace(property.Name) || string.IsNullOrWhiteSpace(property.Value)))))
            || (settings.AppliesTo is { } applies && (applies.Count == 0 || applies.Distinct().Count() != applies.Count
                || applies.Any(value => !((scope == ReviewTriggerScope.Team && value is "layer" or "authors")
                    || (scope is ReviewTriggerScope.Team or ReviewTriggerScope.User && value == "owners")))))
            || (settings.LockedFields is { Count: > 0 } locks && (scope == ReviewTriggerScope.User
                || locks.Distinct(StringComparer.Ordinal).Count() != locks.Count
                || locks.Any(field => !SetFields(scope, settings).Contains(field))))
            || ((settings.SkipAuthors is not null || settings.OnlyAuthors is not null) && scope == ReviewTriggerScope.User)
            || !ReviewTriggerAuthors.IsValid(settings.SkipAuthors) || !ReviewTriggerAuthors.IsValid(settings.OnlyAuthors)
            || settings.MaxChangedFiles < 1 || settings.MaxChangedLines < 1 || !ReviewSizeActions.IsKnown(settings.SizeAction)
            || !ReviewOwnerPositions.IsKnown(settings.OwnerPosition)
            || (settings.OwnerPosition is not null && settings.AppliesTo?.Contains("owners") != true)
            || (settings.Reason is not null && scope != ReviewTriggerScope.User)
            || (settings.Start is { } start && !Enum.IsDefined(start))
            || (settings.Updates is { } updates && !Enum.IsDefined(updates))
            || (settings.BaseMoved is { } moved && !Enum.IsDefined(moved))
            || settings.UpdateDebounceSeconds < 0
            || settings.UpdateDebounceMaxSeconds < 0
            || (settings.PathMatch is not (null or "any" or "all"))
            || (settings.OptInLabel is not null && string.IsNullOrWhiteSpace(settings.OptInLabel))
            || !ReviewReRequestModes.IsKnown(settings.ReRequest)
            || (settings.ReviewRequestTeams is { } teams && (scope != ReviewTriggerScope.Instance
                || teams.Any(team => ReviewTriggerSnapshot.NormalizeTeam(team) is null)))
            || (settings.CommandsOnUnenrolledRepos is not null && scope != ReviewTriggerScope.Instance)
            || !ReviewRequestTeamsMembershipModes.IsKnown(settings.ReviewRequestTeamsMembership)
            || (settings.ReviewRequestTeamsMembership is not null && scope != ReviewTriggerScope.Instance)
            || !ReviewRequestModes.IsKnown(settings.ReviewRequests) || !ReviewRequestSources.IsKnown(settings.ReviewRequestSource)
            // The PR author's own rule is the narrowest, so it could undo a repo's opt-out.
            || ((settings.ReviewRequests is not null || settings.ReviewRequestSource is not null) && scope == ReviewTriggerScope.User))
            throw new BadRequestException(
                "Invalid review trigger settings. Commands on unenrolled repos, review request teams (org/team) and their membership rule (required or not-required) are instance settings. reviewRequests (on or off) and reviewRequestSource (any or manual) need instance, org, team or repo scope.");
        return compiled;
    }

    private static IReadOnlyCollection<string> SetFields(ReviewTriggerScope scope, ReviewTriggerRuleSettings settings)
    {
        var origin = new ReviewRuleOrigin(scope, "candidate", "database");
        var outcome = Resolve([new(Guid.Empty, origin, settings)]);
        return outcome.Provenance.Where(pair => pair.Value == origin).Select(pair => pair.Key).ToArray();
    }

    private static async Task ValidateUserReasonAsync(ReviewTriggerSnapshot policy, string login,
        ReviewTriggerRuleSettings settings, CancellationToken ct)
    {
        var current = await policy.GetAsync(ct);
        var candidate = new ReviewTriggerRule(Guid.Empty, new(ReviewTriggerScope.User, login, "candidate"), settings);
        Check(policy.Rules(current, new ReviewPollingRepo(), "", ""));
        foreach (var repo in policy.Repositories(current))
        {
            var rules = await policy.RulesAsync(current, new() { Host = repo.Host, Repo = repo.FullName }, repo.RepositoryId, login, ct);
            Check(rules);
        }
        foreach (var rule in current.Rules.Where(rule => rule.Origin.Scope == ReviewTriggerScope.Org))
            Check([rule]);
        foreach (var rule in current.Rules.Where(rule => rule.Origin.Scope == ReviewTriggerScope.Team
                     && rule.Settings.AppliesTo?.Contains("authors") == true && rule.Settings.LockedFields is { Count: > 0 }))
        {
            if (await policy.IsTeamMemberAsync(new() { Repo = rule.Origin.Key }, rule.Origin.Key, login, ct))
                Check([rule]);
        }

        void Check(IEnumerable<ReviewTriggerRule> rules)
        {
            var outcome = ReviewTriggerResolver.Decide(false, ReviewTrackedState.None, new(login, false, "", [], ""),
                ReviewTriggerEvent.Other, rules.Where(rule => rule.Origin.Scope != ReviewTriggerScope.User).Append(candidate));
            if (outcome.Blocked?.FirstOrDefault(field => field.Attempt == candidate.Origin) is { } blocked)
                throw new BadRequestException($"A reason is required to override {blocked.Field}, locked by "
                    + $"{blocked.Lock.Scope} {blocked.Lock.Key}.");
        }
    }

    private static ReviewTriggerOutcome Resolve(IEnumerable<ReviewTriggerRule> rules) =>
        ReviewTriggerResolver.Decide(false, ReviewTrackedState.None, new("", false, "", [], ""), ReviewTriggerEvent.Other, rules);

    private static bool IsOperator(ReviewReadScope reads, ReviewViewer viewer) => reads.IsOperator(viewer);

    private static async Task RequireRuleWriteAsync(ReviewTriggerScope scope, string key, ReviewTriggerSnapshot policy,
        ReviewReadScope reads, ReviewViewer viewer, ReviewSettings settings, IReviewRepoAccess access, CancellationToken ct)
    {
        if (scope == ReviewTriggerScope.User && key.Equals(viewer.Login, StringComparison.OrdinalIgnoreCase))
            return;
        if (scope is ReviewTriggerScope.Instance or ReviewTriggerScope.Org or ReviewTriggerScope.Team && IsOperator(reads, viewer))
            return;
        if (scope == ReviewTriggerScope.Team && viewer.ByoaKeyId is null
            && await policy.IsTeamMemberAsync(new() { Repo = key }, key, viewer.Login, ct))
            return;
        if (scope == ReviewTriggerScope.Repo)
        {
            var snapshot = await policy.GetAsync(ct);
            await policy.DiscoverConfiguredAsync(ct);
            var repo = policy.Repositories(snapshot).FirstOrDefault(r => r.RepositoryId == key)
                ?? throw new NotFoundException("Review repository", key);
            await RequireRepoWriteAsync(repo, policy, reads, viewer, settings, access, ct);
            return;
        }
        throw new ForbiddenException("This viewer cannot edit the review trigger rule.");
    }

    private static async Task RequireRepoWriteAsync(ReviewTriggerRepository repo, ReviewTriggerSnapshot policy, ReviewReadScope reads,
        ReviewViewer viewer, ReviewSettings settings, IReviewRepoAccess access, CancellationToken ct, bool allowLayerTeam = true)
    {
        if (IsOperator(reads, viewer) || viewer.WritableRepositoryKeys?.Contains(repo.RepositoryId) == true)
            return;
        if (!settings.Auth.IsGitHub && viewer.ByoaKeyId is null && repo.Host == ReviewHost.GitHub
            && ReviewAuthSettings.Rank(await access.GetLoginPermissionAsync(repo.FullName, repo.RepositoryId, viewer.Login, ct)) >= ReviewAuthSettings.Rank("write"))
            return;
        if (allowLayerTeam && viewer.ByoaKeyId is null)
        {
            var target = new ReviewPollingRepo { Host = repo.Host, Repo = repo.FullName };
            var layer = await policy.LayerTeamAsync(await policy.GetAsync(ct), target, repo.RepositoryId, ct);
            if (layer.Team is { } team && await policy.IsTeamMemberAsync(target, team, viewer.Login, ct))
                return;
        }
        throw new ForbiddenException("Repository enrollment and rules require write access or layer-team membership.");
    }

    internal sealed record LayerTeamRequest([property: System.Text.Json.Serialization.JsonRequired] string? Team);
    internal sealed record EnrollmentRequest(bool? Enrolled, string? Repo = null);
    internal sealed record ExplainRequest(string Repo, int? Pr = null, ReviewTriggerFacts? Facts = null,
        ReviewTriggerEvent? Event = null);
}
