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
            return Results.Ok(policy.Repositories(snapshot).Where(r => r.Enrolled == (state != "seen")).Select(r =>
            {
                var effective = r.Enrolled
                    ? policy.EffectiveSettings(snapshot, new() { Host = r.Host, Repo = r.FullName }, r.RepositoryId) : null;
                return new { r.Host, r.RepositoryId, r.FullName, r.Owner, r.Enrolled, r.LayerTeam, r.Source, r.EnrolledBy, r.EnrolledAt,
                    r.LastEventAt, r.PrEvents7d, Start = effective?.Start, Updates = effective?.Updates };
            }));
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
            await RequireRepoWriteAsync(repo, reads, viewer, settings.Value, access, ct);
            var change = repo with { Enrolled = enrolled, EnrolledBy = viewer.Login, EnrolledAt = time.GetUtcNow(), Source = "database" };
            await store.SetEnrollmentAsync(change, ct);
            await policy.ReloadAsync(ct);
            return Results.Ok(change);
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
            ReviewTriggerSnapshot policy, CancellationToken ct) =>
        {
            var ruleScope = ParseScope(scope, ref key);
            var snapshot = await policy.GetAsync(ct);
            if (ruleScope == ReviewTriggerScope.Repo)
                await policy.DiscoverConfiguredAsync(ct);
            var inherited = policy.InheritedSettings(snapshot, ruleScope, key);
            return Results.Ok(new { inherited.Effective, inherited.Provenance });
        });

        group.MapGet("/rules/{scope}/{key}", async (string scope, string key, ReviewTriggerSnapshot policy, CancellationToken ct) =>
        {
            var ruleScope = ParseScope(scope, ref key);
            var snapshot = await policy.GetAsync(ct);
            if (ruleScope == ReviewTriggerScope.Repo)
                await policy.DiscoverConfiguredAsync(ct);
            var rule = snapshot.Rules.SingleOrDefault(r => r.Origin.Scope == ruleScope && r.Origin.Key == key)
                ?? policy.ConfiguredRule(ruleScope, key);
            return rule is null ? throw new NotFoundException("Review trigger rule", key) : Results.Ok(rule);
        });

        group.MapGet("/rules/{scope}/{key}/revisions", async (string scope, string key, IReviewTriggerStore store, CancellationToken ct) =>
            Results.Ok(await store.RevisionsAsync(ParseScope(scope, ref key), key, ct)));

        group.MapPut("/rules/{scope}/{key}", async (string scope, string key, ReviewTriggerRuleSettings request,
            ReviewTriggerSnapshot policy, IReviewTriggerStore store, ReviewReadScope reads, ReviewViewer viewer,
            IOptions<ReviewSettings> settings, IReviewRepoAccess access, TimeProvider time, CancellationToken ct) =>
        {
            var ruleScope = ParseScope(scope, ref key);
            ValidateSettings(ruleScope, request);
            await RequireRuleWriteAsync(ruleScope, key, policy, reads, viewer, settings.Value, access, ct);
            var rule = await store.WriteRuleAsync(ruleScope, key, request, viewer.Login, time.GetUtcNow(), ct);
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
            CodeHostRouter router, CancellationToken ct) =>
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
            var rules = policy.Rules(snapshot, repo, id, facts.AuthorLogin);
            var enrolled = policy.IsEnrolled(snapshot, id, repo);
            var trigger = request.Event ?? (pullRequest?.State is CodeHostPullRequestState.Closed or CodeHostPullRequestState.Merged
                ? ReviewTriggerEvent.Closed : ReviewTriggerEvent.Opened);
            var decision = ReviewTriggerResolver.Decide(enrolled, tracked, facts, trigger, rules);
            if (decision.NeedsChangedPaths && binding is not null && pullRequest is not null)
            {
                var files = await binding.Host.ListChangedFilesAsync(binding.Target with { Repository = pullRequest.Repository },
                    new CodeHostRange(pullRequest.BaseSha, pullRequest.HeadSha), ct);
                facts = facts with { ChangedPaths = files.SelectMany(f => f.PreviousPath is { } previous ? [f.Path, previous] : new[] { f.Path }).ToArray() };
                decision = ReviewTriggerResolver.Decide(enrolled, tracked, facts, trigger, rules);
            }
            return Results.Ok(decision);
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
            || !parsed.ToString().Equals(scope, StringComparison.OrdinalIgnoreCase) || parsed == ReviewTriggerScope.Team
            || string.IsNullOrWhiteSpace(key))
            throw new BadRequestException("Scope must be instance, org, repo or user, with a key.");
        key = parsed == ReviewTriggerScope.Repo ? Uri.UnescapeDataString(key) : key.Trim().ToLowerInvariant();
        if (parsed == ReviewTriggerScope.Instance && key != "default")
            throw new BadRequestException("The instance rule key is default.");
        return parsed;
    }

    private static void ValidateSettings(ReviewTriggerScope scope, ReviewTriggerRuleSettings settings)
    {
        if ((settings.Start is { } start && !Enum.IsDefined(start))
            || (settings.Updates is { } updates && !Enum.IsDefined(updates))
            || (settings.BaseMoved is { } moved && !Enum.IsDefined(moved))
            || settings.UpdateDebounceSeconds < 0
            || (settings.PathMatch is not (null or "any" or "all"))
            || (settings.OptInLabel is not null && string.IsNullOrWhiteSpace(settings.OptInLabel))
            || (settings.CommandsOnUnenrolledRepos is not null && scope != ReviewTriggerScope.Instance))
            throw new BadRequestException("Invalid review trigger settings. Commands on unenrolled repos is an instance setting.");
    }

    private static bool IsOperator(ReviewReadScope reads, ReviewViewer viewer) =>
        reads.HasInstanceScope(viewer) && reads.IsWorkflowEditor(viewer)
        && (viewer.ByoaKeyId is null || viewer.RepositoryKeys is null);

    private static async Task RequireRuleWriteAsync(ReviewTriggerScope scope, string key, ReviewTriggerSnapshot policy,
        ReviewReadScope reads, ReviewViewer viewer, ReviewSettings settings, IReviewRepoAccess access, CancellationToken ct)
    {
        if (scope == ReviewTriggerScope.User && key.Equals(viewer.Login, StringComparison.OrdinalIgnoreCase))
            return;
        if (scope is ReviewTriggerScope.Instance or ReviewTriggerScope.Org && IsOperator(reads, viewer))
            return;
        if (scope == ReviewTriggerScope.Repo)
        {
            var snapshot = await policy.GetAsync(ct);
            await policy.DiscoverConfiguredAsync(ct);
            var repo = policy.Repositories(snapshot).FirstOrDefault(r => r.RepositoryId == key)
                ?? throw new NotFoundException("Review repository", key);
            await RequireRepoWriteAsync(repo, reads, viewer, settings, access, ct);
            return;
        }
        throw new ForbiddenException("This viewer cannot edit the review trigger rule.");
    }

    private static async Task RequireRepoWriteAsync(ReviewTriggerRepository repo, ReviewReadScope reads, ReviewViewer viewer,
        ReviewSettings settings, IReviewRepoAccess access, CancellationToken ct)
    {
        if (IsOperator(reads, viewer) || viewer.WritableRepositoryKeys?.Contains(repo.RepositoryId) == true)
            return;
        if (!settings.Auth.IsGitHub && viewer.ByoaKeyId is null && repo.Host == ReviewHost.GitHub
            && ReviewAuthSettings.Rank(await access.GetLoginPermissionAsync(repo.FullName, repo.RepositoryId, viewer.Login, ct)) >= ReviewAuthSettings.Rank("write"))
            return;
        throw new ForbiddenException("Repository enrollment and rules require write access.");
    }

    internal sealed record EnrollmentRequest(bool? Enrolled, string? Repo = null);
    internal sealed record ExplainRequest(string Repo, int? Pr = null, ReviewTriggerFacts? Facts = null,
        ReviewTriggerEvent? Event = null);
}
