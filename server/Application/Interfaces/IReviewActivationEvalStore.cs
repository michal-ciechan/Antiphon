using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>The existing pin ledger and workflow snapshots used by activation comparisons.</summary>
public interface IReviewActivationEvalStore
{
    Task<List<ReviewSourcePinEvent>> HoldsAsync(string[] sources, string? action, string? candidateHash, CancellationToken ct);
    Task<List<ReviewSourcePinEvent>> OverlayAttemptsAsync(string source, string inputHash, CancellationToken ct);
    Task<ReviewSourcePinEvent?> LatestAcceptedAsync(string source, CancellationToken ct);
    Task<ReviewSourcePinEvent?> FindHoldAsync(Guid id, string[] sources, CancellationToken ct);
    Task<ReviewWorkflowRevision?> LiveOverlayAsync(string prefix, CancellationToken ct);
    Task<ReviewWorkflowRevision?> UnscopedRevisionAsync(string hash, CancellationToken ct);
    void AddHold(ReviewSourcePinEvent hold);
    void AddRevision(ReviewWorkflowRevision revision);
    Task<bool> CasesFinishedAsync(Guid[] baseline, Guid[] candidate, string closeAuditNode, CancellationToken ct);
}
