using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

// Wire DTOs of docs/features/012-review-engine/api.md. Enums serialise as PascalCase strings.

public sealed record ReviewListDto<T>(IReadOnlyList<T> Items, int Total);

/// <summary>
/// GitHub #116: <c>GET /api/review-runs</c>. <see cref="Finished"/> counts the finished runs that match the other filters
/// (status, repo, stage, q, gate); with <see cref="ActiveOnly"/> they are left out of <see cref="Items"/>, and
/// <see cref="FinishedHidden"/> is that count (otherwise 0). <see cref="FailedActiveDays"/> is the window in force.
/// </summary>
public sealed record ReviewRunListDto(
    IReadOnlyList<ReviewRunSummaryDto> Items, int Total, bool ActiveOnly, int Finished, int FinishedHidden, int FailedActiveDays)
{
    /// <summary>
    /// GitHub #281, with <c>groupBy=sections</c>: the listed runs placed in the viewer's sections, in order (configured and own sections,
    /// then the built-in ones, one per team); null otherwise.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReviewRunGroupDto>? Groups { get; init; }
}

/// <summary>
/// GitHub #281: one section of the runs list with the runs placed in it. <c>Kind</c> is <c>section</c> (a configured or own section),
/// <c>me</c>, <c>team</c> (one per team, with <c>Team</c>), <c>anyone</c> or <c>rest</c>. <c>Collapsed</c> and <c>Hidden</c> are the viewer's.
/// </summary>
public sealed record ReviewRunGroupDto(string Key, string Name, string Kind, string? Team, int Order, bool Collapsed, bool Hidden,
    IReadOnlyList<Guid> RunIds)
{
    /// <summary>GitHub #344: what the section does with the viewer's ignored pull requests: <c>hide</c> (the default), <c>show</c> or <c>only</c>.</summary>
    public string IgnoredMode { get; init; } = ReviewQueueSectionStateDto.HideIgnored;

    /// <summary>GitHub #344: how many of the section's runs the viewer ignores (left out of <see cref="RunIds"/> while hidden).</summary>
    public int Ignored { get; init; }
}

public sealed record ReviewItemsDto<T>(IReadOnlyList<T> Items);

/// <summary>
/// The run subject. <c>RepositoryKey</c> is the immutable repository identity <c>issuer|id</c> captured at intake
/// (<c>ReviewSubjects.ProviderRepositoryKey</c>), the key a repository-scoped workflow save takes (GH-62 S2); null
/// for a subject captured without one (local and legacy runs).
/// </summary>
public sealed record ReviewSubjectDto(
    Guid Id,
    ReviewHost Host,
    string Repo,
    string? RepositoryKey,
    int? PrNumber,
    string Title,
    string? Url,
    string AuthorLogin,
    string? AuthorDisplayName,
    string? AuthorResolvedBy,
    string OpenedByLogin,
    string BaseRef,
    string HeadRef,
    string BaseSha,
    string HeadSha,
    IReadOnlyList<ReviewOwnerDto> Owners,
    string? OwnersSource = null)
{
    /// <summary>GitHub #280: the pull request's labels as intake last read them.</summary>
    public IReadOnlyList<string> Labels { get; init; } = [];

    /// <summary>GitHub #280: the pull request was a draft when intake last read it.</summary>
    public bool IsDraft { get; init; }

    /// <summary>GitHub #280: the size bucket of the counted changed lines (XS, S, M, L, XL); null before intake measured it.</summary>
    public string? Size { get; init; }

    /// <summary>
    /// GitHub #346: how the author of a pull request a service account opened was resolved: every person a signal named, and the
    /// model's pick and confidence when it chose between them. Null when the author was not resolved (a person opened it).
    /// </summary>
    public ReviewAuthorResolutionDto? AuthorResolution { get; init; }
}

/// <summary>GitHub #346: one person a signal named (<c>requested-by</c>, <c>co-authored-by</c>, <c>commit-author</c>, <c>ticket</c>, <c>branch</c>).</summary>
public sealed record ReviewAuthorCandidateDto(string Login, string Signal, string Evidence);

/// <summary>GitHub #346: the stored author resolution; <c>By</c> is the deciding signal, <c>model</c> or <c>unknown</c>.</summary>
public sealed record ReviewAuthorResolutionDto(
    string By,
    IReadOnlyList<ReviewAuthorCandidateDto> Candidates,
    string? ModelPick,
    double? ModelConfidence,
    string? ModelProblem,
    string? CommitsProblem,
    DateTime At);

/// <summary>A code owner: <c>Kind</c> is <c>Team</c> or <c>User</c>.</summary>
public sealed record ReviewOwnerDto(string Kind, string Name);

public sealed record BlastRadiusDto(int Reach, int ExternalContract, int Data, int RollbackAtRelease, int ReversalAfterMonths, int Exposure);

/// <summary>
/// GitHub #283: a run's required checks as the await-checks wait last read them on its head: <c>passed</c>, <c>pending</c>, <c>failed</c>,
/// <c>none</c> (nothing awaited) or <c>off</c> (WaitForChecks off), the counts, and each awaited check with its link.
/// </summary>
public sealed record ReviewRunChecksDto(string HeadSha, string State, int Passed, int Total, string Summary, DateTime ReadAt,
    IReadOnlyList<ReviewRunCheckDto> Checks)
{
    /// <summary>
    /// GitHub #333: the checks could not be read (<c>CI unknown</c>: the code host refused, or the required list could not be read). They
    /// stay pending, and a refresh or a poll reads them again.
    /// </summary>
    public bool Unknown => State == "pending" && Summary.StartsWith(Execution.ReviewChecksWait.UnknownPrefix, StringComparison.Ordinal);

    /// <summary>
    /// GitHub #333: for a run behind the PR head (no round for the new commits yet), the checks on the PR's latest head, read beside the
    /// reviewed head's; null otherwise.
    /// </summary>
    public ReviewRunChecksDto? Latest { get; init; }

    /// <summary>
    /// GitHub #337: the bot approved this head under <c>WaitForChecks: watch</c> and the run keeps reading its checks (check events, refresh,
    /// a due poll) after the approval.
    /// </summary>
    public bool Watching { get; init; }

    /// <summary>The last failed set (head and names) accounted for by waiver or announcement. A waiver implies no comment delivery.</summary>
    public string? Announced { get; init; }
}

/// <summary>
/// GitHub #283: one awaited check: <c>passed</c>, <c>failed</c>, <c>pending</c> or <c>expected</c> (not reported yet). GitHub #337: with the
/// code host's description of it (a status's description, a check run's title).
/// </summary>
public sealed record ReviewRunCheckDto(string Name, string State, string? Url, string? Description = null)
{
    /// <summary>GitHub #337: a waiting check whose description speaks of approvals: it turns green only once enough people approve.</summary>
    public bool WaitsForApprovals => State is "pending" or "expected" && Execution.ReviewChecksWait.CountsApprovals(Description);
}

/// <summary>
/// CARD-2540 (GitHub #297): who paused automatic rounds on the PR, when, and why (null when no reason was given); <c>Until</c> is when
/// the pause resumes by itself (null when it stays until someone resumes it).
/// </summary>
public sealed record ReviewRunPauseDto(string By, DateTimeOffset At, string? Reason, DateTimeOffset? Until = null)
{
    public static ReviewRunPauseDto Of(ReviewTriggerOverride pause) =>
        new(pause.Actor, pause.CreatedAt, ReviewPause.ReasonOf(pause), pause.ExpiresAt);
}

/// <summary>
/// CARD-2540 (GitHub #297): <c>POST /api/review-runs/{id}/pause</c>: an optional reason, shown with the pause, and an optional auto-resume
/// time (in the future, at most 30 days ahead).
/// </summary>
public sealed record ReviewRunPauseRequest(string? Reason, DateTimeOffset? Until = null);

/// <summary>The optional reason recorded with a manual Resume decision and announced on the PR.</summary>
public sealed record ReviewRunResumeRequest(string? Reason);

public class ReviewRunSummaryDto
{
    /// <summary>GitHub #283: the required checks on the current head, when the await-checks wait has read them.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewRunChecksDto? Checks { get; init; }

    /// <summary>
    /// GitHub #283: no open finding above the bar (below-bar and advice findings left out) and every required check passed on the current
    /// head (or none is required): what the row's clean mark shows. False while the checks have not been read on this head.
    /// </summary>
    public bool Clean => CurrentChecks is { State: "passed" or "none" or "off" } && OpenFindings - OpenBelowBar - OpenAdvice <= 0;

