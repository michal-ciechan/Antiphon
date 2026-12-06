using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked transcript reads behind <c>SessionContextUsage</c> (board, card, agent
/// and session fullness, and the Check probe's context diagnostic). The SQL literals are <see cref="SessionContextQueries"/>.
/// </summary>
public interface ISessionContextUsageStore
{
    /// <summary>
    /// The bound session's newest usage, compact-boundary and <c>/clear</c> rows (newest first, at most
    /// <see cref="SessionContextQueries.DiagnosticRowLimit"/> + 1), tagged <c>Context fullness diagnostic</c>, in one
    /// statement that also checks the session generation. Null when no session matches that generation.
    /// </summary>
    Task<List<TranscriptContextRow>?> LoadDiagnosticRowsAsync(ContextDiagnosticSession session, bool usesTurnSums, CancellationToken ct);

    /// <summary>The sessions' usage-bearing rows and the CompactBoundary and local-command rows that can invalidate them.</summary>
    Task<List<(Guid SessionId, TranscriptContextRow Row)>> LoadFullnessRowsAsync(List<Guid> sessionIds, CancellationToken ct);
}
