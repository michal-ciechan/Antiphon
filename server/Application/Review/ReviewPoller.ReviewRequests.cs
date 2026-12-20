using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review;

public sealed partial class ReviewPoller
{
    internal async Task<bool> IsReviewTargetAsync(ReviewPollingRepo repo, string repositoryId, CodeHostReviewTarget target, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var binding = scope.ServiceProvider.GetRequiredService<CodeHostRouter>().Resolve(repo.Host, repo.Repo, null, null, null);
        binding = binding with { Target = binding.Target with { Repository = CodeHostRepositoryIdentity.Parse(repositoryId) } };
        return await IsReviewTargetAsync(binding, repo, target, ct);
    }

    private async Task<bool> IsReviewTargetAsync(CodeHostBinding binding, ReviewPollingRepo repo, CodeHostReviewTarget target, CancellationToken ct)
    {
        string? team = null;
        if (target.Login is null)
        {
            // The instance trigger rule names the teams (live from the database, GitHub #307).
            team = ReviewTriggerSnapshot.NormalizeTeam($"{ReviewTriggerSnapshot.Owner(repo.Repo)}/{target.TeamSlug}");
            var teams = policy is null ? [] : policy.ReviewRequestTeams(await policy.GetAsync(ct));
            if (team is null || !teams.Any(name => ReviewTriggerSnapshot.NormalizeTeam(name) == team))
                return false;
        }
        var login = await binding.Host.GetPostingLoginAsync(binding.Target, ct);
        if (string.IsNullOrWhiteSpace(login))
            return false;
        if (target.Login is not null)
            return string.Equals(login, target.Login, StringComparison.OrdinalIgnoreCase);
        return team is not null && policy is not null && await policy.IsTeamMemberAsync(repo, team, login, ct);
    }

    // GitHub #307: only read the timeline for an outstanding request to this host's posting identity.
    // Use the last iteration, not the original run's start, to avoid reviving a request from an earlier round.
    private async Task<bool> ReconcileRequestAsync(IReviewPollingStore store, IReviewTriggerStore? decisions, IUnitOfWork work,
        CodeHostBinding binding, ReviewPollingRepo repo, string repositoryKey, CodeHostOpenPullRequest listed,
        ReviewPollingRunHead? run, Tally tally, CancellationToken ct, bool enrolled = true)
    {
        var targets = new List<CodeHostReviewTarget>();
        foreach (var target in listed.RequestedReviewers)
            if (await IsReviewTargetAsync(binding, repo, target, ct))
                targets.Add(target);
        if (targets.Count == 0)
            return false;

        var since = run?.LastIterationAt ?? run?.StartedAt ?? _startedAt - 2 * options.Value.Interval;
        var requests = await binding.Host.ListReviewRequestsAsync(binding.Target with { PrNumber = listed.Number }, ct);
        var request = requests.Where(r => r.CreatedAt > since && targets.Any(t => SameTarget(t, r.Reviewer))).MaxBy(r => r.CreatedAt);
        if (request is null)
            return false;

        var live = await ReadPrAsync(binding, repositoryKey, listed.Number, ct);
        if (!live.RequestedReviewers.Any(t => SameTarget(t, request.Reviewer))
            || !await HandleRequestAsync(store, decisions, work, binding, repo, repositoryKey, live, request, enrolled, tally, ct))
            return false;
        tally.Commands++;
        tally.Observe(listed.Number, ReviewTriggerChange.ReviewRequest, request.ClaimId(listed.Number), request.CreatedAt);
        return true;

        static bool SameTarget(CodeHostReviewTarget a, CodeHostReviewTarget b) =>
            string.Equals(a.Login, b.Login, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.TeamSlug, b.TeamSlug, StringComparison.OrdinalIgnoreCase);
    }

    private Task<bool> HandleRequestAsync(IReviewPollingStore store, IReviewTriggerStore? decisions, IUnitOfWork work,
        CodeHostBinding binding, ReviewPollingRepo repo, string repositoryKey, CodeHostPullRequest pr,
        CodeHostReviewRequest request, bool enrolled, Tally tally, CancellationToken ct)
    {
        if (pr.State != CodeHostPullRequestState.Open || pr.Number is not { } number)
            return Task.FromResult(false);
        // Reuse command claims and the reply outbox. There is no comment to react to, or association to trust.
        var command = new ReviewCommand(ReviewCommand.Review, null) { IsReviewRequest = true };
        var source = new CodeHostConversationComment(request.ClaimId(number), number, request.Actor, "", "", request.CreatedAt);
        return TryHandleCommandAsync(store, decisions, work, binding, repo, repo.Repo.Trim(), repositoryKey,
            new Dictionary<int, CodeHostOpenPullRequest> { [number] = OpenPr(number, pr) },
            source, command, ReviewCommand.RequestPrefix + request.Actor, tally, ct, enrolled, pr);
    }
}
