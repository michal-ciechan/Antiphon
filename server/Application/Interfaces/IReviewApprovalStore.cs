using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Commit-scoped staging, and independent short delivery updates for the fixed approval context.</summary>
public interface IReviewApprovalStore
{
    void Append(ReviewApprovalIntent intent);
    Task<bool> CurrentAsync(Guid run, int iteration, string acceptedHead, CancellationToken ct);
    Task RetireAsync(Guid run, CancellationToken ct);
    Task<bool> HasApprovalAsync(string repository, string sha, CancellationToken ct);
    Task<ReviewApprovalIntent?> ForStepAsync(Guid run, int iteration, Guid? execution, string state, CancellationToken ct);
    Task<List<ReviewApprovalIntent>> DueAsync(DateTime now, int limit, CancellationToken ct);
    Task<ReviewApprovalIntent?> LatestAsync(string repository, string sha, CancellationToken ct);
    Task<DateTime?> UncertainUntilAsync(string repository, string sha, DateTime now, CancellationToken ct);
    Task<bool> BeginAttemptAsync(ReviewApprovalIntent intent, DateTime now, DateTime until, Guid? auditKey, CancellationToken ct);
    Task CompleteAsync(ReviewApprovalIntent intent, ReviewApprovalDelivery delivery, string outcome, DateTime? due,
        DateTime? uncertainUntil, CancellationToken ct);
}
