namespace Antiphon.Checkpoints;

/// <summary>The named points at which the executor asks the owner guard whether it may go on.</summary>
internal enum OwnerCheck
{
    /// <summary>Executor entry, before host and Git snapshots or any row state.</summary>
    Entry,

    /// <summary>Immediately before the scheduler admits rows.</summary>
    Admission,

    /// <summary>Immediately before each build, row, rerun, command or baseline process starts.</summary>
    Launch,

    /// <summary>After rows and baseline, before the report records the outcome.</summary>
    Finishing,

    /// <summary>Before output cleanup deletes anything.</summary>
    Cleanup,

    /// <summary>After output cleanup.</summary>
    AfterCleanup,

    /// <summary>After the watcher stops, before terminal publication.</summary>
    Publication,
}

/// <summary>What the starter or executor tells the guard about the run it watches.</summary>
internal sealed record TaskOwnerGuardOptions
{
    public string? ExpectedTaskId { get; init; }
    public string? ExpectedSessionId { get; init; }
    public int? ExpectedAttempt { get; init; }
    public bool AssignmentNotApplicable { get; init; }
    public Action<string>? Log { get; init; }
}

/// <summary>
/// The ownership decisions for a checkpoint run bound to an Antiphon task and session.
/// <see cref="Reason"/> is null while owned, else owner-ended, owner-replaced (both definitive:
/// <see cref="Settled"/> is cancelled) or owner-unverified (<see cref="Ended"/> only).
/// </summary>
internal interface ITaskOwnerGuard : IDisposable
{
    bool Bound { get; }
    string? TaskId { get; }
    string? SessionId { get; }
    int? Attempt { get; }
    bool AssignmentNotApplicable { get; }
    string? Reason { get; }
    string? AssignmentFailure { get; }

    /// <summary>Cancelled when the owner ends for any reason, uncertainty included.</summary>
    CancellationToken Ended { get; }

    /// <summary>Cancelled only for a definitively settled owner. Uncertainty does not cancel running work.</summary>
    CancellationToken Settled { get; }

    /// <summary>Start admission: pins the task and attempt this run will watch, or refuses.</summary>
    Task<bool> AdmitStarterAsync(CancellationToken cancellationToken);

    /// <summary>True when the run may go on past <paramref name="check"/>.</summary>
    Task<bool> EnsureLiveAsync(OwnerCheck check, CancellationToken cancellationToken);

    /// <summary>Polls the owner until cancelled or settled, so a settlement cancels running work.</summary>
    Task WatchAsync(CancellationToken cancellationToken);
}