    /// <summary>
    /// GitHub #333: the checks that say where CI stands: the reviewed head's, or the latest head's when the reviewed head's could not be read
    /// and the run is behind (so an old read error does not stay on the badge, <c>clean:</c> and the digest).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ReviewRunChecksDto? CurrentChecks => Checks is { Unknown: true, Latest: { } latest } ? latest : Checks;

    public string? BehindHeadSha { get; init; }
    public DateTime? BehindSince { get; init; }

    /// <summary>GitHub #297: the commits <see cref="BehindHeadSha"/> adds to the reviewed head; null when not behind or not read.</summary>
    public int? BehindCommits { get; init; }

    /// <summary>
    /// GitHub #308: the round a push is waiting for (the update debounce): when it starts, the head it reviews, the pushes since the last
    /// review. Null when none is pending.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewPendingRoundDto? PendingRound { get; init; }

    public string? TriggerPolicyReason { get; init; }

    /// <summary>
    /// CARD-2540 (GitHub #297): automatic rounds on the run's pull request are paused (Pause on the run page, or <c>/antiphon pause</c>):
    /// who paused them, since when and why. Null when they are not paused, and on a dry run.
    /// </summary>
    public ReviewRunPauseDto? Paused { get; init; }

    public required Guid Id { get; init; }
    public required ReviewSubjectDto Subject { get; init; }
    public required ReviewRunStatus Status { get; init; }
    public required ReviewStage Stage { get; init; }
    public required int Round { get; init; }
    public required int BotOnlyRounds { get; init; }
    public required bool? NeedsHumanApproval { get; init; }
    public required int OpenFindings { get; init; }
    /// <summary>Open blockers excluding out-of-diff advice (#348).</summary>
    public required int OpenBlockers { get; init; }

    /// <summary>GitHub #267: the open findings placed below their round's bar (stored, not posted, not blocking); part of <see cref="OpenFindings"/>.</summary>
    public int OpenBelowBar { get; init; }

    /// <summary>Open worth-advice majors (#267) and out-of-diff advice (#348) outside <see cref="OpenBelowBar"/>.</summary>
    public int OpenAdvice { get; init; }

    /// <summary>Open counts by severity (#280) exclude out-of-diff advice but still include worth-advice majors.</summary>
    public int OpenMajors { get; init; }
    public int OpenMinors { get; init; }
    public int OpenNits { get; init; }
    public required IReadOnlyList<string> Models { get; init; }

    /// <summary>Actual plus estimated.</summary>
    public required decimal CostUsd { get; init; }

    /// <summary>API calls (cost basis <c>actual</c>).</summary>
    public required decimal CostActualUsd { get; init; }

    /// <summary>Seat API-equivalent (cost basis <c>api-equivalent</c>, D-20).</summary>
    public required decimal CostEstimatedUsd { get; init; }

    /// <summary>
    /// GitHub #279: what reviewer calls a push superseded (or a close stopped) spent before they were stopped; part of
    /// <see cref="CostUsd"/>, shown apart so rapid-push waste is its own figure.
    /// </summary>
    public decimal CostSupersededUsd { get; init; }

    public required BlastRadiusDto? BlastRadius { get; init; }
    public required DateTime StartedAt { get; init; }
    public required DateTime UpdatedAt { get; init; }
    public required ReviewWaitingOn? WaitingOn { get; init; }

    /// <summary>GitHub #90: the gate the run is parked on, or null.</summary>
    public ReviewOpenGateDto? OpenGate { get; init; }

    /// <summary>
    /// GitHub #226, runs list only: which of the run's owner teams the viewer belongs to (per <c>Review:Viewers</c> teams, else the
    /// code host's team membership), for the "Waiting for my teams" sections. Null when the run has no team owner, does not wait on
    /// a person, or the viewer's membership cannot be known (the page then shows every owner team).
    /// </summary>
    public IReadOnlyList<string>? ViewerTeams { get; set; }

    /// <summary>
    /// GitHub #281: the keys of the viewer's configured and own sections whose query the run matches, in section order; null when the
    /// viewer has none. Where the run is placed (first match, or every <c>repeat</c> one) is the list's to decide.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Sections { get; set; }

    public IReadOnlyList<ReviewActiveExecutionDto> ActiveExecutions { get; init; } = [];

    /// <summary>GitHub #88: a dry run sends nothing to the code host.</summary>
    public bool DryRun { get; init; }

    /// <summary>GitHub #118: the run's model-call cache directive (<c>use</c>, <c>refresh</c>, <c>bypass</c>); null is <c>use</c>.</summary>
    public string? ModelCache { get; init; }

    /// <summary>GitHub #157: the credential profile the run's model calls use; null is <c>Default</c>.</summary>
    public string? CredentialProfile { get; init; }

    /// <summary>GitHub #165: the eval this run is a case run of (eval id, suite, case, variant, repeat); null for any other run.</summary>
    public ReviewRunEvalDto? Eval { get; init; }

    /// <summary>GitHub #285: a failed run's reason (the failed node and the first line of what it reported); null otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FailureReason { get; init; }

    /// <summary>GitHub #293: a queued run's place in the review executor's queue and what it waits for; null for any other run.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewRunQueueDto? Queue { get; set; }

    /// <summary>GitHub #344: the viewer ignores the run's pull request (their sections leave it out unless set to show ignored).</summary>
    public bool IgnoredByMe { get; set; }

    /// <summary>GitHub #344: how many people ignore the run's pull request now (the "N ignores" chip).</summary>
    public int IgnoreCount { get; set; }

    /// <summary>GitHub #344: who ignores the run's pull request now, oldest first.</summary>
    public IReadOnlyList<ReviewIgnoreDto> IgnoredBy { get; set; } = [];

    /// <summary>
    /// GitHub #344: why the viewer's ignore of the pull request is no longer in force (<c>Review:Queue:IgnoreUntil</c>: "you were assigned",
    /// "a new gate opened", ...), shown as "back: ..."; null when they do not ignore it, or still do.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? IgnoreBack { get; set; }
}

/// <summary>
/// GitHub #293: where a queued run stands among all the instance's queued runs, in the order the executor claims them.
/// <c>Ahead</c> is the queued runs before it, <c>LiveAhead</c> how many of those are live reviews; <c>Waiting</c> says what it waits for.
/// </summary>
public sealed record ReviewRunQueueDto(int Position, int Ahead, int LiveAhead, string Waiting);

/// <summary>GitHub #165: a case run's eval labels.</summary>
public sealed record ReviewRunEvalDto(string EvalId, string Suite, string Case, string? Variant, int Repeat)
{
    public static ReviewRunEvalDto? Of(ReviewRun run) => run.EvalId is { } id
        ? new ReviewRunEvalDto(id, run.EvalSuite ?? "", run.EvalCase ?? "", run.EvalVariant, run.EvalRepeat ?? 1)
        : null;
}

public sealed record ReviewActiveExecutionDto(string NodeId, string? ItemKey, DateTime? StartedAt);

/// <summary>GitHub #90: which gate a parked run waits on, with a readable title.</summary>
public sealed record ReviewOpenGateDto(Guid Id, ReviewGateKind Kind, string? NodeId, string Title, string? Assignee, DateTime OpenedAt)
{
    /// <summary>Decision rights for the runs list's latest and pending round controls. Other rows omit them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReviewGateDecision>? AllowedDecisions { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ViewerCanDecide { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ViewerCannotDecideReason { get; init; }

    /// <summary>GitHub #226: the assignee's login (the gate's claim), for the runs list's "Waiting for me" and "claimed by"; null when unassigned.</summary>
    public string? AssigneeLogin { get; init; }

    /// <summary>GitHub #227: why the gate waits for a person, as data (a check reason with its id, title and severity).</summary>
    public IReadOnlyList<ReviewGateReason> ReasonDetails { get; init; } = [];

    /// <summary>GitHub #226: the logins the gate's open ask is addressed to by name (the runs list's "Waiting for me").</summary>
    public IReadOnlyList<string> AddressedTo { get; init; } = [];

    /// <summary>
    /// GitHub #361: the logins of <see cref="AddressedTo"/> asked for themselves (assigned to the gate, or a named code owner), the queue's
    /// "Mine: waiting for me"; a team member, the review's starter (the fallback) or a widened ask is not personal.
    /// </summary>
    public IReadOnlyList<string> AddressedPersonally { get; init; } = [];

    /// <summary>GitHub #287: the team the gate waits on, so owner chips beside it show that team once, highlighted; null when none resolved.</summary>
    public string? TeamKey { get; init; }

