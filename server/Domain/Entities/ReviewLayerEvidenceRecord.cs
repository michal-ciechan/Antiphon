namespace Antiphon.Server.Domain.Entities;

public enum ReviewLayerEvidenceState
{
    Starting = 0, Running = 1, Scored = 2, Commenting = 3, Commented = 4, Merging = 5, MergeConfirmed = 6,
    Held = 7, Completed = 8,
}

/// <summary>The private, durable identity and progress of a watched-layer proposal.</summary>
public sealed record ReviewLayerEvidenceRecord
{
    public const int MaxDraftBytes = 1_048_576;
    public const int MaxCommentChars = 32_000;

    public Guid Id { get; init; }
    public required string ProposalKey { get; init; }
    public required string SourceIdentity { get; init; }
    public required string SourceName { get; init; }
    public required string ConfigSha { get; init; }
    public required string FromSha { get; init; }
    public required string ToSha { get; init; }
    public required string OriginalGate { get; init; }
    public required string Suite { get; init; }
    public required string Draft { get; init; }
    public int? PullRequestNumber { get; init; }
    public string? RepositoryKey { get; init; }
    public string? HeadSha { get; init; }
    public string? BaselineEvalId { get; init; }
    public string? CandidateEvalId { get; init; }
    public string? Outcome { get; init; }
    public string? CommentBody { get; init; }
    public string? CommentId { get; init; }
    public string? MergeSha { get; init; }
    public ReviewLayerEvidenceState State { get; init; }
    public long Version { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime LastPolledAt { get; init; }
}
