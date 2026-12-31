using Antiphon.Server.Application.Core;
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
        var waiting = requests.Where(r => r.CreatedAt > since && targets.Any(t => SameTarget(t, r.Reviewer)))
            .OrderByDescending(r => r.CreatedAt).ToList();
        if (waiting.Count == 0)
            return false;

        var live = await ReadPrAsync(binding, repositoryKey, listed.Number, ct);
        waiting.RemoveAll(r => !live.RequestedReviewers.Any(t => SameTarget(t, r.Reviewer)));
        if (waiting.Count == 0)
            return false;

        // The newest request stands for the older ones, unless the rules ignore it (GitHub #397): a team CODEOWNERS adds must not hide the
        // person who asked for the bot just before.
        var open = OpenPr(listed.Number, live);
        var tracked = await TrackedStateAsync(run, repositoryKey, listed.Number, ct);
        var decided = await DecideCommandAsync(decisions, binding, repo, repositoryKey, open,
            CommandTrigger(new(ReviewCommand.Review, null) { Request = waiting[0] }, tracked), tracked, enrolled, live, ct);
        CodeHostReviewRequest? request = null;
        foreach (var candidate in waiting)
            if (await IgnoredRequestAsync(binding, candidate, decided, open, live, ct) is null)
            {
                request = candidate;
                break;
            }
        if (request is null)
        {
            // Claims and records the decision once. Nothing happened to the run, so the pass goes on to look at its head.
            await HandleRequestAsync(store, decisions, work, binding, repo, repositoryKey, live, waiting[0], enrolled, tally, ct);
            return false;
        }
        if (!await HandleRequestAsync(store, decisions, work, binding, repo, repositoryKey, live, request, enrolled, tally, ct))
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
        var command = new ReviewCommand(ReviewCommand.Review, null) { Request = request };
        var source = new CodeHostConversationComment(request.ClaimId(number), number, request.Actor, "", "", request.CreatedAt);
        return TryHandleCommandAsync(store, decisions, work, binding, repo, repo.Repo.Trim(), repositoryKey,
            new Dictionary<int, CodeHostOpenPullRequest> { [number] = OpenPr(number, pr) },
            source, command, ReviewCommand.RequestPrefix + request.Actor, tally, ct, enrolled, pr);
    }

    /// <summary>GitHub #397: how long after a PR opens (or is marked ready) a code owner's request still counts as GitHub's own.</summary>
    internal static readonly TimeSpan CodeOwnersRequestWindow = TimeSpan.FromMinutes(1);

    /// <summary>
    /// GitHub #397: the decision to ignore a review request in silence, or null when it is handled. <c>reviewRequests: off</c> and any
    /// refusal silence a team's request only (a person asking for the bot by name still hears why not); <c>reviewRequestSource: manual</c>
    /// silences whatever GitHub requested from CODEOWNERS.
    /// </summary>
    private async Task<ReviewTriggerOutcome?> IgnoredRequestAsync(CodeHostBinding binding, CodeHostReviewRequest request,
        ReviewTriggerOutcome outcome, CodeHostOpenPullRequest open, CodeHostPullRequest? fresh, CancellationToken ct)
    {
        var team = request.Reviewer.Login is null;
        var byCodeOwners = !(team && outcome.Effective.ReviewRequests == ReviewRequestModes.Off)
            && outcome.Effective.ReviewRequestSource == ReviewRequestSources.Manual
            && await IsCodeOwnersRequestAsync(binding, request, open, fresh, ct);
        return IgnoredRequest(outcome, team, byCodeOwners);
    }

    /// <summary>GitHub #397: the rules of <see cref="IgnoredRequestAsync"/>, which explain shares.</summary>
    internal static ReviewTriggerOutcome? IgnoredRequest(ReviewTriggerOutcome outcome, bool team, bool byCodeOwners)
    {
        if (team && outcome.Effective.ReviewRequests == ReviewRequestModes.Off)
            return Because("reviewRequests", "Team review requests are off");
        if (byCodeOwners && outcome.Effective.ReviewRequestSource == ReviewRequestSources.Manual)
            return Because("reviewRequestSource", "GitHub requested the review from CODEOWNERS; only a request a person adds counts");
        return team && outcome.Result is ReviewTriggerResult.Refuse or ReviewTriggerResult.Ignore
            ? outcome with { Result = ReviewTriggerResult.Ignore }
            : null;

        ReviewTriggerOutcome Because(string field, string reason)
        {
            var origin = outcome.Provenance[field];
            return outcome with
            {
                Result = ReviewTriggerResult.Ignore, DecidingRule = origin, DecidingFile = null,
                Reason = $"{reason} ({origin.Scope.ToString().ToLowerInvariant()} {origin.DisplayName ?? origin.Key})",
            };
        }
    }

    /// <summary>
    /// GitHub #397: whether GitHub made the request from CODEOWNERS. Its timeline does not say, so it is one made for a code owner of the
    /// changed files within <see cref="CodeOwnersRequestWindow"/> of the PR opening, by its author, or of it being marked ready, by whoever
    /// did that. A request a person adds later, the author included, is theirs.
    /// </summary>
    private async Task<bool> IsCodeOwnersRequestAsync(CodeHostBinding binding, CodeHostReviewRequest request, CodeHostOpenPullRequest open,
        CodeHostPullRequest? fresh, CancellationToken ct)
    {
        if (policy is null)
            return false;
        binding = binding with { Target = binding.Target with { PrNumber = open.Number } };
        var pr = fresh ?? await binding.Host.GetPullRequestAsync(binding.Target, ct);
        if (!(Same(request.Actor, pr.AuthorLogin) && pr.CreatedAt is { } created && Follows(created))
            && !(await binding.Host.ListReadyForReviewAsync(binding.Target, ct)).Any(ready => Same(request.Actor, ready.Actor) && Follows(ready.At)))
            return false;
        ReviewOwnerResolution? owners;
        try
        {
            owners = await policy.CodeOwnersOfAsync(binding, pr, ct);
        }
        catch (CodeHostException ex)
        {
            // It came when GitHub's own requests come. A person whose request this was can ask again.
            logger.LogWarning(ex, "Could not read the code owners of {Repo} #{Pr}; the review request at its opening counts as GitHub's.",
                binding.Target.Repo, open.Number);
            return true;
        }
        return request.Reviewer.Login is { } login
            ? owners?.Users.Contains(login, StringComparer.OrdinalIgnoreCase) == true
            : owners?.Teams.Contains($"@{ReviewTriggerSnapshot.Owner(binding.Target.Repo)}/{request.Reviewer.TeamSlug}", StringComparer.OrdinalIgnoreCase) == true;

        // The webhook's time is the PR's last update and the timeline's has whole seconds, so either may read a moment early.
        bool Follows(DateTime at) => request.CreatedAt - at is var after && after > TimeSpan.FromSeconds(-5) && after <= CodeOwnersRequestWindow;
        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// GitHub #397: what a listed team's review request, the same request made by GitHub from CODEOWNERS, and a mention would do on a PR
    /// (or, without a <paramref name="binding"/>, on hypothetical facts, where the bot's team membership is not checked).
    /// </summary>
    internal async Task<ReviewTriggerRequestOutcomes> ExplainRequestsAsync(CodeHostBinding? binding, ReviewPollingRepo repo, bool enrolled,
        ReviewTrackedState tracked, string? reviewedHead, ReviewTriggerFacts facts, bool isOpen, IReadOnlyList<ReviewTriggerRule> rules,
        IReadOnlyList<ReviewTriggerOverride> overrides, CancellationToken ct)
    {
        var decision = Decide(enrolled, tracked, facts,
            tracked == ReviewTrackedState.None ? ReviewTriggerEvent.Review : ReviewTriggerEvent.Recheck, rules, overrides: overrides);
        var asked = !isOpen
            ? new ReviewTriggerRequestOutcome(ReviewTriggerResult.Ignore, "The PR is not open")
            : decision.Result == ReviewTriggerResult.NewRound && SameHead(reviewedHead, facts.HeadSha)
                && decision.Effective.ReRequest != ReviewReRequestModes.Rerun
                ? new(ReviewTriggerResult.Ignore, $"Already reviewed at {facts.HeadSha}; nothing new to review", decision.Provenance.GetValueOrDefault("reRequest"))
                : Of(decision);
        var uncounted = await UncountedTeamRequestAsync();
        return new(Team(byCodeOwners: false), Team(byCodeOwners: true),
            triggerSettings?.Value is { } settings && !ReviewMentions.StartsReview(settings.Mentions)
                ? new(ReviewTriggerResult.Ignore, $"Mentions start no review (Review:Triggers:Mentions is {settings.Mentions.Trim()})") : asked,
            StartLock(decision));

        ReviewTriggerRequestOutcome Team(bool byCodeOwners) =>
            uncounted ?? (IgnoredRequest(decision, team: true, byCodeOwners) is { } ignored ? Of(ignored) : asked);

        async Task<ReviewTriggerRequestOutcome?> UncountedTeamRequestAsync()
        {
            var owner = ReviewTriggerSnapshot.Owner(repo.Repo);
            var current = policy is null ? null : await policy.GetAsync(ct);
            var teams = (current is null ? [] : policy!.ReviewRequestTeams(current)).Select(ReviewTriggerSnapshot.NormalizeTeam).OfType<string>()
                .Where(name => ReviewTriggerSnapshot.Owner(name).Equals(owner, StringComparison.OrdinalIgnoreCase)).ToArray();
            var origin = decision.Provenance.GetValueOrDefault("reviewRequestTeams");
            if (teams.Length == 0)
                return new(ReviewTriggerResult.Ignore, $"reviewRequestTeams lists no team of {owner}", origin);
            if (binding is null)
                return null;
            try
            {
                foreach (var name in teams)
                    if (await IsReviewTargetAsync(binding, repo, new(null, name[(name.IndexOf('/') + 1)..]), ct))
                        return null;
            }
            catch (CodeHostException ex)
            {
                return new(ReviewTriggerResult.Ignore, $"Could not check whether the bot is in a listed team of {owner} ({Describe(ex)})", origin);
            }
            return new(ReviewTriggerResult.Ignore, $"The bot is in none of the listed teams of {owner}, and reviewRequestTeamsMembership requires it", origin);
        }

        static ReviewTriggerRequestOutcome Of(ReviewTriggerOutcome outcome) => new(outcome.Result, outcome.Reason, outcome.DecidingRule);
    }

    /// <summary>GitHub #397: "start is locked by team acme/payments; the repo rule's start: off is ignored", or null.</summary>
    private static string? StartLock(ReviewTriggerOutcome outcome)
    {
        if (outcome.Blocked?.LastOrDefault(field => field is { Field: "start", Attempt: not null }) is not { Attempt: { } attempt } blocked)
            return null;
        var start = outcome.Contributions.FirstOrDefault(rule => rule.Origin == attempt)?.Settings.Start;
        return $"start is locked by the {Scope(blocked.Lock)} rule {blocked.Lock.DisplayName ?? blocked.Lock.Key}; the {Scope(attempt)} rule's start"
            + (start is null ? "" : $": {start.ToString()!.ToLowerInvariant()}") + " is ignored";

        static string Scope(ReviewRuleOrigin origin) => origin.Scope.ToString().ToLowerInvariant();
    }
}