    /// <summary>GitHub #334: an approval on the code host shown on the gate (the digest names it); null when none.</summary>
    public ReviewHostApprovalNote? HostApproval { get; init; }

    /// <summary>
    /// The readable gate name: per kind, with the bot-round-limit review named for what it is; a custom node takes its workflow
    /// node's own title (CARD-2214, GitHub #90 item 3) and keeps its id only when the node has none.
    /// </summary>
    public static string TitleFor(ReviewGateKind kind, string? nodeId, string? nodeTitle = null) => (kind, nodeId) switch
    {
        (ReviewGateKind.MergeGate, _) => "Merge gate",
        (ReviewGateKind.ApprovalGate, _) => "Approval gate",
        (ReviewGateKind.DisputedFindings, _) => "Disputed findings",
        (ReviewGateKind.LearnProposal, _) => "Learn proposal",
        (_, "human-review") => "Human review (bot-round limit)",
        (_, "human-approve") => "Approval gate",
        (_, { Length: > 0 } id) => string.IsNullOrWhiteSpace(nodeTitle) ? $"Gate {id}" : nodeTitle.Trim(),
        _ => "Human review",
    };

    /// <summary>Whether <see cref="TitleFor"/> reads the gate's workflow node title: a custom gate node, not a built-in one.</summary>
    public static bool IsCustom(ReviewGateKind kind, string? nodeId) =>
        kind is not (ReviewGateKind.MergeGate or ReviewGateKind.ApprovalGate or ReviewGateKind.DisputedFindings or ReviewGateKind.LearnProposal)
        && nodeId is { Length: > 0 } and not ("human-review" or "human-approve");

    /// <summary>The newest open gate; <paramref name="workflow"/> (the run's pinned one) names a custom gate by its node title.</summary>
    public static ReviewOpenGateDto? From(IEnumerable<ReviewGate> gates, Workflows.WorkflowDefinition? workflow = null) =>
        Newest(gates) is { } gate ? From(gate, workflow) : null;

    internal static ReviewGate? Newest(IEnumerable<ReviewGate> gates) =>
        gates.Where(g => g.Status != ReviewQueueItemStatus.Done).MaxBy(g => g.OpenedAt);

    internal static ReviewOpenGateDto From(ReviewGate g, Workflows.WorkflowDefinition? workflow) =>
        new(g.Id, g.Kind, g.NodeId,
            TitleFor(g.Kind, g.NodeId, g.NodeId is { } node ? workflow?.Node(node)?.Title : null), g.AssigneeDisplayName ?? g.AssigneeLogin, g.OpenedAt)
        {
            AssigneeLogin = g.AssigneeLogin,
            ReasonDetails = ReviewGateReasons.Read(g.ReasonDetailsJson, g.Reasons),
            TeamKey = g.TeamKey,
            HostApproval = ReviewHostApproval.Read(g.HostApprovalJson),
        };
}

public sealed class ReviewRunDetailDto : ReviewRunSummaryDto
{
    /// <summary>True when intake returned the pull request's open run instead of creating one (GH-56).</summary>
    public bool Existing { get; init; }

    public required IReadOnlyList<string> Categories { get; init; }
    public required Guid? WorkflowRevisionId { get; init; }

    /// <summary>GH-62 S4: a revision saved for this run's next round, pinned when that round starts.</summary>
    public Guid? PendingWorkflowRevisionId { get; init; }
    public required IReadOnlyList<ReviewIterationDto> Iterations { get; init; }
    public required IReadOnlyList<NodeExecutionDto> Nodes { get; init; }
    public required IReadOnlyList<ReviewGateDto> Gates { get; init; }

    /// <summary>GitHub #88: what a dry run would have sent, in order; empty for a live run.</summary>
    public IReadOnlyList<DryRunWriteDto> DryRunWrites { get; init; } = [];

    /// <summary>GitHub #64: findings imported from other reviewers' PR threads (found by others, not by Antiphon).</summary>
    public int FoundByOthers { get; init; }

    /// <summary>GitHub #373: the median time of the repository's last rounds; only while a round runs, null when it has none.</summary>
    public int? UsualRoundSeconds { get; init; }

    /// <summary>GitHub #371: an approval here also covers later pushes that change at most this many lines; null when the rule is off.</summary>
    public int? SmallPushLines { get; init; }

    /// <summary>GitHub #373: a person stopped the last round and the run waits for a push or a requested round; else null.</summary>
    public ReviewStoppedRoundDto? StoppedRound { get; init; }

    /// <summary>GitHub #118: what the run's cached model calls cost when first made (saved; not in <c>CostUsd</c>).</summary>
    public decimal CacheSavedUsd { get; init; }

    /// <summary>
    /// GitHub #174: the layer bundles the run read (org, team, facets, repo: repo, folder, commit, pinned or floating, hash), the team
    /// and facets chosen and why, and what was left out; null when no bundle is configured.
    /// </summary>
    public Layers.ReviewConfigBundleStamp? ConfigBundles { get; init; }

    /// <summary>GitHub #178: SHA-256 of the workflow graph the run started on (the run header shows it with the config hashes).</summary>
    public string? WorkflowHash { get; init; }

    /// <summary>GitHub #178: SHA-256 of the effective policy stamped on the run (GitHub #160); null for a run from before it.</summary>
    public string? PolicyHash { get; init; }

    /// <summary>
    /// GitHub #201: the reviewer calls' agent turns and tool calls (the ShowCost footer's numbers, whatever ShowCost is): totals,
    /// calls per tool and each call with its reads, cap and whether it is called out; null when no reviewer call counted them.
    /// </summary>
    public ReviewReviewerActivityDto? ReviewerActivity { get; init; }

    /// <summary>
    /// GitHub #233: the ShowCost footer's layout for the run page, whatever ShowCost is: the headline, one bullet per round (newest
    /// first) and the run totals, as Markdown with the posted footer's text; no round is left out.
    /// </summary>
    public ReviewCostFooterDto? CostFooter { get; init; }

    /// <summary>
    /// GitHub #172 follow-up: each iteration's context metrics from its collate (the context plan's mode and shared section over the
    /// groups, the packs' tokens, the reviewers' prompt-cache reads and writes and prefix hit, their reads and the reads the plan
    /// avoided), for every run whoever started it; empty when no collate recorded them.
    /// </summary>
    public IReadOnlyList<Execution.ReviewContextMetrics> ContextMetrics { get; init; } = [];

    /// <summary>
    /// GitHub #295: the latest iteration's diff coverage (changed files whole in a reviewer's pack, hunk headers only, opened, seen by none,
    /// and the files the capped steps skipped); null when no collate measured one.
    /// </summary>
    public Execution.ReviewDiffCoverage? DiffCoverage { get; init; }

    /// <summary>
    /// GitHub #210: what the shadow checks found, per iteration, apart from the real review: never posted, never findings of the run,
    /// never counted toward approval, blocking or a gate. Empty when no shadow check was reviewed.
    /// </summary>
    public IReadOnlyList<Execution.ReviewShadowFindingDto> ShadowFindings { get; init; } = [];

    /// <summary>GitHub #210: each shadow check's status row from its reviewer, per iteration; empty when no shadow check was reviewed.</summary>
    public IReadOnlyList<Execution.ReviewShadowCheckDto> ShadowChecks { get; init; } = [];
}

/// <summary>
/// GitHub #233: the cost footer's parts, as the PR bodies and the run page show them. <see cref="Headline"/> is the one visible line;
/// <see cref="Rounds"/> holds one Markdown list item per round, newest first (a called-out reviewer call is an indented sub-item);
/// <see cref="EarlierRounds"/> says how many older rounds a posted footer left out to stay in the comment limit (null when none);
/// <see cref="Totals"/> is the last item.
/// </summary>
public sealed record ReviewCostFooterDto(string Headline, IReadOnlyList<string> Rounds, string? EarlierRounds, string Totals);

