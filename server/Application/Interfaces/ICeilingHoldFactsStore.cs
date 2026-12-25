namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>CeilingHoldFacts.DescribeAsync</c>, on the caller's context.
/// </summary>
public interface ICeilingHoldFactsStore
{
    /// <summary>
    /// Whether the session exists with <paramref name="startedAt"/> as its generation (untracked; a null generation
    /// matches no row).
    /// </summary>
    Task<bool> SessionGenerationMatchesAsync(Guid sessionId, DateTime? startedAt, CancellationToken ct);

    /// <summary>The deadline reads on the same context.</summary>
    ITaskDeadlineStore Deadlines { get; }
}
