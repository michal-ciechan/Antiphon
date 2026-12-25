namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: the reads <c>TranscriptBindingIncidentService</c> makes before it records a transcript-binding
/// incident. The incident row itself is written through <see cref="IAgentIncidentRecorder"/> and committed by the
/// scope's <see cref="IUnitOfWork"/>; all three share one unit of work (in production, the scoped database context).
/// </summary>
public interface ITranscriptBindingIncidentStore
{
    /// <summary>
    /// The agent an incident for <paramref name="sessionId"/> may be hung on: the standing agent whose
    /// <c>PersistentSessionId</c> is the session, else the agent of the most recently dispatched task on the session.
    /// Only ever names an agent row that still exists (CARD-0195); null when nobody owns the session.
    /// </summary>
    Task<Guid?> ResolveOwningAgentIdAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Whether any chat channel is bound to <paramref name="agentId"/>.</summary>
    Task<bool> HasChannelBindingAsync(Guid agentId, CancellationToken ct);

    /// <summary>
    /// Whether a <c>TranscriptBindStuck</c> incident for <paramref name="sessionId"/> was created at or after
    /// <paramref name="since"/> (untracked read; the escalation's re-fire gate).
    /// </summary>
    Task<bool> HasStuckIncidentSinceAsync(Guid sessionId, DateTime since, CancellationToken ct);

    /// <summary>
    /// Names a failure of the incident write the way the database reported it (CARD-0195: never report a database
    /// failure without the database's own message): a persistence update failure is described by its constraint and
    /// error kind, anything else by its innermost message. Pure: it reads only <paramref name="exception"/>.
    /// </summary>
    string DescribeWriteFailure(Exception exception);
}
