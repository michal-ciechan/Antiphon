namespace Antiphon.Server.Domain.Enums;

/// <summary>
/// What happened to one claimed fire (CARD-0057). Numbering is the contract: append, never
/// renumber.
/// </summary>
public enum ScheduleFireOutcome
{
    /// <summary>Written inside the claim, before the worker runs.</summary>
    Claimed = 0,

    /// <summary>WhenIdle delivered immediately into an idle live session.</summary>
    Delivered = 1,

    /// <summary>Queued WhenIdle; the session is busy or still starting.</summary>
    Enqueued = 2,

    /// <summary>No live session; always-on (or Queue policy). The relaunch carry-over delivers it.</summary>
    QueuedForRelaunch = 3,

    /// <summary>No live session and nobody will start one; or never launched.</summary>
    SkippedNoSession = 4,

    /// <summary>The one overdue claim was past MissedGraceMinutes. Recurring only.</summary>
    SkippedLate = 5,

    /// <summary>Card target gone (archived, owned, terminal, NeedsDecision). Phase 2.</summary>
    SkippedTargetGone = 6,

    /// <summary>Card Start=None moved. Phase 2.</summary>
    Moved = 7,

    /// <summary>Card Start=Release moved and lifted the hold. Phase 2.</summary>
    Released = 8,

    /// <summary>Card Start=Spawn launched. Phase 2.</summary>
    Spawned = 9,

    /// <summary>Fire-time refusal (quota 409, forbidden body). Never retried, never rerouted.</summary>
    Refused = 10,

    /// <summary>The worker threw. The schedule has already moved on; not reclaimed.</summary>
    Failed = 11,

    /// <summary>Delegate: the agent task was created (GitHub #98); the fire row holds its id.</summary>
    Delegated = 12,

    /// <summary>Delegate with SkipIfPreviousOpen: the previous fire's task is still open.</summary>
    SkippedPreviousOpen = 13,

    /// <summary>ReviewRun kind: the fire started a review run (GitHub #69).</summary>
    ReviewStarted = 14,

    /// <summary>
    /// GitHub #185, "remind me if nothing has happened": the agent's session had activity since the schedule was made (or
    /// since its previous fire), so the reminder was not needed.
    /// </summary>
    SkippedActive = 15,

    /// <summary>Command kind (GitHub #257): the command was resolved at the default branch head and is running; the fire row holds the SHA.</summary>
    CommandRunning = 16,

    /// <summary>Command kind: it exited 0 and reported <c>ok</c> (or nothing).</summary>
    CommandOk = 17,

    /// <summary>Command kind: it exited 0 and reported <c>changed</c>: a Needs me item until someone has seen it.</summary>
    CommandChanged = 18,

    /// <summary>Command kind: it exited non-zero, timed out, reported <c>failed</c>, or could not start: a Needs me item until seen.</summary>
    CommandFailed = 19,
}
