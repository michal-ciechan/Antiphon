using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>One unresolved standing-resume note, tracked, plus whether its refusal incident exists.</summary>
public sealed record ResumeObligationRow(SessionQueuedMessage Note, bool Refused);

/// <summary>Untracked status of one queue row, for the resume-absence disposition read.</summary>
public sealed record ReceiptDispositionRow(
    QueuedMessageStatus Status, DeliveryVerdict? DeliveryVerdict, DateTime? DeliveryVerdictAt);

/// <summary>A user-prompt row after an expectation send's baseline.</summary>
public sealed record ExpectationPromptRow(string? Text, long Sequence, DateTime? Timestamp, DateTime CreatedAt);

/// <summary>
/// A transcript row that mentions a dispatch-brief marker. The service maps this onto its evidence type.
/// </summary>
public sealed record DispatchBriefPromptRow(
    Guid AgentSessionId, string Kind, string? Text, DateTime? Timestamp, long? Sequence);

public partial interface ISessionMessageQueueStore
{
    Task<SessionQueuedMessage?> FindQueuedMessageAsync(Guid messageId, Guid sessionId, CancellationToken ct);

    Task<bool> AbandonAuditExistsAsync(Guid messageId, string auditKey, CancellationToken ct);

    /// <summary><c>SELECT * FROM "SpecialistRequests" WHERE "Id" = … FOR UPDATE</c>. Throws when the row is missing.</summary>
    Task<SpecialistRequest> LockSpecialistRequestAsync(Guid requestId, CancellationToken ct);

    Task<AgentTask?> FindTaskUntrackedAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// CARD-2932: the task's current session and attempt, with that session's state. <paramref name="forUpdate"/> locks the
    /// task row until the open transaction ends, so a retry or restart of the task waits for the message's insert or is
    /// seen by it.
    /// </summary>
    Task<JobWorkerFacts?> ReadJobWorkerAsync(Guid taskId, bool forUpdate, CancellationToken ct);

    Task<AgentTask?> FindTaskTrackedAsync(Guid id, CancellationToken ct);

    Task<bool> EventExistsAsync(Guid id, CancellationToken ct);

    Task<long> NextQueueSequenceAsync(Guid sessionId, CancellationToken ct);

    Task<TaskSupervisionNotice?> FindSupervisionNoticeAsync(Guid id, CancellationToken ct);

    Task<AgentSession?> FindSessionUntrackedAsync(Guid id, CancellationToken ct);

    Task<bool> SessionExistsUntrackedAsync(Guid id, CancellationToken ct);

    Task<bool> ModalEpisodeOpenAsync(Guid sessionId, DateTime generation, CancellationToken ct);

    /// <summary>The withhold of a message whose text cannot be put where its pointer says (CARD-2880).</summary>
    const string RecursiveInboxFile = "Session inbox file points to itself";
    const string InboxFileUnwritable = "Session inbox file cannot be written";

    /// <param name="only">The rows it concerns, or null for every waiting row of the session.</param>
    Task ChargeDurableWithholdAsync(Guid sessionId, string recordedReason, DateTime now, CancellationToken ct, IReadOnlyCollection<Guid>? only = null);

    Task<List<PendingNoteDto>> ListPendingNotePageAsync(
        Guid sessionId, long since, int limit, string? reason, CancellationToken ct);

    /// <summary>
    /// CARD-2719: the session's oldest never-typed, unheld notes that Antiphon wrote (delegation,
    /// check, system), tracked so the caller can lease them. Human turns and runtime-owned rows are excluded.
    /// </summary>
    Task<List<SessionQueuedMessage>> ListCollectableNotesAsync(Guid sessionId, DateTime now, int limit, CancellationToken ct);

    /// <summary>
    /// CARD-2719: of <paramref name="ids"/>, the session's rows that still pass the collect test and
    /// still carry exactly the lease the collected page set, tracked so they can be marked received.
    /// </summary>
    Task<List<SessionQueuedMessage>> ListLeasedNotesAsync(
        Guid sessionId, IReadOnlyList<Guid> ids, DateTime leaseUntil, CancellationToken ct);

    /// <summary>
    /// CARD-2719: a collected completion note whose body is the parent's settled report stamps the
    /// same parent-read receipt an authenticated status read does.
    /// </summary>
    Task RecordCollectedReportReceiptsAsync(IReadOnlyList<SessionQueuedMessage> messages, DateTime now, CancellationToken ct);

    Task<ResumeObligationRow?> FindUnresolvedResumeAsync(Guid sessionId, string key, CancellationToken ct);

    Task<bool> HasUnresolvedResumeAsync(Guid sessionId, string key, CancellationToken ct);

    Task<List<ReceiptDispositionRow>> ListReceiptDispositionsAsync(
        Guid sessionId, IReadOnlyList<Guid> ids, CancellationToken ct);

    Task<List<SessionQueuedMessage>> ListTrackedMessagesAsync(
        Guid sessionId, IReadOnlyList<Guid> ids, CancellationToken ct);

    Task<List<string?>> ListPointerPromptTextsAsync(
        Guid sessionId, bool baselineObservable, long baselineMaxSequence, DateTime from, DateTime? acceptedGeneration,
        CancellationToken ct);

    Task<Agent?> FindAgentByPersistentSessionAsync(string persistentSessionId, CancellationToken ct);

    Task<bool> PointerIncidentExistsAsync(Guid sessionId, string key, CancellationToken ct);

    /// <summary>
    /// The three brief reads cover the ensure's own session only: DispatchBriefEvidence counts no row
    /// and no prompt of another session. They have no time or session-state bound, because a prompt can
    /// be ingested after its session ended; the evidence applies the dispatch window itself.
    /// </summary>
    Task<List<SessionQueuedMessage>> ListBriefRelatedAsync(
        Guid sessionId, Guid taskId, string correlationPrefix, string marker, CancellationToken ct);

    /// <summary>Rows a related row covers. Rules coverage is only written within one session.</summary>
    Task<List<SessionQueuedMessage>> ListBriefCustodyAsync(
        Guid sessionId, IReadOnlyCollection<Guid> relatedIds, CancellationToken ct);

    Task<List<DispatchBriefPromptRow>> ListBriefPromptsAsync(Guid sessionId, string marker, CancellationToken ct);

    Task<string?> FindAgentPersistentSessionIdAsync(Guid agentId, CancellationToken ct);

    Task<bool> UnreconciledSentWithinAsync(Guid sessionId, DateTime windowFloor, CancellationToken ct);

    Task<List<SessionQueuedMessage>> ListPendingUntrackedAsync(Guid sessionId, CancellationToken ct);

    Task<List<ExpectationPromptRow>> ListUserPromptsAfterAsync(Guid sessionId, long baselineSequence, CancellationToken ct);

    Task<List<ExpectationNudge>> ListHoldingNudgesAsync(Guid sessionId, CancellationToken ct);

    Task<DateTime?> FindSessionStartedAtAsync(Guid sessionId, CancellationToken ct);

    Task<AgentKind> FindSessionKindAsync(Guid sessionId, CancellationToken ct);

    Task<int> ReleaseExpectationAttemptAsync(Guid id, ExpectationAttemptState state, Guid concurrencyToken, CancellationToken ct);

    Task AddExpectationAuditAsync(
        Guid auditCommentId, string checkEventIdsJson, string text, string author, DateTime now, CancellationToken ct);
}
