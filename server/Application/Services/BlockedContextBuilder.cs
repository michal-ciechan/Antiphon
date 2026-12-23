using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0033: project a Blocked task into the question, prior rounds and (bounded) git progress
/// the drawer and attention rows share. Null when the task is not Blocked.
/// </summary>
internal static partial class BlockedContextBuilder
{
    private static readonly TimeSpan ProgressBudget = TimeSpan.FromSeconds(2);

    public static async Task<BlockedContextDto?> BuildAsync(
        AgentTask task,
        IReadOnlyList<AgentTask> family,
        IReadOnlyList<AgentTaskEventDto> events,
        DelegateCheckProbe? probe,
        CancellationToken ct,
        bool confirmedPark = false)
    {
        if (task.Status != AgentTaskStatus.Blocked)
            return null;

        var current = Describe(task, events);
        var kind = current.Kind;
        var round = CurrentRound(events);
        var blockedAt = current.Event?.At ?? task.CompletedAt ?? task.DispatchedAt ?? task.CreatedAt;
        var retainedQuestion = BlockedNote.RetainedQuestion(task, current.Event?.Detail);
        var (question, context) = current.Summary is { } summary
            ? (summary, current.Guidance(task))
            : QuestionAndContext(kind, task, retainedQuestion);
        if (confirmedPark && kind == BlockedKind.Question)
        {
            const string released =
                "The published seat was released. Reply to continue this task (scripts/antiphon delegate reply); do not cancel it to start a follow-up.";
            context = string.IsNullOrWhiteSpace(context) ? released : context + "\n" + released;
        }

        var prior = PriorRounds(events);
        var progress = await ProgressAsync(task, events, probe, ct);
        var (canAnswer, cannotAnswer) = Answerability(current, task, confirmedPark);

        var mergeTaskId = kind == BlockedKind.MergeConflict
            ? family
                .Where(t => t.ParentTaskId == task.Id && t.Role == AgentTaskRole.Merge
                    && (t.Status is AgentTaskStatus.Queued or AgentTaskStatus.Dispatched
                        or AgentTaskStatus.Working or AgentTaskStatus.Blocked))
                .OrderByDescending(t => t.CreatedAt)
                .Select(t => (Guid?)t.Id)
                .FirstOrDefault()
            : null;

        var authority = string.IsNullOrWhiteSpace(task.StandingAuthority)
            ? null
            : task.StandingAuthority.Trim();
        var canContinue = kind == BlockedKind.Question && canAnswer && authority is not null;
        var reason = kind != BlockedKind.Question ? null
            : retainedQuestion is not null ? BlockedNote.ReasonQuestionAfterReply
            : BlockedNote.ReasonWord(task.ReportEvidence);

        return new BlockedContextDto(
            kind, round, blockedAt, question, context, prior, progress,
            canAnswer, cannotAnswer, mergeTaskId,
            reason, authority, canContinue, task.AutoContinuedAt);
    }

    internal sealed record CurrentBlock(BlockedKind Kind, AgentTaskEventDto? Event, string? Summary = null,
        string? Reason = null, bool MissingReport = false)
    {
        internal bool NeedsReport(AgentTask task) => MissingReport
            || Kind == BlockedKind.RunnerSync && Reason != RemoteSettlementSyncReasons.LeaseBusy
                && task.NextStage == PipelineHandoffKind.Decide
                && task.NextHandoff?.StartsWith($"Runner sync blocked ({Reason}):", StringComparison.Ordinal) == true;

        internal string Guidance(AgentTask task) => MissingReport
            ? "Request a fresh full completion report with its closing token to confirm the pushed commit."
            : NeedsReport(task) ? task.NextHandoff!
            : Reason == RemoteSettlementSyncReasons.LeaseBusy
                ? "The report is retained. Wait for desktop sync. Lease contention alone needs no reply."
                : "Inspect the task and its settlement. No new report has been requested.";
    }

