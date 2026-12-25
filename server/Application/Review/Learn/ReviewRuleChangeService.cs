using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Learn;

/// <summary>Findings a check raised in a period, and how many of them people dismissed.</summary>
public sealed record ReviewRuleOutcomeDto(int Raised, int Dismissed);

/// <summary>One week of findings over every check. <c>Start</c> is the first of its seven UTC days.</summary>
public sealed record ReviewRuleWeekDto(DateTime Start, int Raised, int Dismissed);

/// <summary>
/// One person's answer to a finding, behind a suggested change. <c>Won</c>: <c>person</c> (the finding was dismissed), <c>antiphon</c> (it stood),
/// or null while it is not settled.
/// </summary>
public sealed record ReviewRuleDisputeDto(string Repo, int? PrNumber, string FindingKey, string? Title, string Login, string? Name, string? Said, string? Won,
    string? ThreadUrl, DateTime At);

/// <summary>
/// The A/B on old reviews, in the numbers a reader needs: the false alarms the current rules raise and how many the change removes or adds, the
/// real problems it loses (<c>Real</c>: out of how many; null on an A/B from before that was kept), and the reviews the change came from
/// (<c>Cases</c>), with how many of them it sets right.
/// </summary>
public sealed record ReviewRuleReplayDto(int FalseAlarms, int FalseAlarmsGone, int FalseAlarmsNew, int? Real, int RealLost, int Cases, int CasesFixed);

/// <summary>A suggested change to a check, as the rule changes page shows it.</summary>
public sealed record ReviewRuleChangeDto
{
    public required Guid Id { get; init; }

    /// <summary><see cref="ReviewLearnStatuses"/>.</summary>
    public required string Status { get; init; }

    /// <summary><see cref="ReviewLearnKinds"/>.</summary>
    public required string Kind { get; init; }

    public required string Repo { get; init; }
    public required IReadOnlyList<string> Repos { get; init; }
    public required string LayerKind { get; init; }
    public string? CheckId { get; init; }
    public string? CheckTitle { get; init; }
    public string? PathGlob { get; init; }
    public string? FilePath { get; init; }
    public string? Summary { get; init; }
    public string? Why { get; init; }

    /// <summary>The whole text of <see cref="FilePath"/> with the change (not a diff).</summary>
    public string? PatchText { get; init; }

    public int? PullRequestNumber { get; init; }
    public string? PullRequestUrl { get; init; }
    public string? LayerRepo { get; init; }
    public string? Problem { get; init; }
    public DateTime CreatedAt { get; init; }

    /// <summary>It does not move on by itself: a person approves or dismisses it.</summary>
    public bool NeedsPerson { get; init; }

    public bool MayApprove { get; init; }
    public bool MayOpenPullRequest { get; init; }
    public bool MayEdit { get; init; }
    public bool MayDismiss { get; init; }

    /// <summary>The check's findings of the last <see cref="ReviewRuleChanges.CheckDays"/> days where the change applies.</summary>
    public int Raised { get; init; }

    public int Dismissed { get; init; }
    public IReadOnlyList<ReviewRuleDisputeDto> Disputes { get; init; } = [];
    public ReviewRuleReplayDto? Replay { get; init; }
    public DateTime? MergedAt { get; init; }

    /// <summary>Null when Antiphon merged it without a person.</summary>
    public string? MergedBy { get; init; }

    /// <summary>
    /// The check's findings in the <see cref="ReviewRuleChanges.EffectDays"/> days before the day of the merge, and from the day after it. The
    /// day itself counts for neither: its findings were made partly under each rule.
    /// </summary>
    public ReviewRuleOutcomeDto? Before { get; init; }

    public ReviewRuleOutcomeDto? Since { get; init; }
}

/// <summary><c>Total</c>: how many there are; <c>Changes</c> has at most the newest <see cref="ReviewRuleChangeService.MaxListed"/>.</summary>
public sealed record ReviewRuleChangesDto(IReadOnlyList<ReviewRuleChangeDto> Changes, int Total, IReadOnlyList<ReviewRuleWeekDto> Weeks, bool MayDecide);