/// <summary>
/// GitHub #201: what a run's reviewer calls did. <see cref="TurnsWarnAt"/> is the effective <c>Review:Policy:CostTurnsWarnAt</c>; a
/// call at or over it, or capped, is <see cref="ReviewReviewerCallDto.Flagged"/>. <see cref="Tools"/> is the calls per tool, most used first.
/// </summary>
public sealed record ReviewReviewerActivityDto(int Calls, int Turns, int ToolCalls, IReadOnlyDictionary<string, int> Tools, int TurnsWarnAt,
    IReadOnlyList<ReviewReviewerCallDto> Reviewers)
{
    public static ReviewReviewerActivityDto? From(Execution.ReviewReviewerActivity activity, int turnsWarnAt, Guid runId) =>
        activity.Calls.Count == 0
            ? null
            : new(activity.Calls.Count, activity.Turns, activity.ToolCalls,
                activity.Tools.ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal), turnsWarnAt,
                activity.Calls.Select(c => new ReviewReviewerCallDto(c.ExecutionId, c.Group, c.Iteration, c.Turns, c.ToolCalls,
                    c.Tools.OrderByDescending(t => t.Value).ThenBy(t => t.Key, StringComparer.Ordinal)
                        .ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal),
                    c.FileReads, c.ReadsOutsidePack, c.FilesOutsidePack, c.Cap, c.IsFlagged(turnsWarnAt),
                    ReviewTraceMapper.TranscriptPageUrl(runId, c.ExecutionId))).ToList());
}

/// <summary>
/// GitHub #201: one reviewer call: its group, iteration, turns, tool calls (and per tool), its file reads and those of files its pack
/// did not hold (null when the context ledger knows nothing), its cap (GitHub #164), whether it is called out, and its transcript page.
/// </summary>
public sealed record ReviewReviewerCallDto(Guid ExecutionId, string Group, int Iteration, int Turns, int ToolCalls, IReadOnlyDictionary<string, int> Tools,
    int? FileReads, int? ReadsOutsidePack, int? FilesOutsidePack, Interfaces.ReviewCallCap? Cap, bool Flagged, string TranscriptUrl);

public sealed record ReviewIterationDto(int Iteration, int Round, string Trigger, DateTime StartedAt, string? BaseSha, string? HeadSha);

public sealed record NodeExecutionDto(
    Guid Id,
    string NodeId,
    int Iteration,
    ReviewNodeKind Kind,
    ReviewNodeStatus Status,
    string? ItemKey,
    string? Outcome,
    string? Provider,
    string? Model,
    ReviewTransport? Transport,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    DateTime? StartedAt,
    DateTime? CompletedAt,
    string? Summary,
    string[]? Warnings = null,
    NodeDecisionDto? Decision = null,
    NodePromptDto? Prompt = null,
    bool SummaryTruncated = false,
    int? SummaryLength = null,
    string? CliName = null,
    string? CliVersion = null,
    string? CacheStatus = null,
    string? CacheKey = null,
    decimal CacheSavedUsd = 0m,
    NodeApprovalDto? Approval = null,
    Guid? ReviewerTaskId = null,
    IReadOnlyList<ReviewGateReason>? ReasonDetails = null)
{
    /// <summary>
    /// GitHub #136: the one-line reason for the cache status (<c>miss: cli.version 2.1.327 → 2.1.330; everything else
    /// equal</c>, <c>hit: served from an entry cached …</c>), as worked out when the step ran; null when none was kept.
    /// </summary>
    public string? CacheReason { get; init; }

    /// <summary>
    /// GitHub #152: where <see cref="CostUsd"/> came from: <c>cli</c>, <c>price-table</c>, <c>mixed</c> or <c>unpriced</c>; null
    /// when not recorded.
    /// </summary>
    public string? CostSource { get; init; }

    /// <summary>
    /// GitHub #152 follow-up: which table priced <see cref="CostUsd"/> (a <c>Review:Providers</c> table's name, the CLI and version
    /// whose built-in table did, or both); null when not recorded.
    /// </summary>
    public string? CostTable { get; init; }

    /// <summary>
    /// GitHub #162: the provider prompt cache's part in this execution's calls: input tokens read from the cache, written to it and
    /// sent uncached (each part of <see cref="InputTokens"/>); null when not recorded.
    /// </summary>
    public long? PromptCacheReadTokens { get; init; }

    /// <inheritdoc cref="PromptCacheReadTokens"/>
    public long? PromptCacheWriteTokens { get; init; }

    /// <inheritdoc cref="PromptCacheReadTokens"/>
    public long? UncachedInputTokens { get; init; }

    /// <summary>GitHub #157: the credential profile this execution's model calls used; null is <c>Default</c>.</summary>
    public string? CredentialProfile { get; init; }

    /// <summary>GitHub #158: the fingerprints of the keys this execution's calls used (never a key); null when none was recorded.</summary>
    public string? CredentialFingerprint { get; init; }

    /// <summary>
    /// GitHub #164: for a reviewer stopped at a per-call cap (outcome <c>capped</c>), the cap, its reason and the call's totals at the
    /// stop (turns, input tokens, cost, minutes); null otherwise.
    /// </summary>
    public Interfaces.ReviewCallCap? Cap { get; init; }

    /// <summary>
    /// GitHub #172: a context-plan execution's plan: its mode, shared budget and use, and the plan ledger (every file with its
    /// decision, reason, tokens and the rule or model that chose it); null for any other execution.
    /// </summary>
    public ReviewContextPlanOutput? ContextPlan { get; init; }

    /// <summary>
    /// GitHub #201: a reviewer call's agent turns, tool calls and calls per tool, summed over its attempts; null for any other execution
    /// and for a reviewer whose transport does not count them.
    /// </summary>
    public Execution.ReviewerActivity? Activity { get; init; }
}

/// <summary>GitHub #157: one credential profile, who may use it, its cap and what its calls cost (all time and in the cap window).</summary>
public sealed record ReviewCredentialProfileDto(
    string Name,
    bool Configured,
    IReadOnlyList<string> AllowedRepos,
    decimal? SpendCapUsd,
    int? SpendCapDays,
    bool FallbackToDefault,
    decimal CostUsd,
    decimal WindowCostUsd,
    long InputTokens,
    long OutputTokens,
    int Executions,
    bool CapReached)
{
    /// <summary>GitHub #158: the keys the profile names, each with its fingerprint and last-changed time; never a value.</summary>
    public IReadOnlyList<ReviewCredentialKeyDto> Keys { get; init; } = [];

    /// <summary>GitHub #303: the percentages of <see cref="SpendCapUsd"/> that warn; empty when none.</summary>
    public IReadOnlyList<int> NotifyAtPercent { get; init; } = [];

    /// <summary>GitHub #303: the spend in the cap window that warns; null when none.</summary>
    public decimal? NotifyAtUsd { get; init; }

    /// <summary>GitHub #303: the chat channel and people the profile's cap notices go to; null when none.</summary>
    public Core.ReviewCapNotifyTargets? Notify { get; init; }
}

/// <summary>
/// GitHub #158: one key a credential profile names (<see cref="Slot"/> is <c>profile</c> or <c>Providers:&lt;id&gt;</c>), where it
/// is kept (<see cref="Source"/>: <c>file</c>, <c>config</c>, <c>stored</c> or <c>inline</c>) and what identifies its current value
/// without revealing it: the last 4 characters (empty for a short key) and a SHA-256 prefix. <see cref="LastChangedAt"/> is when
/// this server first read the current value; <see cref="ReadAt"/> when it last read it. <see cref="Problem"/> says why no key is
/// available (a missing file, an unset configuration key), when so.
/// </summary>
public sealed record ReviewCredentialKeyDto(
    string Profile,
    string Slot,
    string Source,
    string? Fingerprint,
    string? Last4,
    string? Sha256Prefix,
    DateTime? LastChangedAt,
    DateTime? ReadAt,
    string? Problem);

/// <summary>
/// GitHub #117: an approval step's rationale (why no person is needed, in business terms) and the facts it was built from.
/// CARD-2180 adds the stored verdict: <see cref="Required"/>, <see cref="Reasons"/>, <see cref="NotChecked"/> and
/// <see cref="PolicySource"/>. A missing key stays null; a stored false or an empty list stays as stored.
/// Null for other executions and older rows.
/// </summary>
public sealed record NodeApprovalDto(
    string? Rationale,
    IReadOnlyList<NodeFactDto>? Facts,
    IReadOnlyList<string>? FactNotes,
    bool? Required = null,
    IReadOnlyList<string>? Reasons = null,
    IReadOnlyList<string>? NotChecked = null,
    string? PolicySource = null);

/// <summary>GitHub #117: one fact (<c>env</c>, <c>app.riskCategory</c>, <c>change.ticket</c>), its values and the source that answered.</summary>
public sealed record NodeFactDto(string Key, IReadOnlyList<string> Values, string Source);