    // All projections read one task's timeline ordered by At, then Id. History still counts
    // every round, but a previous dispatch cannot establish the reason or age of this block.
    internal static CurrentBlock Describe(AgentTask task, IEnumerable<AgentTaskEventDto> events)
    {
        var block = events.LastOrDefault(e =>
            (task.DispatchedAt is null || e.At >= task.DispatchedAt)
            && (e.Type is AgentTaskEventType.Blocked or AgentTaskEventType.Conflicted
                || task.DispatchedAt is null && e.Type is AgentTaskEventType.Retried
                    or AgentTaskEventType.Rerouted or AgentTaskEventType.Escalated));
        if (block?.Type is not (AgentTaskEventType.Blocked or AgentTaskEventType.Conflicted))
            block = null;
        if (task.FailureCode == AgentTaskFailureCode.SubscriptionQuotaExceeded)
            return new(BlockedKind.SubscriptionQuota, block);
        if (block?.Type == AgentTaskEventType.Conflicted)
            return new(BlockedKind.MergeConflict, block);
        if (task.FailureReason?.StartsWith(BlockedQuestion.CostCeilingPrefix, StringComparison.Ordinal) == true)
            return new(BlockedKind.CostCeiling, block);
        if (task.FailureReason?.StartsWith(ComplexityRoutingService.RoutingExhaustedPrefix, StringComparison.Ordinal) == true)
            return new(BlockedKind.RoutingExhausted, block);

        var question = new CurrentBlock(BlockedKind.Question, block);
        if (block is null) return question;

        const string bind = "Blocked: bind refusal recovery cannot confirm the runner's pushed commit (";
        var missing = block.Detail.StartsWith(bind, StringComparison.Ordinal);
        var done = false;
        if (!missing)
        {
            // Bind recovery writes its own block but can retain the previous attempt's question flag.
            if (task.ReportEvidence is AgentTaskReportEvidence.QuestionHeuristic or AgentTaskReportEvidence.UnmarkedWaiting)
                return question;
            var report = ReportEvent().Match(block.Detail);
            if (!report.Success) return question;
            done = report.Groups["done"].Success;
            if (!done && task.ReportEvidence != (report.Groups["nudge"].Success
                    ? AgentTaskReportEvidence.UnmarkedAfterNudge : AgentTaskReportEvidence.FinalMessageMissing))
                return question;
        }

        var evidence = TaskProgressJson.TryReadEvidence(task.CompletionProgressEvidenceJson);
        var sync = evidence?.RemoteSync;
        if (sync?.Attempt != task.Attempt
            || evidence?.ReportSettlement is { } link && (link.Attempt != task.Attempt || link.EventId != block.EventId)
            || missing && task.RecoveredAt != block.At)
            sync = null;

        string? reason;
        if (missing)
        {
            var end = block.Detail.IndexOf(';', bind.Length);
            var code = end > bind.Length ? block.Detail[bind.Length..end] : "";
            reason = ReasonCode().IsMatch(code) ? code : "reason unknown";
        }
        else
        {
            reason = WarningReason(events, block.At);
            if (reason is null && sync is not null)
                reason = SettlementSyncDebtPolicy.BlockReason(task, new(sync.State, sync.Reason,
                    DesktopAfterSha: sync.ConfirmedSha), evidence);
        }
        if (!done && reason is null) return question;

        var origin = "pushed SHA unknown";
        if (sync is { State: not RemoteSettlementSyncState.NoPushedProgress, ObservedSha: { } sha }
            && GitObjectId.IsFull(sha) && RemoteWorkspaceService.OwnedBranch(task) is { } branch
            && sync.FullRef == "refs/heads/" + branch
            && sha != TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson)?.Primary?.LocalSha)
            origin = $"origin {sha}";

