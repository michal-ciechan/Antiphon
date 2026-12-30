using System.Runtime.CompilerServices;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>A session's status and the fields a mention liveness stamp is built from. Untracked.</summary>
public sealed record SessionMentionLivenessRow(SessionStatus Status, DateTime StartedAt, Guid? CardId, Guid? StandingAgentId);

/// <summary>Ownership columns of one session. Untracked.</summary>
public sealed record SessionOwnershipRow(DateTime StartedAt, SessionStatus Status, string? RunnerId, Guid? RunnerStoreId, string? RunnerCwd);

/// <summary>
/// The running session's launch coordinates when it is this standing agent's persistent session.
/// Untracked. The standing-agent id is the caller's, not a column.
/// </summary>
public sealed record SessionReceiptLaunchRow(DateTime Generation, string? RunnerId, Guid? RunnerStoreId, string? RunnerCwd);

/// <summary>Kind and text of a user or queued prompt, untracked.</summary>
public readonly record struct TranscriptPromptText(string? Kind, string? Text);

/// <summary>A late-confirmed queue row's publish fields. Untracked.</summary>
public sealed record LateChannelReplyRow(Guid Id, string? ConversationKey, DateTime? ChannelReplySettledAt);

/// <summary>The open Working or Dispatched task an admitted transcript action stamps.</summary>
public readonly record struct RuntimeAdmitTask(Guid Id, int Attempt);

/// <summary>Recovery stamp: max sequence, first row, top row, and whether rows exist beyond the 64-row tail.</summary>
public readonly record struct RuntimeRecoveryStamp(long? MaxSequence, Guid? FirstRowId, Guid? TopRowId, bool LongerThanTail);

/// <summary>An older transcript row the recovery frontier scan checks for activity. Untracked.</summary>
public readonly record struct RuntimeRecoveryFrontierCandidate(Guid Id, long Sequence, string Kind, DateTime? Timestamp, string? Text);

/// <summary>One transcript row as checked recovery compares it. Untracked.</summary>
public sealed record RuntimeRecoveryRow(
    Guid Id, long Sequence, string Kind, string? Uuid, string? ParentUuid, DateTime? Timestamp, string? Role,
    string? Text, string? ToolName, string? ToolInput, string? ToolUseId, bool? ToolIsError, string? StopReason,
    string? ApiCallId, int? InputTokens, int? OutputTokens, int? CacheReadTokens, int? CacheCreationTokens,
    bool? IsApiError, string? ApiErrorClass, int? ApiErrorStatus, string? ApiErrorTimeZoneId, string? Model,
    int? ModelCalls, DateTime CreatedAt);

/// <summary>
/// The one-command ingest prelude. <see cref="Identities"/> and <see cref="Sequences"/> are the mutable sets the
/// caller unions the rest of the batch into.
/// </summary>
public sealed record SessionIngestPrelude(
    DateTime? StartedAt, long? MaxSequence, HashSet<(string Uuid, string Kind)> Identities, HashSet<long> Sequences,
    Guid? FirstRowId = null, Guid? TopRowId = null, long? SessionCount = null, Guid? PrefixRowId = null, long? PrefixCount = null,
    HashSet<string>? NullUuidIdentities = null);

/// <summary>
/// A <c>SaveChanges</c> failure of the transcript batch or row fallback (<c>DbUpdateException</c>). The database
/// exception is <see cref="Exception.InnerException"/>, so sql-state and transient walks see the same chain.
/// </summary>
public sealed class TrackedUpdateException : Exception
{
    public TrackedUpdateException(Exception inner) : base(inner.Message, inner) { }
}

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>AgentSessionRuntime</c> reads and writes on the caller's context. Tracked
/// reads are the ones the service mutates and <see cref="SaveAsync"/> commits. The session row lock is
/// <c>SELECT * FROM "AgentSessions" WHERE "Id" = {id} FOR UPDATE</c>. The question-closure lock is
/// <c>SELECT "Id" FROM "AgentSessions" WHERE "Id" = {id} FOR UPDATE</c>. Activity is the single
/// <c>-- rt.activity.write</c> statement. The Codex heartbeat is the conditional <c>ExecuteUpdate</c> of
/// <c>CodexTokenCountAt</c>.
/// </summary>
public interface IAgentSessionRuntimeStore
{
    /// <summary>Whether this context already has a transaction.</summary>
    bool InTransaction { get; }

