using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Dtos;

public sealed record CreateScheduleRequest(
    string Name,
    ScheduleKind Kind = ScheduleKind.Prompt,
    ScheduleRepeat Repeat = ScheduleRepeat.Once,
    string? TimeZoneId = null,
    string? Agent = null,
    string? PromptText = null,
    ScheduleWhenTargetDown? WhenTargetDown = null,
    DateTime? FireAt = null,
    int? EveryMinutes = null,
    DateTime? AnchorAt = null,
    string? AtLocal = null,
    int? DaysOfWeek = null,
    int? MissedGraceMinutes = null,
    string? CreatedBy = null,
    string? CardId = null,
    CardStatus? TargetStatus = null,
    ScheduleStart Start = ScheduleStart.None,
    bool AcceptSpend = false,
    /// <summary>Delegate kind (GitHub #98): the task each fire creates, exactly as <c>POST /api/agent-tasks</c> takes it.</summary>
    CreateAgentTaskRequest? Delegate = null,
    /// <summary>Delegate kind: skip a fire while the previous fire's task is still open.</summary>
    bool SkipIfPreviousOpen = false,
    /// <summary>ReviewRun kind (GitHub #69): the review run each fire starts.</summary>
    ScheduledReviewRunRequest? ReviewRun = null,
    /// <summary>GitHub #185: a one-off this many minutes from now (Once; fireAt is then not needed).</summary>
    int? InMinutes = null,
    /// <summary>GitHub #185: "next time the agent is idle after T": claim only while the agent's session is idle.</summary>
    bool WaitForIdle = false,
    /// <summary>GitHub #185: "remind me if nothing has happened by T": skip when the session had activity since the schedule was made.</summary>
    bool SkipIfActive = false,
    /// <summary>GitHub #185: Repeat=Event waits for this event instead of a time.</summary>
    ScheduleTriggerEvent? TriggerEvent = null,
    /// <summary>GitHub #185: the card (CARD-nnnn or id), task, run or ask id, or owner/repo#N; null: any.</summary>
    string? TriggerSubject = null,
    /// <summary>GitHub #185: a card's new status, a task's status, or field=value.</summary>
    string? TriggerFilter = null,
    /// <summary>GitHub #185: disable after the first event fire.</summary>
    bool TriggerOnce = false,
    /// <summary>GitHub #185: what happens when the creating task finishes or key is revoked.</summary>
    ScheduleCreatorEndPolicy OnCreatorEnd = ScheduleCreatorEndPolicy.Disable,
    /// <summary>
    /// Command kind (GitHub #257): which command, declared in the repo's <c>.antiphon/commands.yaml</c>, each fire runs and where. A
    /// Command schedule skips a fire while the previous one is still running, unless <c>command.allowOverlap</c> is true.
    /// </summary>
    ScheduledCommandRequest? Command = null);

public sealed record PatchScheduleRequest(
    Guid ConcurrencyToken,
    string? Name = null,
    bool? Enabled = null,
    string? TimeZoneId = null,
    string? PromptText = null,
    ScheduleWhenTargetDown? WhenTargetDown = null,
    DateTime? FireAt = null,
    int? EveryMinutes = null,
    DateTime? AnchorAt = null,
    string? AtLocal = null,
    int? DaysOfWeek = null,
    int? MissedGraceMinutes = null,
    ScheduleRepeat? Repeat = null,
    CreateAgentTaskRequest? Delegate = null,
    bool? SkipIfPreviousOpen = null,
    ScheduledReviewRunRequest? ReviewRun = null,
    /// <summary>
    /// GitHub #98 (CARD-2193): a Delegate schedule whose task request changes, or that is enabled again, starts paid tasks
    /// under terms the operator has not seen; the patch needs this, or it is 422 <c>spend_unacknowledged</c> with the preview.
    /// </summary>
    bool AcceptSpend = false,
    /// <summary>GitHub #185: re-arm a one-off this many minutes from now.</summary>
    int? InMinutes = null,
    bool? WaitForIdle = null,
    bool? SkipIfActive = null,
    ScheduleTriggerEvent? TriggerEvent = null,
    /// <summary>GitHub #185: empty clears it (any subject).</summary>
    string? TriggerSubject = null,
    /// <summary>GitHub #185: empty clears it.</summary>
    string? TriggerFilter = null,
    bool? TriggerOnce = null,
    ScheduleCreatorEndPolicy? OnCreatorEnd = null,
    /// <summary>Command kind (GitHub #257): another declared command, repo or runner.</summary>
    ScheduledCommandRequest? Command = null);

