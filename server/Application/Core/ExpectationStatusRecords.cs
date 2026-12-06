namespace Antiphon.Server.Application.Services;

// CARD-1729 Phase 9: moved unchanged from ExpectationWatchdogStatusService so IExpectationWatchdogStatusStore can return
// the same projections; the namespace is unchanged.

public sealed record ExpectationStatusEpisode(Guid Id, string SubjectKey, string Kind,
    DateTime FirstObservedAt, DateTime LastObservedAt, DateTime? ResolvedAt, string Evidence);
public sealed record ExpectationStatusNudge(Guid Id, int Ordinal, DateTime CreatedAt,
    string AttemptState, DateTime? AttemptStartedAt, DateTime? AnswerDueAt,
    DateTime? ReceiptAt, long? ReceiptSequence, DateTime? AnsweredAt, long? AnsweredSequence,
    string OperatorState, int OperatorAttemptCount, DateTime? OperatorNextAttemptAt,
    DateTime? OperatorPublishedAt, Guid AuditCommentId);
