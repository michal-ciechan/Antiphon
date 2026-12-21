using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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

    /// <summary>
    /// GitHub #351: the handles a PR comment addresses the bot by: <c>Review:Triggers:MentionLogins</c> and the host's posting login.
    /// None when <c>Review:Triggers:Mentions</c> is not <c>review</c>.
    /// </summary>
    internal async Task<IReadOnlyList<string>> MentionHandlesAsync(CodeHostBinding binding, CancellationToken ct)
    {
        var settings = triggerSettings?.Value;
        if (settings is not null && !ReviewMentions.StartsReview(settings.Mentions))
            return [];
        string? login = null;
        try
        {
            login = await binding.Host.GetPostingLoginAsync(binding.Target, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read the posting login for {Repo}; only the configured mention logins count.", binding.Target.Repo);
        }
        return ReviewMentions.Handles([.. settings?.MentionLogins ?? [], login]);
    }

    internal async Task<IReadOnlyList<string>> MentionHandlesAsync(ReviewPollingRepo repo, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var binding = scope.ServiceProvider.GetRequiredService<CodeHostRouter>().Resolve(repo.Host, repo.Repo, null, null, null);
        return await MentionHandlesAsync(binding, ct);
    }

    private async Task<bool> IsReviewTargetAsync(CodeHostBinding binding, ReviewPollingRepo repo, CodeHostReviewTarget target, CancellationToken ct)
    {
        string? team = null;
        if (target.Login is null)
        {
            // The instance trigger rule names the teams (live from the database, GitHub #307).
            team = ReviewTriggerSnapshot.NormalizeTeam($"{ReviewTriggerSnapshot.Owner(repo.Repo)}/{target.TeamSlug}");
            var current = policy is null ? null : await policy.GetAsync(ct);
            var teams = current is null ? [] : policy!.ReviewRequestTeams(current);
            if (team is null || !teams.Any(name => ReviewTriggerSnapshot.NormalizeTeam(name) == team))
                return false;
            // GitHub #351: with reviewRequestTeamsMembership: not-required the listed team stands for the bot; the requester's write
            // access is still checked when the request is handled.
            if (current is not null && !policy!.ReviewRequestTeamsNeedMembership(current))
                return true;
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