/// <summary>
/// A decision execution's structured output (GH-61): categorise's change kind, its six 1-5 scores and
/// categories, and select's chosen checks. Null for other executions and for output it cannot read.
/// GitHub #128: <see cref="Calls"/> is every chain call a Decision or Completion execution stored (bounded, null for older
/// rows), like a Prompt execution's attempts; <see cref="CallsOmitted"/> counts calls left out by the cap.
/// CARD-2180: <see cref="Candidates"/> is every selected and shadow-selected candidate plus at most 32 rejected;
/// <see cref="CandidatesOmitted"/> is how many rejected were left out, null when the execution stored no candidates array.
/// </summary>
public sealed record NodeDecisionDto(
    string? ChangeKind,
    DecisionScoresDto? Scores,
    IReadOnlyList<string>? Categories,
    IReadOnlyList<DecisionCheckDto>? SelectedChecks,
    IReadOnlyList<Decisions.DecisionAnswerTrace>? Answers = null,
    IReadOnlyList<Decisions.DecisionCallTrace>? Calls = null,
    int CallsOmitted = 0,
    IReadOnlyList<DecisionCandidateDto>? Candidates = null,
    int? CandidatesOmitted = null);

/// <summary>The categorise blast radius, each on a 1-5 scale.</summary>
public sealed record DecisionScoresDto(int Reach, int ExternalContract, int Data, int RollbackAtRelease, int ReversalAfterMonths, int Exposure);

/// <summary>A selected check; <see cref="DerivedFrom"/> is the source it was converted from (GitHub #119).</summary>
public sealed record DecisionCheckDto(string Id, string? Title, string? Layer = null, string? DerivedFrom = null);

/// <summary>
/// CARD-2180: one stored select candidate. Missing keys stay null, including a non-boolean <see cref="Selected"/>
/// and a non-numeric <see cref="Probability"/>. <see cref="Severity"/> is the stored enum name.
/// </summary>
public sealed record DecisionCandidateDto(
    string Id,
    string? Title = null,
    string? Category = null,
    string? Severity = null,
    string? Layer = null,
    string? DerivedFrom = null,
    double? Probability = null,
    bool? Selected = null,
    bool? Shadow = null,
    bool? ShadowSelected = null,
    string? Reason = null);

/// <summary>
/// A Prompt execution's stored output (GH-63): the accepted schema values (null after a failure), every
/// completion-chain call's metadata, and a failed run's reason. Raw prompts and responses are never stored.
/// Null for other kinds and for rows with no readable output that did not fail.
/// </summary>
public sealed record NodePromptDto(IReadOnlyList<PromptFieldDto>? Fields, IReadOnlyList<PromptAttemptDto> Attempts, string? FailureReason);

public sealed record PromptFieldDto(string Key, string Value);

/// <summary>One chain call: the entry's provider alias, its stable outcome code, and its spend.</summary>
public sealed record PromptAttemptDto(string Provider, string Outcome, string? Model, long InputTokens, long OutputTokens,
    decimal CostUsd, string CostBasis, long LatencyMs);

/// <param name="ViaByoa">GitHub #133: the actor responded through a BYOA key.</param>
public sealed record FindingEventDto(
    Guid Id,
    ReviewFindingAction Action,
    string ActorLogin,
    string? ActorDisplayName,
    ReviewReasonCategory? ReasonCategory,
    ReviewDismissScope? Scope,
    string? Text,
    ReviewSyncState SyncState,
    DateTime CreatedAt,
    bool ViaByoa = false)
{
    /// <summary>
    /// GitHub #190: what an imported reply means, as classified, or as a person corrected it (then <see cref="ReplyIntentDto.Classified"/>
    /// keeps the classifier's reading); null for a response made in Antiphon and for older rows.
    /// </summary>
    public ReplyIntentDto? Intent { get; init; }

    /// <summary>GitHub #363: why this response's sync failed, or its resolve was skipped; null when it synced cleanly.</summary>
    public ReviewSyncIssueDto? SyncIssue { get; init; }
}

/// <summary>
/// GitHub #363: a response's code-host sync problem. <see cref="Operation"/> is <c>reply</c> (nothing posted) or <c>resolve</c> (the reply
/// posted, the thread was not resolved), null for a note only (the thread was resolved on the code host). <see cref="Kind"/> is the
/// failure kind (<c>Rejected</c>, <c>NotFound</c>, <c>Unavailable</c>, ...) or <c>NoAccess</c> (a resolve skipped because the reviewer
/// account has read access, GitHub #356). <see cref="NextAttemptAt"/> is set while a failed attempt is retried with backoff.
/// </summary>
public sealed record ReviewSyncIssueDto(string? Operation, string? Kind, string? Message, int Attempts, DateTime? AttemptedAt, DateTime? NextAttemptAt);

/// <summary>GitHub #363: a sync retry: the failed responses set pending again, and the responses the sync pass then handled.</summary>
public sealed record ReviewSyncRetryDto(int Reset, int Handled);

/// <summary>
/// GitHub #190: a reply's classification. <see cref="Classifier"/> is <c>model</c>, <c>regex</c>, <c>regex-fallback</c> or, for a
/// correction, <c>user</c>; <see cref="Confidence"/> is the model's, null otherwise.
/// </summary>
public sealed record ReplyIntentDto(
    ReviewReplyIntent Outcome,
    bool StandingInstruction,
    double? Confidence,
    string? Instruction,
    ReviewInstructionScope? Scope,
    string? ScopePath,
    string Classifier)
{
    /// <summary>The classifier's own reading when a person corrected it; null otherwise.</summary>
    public ReplyIntentDto? Classified { get; init; }

    /// <summary>GitHub #382: what the classifier answered, when a rule recorded something else as <see cref="Outcome"/>.</summary>
    public ReviewReplyIntent? Pick { get; init; }

    /// <summary>GitHub #382: why the rule changed the reading, or the commit that backs a fix.</summary>
    public string? Note { get; init; }

    /// <summary>GitHub #388: the outcome's name in the policy's own list (<c>ReplyIntent:Outcomes</c>); null for the built-in list.</summary>
    public string? Option { get; init; }

    /// <summary>GitHub #388: the hash of that list; null for the built-in one.</summary>
    public string? OptionSet { get; init; }

    /// <summary>GitHub #388: the first reading against the bar, the judge's reading, and which one won; null when no bar applied.</summary>
    public ReviewReplyJudgement? Judgement { get; init; }

    public string? CorrectedBy { get; init; }
    public DateTime? CorrectedAt { get; init; }
}

/// <summary>
/// GitHub #190: a person's correction of a reply's classification (<c>POST /api/review-findings/{id}/events/{eventId}/intent</c>).
/// <see cref="Instruction"/> and <see cref="Scope"/> are kept only for a standing instruction or a wrong direction.
/// </summary>
public sealed record ReplyIntentCorrectionRequest(
    ReviewReplyIntent Outcome,
    bool StandingInstruction = false,
    string? Instruction = null,
    ReviewInstructionScope? Scope = null,
    string? ScopePath = null);

/// <summary>GitHub #383: a fix someone asked for on the finding's thread and that has not arrived: who asked, whom (null: nobody named), when.</summary>
public sealed record ReviewFixRequestDto(string By, string? From, DateTime At);

