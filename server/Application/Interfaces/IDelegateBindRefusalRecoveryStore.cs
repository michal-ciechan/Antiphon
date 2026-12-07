namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the held-report read behind <c>DelegateBindRefusalRecovery.ReadHeldDoneReportAsync</c>,
/// on the caller's context.
/// </summary>
public interface IDelegateBindRefusalRecoveryStore
{
    /// <summary>How many candidate texts the held-report read scans; a SQL literal.</summary>
    const int HeldReportScanLimit = 20;

    /// <summary>
    /// The texts of the session's non-error AssistantText rows that contain <paramref name="token"/> and are not stamped
    /// at or before <paramref name="dispatchedAt"/> (a null dispatch or a null stamp passes), untracked, newest sequence
    /// first, at most <see cref="HeldReportScanLimit"/>.
    /// </summary>
    Task<List<string>> ListAssistantTextsContainingAsync(Guid sessionId, DateTime? dispatchedAt, string token,
        CancellationToken ct);
}