public sealed record ScheduleDto(
    Guid Id,
    string Name,
    ScheduleKind Kind,
    ScheduleRepeat Repeat,
    string RepeatDescription,
    string TimeZoneId,
    DateTime? NextFireAt,
    DateTimeOffset? NextFireAtLocal,
    bool Enabled,
    int? MissedGraceMinutes,
    int FireCount,
    DateTime? LastFiredAt,
    ScheduleFireOutcome? LastOutcome,
    string? LastOutcomeDetail,
    string? CreatedBy,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    Guid ConcurrencyToken,
    Guid? AgentId,
    string? AgentName,
    string? AgentSlug,
    string? PromptText,
    ScheduleWhenTargetDown WhenTargetDown,
    Guid? CardId,
    string? CardIdentifier,
    CardStatus? TargetStatus,
    ScheduleStart Start,
    DateTime? SpendAcceptedAt,
    string? SpendAcceptedBy,
    DateTime? FireAt,
    int? EveryMinutes,
    DateTime? AnchorAt,
    string? AtLocal,
    int DaysOfWeek,
    IReadOnlyList<ScheduleFireDto>? Fires = null)
{
    /// <summary>Delegate kind (GitHub #98): the task request each fire sends.</summary>
    public CreateAgentTaskRequest? Delegate { get; init; }

    public bool SkipIfPreviousOpen { get; init; }

    /// <summary>ReviewRun kind (GitHub #69): the review run each fire starts.</summary>
    public ScheduledReviewRunRequest? ReviewRun { get; init; }

    /// <summary>Command kind (GitHub #257): the declared command each fire runs, and where.</summary>
    public ScheduledCommandRequest? Command { get; init; }

    // GitHub #185.
    public bool WaitForIdle { get; init; }
    public bool SkipIfActive { get; init; }
    public ScheduleTriggerEvent? TriggerEvent { get; init; }
    public string? TriggerSubject { get; init; }
    public string? TriggerFilter { get; init; }
    public bool TriggerOnce { get; init; }
    public ScheduleCreatorKind CreatorKind { get; init; }
    public string? CreatorLogin { get; init; }
    public Guid? CreatorTaskId { get; init; }
    public Guid? CreatorSessionId { get; init; }
    public Guid? CreatorAgentId { get; init; }
    public Guid? CreatorByoaKeyId { get; init; }
    public ScheduleCreatorEndPolicy OnCreatorEnd { get; init; }
    public DateTime? CreatorEndedAt { get; init; }

    /// <summary>"disabled: ..." or "handed over to ...": what happened when the creating task or key ended.</summary>
    public string? CreatorEndNote { get; init; }

    /// <summary>The target agent's owner (null: the instance's own).</summary>
    public string? AgentOwnerLogin { get; init; }

    /// <summary>The target card's board.</summary>
    public Guid? BoardId { get; init; }
}

public sealed record ScheduleFireDto(
    Guid Id,
    int FireNumber,
    DateTime DueAt,
    DateTime ClaimedAt,
    DateTime? CompletedAt,
    ScheduleFireOutcome Outcome,
    string? Detail,
    Guid? QueuedMessageId,
    Guid? SpawnedSessionId,
    bool Manual)
{
    /// <summary>Delegate kind: the agent task this fire created (GitHub #98).</summary>
    public Guid? CreatedTaskId { get; init; }

    /// <summary>ReviewRun kind: the review run this fire started (GitHub #69).</summary>
    public Guid? CreatedReviewRunId { get; init; }

    /// <summary>GitHub #185: the event that armed an event-triggered fire (kind, subject and fields).</summary>
    public IReadOnlyDictionary<string, string?>? Event { get; init; }

    /// <summary>Command kind (GitHub #257): the default-branch commit the command was read and run at.</summary>
    public string? CommandSha { get; init; }

    /// <summary>Command kind: how the run ended (null while it runs).</summary>
    public ScheduleCommandRunDto? CommandRun { get; init; }

    /// <summary>Command kind: when a changed or failed run was marked seen, and by whom.</summary>
    public DateTime? SeenAt { get; init; }

    public string? SeenBy { get; init; }
}