public sealed record ReviewFindingDto(
    Guid Id,
    Guid RunId,
    string Key,
    string? CheckId,
    string? CheckWhy,
    ReviewSeverity Severity,
    IReadOnlyList<string> Flags,
    bool BypassesRoundBar,
    double Confidence,
    string FilePath,
    int? LineStart,
    int? LineEnd,
    string Anchor,
    string Title,
    string Body,
    string? Suggestion,
    string? Hunk,
    ReviewFindingStatus Status,
    int RoundRaised,
    bool Posted,
    ReviewSyncState SyncState,
    string? ExternalThreadUrl,
    IReadOnlyList<FindingEventDto> Events)
{
    /// <summary>GitHub #372: whether the PR's author may settle this dispute themselves; null when it is not disputed or the policy was not read.</summary>
    public bool? AuthorMaySettle { get; init; }

    /// <summary>GitHub #375: what goes wrong for people; null when the finding has one text, <c>Body</c>.</summary>
    public string? Harm { get; init; }

    /// <summary>GitHub #375: the rest of <c>Body</c>, what is wrong in the code; null without <see cref="Harm"/>.</summary>
    public string? Fault { get; init; }

    public Execution.ReviewVerification? Verification { get; init; }

    /// <summary>GitHub #155: the verifier's facts score as stored on the finding; null when the verifier did not score it.</summary>
    public double? VerifierFacts { get; init; }

    /// <summary>GitHub #155: which score the posting bar compared, <c>reviewer</c> or <c>facts</c>; null before it was recorded.</summary>
    public string? PlacedBy { get; init; }

    /// <summary>
    /// GitHub #155/#167: where publish put the finding: <c>inline</c>, <c>summary</c>, <c>belowBar</c> or <c>notPosted</c>
    /// (<see cref="ReviewFindingPlacementView"/>), read from the placement stored on the finding.
    /// </summary>
    public string? Placement { get; init; }

    /// <summary>GitHub #167: why it was placed there: the bar's rule that decided it.</summary>
    public string? PlacementReason { get; init; }

    /// <summary>GitHub #167: the posting bar of the round it was placed in, and the score compared; null when not known.</summary>
    public ReviewRoundBarDto? RoundBar { get; init; }

    /// <summary>
    /// Whether this finding holds the bot's approval now, by the same rule the approval step uses (<see cref="ReviewRoundsPolicy.IsBlocking"/>).
    /// Null where the run's round and policy were not read (a response's own result).
    /// </summary>
    public bool? BlocksMerge { get; init; }

    /// <summary>GitHub #335: people's reactions on the finding's comment, as the last sync read them; null when none was seen.</summary>
    public ReviewFindingReactionsDto? Reactions { get; init; }

    /// <summary>GitHub #320: the finding's latest fix-check verdict and a person's answer to it; null when no fix check judged it.</summary>
    public ReviewFindingFixCheckDto? FixCheck { get; init; }

    /// <summary>GitHub #383: a fix asked for on the thread that has not arrived; null when none is pending.</summary>
    public ReviewFixRequestDto? FixRequest { get; init; }

    /// <summary>GitHub #384: open, and a reply or the fix check says part of it is fixed.</summary>
    public bool PartlyFixed { get; init; }

    /// <summary>GitHub #384: what a reply says is left of a partly fixed finding; null when nobody said.</summary>
    public string? Remaining { get; init; }

    /// <summary>GitHub #363: the latest response's sync failure or skipped resolve; null when there is none.</summary>
    public ReviewSyncIssueDto? SyncIssue { get; init; }
}

/// <summary>
/// GitHub #335: the reactions on a finding's comment: how many say it was useful (<see cref="Positive"/>), how many that it may be noise
/// (<see cref="Negative"/>), and each one still there (who, which, what it meant, when). Removed reactions are not counted or listed.
/// </summary>
public sealed record ReviewFindingReactionsDto(int Positive, int Negative, IReadOnlyList<ReviewFindingReactionDto> Items)
{
    public static ReviewFindingReactionsDto From(ReviewFindingReactions reactions) => new(reactions.Positive, reactions.Negative,
        reactions.Items.Where(i => i.RemovedAt is null).Select(i => new ReviewFindingReactionDto(i.Login, i.Content, i.Meaning, i.ReactedAt)).ToList());
}

/// <summary>GitHub #335: one reaction: who, its content (<c>+1</c>), what it meant (<c>positive</c>, <c>negative</c>, <c>ignored</c>) and when.</summary>
public sealed record ReviewFindingReactionDto(string Login, string Content, string Meaning, DateTime ReactedAt);

/// <summary>
/// GitHub #320: a finding's latest fix-check verdict (<c>fixed</c>, <c>partly</c>, <c>not-fixed</c>, <c>outdated</c>, <c>unverified</c> or
/// <c>untouched</c>), with the way an unverified answer leaned, its probability against the run's <see cref="Threshold"/>, the cited
/// <c>path:line</c>, the head it was checked at and a short excerpt of the evidence. <see cref="Decision"/> (<c>fixed</c> or
/// <c>present</c>) is a person's Confirm fixed or Still present after it; <see cref="CanDecide"/> says the verdict is unconfirmed and
/// still open to that answer.
/// </summary>
public sealed record ReviewFindingFixCheckDto(
    string Verdict,
    string? Leaning,
    double? Confidence,
    double Threshold,
    string? Commit,
    string? Citation,
    string Head,
    string? Detail,
    string? Excerpt,
    DateTime CheckedAt)
{
    public string? Decision { get; init; }
    public string? DecidedBy { get; init; }
    public DateTime? DecidedAt { get; init; }
    public bool CanDecide { get; init; }
}

/// <summary>GitHub #320: <c>POST /api/review-findings/{id}/fix-verdict</c>: <c>fixed</c> (Confirm fixed) or <c>present</c> (Still present).</summary>
public sealed record FixVerdictDecisionRequest(string Decision);

/// <summary>
/// A candidate dropped before publishing (GitHub #79): <c>Stage</c> is <c>collate</c> (a duplicate, or an
/// anchor not found) or <c>verify</c> (disproved, with <c>VerifierProbability</c>). Reviewer fields are null
/// for candidates stored before they were recorded.
/// </summary>
public sealed record DroppedFindingDto(
    int Iteration,
    string Stage,
    string Group,
    string CheckId,
    string FilePath,
    int? Line,
    string Anchor,
    string? Title,
    string? Severity,
    double? Confidence,
    double? VerifierProbability,
    string Reason,
    Execution.ReviewVerification? Verification = null);

/// <summary><c>GET /api/review-runs/{id}/findings/export</c>: posted, kept below the bar (not posted), and dropped.</summary>
public sealed record ReviewFindingsExportDto(
    Guid RunId,
    DateTime ExportedAt,
    IReadOnlyList<ReviewFindingDto> Posted,
    IReadOnlyList<ReviewFindingDto> NotPosted,
    IReadOnlyList<DroppedFindingDto> Dropped);

public sealed record FindingResponseRequest(
    ReviewFindingAction Action,
    ReviewReasonCategory? ReasonCategory = null,
    ReviewDismissScope? Scope = null,
    string? Text = null);

public sealed record BatchFindingResponse(
    Guid FindingId,
    ReviewFindingAction Action,
    ReviewReasonCategory? ReasonCategory = null,
    ReviewDismissScope? Scope = null,
    string? Text = null)
{
    public FindingResponseRequest ToRequest() => new(Action, ReasonCategory, Scope, Text);
}

public sealed record BatchFindingResponsesRequest(IReadOnlyList<BatchFindingResponse> Responses);

/// <param name="DecidedViaByoa">GitHub #133: <c>DecidedBy</c> decided through a BYOA key.</param>
public sealed record ReviewGateDto(
    Guid Id,
    Guid RunId,
    ReviewGateKind Kind,
    ReviewQueueItemStatus Status,
    string? TeamKey,
    string? AssigneeLogin,
    string? AssigneeDisplayName,
    DateTime OpenedAt,
    DateTime? DecidedAt,
    string? DecidedBy,
    ReviewGateDecision? Decision,
    string? SteerPrompt,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<ReviewGateDecision> AllowedDecisions,
    bool ViewerCanDecide,
    string? ViewerCannotDecideReason,
    IReadOnlyList<GatePassDto> Passes,
    bool DecidedViaByoa = false)
{
    /// <summary>GitHub #227: <see cref="Reasons"/> as data: a check reason carries the check's id, title and severity.</summary>
    public IReadOnlyList<ReviewGateReason> ReasonDetails { get; init; } = [];

    /// <summary>GitHub #334: a person's approval on the code host the gate saw, and what it did (decided it, or only shown); null when none.</summary>
    public ReviewHostApprovalNote? HostApproval { get; init; }

    /// <summary>GitHub #371: whether a person's approval of an earlier head still counts here, and why; null when that was not in question.</summary>
    public ReviewEarlierApprovalNote? EarlierApproval { get; init; }

    /// <summary>GitHub #370: the viewer may take this approval back now. Sent on a run's own page; false elsewhere.</summary>
    public bool CanUndo { get; init; }

    public DateTime? UndoneAt { get; init; }

    public string? UndoneBy { get; init; }
}

public sealed record GatePassDto(string Login, string Reason, DateTime At);

/// <param name="Findings">
/// GitHub #336: a disputed findings gate only: a decision for each listed finding by key (<c>{"F5": "Approve", "F10": "AnotherRound"}</c>);
/// <see cref="Decision"/> covers every listed finding not in it ("apply to all").
/// </param>
public sealed record GateDecisionRequest(ReviewGateDecision Decision, string? SteerPrompt = null,
    IReadOnlyDictionary<string, ReviewGateDecision>? Findings = null);

public sealed record GateAssignRequest(string? Login = null);

public sealed record GatePassRequest(string? Reason);