    /// <summary>Opens a transaction. An open one is an error, as <c>BeginTransaction</c> was.</summary>
    Task<ITransactionScope> BeginTransactionAsync(CancellationToken ct);

    /// <summary>Commits tracked changes. A failure throws, as <c>SaveChanges</c> did.</summary>
    Task SaveAsync(CancellationToken ct);

    /// <summary>Commits tracked changes with no caller token, as the manual-turn saves did.</summary>
    Task SaveAsync();

    /// <summary>Forgets every tracked change and instance.</summary>
    void Discard();

    /// <summary><c>SELECT * FROM "AgentSessions" WHERE "Id" = sessionId FOR UPDATE</c>, tracked.</summary>
    Task<AgentSession?> LockSessionForUpdateAsync(Guid sessionId, CancellationToken ct);

    /// <summary><c>SELECT "Id" FROM "AgentSessions" WHERE "Id" = sessionId FOR UPDATE</c> in the caller's transaction.</summary>
    Task LockSessionRowAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// Saves tracked rows. An open transaction just saves (the caller's fence stays up). Otherwise a question
    /// closure opens a transaction, takes <see cref="LockSessionRowAsync"/> with <see cref="CancellationToken.None"/>,
    /// saves and commits. A <c>DbUpdateException</c> becomes <see cref="TrackedUpdateException"/>.
    /// </summary>
    Task SaveTrackedChangesAsync(Guid sessionId, bool lockSession, CancellationToken ct);