/// <summary>
/// GitHub #257: the command a Command schedule runs: <see cref="Command"/> names an entry of the repo's <c>.antiphon/commands.yaml</c>
/// (read at the default branch head at every fire; the API never carries command text). <see cref="Runner"/> is <c>server</c> (the
/// server's checkout of the repo), a runner id, or <c>any</c> (any connected runner that matches the command's <c>os</c> and
/// <c>needs</c>). <see cref="AllowOverlap"/> lets a fire start while the previous one still runs (by default it is skipped).
/// </summary>
public sealed record ScheduledCommandRequest(
    string Repo, string Command, string Runner = ScheduledCommandRequest.Server, ReviewHost Host = ReviewHost.GitHub, bool AllowOverlap = false)
{
    public const string Server = "server";
    public const string AnyRunner = "any";
}

/// <summary>
/// GitHub #257: how one command run ended. <see cref="Verdict"/> is <c>ok</c>, <c>changed</c> or <c>failed</c>; <see cref="Error"/> says
/// why it did not run (refused, or the program could not start). <see cref="LogTail"/> is the last 60 lines of output;
/// <see cref="Status"/>, <see cref="Summary"/> and <see cref="Links"/> come from a JSON last stdout line.
/// </summary>
public sealed record ScheduleCommandRunDto(
    string Where,
    string Verdict,
    int? ExitCode,
    bool TimedOut,
    string? Error,
    long DurationMs,
    string? Display,
    string? LogTail,
    string? LastLine,
    string? Status,
    string? Summary,
    IReadOnlyList<string> Links);

/// <summary>
/// GitHub #69: the review run a ReviewRun schedule starts each fire: a GitHub PR, or a Local commit pair (refs allowed, for
/// example <c>main~20</c>..<c>main</c>), optionally on a saved workflow revision and as a dry run.
/// </summary>
public sealed record ScheduledReviewRunRequest(
    ReviewHost Host,
    string Repo,
    int? PrNumber = null,
    string? BaseSha = null,
    string? HeadSha = null,
    Guid? WorkflowRevisionId = null,
    bool DryRun = false);

public sealed record ScheduleListDto(IReadOnlyList<ScheduleDto> Schedules);

/// <summary>GitHub #185: <c>GET /api/schedules/triggers</c>, the events a schedule can wait for.</summary>
public sealed record ScheduleTriggerListDto(IReadOnlyList<Antiphon.Server.Application.Core.ScheduleTriggerInfo> Triggers);

public sealed record ScheduleOccurrenceDto(DateTime Utc, DateTimeOffset Local);

public sealed record ScheduleTargetDto(
    Guid? AgentId,
    string? AgentName,
    bool? AgentLive,
    bool? AgentAlwaysOn,
    string? SessionStatus,
    Guid? CardId,
    string? CardIdentifier,
    CardStatus? CardStatus,
    bool? CardArchived,
    string? CardColumn = null,
    Guid? CardOwnerSessionId = null);

public sealed record SchedulePreviewEnvironmentDto(
    bool OrchestratorPaused,
    int? BoardActiveCount = null,
    int? BoardCap = null,
    string? ModelAvailabilityHold = null,
    string? AssignedAgent = null,
    string? DefaultDefinition = null);

public sealed record SchedulePreviewDto(
    IReadOnlyList<ScheduleOccurrenceDto> NextOccurrences,
    ScheduleTargetDto Target,
    string Effect,
    string Spend,
    IReadOnlyList<string> Warnings,
    bool WillStartSession = false,
    string? WillMove = null,
    SchedulePreviewEnvironmentDto? Environment = null);
