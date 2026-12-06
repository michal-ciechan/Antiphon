using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the persistence behind <c>TaskSupervisionNoticeWriter</c>. The writer stages the
/// failure notice with <see cref="Add"/>; the caller's failure transaction saves it through its unit of work.
/// </summary>
public interface ITaskSupervisionNoticeWriterStore
{
    /// <summary>
    /// Whether a failure-delegate notice for this task attempt and failure event exists, staged in this unit of work
    /// (checked first) or stored.
    /// </summary>
    Task<bool> HasFailureNoticeAsync(Guid taskId, int attempt, Guid sourceEventId, CancellationToken ct);

    /// <summary>The session row, untracked.</summary>
    Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// The parent generation recorded by the newest ceiling-parent notice for this task attempt and parent session,
    /// or null.
    /// </summary>
    Task<DateTime?> FindCeilingParentGenerationAsync(Guid taskId, int attempt, Guid? parentSessionId, CancellationToken ct);

    /// <summary>The accepted session generation of the runtime-action task fence this unit of work carries, or null.</summary>
    DateTime? RuntimeActionFenceGeneration { get; }

    /// <summary>
    /// The highest transcript sequence of the session, or null when it has none. When <paramref name="historical"/> is
    /// true only entries with a timestamp at or before <paramref name="failedAt"/> count.
    /// </summary>
    Task<long?> MaxTranscriptSequenceAsync(Guid sessionId, bool historical, DateTime failedAt, CancellationToken ct);

    void Add(TaskSupervisionNotice notice);
}
