namespace Antiphon.Server.Domain.Entities;

public enum ReviewApprovalDelivery { PendingPublish, Published, Superseded }

/// <summary>One immutable decision for the antiphon/approval context. RepositoryKey includes the issuer and numeric ID.</summary>
public sealed class ReviewApprovalIntent
{
    public long Sequence { get; init; }
    public Guid RunId { get; init; }
    public int Iteration { get; init; }
    public Guid? ExecutionId { get; init; }
    public bool Required { get; init; }
    public required string HostId { get; init; }
    public required string RepositoryKey { get; init; }
    public required string Repo { get; init; }
    public int PrNumber { get; init; }
    public required string Sha { get; init; }
    public required string State { get; init; }
    public required string Description { get; init; }
    public string? TargetUrl { get; init; }

    public ReviewApprovalDelivery Delivery { get; set; }
    public int Attempts { get; set; }
    public DateTime? AttemptedAt { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    public DateTime? UncertainUntil { get; set; }
    public Guid? AuditKey { get; set; }
    public string? Outcome { get; set; }
}