/// <summary>The change after an action, and what the person should know about it (an approved change that could not be merged yet).</summary>
public sealed record ReviewRuleChangeResultDto(ReviewRuleChangeDto Change, string? Note);

/// <summary><c>Decision</c>: <c>approve</c> or <c>dismiss</c>.</summary>
public sealed record ReviewRuleChangeDecisionRequest(string? Decision);

public sealed record ReviewRuleChangeEditRequest(string? Text);

/// <summary>What the rule changes page derives from a proposal and the finding counts. Pure.</summary>
public static class ReviewRuleChanges
{
    public const int CheckDays = 90;
    public const int EffectDays = 30;
    public const int Weeks = 12;
    public const int MaxSaid = 400;

    /// <summary>
    /// Whether the proposal waits for a person: a gated or guard-refused one; one whose A/B passed but that has a gate, no pull request or a
    /// problem; an approved one that could not be merged; and, with the A/B off (<paramref name="tested"/> false), one that nothing will test.
    /// </summary>
    public static bool NeedsPerson(ReviewLearnProposal p, bool tested) => p.Status switch
    {
        ReviewLearnStatuses.Gated or ReviewLearnStatuses.Refused => true,
        ReviewLearnStatuses.Passed => p.GateId is not null || p.PullRequestNumber is null || p.Problem is not null,
        ReviewLearnStatuses.Approved => p.Problem is not null,
        ReviewLearnStatuses.Proposed or ReviewLearnStatuses.AwaitingEval => !tested,
        _ => false,
    };

    public static ReviewRuleReplayDto? Replay(ReviewLearnEvalOutcome? outcome)
    {
        if (outcome is null)
            return null;
        static int Count(IEnumerable<string> expectations, string prefix) => expectations.Count(e => e.StartsWith(prefix, StringComparison.Ordinal));
        var fresh = outcome.Cases.Where(c => c.New).ToList();
        return new ReviewRuleReplayDto(outcome.Variants[0].MustNotPostFailures,
            outcome.Cases.Sum(c => Count(c.Improvements, ReviewEvalComparisons.MustNotPostPrefix)),
            outcome.Cases.Sum(c => Count(c.Regressions, ReviewEvalComparisons.MustNotPostPrefix)),
            outcome.Variants[0].MustFindTotal,
            outcome.Cases.Sum(c => Count(c.Regressions, ReviewEvalComparisons.MustFindPrefix)),
            fresh.Count, fresh.Count(c => c.CandidatePassed));
    }

    /// <summary>One line per person and finding (their latest answer, with words when any had them), newest first.</summary>
    public static IReadOnlyList<ReviewRuleDisputeDto> Disputes(IEnumerable<ReviewRuleChangeDisputeRow> rows) => rows
        .GroupBy(r => (r.Repo.ToLowerInvariant(), r.PrNumber, r.FindingKey, r.Login.ToLowerInvariant()))
        .Select(g => g.OrderBy(r => Said(r) is null).ThenByDescending(r => r.CreatedAt).First())
        .OrderByDescending(r => r.CreatedAt)
        .Select(r => new ReviewRuleDisputeDto(r.Repo, r.PrNumber, r.FindingKey, r.Title, r.Login, r.DisplayName, Said(r), Won(r.FindingStatus), r.ThreadUrl, r.CreatedAt))
        .ToList();

    private static string? Said(ReviewRuleChangeDisputeRow r)
    {
        var text = string.IsNullOrWhiteSpace(r.Text) ? r.Instruction : r.Text;
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim() is { Length: > MaxSaid } said ? said[..MaxSaid].TrimEnd() + "…" : text.Trim();
    }

    private static string? Won(ReviewFindingStatus? status) => status switch
    {
        ReviewFindingStatus.Dismissed => "person",
        null or ReviewFindingStatus.Open or ReviewFindingStatus.Disputed => null,
        _ => "antiphon",
    };

