namespace Antiphon.Server.Domain.Entities;

public enum ReviewPickupDisposition { Pending, Ignored, Admitted, Reported, Failed }

/// <summary>One irreversible decision per GitHub label event, across board and workflow lifetimes.</summary>
public sealed class GitHubReviewPickup
{
    public required string Repository { get; init; }
    public int IssueNumber { get; init; }
    public long EventId { get; init; }
    public Guid BoardId { get; init; }
    public DateTime EnabledAtUtc { get; init; }
    public DateTime EventAtUtc { get; init; }
    public long ActorId { get; init; }
    public ReviewPickupDisposition Disposition { get; set; }
    public Guid? CardId { get; set; }
    public Guid? TaskId { get; set; }
    public DateTime? AdmittedAtUtc { get; set; }
    public Guid? CommentId { get; set; }
}