/// <summary>
/// GitHub #308: a debounced round: <c>LatestHead</c> it will review (<c>ReviewedHead</c> was reviewed last), <c>DueAt</c> it starts (the last
/// push plus <c>DebounceSeconds</c>, or <c>MaxDueAt</c>, the first unreviewed push plus <c>updateDebounceMaxSeconds</c>, whichever is
/// sooner), <c>UpdatesSinceReview</c> pushes, the last by <c>LastPushBy</c> at <c>LastPushAt</c>. <c>Paused</c> when automatic rounds are
/// paused (the round is refused when it falls due, unless they resume first).
/// </summary>
public sealed record ReviewPendingRoundDto(string LatestHead, string? ReviewedHead, DateTime DueAt, DateTime? MaxDueAt, int DebounceSeconds,
    int UpdatesSinceReview, DateTime? LastPushAt, string? LastPushBy, bool Paused);

public sealed record QueueItemDto(ReviewGateDto Gate, ReviewRunSummaryDto Run, int AgeWorkingMinutes, int SlaWorkingMinutes, string SlaState);

/// <summary><c>GET /api/review-me</c>.</summary>
/// <param name="MaySaveInstanceWorkflow">GH-62 D-5: the viewer may save instance-wide workflow revisions.</param>
public sealed record ReviewViewerDto(string Login, string? DisplayName, IReadOnlyList<string> Teams, bool MaySaveInstanceWorkflow = true)
{
    /// <summary>GitHub #97: the identity before mapping, and the step that produced <see cref="Login"/>.</summary>
    public string? Identity { get; init; }

    public string? LoginSource { get; init; }

    /// <summary>GitHub #96: the e-mail a trusted proxy sent.</summary>
    public string? Email { get; init; }

    /// <summary>
    /// GitHub #124: <c>Review:Trace:ViewerUrl</c>, the external trace viewer's URL template with its <c>{traceId}</c>
    /// placeholder unfilled (the client fills it per run); null when none is configured.
    /// </summary>
    public string? TraceViewerUrl { get; init; }
}

public sealed record ModelUsageDto(string Model, string Provider, ReviewTransport Transport, int Calls, decimal CostUsd);

public sealed record ReviewKpisDto(
    int InReview,
    int WaitingOnHumans,
    double AverageRounds,
    decimal CostTodayUsd,
    decimal? CostPerAcceptedFindingUsd,
    IReadOnlyList<ModelUsageDto> ModelUsage);

/// <summary>Manual intake (<c>POST /api/review-runs</c>).</summary>
/// <param name="PolicyOverrides">GitHub #160: the run's own policy layer, in the shape of <c>Review:Policy</c> (camelCase), merged by
/// key over every other layer, for example <c>{ "post": [{ "round": 1, "minConfidence": 0.4 }] }</c>.</param>
/// <param name="LayerSelection">GitHub #175: the run's layer choices over what Antiphon picks: <c>team</c> (<c>org/team</c>),
/// <c>facets</c> to apply and <c>excludeFacets</c> to leave out. Choosing the team or excluding a facet needs policy admin rights.</param>
/// <param name="WorkflowOverlay">GitHub #81 follow-up: the run layer's <c>workflow.yaml</c> overlay (YAML text, <c>extends: pr-review</c> plus
/// operations), the last layer of the overlay stack, after the org, team, facet and repo bundles, under every layer's guards. Needs policy
/// admin rights; not with <c>workflowRevisionId</c>; an overlay that does not apply is 422 naming its conflicts.</param>
/// <param name="NewRun">GitHub #209: start a run even though a run of the same repo, PR and head SHA is open or finished with a posted outcome
/// (or, for a dry run, an earlier dry run on that head exists); without it that is 409 <c>review_run_exists_for_head</c> naming the run.
/// It never opens a second live run beside the PR's open run (that one is returned with <c>existing: true</c>).</param>
/// <param name="EnableChecks">GitHub #210: check ids made <c>active</c> for this run only (a shadow, candidate or retired check), so one PR can try
/// a check without editing any layer. Needs <c>dryRun: true</c> (422 otherwise); an id the catalogue lacks is a problem on the select step.</param>
public sealed record CreateReviewRunRequest(
    ReviewHost Host,
    string Repo,
    int? PrNumber = null,
    string? BaseSha = null,
    string? HeadSha = null,
    string? Title = null,
    bool DryRun = false,
    Guid? WorkflowRevisionId = null,
    string? CliProfile = null,
    string? ModelCache = null,
    string? CredentialProfile = null,
    System.Text.Json.Nodes.JsonObject? PolicyOverrides = null,
    Layers.ReviewLayerSelection? LayerSelection = null,
    string? WorkflowOverlay = null,
    bool NewRun = false,
    IReadOnlyList<string>? EnableChecks = null);

/// <summary>What was typed into the "New review" box (<c>POST /api/review-runs/resolve</c>).</summary>
public sealed record ResolveReviewIntakeRequest(string? Text);

public enum ReviewIntakeStatus
{
    Resolved,
    Ambiguous,
    Unresolved,
}

/// <summary>How the text was read: by a known pattern, or by a model.</summary>
public enum ReviewIntakeSource
{
    Pattern,
    Ai,
}

public enum ReviewIntakeKind
{
    GitHubPullRequest,
    LocalFolder,
    Unknown,
}

public enum ReviewIntakeTitleSource
{
    PullRequest,
    Ai,
    HeadCommit,
    None,
}

public enum ReviewIntakeStepOutcome
{
    Matched,
    NoMatch,
    Failed,
    Info,
}

public enum ReviewIntakeConfidence
{
    High,
    Medium,
    Low,
}

public enum ReviewIntakePullRequestState
{
    Open,
    Draft,
    Merged,
    Closed,
}

/// <summary>One line of "how we read it": a short name, what came of it, and a plain sentence.</summary>
public sealed record ReviewIntakeStepDto(string Name, ReviewIntakeStepOutcome Outcome, string Detail);

/// <summary>A local folder as git reports it: its branch against origin's default branch (<c>CompareTo</c>).</summary>
public sealed record ReviewIntakeLocalDto(string Folder, string Branch, string CompareTo, int Ahead, int Behind, int UncommittedFiles);

public sealed record ReviewIntakeAiDto(string Model, string Reason, ReviewIntakeConfidence Confidence, decimal CostUsd);

/// <summary><c>Text</c> is canonical input (<c>owner/repo#612</c>) that resolves by pattern when sent again.</summary>
public sealed record ReviewIntakeCandidateDto(string Text, string Label, string Reason);

/// <summary>
/// What the "New review" text was read as. <c>Request</c> is exactly what the client then posts to
/// <c>POST /api/review-runs</c>, and is null unless <c>Status</c> is <c>Resolved</c>. <c>Problem</c> says why
/// when <c>Unresolved</c>, or warns when <c>Resolved</c> (the pull request is closed). <c>Repo</c> and
/// <c>PrNumber</c> are set whenever they were parsed or picked, also when <c>Unresolved</c> (a link whose
/// pull request was not found). For a local folder <c>BaseRef</c> is <c>Local.CompareTo</c> and
/// <c>HeadRef</c> is <c>Local.Branch</c>. <c>ExistingRunId</c> is information only. Resolving creates nothing.
/// </summary>
public sealed record ReviewIntakeResolutionDto(
    ReviewIntakeStatus Status,
    ReviewIntakeSource Source,
    ReviewIntakeKind Kind,
    CreateReviewRunRequest? Request,
    string? Repo,
    int? PrNumber,
    string? HostUrl,
    bool Enterprise,
    string? Title,
    ReviewIntakeTitleSource TitleSource,
    string? AuthorLogin,
    ReviewIntakePullRequestState? State,
    string? BaseRef,
    string? HeadRef,
    ReviewIntakeLocalDto? Local,
    ReviewIntakeAiDto? Ai,
    ReviewIntakeAiDto? TitleAi,
    Guid? ExistingRunId,
    IReadOnlyList<ReviewIntakeStepDto> Steps,
    string? Problem,
    IReadOnlyList<ReviewIntakeCandidateDto> Candidates);

/// <summary>
/// The workflow graph. <c>overflow</c> and <c>description</c> on edges are additions to the v0.1
/// contract: the over-limit gate of D-2 has nowhere else to live.
/// </summary>
public sealed record WorkflowGraphDto(
    string Name,
    Guid? RevisionId,
    string? Hash,
    IReadOnlyList<WorkflowSectionDto> Sections,
    IReadOnlyList<WorkflowNodeDto> Nodes,
    IReadOnlyList<WorkflowEdgeDto> Edges);

public sealed record WorkflowSectionDto(string Id, string Title, IReadOnlyList<string> NodeIds, bool Collapsed = false);

public sealed record WorkflowNodeDto(string Id, ReviewNodeKind Kind, string? Run, string? Description, IReadOnlyDictionary<string, object?>? Params);