    /// <summary>The findings of the proposal's check where the change applies: its repos for a repo or team change, every repo for an org one.</summary>
    public static IReadOnlyList<ReviewCheckDayRow> RowsOf(ReviewLearnProposal p, ILookup<string, ReviewCheckDayRow> byCheck) =>
        p.CheckId is null ? [] : byCheck[p.CheckId.ToLowerInvariant()]
            .Where(r => p.LayerKind == ReviewLayerKinds.Org || p.Repos.Append(p.Repo).Contains(r.Repo, StringComparer.OrdinalIgnoreCase)).ToList();

    public static ReviewRuleOutcomeDto Between(IEnumerable<ReviewCheckDayRow> rows, DateTime from, DateTime until)
    {
        var list = rows.Where(r => r.Day >= from && r.Day < until).ToList();
        return new(list.Sum(r => r.Raised), list.Sum(r => r.Dismissed));
    }

    /// <summary>The last <see cref="Weeks"/> weeks up to and with <paramref name="today"/>, oldest first, empty ones too.</summary>
    public static IReadOnlyList<ReviewRuleWeekDto> ByWeek(IReadOnlyCollection<ReviewCheckDayRow> rows, DateTime today)
    {
        var first = today.AddDays(1 - 7 * Weeks);
        return Enumerable.Range(0, Weeks).Select(i => first.AddDays(7 * i)).Select(start =>
        {
            var week = Between(rows, start, start.AddDays(7));
            return new ReviewRuleWeekDto(start, week.Raised, week.Dismissed);
        }).ToList();
    }
}

