using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// One clock-driven action (CARD-0057). A schedule is N:1 with its target, outlives any one
/// session, and has its own lifecycle (enable, edit, history). Prompt and card kinds share this
/// row; phase 1 fires prompts only.
/// </summary>
public class Schedule
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public ScheduleKind Kind { get; set; }
    public ScheduleRepeat Repeat { get; set; }

    /// <summary>IANA or Windows id. Validated at create with <c>TimeZoneInfo.FindSystemTimeZoneById</c>.</summary>
    public string TimeZoneId { get; set; } = string.Empty;

    /// <summary>Next due instant, UTC. Null means disarmed (Once after it fires, or budget spent).</summary>
    public DateTime? NextFireAt { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Whether the one overdue claim after downtime still fires. Null = unlimited (Once default).
    /// Daily default 60; Interval default min(every, 60).
    /// </summary>
    public int? MissedGraceMinutes { get; set; }

    public int FireCount { get; set; }
    public DateTime? LastFiredAt { get; set; }
    public ScheduleFireOutcome? LastOutcome { get; set; }
    public string? LastOutcomeDetail { get; set; }

    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();

    // ---- Prompt ----
    public Guid? AgentId { get; set; }
    public string? PromptText { get; set; }
    public ScheduleWhenTargetDown WhenTargetDown { get; set; }

    // ---- Card (phase 2 columns; unused by the prompt fire arm) ----
    public Guid? CardId { get; set; }
    public CardStatus? TargetStatus { get; set; }
    public ScheduleStart Start { get; set; }
    public DateTime? SpendAcceptedAt { get; set; }
    public string? SpendAcceptedBy { get; set; }

    // Delegate kind (GitHub #98).
    /// <summary>The <c>CreateAgentTaskRequest</c> each fire sends, as JSON: role, kind, model, worktree, runner, scope, goal.</summary>
    public string? DelegateRequestJson { get; set; }

    /// <summary>Skip a fire while the previous fire's task is still open.</summary>
    public bool SkipIfPreviousOpen { get; set; }

    /// <summary>ReviewRun kind (GitHub #69): the review run each fire starts, as JSON (<c>ScheduledReviewRunRequest</c>).</summary>
    public string? ReviewRunRequestJson { get; set; }

    /// <summary>
    /// Command kind (GitHub #257): which declared command each fire runs and where, as JSON (<c>ScheduledCommandRequest</c>: repo, command,
    /// runner). Never the command's text: that is read from the repo at every fire.
    /// </summary>
    public string? CommandRequestJson { get; set; }

    // ---- Recurrence payload ----
    /// <summary>Once: the UTC instant.</summary>
    public DateTime? FireAt { get; set; }

    /// <summary>Interval: 1..10080 minutes.</summary>
    public int? EveryMinutes { get; set; }

    /// <summary>Interval: UTC anchor so ticks never drift.</summary>
    public DateTime? AnchorAt { get; set; }

    /// <summary>Daily: local wall time "HH:mm".</summary>
    public string? AtLocal { get; set; }

    /// <summary>
    /// Daily: Mon=bit 0 .. Sun=bit 6. Zero means all days (the create default).
    /// </summary>
    public int DaysOfWeek { get; set; }

    // ---- GitHub #185: idle-aware delivery ----
    /// <summary>
    /// "Next time the agent is idle after T": the sweep claims a due row only while the agent's session is idle (not
    /// mid-turn), so the fire, its "nothing happened" check and its banner happen at the idle moment. A down agent is
    /// claimed at once and <see cref="WhenTargetDown"/> decides.
    /// </summary>
    public bool WaitForIdle { get; set; }

    /// <summary>
    /// "Remind me if nothing has happened by T": the fire is skipped (<see cref="ScheduleFireOutcome.SkippedActive"/>) when the
    /// agent's session had activity since the schedule was made, or since its previous fire.
    /// </summary>
    public bool SkipIfActive { get; set; }

    // ---- GitHub #185: event triggers (Repeat = Event) ----
    public ScheduleTriggerEvent? TriggerEvent { get; set; }

    /// <summary>The card, task, run or ask id, or <c>owner/repo#N</c> / <c>owner/repo</c>; null matches any subject.</summary>
    public string? TriggerSubject { get; set; }

    /// <summary>Optional: a card's new status, a task's status, or <c>field=value</c> on the event's fields.</summary>
    public string? TriggerFilter { get; set; }

    /// <summary>Disable the schedule after its first event fire.</summary>
    public bool TriggerOnce { get; set; }

    /// <summary>The fields of the event that armed the row, as JSON; read by the claim, rendered into the prompt.</summary>
    public string? PendingEventJson { get; set; }

    // ---- GitHub #185: ownership ----
    public ScheduleCreatorKind CreatorKind { get; set; }

    /// <summary>The person's login, or the BYOA key owner's.</summary>
    public string? CreatorLogin { get; set; }

    /// <summary>The orchestrator or delegate task whose token made the schedule.</summary>
    public Guid? CreatorTaskId { get; set; }

    /// <summary>The session behind the creating token (a standing agent's session token has no task).</summary>
    public Guid? CreatorSessionId { get; set; }

    /// <summary>The agent the creating token belongs to ("self").</summary>
    public Guid? CreatorAgentId { get; set; }

    public Guid? CreatorByoaKeyId { get; set; }

    public ScheduleCreatorEndPolicy OnCreatorEnd { get; set; }

    /// <summary>When the creating task finished or key was revoked and the schedule was disabled for it.</summary>
    public DateTime? CreatorEndedAt { get; set; }

    /// <summary>What happened to the schedule when its creator ended: "disabled: ..." or "handed over to ...".</summary>
    public string? CreatorEndNote { get; set; }

    public Agent? Agent { get; set; }
    public Card? Card { get; set; }
    public ICollection<ScheduleFire> Fires { get; set; } = new List<ScheduleFire>();
}
