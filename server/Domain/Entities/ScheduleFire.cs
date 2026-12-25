using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// One claimed fire of a <see cref="Schedule"/> (CARD-0057). Written inside the claim so a crash
/// between claim and run leaves a row stuck at <see cref="ScheduleFireOutcome.Claimed"/> rather
/// than a silent gap. Unique on (ScheduleId, FireNumber).
/// </summary>
public class ScheduleFire
{
    public Guid Id { get; set; }
    public Guid ScheduleId { get; set; }
    public int FireNumber { get; set; }
    public DateTime DueAt { get; set; }
    public DateTime ClaimedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public ScheduleFireOutcome Outcome { get; set; } = ScheduleFireOutcome.Claimed;
    public string? Detail { get; set; }
    public Guid? QueuedMessageId { get; set; }
    public Guid? SpawnedSessionId { get; set; }

    /// <summary>Delegate kind: the agent task this fire created (GitHub #98).</summary>
    public Guid? CreatedTaskId { get; set; }

    /// <summary>ReviewRun kind: the review run this fire started (GitHub #69).</summary>
    public Guid? CreatedReviewRunId { get; set; }

    /// <summary>Command kind (GitHub #257): the default-branch commit the command was read and run at.</summary>
    public string? CommandSha { get; set; }

    /// <summary>Command kind: how the run ended, as JSON (<c>RepoCommandRun</c>): where, exit code, duration, the log tail, the last stdout line and its report.</summary>
    public string? CommandRunJson { get; set; }

    /// <summary>Command kind: when someone marked a changed or failed run as seen ("Got it"), which clears its Needs me item.</summary>
    public DateTime? SeenAt { get; set; }

    /// <summary>Who marked it seen.</summary>
    public string? SeenBy { get; set; }

    /// <summary>GitHub #185: the event that armed an event-triggered fire, as JSON (its kind, subject and fields).</summary>
    public string? EventJson { get; set; }

    /// <summary>True for POST .../fire-now: bypasses grace and does not advance recurrence.</summary>
    public bool Manual { get; set; }

    public Schedule Schedule { get; set; } = null!;
}