    Task<SessionMentionLivenessRow?> ReadMentionLivenessAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Which of these sessions no row has closed yet (Starting, Running or Stopping). Untracked.</summary>
    Task<HashSet<Guid>> ListOpenAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct);

    Task<Agent?> FindAgentByPersistentSessionTrackedAsync(string persistentSessionId, CancellationToken ct);

    Task ReloadAgentAsync(Agent agent, CancellationToken ct);

    Task<bool> HasIncidentAsync(Guid sessionId, AgentIncidentKind kind, CancellationToken ct);

    void AddIncident(AgentIncident incident);

    Task<bool> IsSessionRunningAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The newest open attempt of the session, tracked, with its card.</summary>
    Task<RunAttempt?> LatestOpenAttemptWithCardAsync(Guid sessionId, CancellationToken ct);

    Task<List<TranscriptPromptText>> PromptsSinceAsync(Guid sessionId, DateTime since, CancellationToken ct);

    Task<Guid?> AgentIdByPersistentSessionAsync(string persistentSessionId, CancellationToken ct);

    Task<bool> HasTranscriptIdentityAsync(Guid sessionId, string uuid, string kind, CancellationToken ct);

    Task<bool> HasTurnEndApiCallAsync(Guid sessionId, string apiCallId, CancellationToken ct);

    Task<List<LateChannelReplyRow>> LateConfirmedRowsAsync(Guid sessionId, IReadOnlySet<Guid> ids, CancellationToken ct);

    Task<bool> HasAnyTranscriptAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// Sets <c>CodexTokenCountAt</c> when it is null or earlier than <paramref name="normalized"/>. A later stamp
    /// is left alone.
    /// </summary>
    Task StampCodexTokenCountAsync(Guid sessionId, DateTime normalized, CancellationToken ct);

    /// <summary>
    /// The working read. <paramref name="callerFile"/> and <paramref name="callerMember"/> are the caller's, so the
    /// diagnostics tag stays the runtime method that asked.
    /// </summary>
    Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "");

    Task<bool> HasOpenTaskAsync(Guid sessionId, CancellationToken ct);

    Task<SessionOwnershipRow?> ReadOwnershipAsync(Guid sessionId, CancellationToken ct);

    Task<(RuntimeRecoveryStamp Stamp, RuntimeRecoveryRow[] Tail)> ReadRecoveryTailAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// Up to <paramref name="limit"/> rows below <paramref name="beforeSequence"/>, newest first, tagged
    /// <c>rt.recovery.frontier</c>.
    /// </summary>
    Task<RuntimeRecoveryFrontierCandidate[]> ReadRecoveryFrontierPageAsync(Guid sessionId, long beforeSequence, int limit, CancellationToken ct);

    /// <summary>One transcript row as checked recovery compares it, or null.</summary>
    Task<RuntimeRecoveryRow?> ReadRecoveryRowAsync(Guid id, CancellationToken ct);

    Task<(RuntimeRecoveryStamp Stamp, long AddedCount)> ReadAddedRecoveryAsync(Guid sessionId, long beforeMax, CancellationToken ct);

    Task<SessionReceiptLaunchRow?> ReadReceiptLaunchAsync(Guid sessionId, Guid standingAgentId, CancellationToken ct);

    /// <summary>The session, untracked. Throws when two rows exist, as <c>SingleOrDefault</c> did.</summary>
    Task<AgentSession?> FindSessionUntrackedAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's start. Throws when the row is missing, as <c>Single</c> did.</summary>
    Task<DateTime> SessionStartedAtAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's agent kind. Throws when the row is missing, as <c>Single</c> did.</summary>
    Task<AgentKind> SessionAgentKindAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The stored backend, or null when the row is missing. PtyHost is 0, so a missing row stays null.</summary>
    Task<SessionBackend?> TryReadSessionBackendAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The <c>-- rt.activity.write</c> statement. No caller token, as the runtime wrote it.</summary>
    Task RecordActivityAsync(Guid sessionId, DateTime now);

    /// <summary>The session with its card, tracked. No caller token, as the manual-turn read had none.</summary>
    Task<AgentSession?> SessionWithCardTrackedAsync(Guid sessionId);

    /// <summary>The card's newest attempt, tracked. No caller token.</summary>
    Task<RunAttempt?> LatestAttemptForCardTrackedAsync(Guid cardId);

    /// <summary>The card's highest attempt number, or 0. No caller token.</summary>
    Task<int> MaxAttemptNumberAsync(Guid cardId);

    void AddRunAttempt(RunAttempt attempt);

    /// <summary>The attempt with its session and card, tracked. No caller token.</summary>
    Task<RunAttempt?> AttemptWithSessionAndCardTrackedAsync(Guid attemptId);

    /// <summary>The attempt, tracked. No caller token.</summary>
    Task<RunAttempt?> AttemptTrackedAsync(Guid attemptId);

    Task<SessionIngestPrelude> ReadIngestPreludeAsync(Guid sessionId, IReadOnlyCollection<string> uuids,
        IReadOnlyCollection<long> sequences, bool recordPrefix, long? memoPrefixMax,
        IReadOnlyCollection<string> nullUuidIdentities, CancellationToken ct);

    /// <summary>Stored null-uuid queue identities among <paramref name="identities"/>, tagged <c>session-state.identity</c>.</summary>
    Task<List<string>> NullUuidIdentitiesAsync(Guid sessionId, IReadOnlyCollection<string> identities, CancellationToken ct);

    void AddNullUuidIdentity(TranscriptNullUuidIdentity identity);

    /// <summary>The compaction facts store on this context, so the staged facts row folds into the transcript save.</summary>
    ISessionCompactionFactsStore CompactionFacts { get; }

    /// <summary>Stored (uuid, kind) pairs for the chunk, tagged <c>session-state.identity</c>.</summary>
    Task<List<(string Uuid, string Kind)>> TranscriptIdentitiesAsync(Guid sessionId, string[] uuids, CancellationToken ct);

    void AddTranscript(TranscriptEntry row);

    Task<RuntimeAdmitTask?> OpenAdmitTaskAsync(Guid sessionId, CancellationToken ct);

    Task<List<string>> SeenTurnEndApiCallsAsync(Guid sessionId, string[] apiIds, CancellationToken ct);

    /// <summary>Tracks one runtime action on this context, the same row <c>SessionRuntimeActionStore.Add</c> tracks.</summary>
    void AddRuntimeAction(SessionRuntimeAction action);

    /// <summary>The stored sequence of the colliding row, or null. Untracked.</summary>
    Task<long?> DurableTranscriptSequenceAsync(Guid sessionId, string? uuid, string kind, long sequence, CancellationToken ct);

    /// <summary>Question-tool ids among <paramref name="toolUseIds"/> that have no later result. No caller token.</summary>
    Task<HashSet<string>> OpenQuestionToolUseIdsAsync(Guid sessionId, IReadOnlyCollection<string> toolUseIds);
}