        if (reason is null)
            return new(BlockedKind.ReportCompleted, block, $"Report completed · settlement blocked · {origin}");
        var state = missing ? "correlated report missing" : done ? "report completed" : "unmarked report retained";
        return new(BlockedKind.RunnerSync, block, $"Runner sync blocked · {state} · {reason} · {origin}", reason, missing);
    }

    private static string? WarningReason(IEnumerable<AgentTaskEventDto> events, DateTime at)
    {
        string? reason = null;
        foreach (var e in events)
        {
            if (e.Type != AgentTaskEventType.Warning || e.At != at) continue;
            var match = SyncWarning().Match(e.Detail);
            if (!match.Success) continue;
            var code = match.Groups[1].Value;
            if (reason is not null && reason != code) return null;
            reason = code;
        }
        return reason;
    }

    // AgentTaskReplyService.DescribeReported formats both counts with the writer's N0 culture.
    private const string CountPattern = @"[0-9]+(?:[.,'’\p{Zs}٬][0-9]+)*";
    [GeneratedRegex(@"\ADelegate reported " + CountPattern + @" characters(?: \(final message; "
        + CountPattern + @" characters of mid-turn narration not included\))?"
        + @"(?:(?<done> \(verdict: done\))|(?<nudge> \(no closing line; settled after one nudge\)))?\.\z")]
    private static partial Regex ReportEvent();

    [GeneratedRegex(@"\ARunner sync (?:unavailable|refused|synchronized|nopushedprogress): ([a-z][a-z0-9_]{0,127})\.")]
    private static partial Regex SyncWarning();

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,127}\z")]
    private static partial Regex ReasonCode();

    public static int CurrentRound(IReadOnlyList<AgentTaskEventDto> events)
    {
        var count = events.Count(e => e.Type is AgentTaskEventType.Blocked or AgentTaskEventType.Conflicted);
        return count == 0 ? 1 : count;
    }

    /// <param name="latestBlockDetail">The detail of the task's latest Blocked event when that is its
    /// latest Blocked/Conflicted event: a question asked after a Reply lives there, not in Result (CARD-1503).</param>
    public static string AttentionPrimary(AgentTask task, string? latestBlockDetail = null)
    {
        if (!string.IsNullOrWhiteSpace(task.FailureReason))
            return task.FailureReason;
        if (BlockedNote.RetainedQuestion(task, latestBlockDetail) is { } retainedQuestion)
            return BlockedNote.ExtractAsks(retainedQuestion);
        if (task.ReportEvidence == AgentTaskReportEvidence.UnmarkedWaiting)
            return BlockedNote.ExtractAsks(task.Result);
        if (BlockedQuestion.TryExtract(task.Result, out var question, out _))
            return question;
        return task.Result ?? "The delegate is blocked and gave no reason.";
    }

    private static (string Question, string? Context) QuestionAndContext(
        BlockedKind kind, AgentTask task, string? retainedQuestion)
    {
        if (kind != BlockedKind.Question)
            return (task.FailureReason ?? task.Result ?? "The delegate is blocked.", null);

        // CARD-1503: Result is the retained marked report; the question is the latest Block's.
        if (retainedQuestion is not null)
            return (BlockedNote.ExtractAsks(retainedQuestion), RetainedQuestionContext);

        if (task.ReportEvidence == AgentTaskReportEvidence.UnmarkedWaiting)
        {
            var asks = BlockedNote.ExtractAsks(task.Result);
            return (asks, BlockedNote.ContextBeforeAsks(task.Result, asks));
        }

        if (BlockedQuestion.TryExtract(task.Result, out var question, out var context))
            return (question, context);

        if (!string.IsNullOrWhiteSpace(task.Result))
        {
            BlockedQuestion.TryExtract(task.Result, out question, out context);
            if (!string.IsNullOrWhiteSpace(question))
                return (question, context);
            return (task.Result, null);
        }

        return ("The delegate is blocked and gave no reason.", null);
    }

    private const string RetainedQuestionContext =
        "Asked after a Reply. The retained marked report stands unchanged; it is the task's result.";

    private static IReadOnlyList<BlockedRoundDto> PriorRounds(IReadOnlyList<AgentTaskEventDto> events)
    {
        var prior = new List<BlockedRoundDto>();
        var round = 0;
        string? question = null;
        DateTime askedAt = default;
        foreach (var e in events)
        {
            if (e.Type is AgentTaskEventType.Blocked or AgentTaskEventType.Conflicted)
            {
                if (question is not null)
                    prior.Add(new BlockedRoundDto(round, question, askedAt, null, null, null));
                round++;
                question = BlockedQuestion.QuestionFromEventDetail(e.Detail);
                askedAt = e.At;
            }
            else if (e.Type == AgentTaskEventType.Replied
                && question is not null
                && BlockedQuestion.IsBlockedAnswer(e.Detail))
            {
                var (answer, origin) = BlockedQuestion.AnswerFromEventDetail(e.Detail);
                prior.Add(new BlockedRoundDto(round, question, askedAt, answer, e.At, origin));
                question = null;
            }
        }

        return prior;
    }

    private static (bool CanAnswer, string? Reason) Answerability(CurrentBlock current, AgentTask task, bool confirmedPark)
    {
        if (current.Kind is BlockedKind.CostCeiling or BlockedKind.RoutingExhausted or BlockedKind.SubscriptionQuota)
            return (false, task.FailureReason);
        if (current.Summary is not null && !current.NeedsReport(task))
            return (false, "This block does not need an answer.");
        if (!confirmedPark && task.AgentSessionId is null)
            return (false, "The delegate's session is no longer available.");
        return (true, null);
    }

    private static async Task<BlockedProgressDto?> ProgressAsync(
        AgentTask task,
        IReadOnlyList<AgentTaskEventDto> events,
        DelegateCheckProbe? probe,
        CancellationToken ct)
    {
        string? lastDigest = null;
        DateTime? lastAt = null;
        int? unknownCount = task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly ? null : 0;
        var check = events.LastOrDefault(e => e.Type == AgentTaskEventType.Check);
        if (check is not null)
        {
            lastAt = check.At;
            var line = check.Detail.ReplaceLineEndings("\n").Split('\n')
                .Select(l => l.Trim())
                .FirstOrDefault(l => l.Length > 0);
            lastDigest = line is { Length: > 400 } longLine ? longLine[..400] : line;
        }

        if (task.Workspace != WorkspaceMode.Worktree)
        {
            return new BlockedProgressDto(
                task.WorktreeBranch,
                [],
                0,
                0,
                lastDigest,
                lastAt,
                DelegateCheckProbe.SharedWorkspaceUnattributableExplanation);
        }

        if (probe is null)
        {
            return new BlockedProgressDto(
                task.WorktreeBranch, [], unknownCount, unknownCount, lastDigest, lastAt,
                "git progress was not collected.");
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(ProgressBudget);
            var facts = await probe.GatherAsync(task, linked.Token);
            var git = facts.Git;
            if (git is null)
            {
                return new BlockedProgressDto(
                    task.WorktreeBranch, [], unknownCount, unknownCount, lastDigest, lastAt,
                    "working directory is not a git repository.");
            }

            var unavailable = git.Unavailable;
            if (git.Scope == DelegateCheckProbe.CheckGitEvidenceScope.SharedWorkspaceUnattributable)
                unavailable ??= DelegateCheckProbe.SharedWorkspaceUnattributableExplanation;

            return new BlockedProgressDto(
                task.WorktreeBranch,
                git.Commits,
                git.ChangedFiles,
                git.UntrackedFiles,
                lastDigest,
                lastAt,
                unavailable);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new BlockedProgressDto(
                task.WorktreeBranch, [], unknownCount, unknownCount, lastDigest, lastAt, "git probe timed out.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new BlockedProgressDto(
                task.WorktreeBranch, [], unknownCount, unknownCount, lastDigest, lastAt, ex.Message);
        }
    }
}