public sealed record WorkflowEdgeDto(
    string From,
    string To,
    string? Label,
    int? MaxIterations,
    bool IsBackEdge,
    string? Overflow = null,
    string? Description = null);

public sealed record WorkflowEdgeRefDto(string From, string To, int Index);

/// <summary>
/// GH-62 S3 (D-6): the steps a workflow node may run, from the server registry, with the gate decisions
/// and wait events a graph may use. The draft editor's step picker reads it.
/// </summary>
public sealed record WorkflowStepCatalogueDto(
    IReadOnlyList<WorkflowStepDto> Steps,
    IReadOnlyList<string> GateDecisions,
    IReadOnlyList<string> WaitEvents);

/// <summary>One registered step: its node kind, contract outputs, model chain family and default, and the steps it needs before it.</summary>
public sealed record WorkflowStepDto(
    string Run,
    ReviewNodeKind Kind,
    IReadOnlyList<string> Outputs,
    WorkflowStepChainDto? Chain,
    bool AcceptsInputs,
    IReadOnlyList<string> RequiredSteps);

/// <summary><c>Family</c> is <c>Decision</c> or <c>Completion</c>; <c>Default</c> is the chain used when the node names none.</summary>
public sealed record WorkflowStepChainDto(string Family, string Default);

/// <summary><c>Severity</c> is <c>Error</c> or <c>Warning</c>; a missing description is a warning (design 3.3).</summary>
public sealed record WorkflowDiagnosticDto(string Code, string Severity, string Message, IReadOnlyList<string> NodeIds, WorkflowEdgeRefDto? Edge)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Field { get; init; }
}

public sealed record WorkflowValidationDto(bool Valid, IReadOnlyList<WorkflowDiagnosticDto> Diagnostics);

/// <summary>GH-62 S2: save a validated graph as a new revision at the instance or one repository identity.</summary>
/// <param name="BaseRevisionId">
/// The newest saved revision at the scope when the author started editing (GH-62 save concurrency):
/// <see cref="Guid.Empty"/> when the scope had none; absent skips the check. A save whose base is no longer the
/// newest is refused 409 <c>workflow_save_conflict</c> unless <paramref name="Force"/>.
/// </param>
public sealed record SaveWorkflowRevisionRequest(
    ReviewWorkflowScope Scope, string? RepositoryKey, string? Name, string? Note, JsonElement Graph,
    Guid? BaseRevisionId = null, bool Force = false, Guid? RunId = null);

/// <summary>A stored revision's metadata; the graph is <c>GET /api/review-workflows/revisions/{id}</c>.</summary>
public sealed record WorkflowRevisionSummaryDto(
    Guid Id,
    string Hash,
    string Name,
    ReviewWorkflowScope? Scope,
    string? RepositoryKey,
    string? Note,
    string? AuthorLogin,
    DateTime CreatedAt);

/// <summary>A refused save (422): the server-side validation; nothing was stored.</summary>
public sealed record WorkflowSaveRefusalDto(string Error, WorkflowValidationDto Validation);

public enum WorkflowPolicySource
{
    InstanceOverride,
    RepoRule,
    WorkflowRevision,
    StepDefault,
}

public sealed record WorkflowPolicyValue<T>(T Value, WorkflowPolicySource Source);

public sealed record WorkflowNodePolicyDto(
    string NodeId,
    WorkflowPolicyValue<string>? OnFailure,
    WorkflowPolicyValue<bool>? GatesOff,
    WorkflowPolicyValue<string>? Chain);

public sealed record WorkflowPolicyDto(
    Guid RunId,
    Guid? RevisionId,
    string Name,
    string Hash,
    IReadOnlyList<WorkflowNodePolicyDto> Nodes);

/// <summary>The SignalR payload of <c>ReviewRunChanged</c>.</summary>
public sealed record ReviewRunChangedEvent(Guid RunId);

/// <summary>A manual review round (<c>POST /api/review-runs/{id}/rounds</c>), with an optional steer prompt.</summary>
public sealed record ReviewRoundRequest(string? SteerPrompt = null);

/// <summary>GitHub #373: who stopped a round, when and why.</summary>
public sealed record ReviewStoppedRoundDto(int Round, string By, DateTime At, string? Reason);

/// <summary><c>POST /api/review-runs/{id}/stop-round</c>: an optional reason, kept in the run's history.</summary>
public sealed record StopReviewRoundRequest(string? Reason = null);

/// <summary><c>POST /api/review-runs/{id}/close</c>: an optional reason, kept in the run's history.</summary>
public sealed record CloseReviewRunRequest(string? Reason = null);

/// <summary>Polling settings and the last pass (<c>GET /api/review-polling</c>, design 8.5).</summary>
public sealed record ReviewPollingDto(
    bool Enabled,
    int IntervalSeconds,
    string CommandPrefix,
    IReadOnlyList<ReviewPollingRepoDto> Repos,
    bool Running,
    ReviewPollingPassDto? LastPass);

public sealed record ReviewPollingRepoDto(
    string Repo,
    ReviewHost Host,
    IReadOnlyList<string> BaseBranches,
    bool IncludeDrafts,
    IReadOnlyList<string> SkipLabels,
    string? RequireLabel,
    IReadOnlyList<string> IncludePaths,
    IReadOnlyList<string> ExcludePaths,
    string PathMatch);

/// <summary>One polling pass. <c>Trigger</c> is <c>timer</c> or <c>manual</c>; <c>Ok</c> when no repo reported an error.</summary>
public sealed record ReviewPollingPassDto(
    string Trigger,
    DateTime StartedAt,
    DateTime FinishedAt,
    bool Ok,
    IReadOnlyList<ReviewPollingRepoPassDto> Repos);

/// <summary>One repo in a pass; <c>Error</c> is the last error the pass hit for it, or null. <c>PathSkipped</c> counts the open PRs
/// without a run that the repo's path filter kept from getting one (GitHub #85).</summary>
public sealed record ReviewPollingRepoPassDto(
    string Repo,
    int OpenPullRequests,
    int RunsStarted,
    int RunsRefreshed,
    int CommandsHandled,
    string? Error,
    int PathSkipped = 0);

/// <summary>Converts <c>params</c> values that arrive as <see cref="JsonElement"/> into plain CLR values.</summary>
public static class ReviewJsonValues
{
    public static object? ToClr(object? value) => value switch
    {
        JsonElement element => FromElement(element),
        _ => value,
    };

    private static object? FromElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number when element.TryGetInt64(out var l) => l,
        JsonValueKind.Number => element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Array => element.EnumerateArray().Select(FromElement).ToList(),
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(p => p.Name, p => FromElement(p.Value), StringComparer.Ordinal),
        _ => null,
    };
}

/// <summary>
/// GitHub #145 item 2: <c>POST /api/review-runs/publish-dry-runs</c>. <see cref="Repo"/> (<c>owner/name</c>, any case) and
/// <see cref="MaxAgeDays"/> (dry runs started within that many days) narrow it; <see cref="Outcome"/> is <c>any</c> (the
/// default), <c>clean</c> (no open findings) or <c>findings</c>. <see cref="Approve"/> also posts each recorded approval;
/// <see cref="Preview"/> posts nothing.
/// </summary>
public sealed record ReviewDryRunBulkPublishRequest(string? Repo, int? MaxAgeDays, string? Outcome, bool Approve, bool Preview);

/// <summary>
/// One dry run in a bulk publish: the PR, the head its recording is for, whether it is clean, what is left to post
/// (<see cref="Writes"/>), and the <see cref="Result"/>: <c>would-publish</c> (preview), <c>published</c>,
/// <c>skipped-stale</c>, <c>skipped-closed</c>, <c>skipped-live</c>, <c>skipped-superseded</c>, <c>skipped-limit</c> or
/// <c>failed</c>, with the reason in <see cref="Detail"/>.
/// </summary>
public sealed record ReviewDryRunPublishItemDto(
    Guid RunId,
    string Repo,
    int PrNumber,
    string Title,
    string? HeadSha,
    DateTime StartedAt,
    string Outcome,
    int OpenFindings,
    IReadOnlyList<string> Writes,
    string? Result,
    string? Detail,
    string? Url = null);

/// <summary>GitHub #145 item 2: the per-run report of a bulk publish, newest dry run first, with counts per result.</summary>
public sealed record ReviewDryRunBulkPublishDto(
    bool Preview,
    bool Approve,
    IReadOnlyList<ReviewDryRunPublishItemDto> Items,
    int WouldPublish,
    int Published,
    int SkippedStale,
    int SkippedClosed,
    int SkippedOther,
    int Failed,
    bool Truncated);