/// <summary>
/// The rule changes page: the changes to checks that disputes suggested (learn proposals, GitHub #191), with what led to each and what happened to
/// its check since it was merged, and a person's actions on them. Antiphon tests, opens and merges them by itself where its settings allow; here a
/// person can step in at any point. The actions change review configuration, so they need a review policy administrator, as the
/// <c>LearnProposal</c> gate does.
/// </summary>
public sealed class ReviewRuleChangeService(
    IReviewRuleChangeStore store,
    IUnitOfWork work,
    ReviewReadScope reads,
    ReviewViewer viewer,
    ReviewLearnService learn,
    ReviewCheckCatalogue catalogue,
    CodeHostRouter router,
    IOptions<ReviewSettings> settings,
    IEventBus events,
    TimeProvider time,
    ILogger<ReviewRuleChangeService>? logger = null)
{
    public const int MaxListed = 500;

    /// <summary>The most pull requests one pass asks the code host about.</summary>
    public const int MaxPullRequestsPerPass = 50;

    /// <summary>How long after it was dismissed a proposal's pull request is still looked at.</summary>
    public const int DismissedDays = 30;

    /// <summary><c>GET /api/review-learn/changes</c>: for a repo (read access) or every repo (instance-wide access).</summary>
    public async Task<ReviewRuleChangesDto> ListAsync(string? repo, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(repo) ? null : repo.Trim();
        await RequireReadAsync(name, ct);
        var proposals = await store.NewestAsync(name, MaxListed, ct);
        var total = proposals.Count < MaxListed ? proposals.Count : await store.CountAsync(name, ct);
        var (changes, days) = await ReadAsync(proposals, name, ct);
        return new ReviewRuleChangesDto(changes, total, ReviewRuleChanges.ByWeek(days, Now().Date), MayDecide());
    }

    /// <summary>
    /// <c>POST /api/review-learn/proposals/{id}/decision</c>: approve merges the change (its pull request is opened first when it has none); dismiss
    /// ends it. A gate waiting for the same decision is settled with it.
    /// </summary>
    public async Task<ReviewRuleChangeResultDto> DecideAsync(Guid id, ReviewRuleChangeDecisionRequest request, CancellationToken ct)
    {
        var proposal = await TrackedAsync(id, ct);
        var approve = request.Decision switch
        {
            "approve" => true,
            "dismiss" => false,
            _ => throw new BadRequestException("decision is approve or dismiss.", "review_rule_change_decision"),
        };
        if (approve ? !MayApprove(proposal) : !MayDismiss(proposal))
            throw new ConflictException($"This change is {proposal.Status}; it cannot be {(approve ? "approved" : "dismissed")} now.", "review_rule_change_state");
        var decision = approve ? ReviewGateDecision.Approve : ReviewGateDecision.Close;
        var now = Now();
        await SettleGateAsync(proposal, decision, viewer.Login, now, ct);
        var note = await ReviewLearnMerges.DecideProposalAsync(store, router, settings.Value, proposal, decision, viewer.Login, now, ct);
        if (!approve)
        {
            var open = proposal.PullRequestNumber is { } number ? $" Its pull request {proposal.LayerRepo}#{number} stays open on the code host; close it there." : "";
            proposal.Problem = $"Dismissed by {viewer.Login}.{open}";
            note = open.Length > 0 ? proposal.Problem : null;
        }

        return await SavedAsync(proposal, note, ct);
    }

    /// <summary><c>POST /api/review-learn/proposals/{id}/pull-request</c>: opens its pull request now, before its A/B; the A/B still runs.</summary>
    public async Task<ReviewRuleChangeResultDto> OpenPullRequestAsync(Guid id, CancellationToken ct)
    {
        var proposal = await TrackedAsync(id, ct);
        if (!MayOpenPullRequest(proposal))
            throw new ConflictException(proposal.PullRequestNumber is { } number ? $"This change is already in pull request {proposal.LayerRepo}#{number}."
                : $"This change is {proposal.Status}; no pull request can be opened for it here.", "review_rule_change_state");
        var id8 = proposal.Id.ToString("N")[..8];
        await ReviewLearnPullRequests.OpenAsync(router, settings.Value, [proposal], $"antiphon/learn-p{id8}", $"learn proposal {id8}, opened by {viewer.Login}",
            proposal.Status == ReviewLearnStatuses.Proposed ? ReviewLearnStatuses.AwaitingEval : null, Now(), ct);
        return await SavedAsync(proposal, proposal.PullRequestNumber is null ? proposal.Problem : null, ct);
    }

    /// <summary><c>PUT /api/review-learn/proposals/{id}/text</c>: a person's own text for the change (<see cref="ReviewLearnService.EditAsync"/>).</summary>
    public async Task<ReviewRuleChangeResultDto> EditAsync(Guid id, ReviewRuleChangeEditRequest request, CancellationToken ct)
    {
        var proposal = await TrackedAsync(id, ct);
        await learn.EditAsync(proposal, request.Text ?? "", ct);
        // The gate was about the text before; the new one gets a gate of its own when its A/B asks for a person.
        await SettleGateAsync(proposal, ReviewGateDecision.Close, viewer.Login, Now(), ct);
        proposal.GateId = null;
        return await SavedAsync(proposal, null, ct);
    }

    /// <summary>
    /// The scheduled look at the code host: a proposal whose pull request a person merged there is merged (when, and by whom), one whose pull request
    /// was closed there is dismissed. Returns how many changed.
    /// </summary>
    public async Task<int> SyncPullRequestsAsync(CancellationToken ct)
    {
        var now = Now();
        var changed = 0;
        var tracked = await store.TrackedInPullRequestAsync(now.AddDays(-DismissedDays), MaxPullRequestsPerPass, ct);
        foreach (var group in tracked.GroupBy(p => (p.Host, Repo: p.LayerRepo!, Number: p.PullRequestNumber!.Value)))
        {
            CodeHostPullRequest pr;
            try
            {
                var binding = router.Resolve(group.Key.Host, group.Key.Repo, group.Key.Number, null, null);
                pr = await binding.Host.GetPullRequestAsync(binding.Target with { PrNumber = group.Key.Number }, ct);
            }
            catch (Exception ex) when (ex is HttpException or CodeHostException)
            {
                logger?.LogWarning("Learn pull request {Repo}#{Number} could not be read: {Message}", group.Key.Repo, group.Key.Number, ex.Message);
                continue;
            }

            foreach (var proposal in group)
            {
                if (pr.State == CodeHostPullRequestState.Merged)
                {
                    var by = pr.MergedByLogin ?? "the code host";
                    await SettleGateAsync(proposal, ReviewGateDecision.Approve, by, now, ct);
                    (proposal.Status, proposal.Problem, proposal.MergedAt, proposal.MergedBy, proposal.UpdatedAt) =
                        (ReviewLearnStatuses.Merged, null, pr.ClosedAt ?? now, by, now);
                    proposal.ProvenanceJson = ReviewLearnMerges.WithProvenance(proposal.ProvenanceJson, "merge", $"merged on the code host by {by}");
                    changed++;
                }
                else if (pr.State == CodeHostPullRequestState.Closed && proposal.Status != ReviewLearnStatuses.Rejected)
                {
                    await SettleGateAsync(proposal, ReviewGateDecision.Close, "the code host", now, ct);
                    (proposal.Status, proposal.Problem, proposal.UpdatedAt) =
                        (ReviewLearnStatuses.Rejected, "Its pull request was closed on the code host without a merge.", now);
                    changed++;
                }
            }
        }

        if (changed > 0)
            await work.SaveAsync(ct);
        return changed;
    }

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    private bool MayDecide() => ReviewPolicyService.IsPolicyAdmin(reads, viewer);

    /// <summary>Whether the A/B will test the proposal (it is on for its layer and repo, and can run).</summary>
    private bool Tested(ReviewLearnProposal p) =>
        ReviewLearnPrerequisites.EvalReady(settings.Value) && ReviewLearnMerges.Switches(settings.Value, p).EvalEnabled.Value;

    private bool MayApprove(ReviewLearnProposal p) => p.Status != ReviewLearnStatuses.Refused && p.PatchText is not null && ReviewRuleChanges.NeedsPerson(p, Tested(p));

    private static bool MayDismiss(ReviewLearnProposal p) =>
        p.Status == ReviewLearnStatuses.Proposed || p.Status == ReviewLearnStatuses.Refused || ReviewLearnStatuses.OnTheWay.Contains(p.Status);

    private static bool MayOpenPullRequest(ReviewLearnProposal p) => p is { PullRequestNumber: null, PatchText: not null, FilePath: not null, LayerRepo: not null }
        && (p.Status == ReviewLearnStatuses.Proposed || ReviewLearnStatuses.OnTheWay.Contains(p.Status));

    private static bool MayEdit(ReviewLearnProposal p) => MayOpenPullRequest(p) && p is { RunId: not null, Target: not null }
        && p.Status is (ReviewLearnStatuses.Proposed or ReviewLearnStatuses.Gated or ReviewLearnStatuses.Passed);

    private async Task RequireReadAsync(string? repo, CancellationToken ct)
    {
        if (reads.HasInstanceScope(viewer))
            return;
        if (repo is null || await reads.GrantedRepositoryKeyAsync(viewer, ReviewHost.GitHub, repo, ct) is null)
            throw new ForbiddenException("You need access to the repository to see its rule changes.", "review_run_repo_scope");
    }

    private async Task<ReviewLearnProposal> TrackedAsync(Guid id, CancellationToken ct)
    {
        if (!MayDecide())
            throw new ForbiddenException("A rule change changes review configuration; a review policy administrator decides it.", "review_learn_forbidden");
        return await store.FindTrackedAsync(id, ct) ?? throw reads.NotFound("Review learn proposal", id);
    }

    private async Task SettleGateAsync(ReviewLearnProposal proposal, ReviewGateDecision decision, string by, DateTime now, CancellationToken ct)
    {
        if (proposal.GateId is not { } gateId || await store.FindTrackedGateAsync(gateId, ct) is not { } gate || gate.Status == ReviewQueueItemStatus.Done)
            return;
        (gate.Status, gate.Decision, gate.DecidedAt, gate.DecidedBy, gate.DecidedViaByoaKeyId) =
            (ReviewQueueItemStatus.Done, decision, now, by, by == viewer.Login ? viewer.ByoaKeyId : null);
    }

    private async Task<ReviewRuleChangeResultDto> SavedAsync(ReviewLearnProposal proposal, string? note, CancellationToken ct)
    {
        await work.SaveAsync(ct);
        if (proposal.RunId is { } runId)
            await events.PublishToAllAsync(ReviewService.RunChangedEvent, new ReviewRunChangedEvent(runId), ct);
        var (changes, _) = await ReadAsync([proposal], null, ct);
        return new ReviewRuleChangeResultDto(changes[0], note);
    }

    private async Task<(List<ReviewRuleChangeDto> Changes, List<ReviewCheckDayRow> Days)> ReadAsync(IReadOnlyList<ReviewLearnProposal> proposals, string? repo,
        CancellationToken ct)
    {
        var today = Now().Date;
        var since = proposals.Select(p => p.MergedAt).OfType<DateTime>().Select(at => at.Date.AddDays(-ReviewRuleChanges.EffectDays))
            .Append(today.AddDays(1 - ReviewRuleChanges.CheckDays)).Min();
        var days = await store.FindingDaysAsync(repo, since, ct);
        var byCheck = days.ToLookup(d => d.CheckId.ToLowerInvariant());
        var signalIds = proposals.SelectMany(p => p.SignalIds).Distinct().ToList();
        var disputes = signalIds.Count == 0 ? [] : (await store.DisputesAsync(signalIds, ct))
            // Someone who may read only this repo does not get other repos' replies with a change promoted from several.
            .Where(d => reads.HasInstanceScope(viewer) || string.Equals(d.Repo, repo, StringComparison.OrdinalIgnoreCase)).ToDictionary(d => d.SignalId);
        var titles = catalogue.LoadLocal().Checks.GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Title, StringComparer.OrdinalIgnoreCase);
        var decides = MayDecide();
        var changes = proposals.Select(p =>
        {
            var rows = ReviewRuleChanges.RowsOf(p, byCheck);
            var recent = ReviewRuleChanges.Between(rows, today.AddDays(1 - ReviewRuleChanges.CheckDays), today.AddDays(1));
            var mergedDay = p.MergedAt?.Date;
            return new ReviewRuleChangeDto
            {
                Id = p.Id, Status = p.Status, Kind = p.Kind, Repo = p.Repo, Repos = p.Repos, LayerKind = p.LayerKind, CheckId = p.CheckId,
                CheckTitle = p.CheckId is { } checkId ? titles.GetValueOrDefault(checkId) : null, PathGlob = p.PathGlob, FilePath = p.FilePath,
                Summary = p.Summary ?? p.Change, Why = p.Why, PatchText = p.PatchText, PullRequestNumber = p.PullRequestNumber,
                PullRequestUrl = p.PullRequestUrl, LayerRepo = p.LayerRepo, Problem = p.Problem, CreatedAt = p.CreatedAt,
                NeedsPerson = ReviewRuleChanges.NeedsPerson(p, Tested(p)), MayApprove = decides && MayApprove(p),
                MayOpenPullRequest = decides && MayOpenPullRequest(p), MayEdit = decides && MayEdit(p), MayDismiss = decides && MayDismiss(p),
                Raised = recent.Raised, Dismissed = recent.Dismissed,
                Disputes = ReviewRuleChanges.Disputes(p.SignalIds.Select(s => disputes.GetValueOrDefault(s)).OfType<ReviewRuleChangeDisputeRow>()),
                Replay = ReviewRuleChanges.Replay(ReviewLearnEvals.OutcomeOf(p)), MergedAt = p.MergedAt, MergedBy = p.MergedBy,
                Before = mergedDay is { } day ? ReviewRuleChanges.Between(rows, day.AddDays(-ReviewRuleChanges.EffectDays), day) : null,
                Since = mergedDay is { } merged ? ReviewRuleChanges.Between(rows, merged.AddDays(1), today.AddDays(1)) : null,
            };
        }).ToList();
        return (changes, days);
    }
}
