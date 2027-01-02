using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public sealed record WorkerArchiveRow(Guid Id, string Name, string Decision, DateTime? MarkedAt, bool Changed)
{
    public bool Eligible => Decision is "mark" or "review" or "archive";
}

public sealed record RetentionInboundCandidate(Guid Id, Guid? QueueMessageId, long AcceptanceSequence);

/// <summary>GitHub #394. The removable copies of one session: how many there are, and the first of them in sequence order.</summary>
public sealed record DuplicateQueueRows(int Total, IReadOnlyList<DuplicateQueueCopy> Copies);

/// <summary>GitHub #394. One removable copy, and the first copy of its record, which stays.</summary>
public sealed record DuplicateQueueCopy(Guid Id, Guid FirstId);

/// <summary>GitHub #394. An ended session the duplicate-queue-row pass looks at, and when its copies were reported, if they were.</summary>
public sealed record DuplicateQueueCandidate(Guid SessionId, DateTime? ReportedAt);

/// <summary>
/// CARD-2896 S1. One reason a task tree is kept. With an owner, the owner's tree must go before or with the target's tree.
/// Without one, the target's tree is held. <see cref="Entry"/> names the inventory field or existence dependency.
/// </summary>
public sealed record TaskRetentionReference(string Entry, Guid? OwnerTaskId, Guid TargetTaskId);

/// <summary>
/// CARD-2896 S2. One task tree with a member past the cutoff. <see cref="Live"/>: a member is not finished.
/// <see cref="NewestAt"/> is the newest <c>COALESCE(CompletedAt, CreatedAt)</c>. <see cref="EstimatedBytes"/> counts its task and
/// event rows (<c>pg_column_size</c>), only for a tree whose newest member is past the cutoff.
/// </summary>
public sealed record TaskRetentionTree(Guid RootTaskId, int Members, bool Live, DateTime NewestAt, long EstimatedBytes);

/// <summary>
/// CARD-2896 S2. What a tree's fingerprint is made of, besides its incoming references. <see cref="Statuses"/> holds each member's
/// id, status, parent and attempt; <see cref="NewestEventId"/> is the newest event by time, then id (S3: a replaced event with the
/// same time and count still changes it).
/// </summary>
public sealed record TaskRetentionTreeFacts(Guid RootTaskId, int Members, DateTime NewestAt, string Statuses, int Events,
    DateTime? NewestEventAt, int Notes, string NoteStates, Guid? NewestEventId = null);

/// <summary>
/// CARD-2896 S3. The statistics check before a task retention sweep. <see cref="Analyzed"/>: tables that had no statistics and were
/// analyzed. <see cref="SkipReason"/>: set when they could not be analyzed; the sweep then reads nothing.
/// </summary>
public sealed record TaskRetentionStatistics(IReadOnlyList<string> Analyzed, string? SkipReason);

/// <summary>CARD-2896 S3. Why a due tree was not deleted, and whether its mark goes (it changed) or stays (it is held now).</summary>
public sealed record TaskRetentionRefusal(string Reason, bool RemoveMark)
{
    /// <summary>The tree changed since it was marked: a new fingerprint means a new wait.</summary>
    public const string Changed = "fingerprint_changed";
    /// <summary>The tree has no task left (deleted by something else).</summary>
    public const string Gone = "gone";
    /// <summary>The tree's archive would hold more rows or bytes than the settings allow.</summary>
    public const string OverLimit = "over_limit";
    /// <summary>The transaction's byte limit was reached before this tree: it waits for the next transaction.</summary>
    public const string BatchFull = "batch_full";
}

/// <summary>CARD-2896 S3. One delete transaction: the trees, the settings it runs under and the time it starts.</summary>
public sealed record TaskRetentionDeleteBatch(IReadOnlyList<Guid> Roots, DateTime Cutoff, DateTime Now, TimeSpan LockTimeout,
    TimeSpan TransactionLimit, int MaxTreeRows, long MaxTreeBytes, string InventoryVersion)
{
    /// <summary>Bytes of row text the transaction may archive (a single tree only its tree limit).</summary>
    public long MaxBatchBytes { get; init; } = long.MaxValue;
}

/// <summary>
/// CARD-2896 S3. What the delete transaction read after locking the members, for the fresh check: member to root, the facts of the
/// fingerprint, and every reference to a member (inventory columns, existence holds and restrict holds), read for the batch alone.
/// </summary>
public sealed record TaskRetentionFreshBatch(IReadOnlyDictionary<Guid, Guid> MemberRoots, IReadOnlyList<TaskRetentionTreeFacts> Facts,
    IReadOnlyList<TaskRetentionReference> References);

/// <summary>CARD-2896 S3b review. A tree whose delete committed although the client saw an error: its archive's size.</summary>
public sealed record TaskRetentionCommittedRoot(Guid RootTaskId, int Rows, long ArchiveBytes);

public enum TaskRetentionBatchStatus
{
    /// <summary>Committed: the deleted trees are archived, the refused ones are untouched.</summary>
    Committed,
    /// <summary>A writer held a member row longer than the lock timeout, or a deadlock: rolled back, tried again next sweep.</summary>
    GaveWay,
    /// <summary>The transaction ran out of its time limit: rolled back.</summary>
    TimedOut,
    /// <summary>A foreign key refused a delete (23503) although the fresh check found nothing: rolled back.</summary>
    ConstraintRefused,
    /// <summary>What was deleted differs from what was archived, or something is left: rolled back.</summary>
    Mismatch,
    /// <summary>Any other error: rolled back; the detail is the exception's type chain only. Set by the service, not the store.</summary>
    Failed,
}

/// <summary>
/// CARD-2896 S3. The outcome of one delete transaction. <see cref="Detail"/> names the constraint or the steps, never row content.
/// </summary>
public sealed record TaskRetentionDeleteBatchResult(TaskRetentionBatchStatus Status, string? Detail, IReadOnlyList<Guid> DeletedRoots,
    int DeletedTasks, int Rows, long ArchiveBytes, IReadOnlyDictionary<Guid, TaskRetentionRefusal> Refused, long Milliseconds)
{
    /// <summary>The wide check before any lock, in milliseconds.</summary>
    public long CheckMilliseconds { get; init; }

    /// <summary>From the member locks to the commit or rollback: the longest a writer touching the batch waits.</summary>
    public long LockedMilliseconds { get; init; }

    /// <summary>For <see cref="TaskRetentionBatchStatus.Failed"/>: the error says the connection failed, not the tree.</summary>
    public bool ConnectionFault { get; init; }
}

/// <summary>CARD-2896 S4. One task tree archive, without its rows: ids, times, counts and sizes only.</summary>
public sealed record TaskRetentionArchiveSummary(Guid Id, Guid RootTaskId, DateTime ArchivedAt, string MigrationId, string ProductVersion,
    int Members, int Rows, int PayloadBytes, DateTime? RestoredAt, string? RestoredBy);

/// <summary>
/// CARD-2896 S4. Put tree <see cref="RootTaskId"/> back: from <see cref="ArchiveId"/>, or the newest archive of the tree not yet
/// restored. <see cref="DryRun"/> does everything and rolls back. <see cref="Again"/> allows an archive that was restored before.
/// </summary>
public sealed record TaskRetentionRestoreRequest(Guid RootTaskId, Guid? ArchiveId, bool DryRun, bool Again, string RestoredBy, DateTime Now);

public enum TaskRetentionRestoreStatus
{
    /// <summary>The tree is back and the archive says when and by whom.</summary>
    Restored,
    /// <summary>A dry run: everything worked and was rolled back.</summary>
    WouldRestore,
    NotFound,
    /// <summary>The archive was restored before and the request did not say again.</summary>
    AlreadyRestored,
    /// <summary>A row of the archive exists already (the same id): nothing is restored.</summary>
    IdsExist,
    /// <summary>The archive comes from a migration this database does not have yet.</summary>
    NewerMigration,
    /// <summary>The archive holds rows of a step the current plan does not know.</summary>
    UnknownStep,
    /// <summary>A row of the archive names a row that is gone (a foreign key refused it).</summary>
    MissingReference,
    /// <summary>The payload or manifest cannot be read or do not match, or a step inserted fewer rows than it held.</summary>
    Mismatch,
    /// <summary>An archived value does not fit its column as the table is now (a changed type, a new not-null column).</summary>
    IncompatibleColumn,
}

/// <summary>
/// CARD-2896 S4. One step of a restore. <see cref="Kind"/> "insert": <see cref="Restored"/> rows inserted. "set-back": the archived
/// value put back into <see cref="Restored"/> rows; <see cref="Kept"/> rows keep what they hold now (written since, or gone).
/// </summary>
public sealed record TaskRetentionRestoreStep(string Step, string Table, string Kind, int Archived, int Restored, int Kept);

/// <summary>
/// CARD-2896 S4. The outcome of a restore. <see cref="DroppedColumns"/>: archived columns the table no longer has, left out.
/// <see cref="Detail"/> names ids, steps and constraints, never row content.
/// </summary>
public sealed record TaskRetentionRestoreResult(TaskRetentionRestoreStatus Status, string? Detail, Guid? ArchiveId, Guid RootTaskId,
    bool DryRun, IReadOnlyList<TaskRetentionRestoreStep> Steps, IReadOnlyList<string> DroppedColumns, DateTime? RestoredAt)
{
    /// <summary>Columns the table has gained since the archive was written (<c>Table.Column</c>): they get their defaults.</summary>
    public IReadOnlyList<string> AddedColumns { get; init; } = [];

    /// <summary>
    /// CARD-2896 S4 review D-1. What the restore did, as the database would have, for rows whose target went away after the delete:
    /// links of a set-null key cleared, rows of any other key left out. The archive itself still holds every row.
    /// </summary>
    public IReadOnlyList<TaskRetentionRestoreAdjustment> Adjustments { get; init; } = [];
}

/// <summary>
/// CARD-2896 S4 review D-1. <see cref="Rows"/> rows of <see cref="Table"/> whose <see cref="Constraint"/> (columns
/// <see cref="Columns"/>) names a <see cref="Target"/> row that is gone: <see cref="Action"/> "cleared" (the link set to null, as a
/// set-null key does) or "left-out" (the row is not restored, as it could not exist without its target).
/// </summary>
public sealed record TaskRetentionRestoreAdjustment(string Table, string Constraint, string Columns, string Target, string Action, int Rows);

public interface IDataRetentionStore
{
    Task<List<WorkerArchiveRow>> SweepWorkersAsync(DateTime now, bool execute, int batchSize, CancellationToken ct);

    /// <summary>Copy worker history from a bounded batch of pre-migration task archives.</summary>
    Task<int> BackfillWorkerTaskEndsAsync(CancellationToken ct);

    /// <summary>
    /// CARD-2896 S4. In one transaction, with the archive row locked: checks the archive (not restored before unless asked again, not
    /// from a newer migration, payload equal to its manifest, every step known), refuses if any archived row exists already, then
    /// inserts the deleted rows parents first with their original ids (columns added since get their defaults, columns dropped since
    /// are listed), puts set-null values back where the column is still null, and records when and by whom. The mark does not come
    /// back. A dry run rolls back at the end.
    /// </summary>
    Task<TaskRetentionRestoreResult> RestoreTaskRetentionArchiveAsync(TaskRetentionRestoreRequest request, CancellationToken ct);
    /// <summary>CARD-2896 S4. The archives, newest first, of one tree or of all.</summary>
    Task<List<TaskRetentionArchiveSummary>> ListTaskRetentionArchivesAsync(Guid? root, int limit, CancellationToken ct);
    /// <summary>CARD-2896 S4. Trees restored after <paramref name="since"/>: the mark pass leaves them alone.</summary>
    Task<List<Guid>> ReadTaskRetentionRestoredRootsAsync(DateTime since, CancellationToken ct);
    /// <summary>CARD-2896 S4. Archives older than <paramref name="before"/>, counted from their restore when restored, oldest first.</summary>
    Task<List<TaskRetentionArchiveSummary>> ReadExpiredTaskRetentionArchivesAsync(DateTime before, DateTime restoredBefore, int limit, CancellationToken ct);
    /// <summary>CARD-2896 S4. Deletes those of <paramref name="ids"/> still older than <paramref name="before"/>.</summary>
    Task<int> DeleteTaskRetentionArchivesAsync(IReadOnlyCollection<Guid> ids, DateTime before, DateTime restoredBefore, CancellationToken ct);
    /// <summary>
    /// CARD-2896 S3. One delete transaction for <paramref name="batch"/>' trees. First, without locks, the wide check: facts, the
    /// scoped references, restrict holds, asked of <paramref name="check"/>. Then the transaction: locks the members in Id order
    /// (FOR UPDATE, under the lock timeout), locks and sizes every planned row in SQL (tree and batch byte limits), the short check
    /// (facts, the references written since the wide check, existence and restrict holds, <paramref name="check"/> again), restrict
    /// holds again until a tree leaving the batch frees or holds no other, then archives the rest (read back and checked), deletes
    /// step by step comparing what each step returns with the archive, removes the marks of changed trees and commits. Any failure
    /// rolls everything back.
    /// </summary>
    Task<TaskRetentionDeleteBatchResult> DeleteTaskRetentionBatchAsync(TaskRetentionDeleteBatch batch,
        Func<TaskRetentionFreshBatch, CancellationToken, Task<IReadOnlyDictionary<Guid, TaskRetentionRefusal>>> check, CancellationToken ct);
    /// <summary>CARD-2896 S3. Records the constraint that refused a tree's delete; the delete leaves it out until its mark restarts.</summary>
    Task SetTaskRetentionDeleteRefusalAsync(Guid root, string refusal, CancellationToken ct);
    /// <summary>CARD-2896 S1. Every reference and existence hold from the task reference inventory; <paramref name="cutoff"/> bounds the existence holds to tasks retention could select.</summary>
    Task<List<TaskRetentionReference>> ReadTaskRetentionReferencesAsync(DateTime cutoff, CancellationToken ct);
    /// <summary>CARD-2896 S3. What <see cref="ReadTaskRetentionReferencesAsync"/> gives for <paramref name="targets"/>, read for them alone.</summary>
    Task<List<TaskRetentionReference>> ReadTaskRetentionReferencesForAsync(IReadOnlyCollection<Guid> targets, DateTime cutoff, CancellationToken ct);
    /// <summary>CARD-2896 S2. The <c>TaskReferenceInventory</c> version a mark records.</summary>
    string TaskReferenceInventoryVersion { get; }
    /// <summary>CARD-2896 S2. Every tree with a member whose <c>COALESCE(CompletedAt, CreatedAt)</c> is before <paramref name="cutoff"/>.</summary>
    Task<List<TaskRetentionTree>> ReadTaskRetentionTreesAsync(DateTime cutoff, CancellationToken ct);
    /// <summary>CARD-2896 S2. The root of each task id that exists.</summary>
    Task<Dictionary<Guid, Guid>> ReadTaskRootsAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct);
    /// <summary>CARD-2896 S2. The roots of <paramref name="roots"/> that the existing task-prune rules would still select.</summary>
    Task<List<Guid>> ReadEligibleTaskRootsAsync(List<Guid> roots, DateTime cutoff, HashSet<Guid> outboundTaskIds, CancellationToken ct);
    Task<List<TaskRetentionTreeFacts>> ReadTaskRetentionTreeFactsAsync(IReadOnlyCollection<Guid> roots, CancellationToken ct);
    /// <summary>
    /// CARD-2896 S3. For each foreign key the database does not resolve on delete (from the EF model, <c>TaskTreeDeletePlan</c>): a
    /// hold on each member of <paramref name="roots"/>' trees whose deleted rows a row that stays still references.
    /// </summary>
    Task<List<TaskRetentionReference>> ReadTaskRetentionRestrictHoldsAsync(IReadOnlyCollection<Guid> roots, CancellationToken ct);
    /// <summary>CARD-2896 S3. The tasks of <paramref name="roots"/>' trees.</summary>
    Task<List<Guid>> ReadTaskRetentionMembersAsync(IReadOnlyCollection<Guid> roots, CancellationToken ct);
    /// <summary>
    /// CARD-2896 S3. Analyzes the task retention tables that have no statistics (after a restore the reads would otherwise take
    /// minutes); a missing permission skips the sweep with a reason.
    /// </summary>
    Task<TaskRetentionStatistics> EnsureTaskRetentionStatisticsAsync(CancellationToken ct);

    /// <summary>
    /// CARD-2896 S3. Database foreign keys into rows the delete plan removes that resolve on delete (cascade, set null, set default)
    /// but are not in the model: each would change rows the archive does not hold, so the delete pass does not run.
    /// </summary>
    Task<List<string>> ReadTaskRetentionUnplannedCascadesAsync(CancellationToken ct);

    /// <summary>
    /// CARD-2896 S3b review. True when an error says the database connection itself failed (a transient database exception, a
    /// broken socket or stream, a time-out): only these count towards ending the delete pass, a tree's own error never does.
    /// </summary>
    bool IsTaskRetentionConnectionFault(Exception error);

    /// <summary>
    /// CARD-2896 S3b review. After a batch failed with an uncertain outcome (an error that may have come after the commit): the
    /// roots among <paramref name="roots"/> that this pass did delete, known by an archive written at <paramref name="archivedAt"/>
    /// (the pass's own time) and no task row left, with the archive's row count and payload size.
    /// </summary>
    Task<List<TaskRetentionCommittedRoot>> ReadTaskRetentionCommittedRootsAsync(IReadOnlyCollection<Guid> roots, DateTime archivedAt,
        CancellationToken ct);
    /// <summary>CARD-2896 S3. Sets the command timeout of this store's reads until the result is disposed.</summary>
    IDisposable UseTaskRetentionCommandTimeout(int seconds);
    Task<List<TaskRetentionMark>> ReadTaskRetentionMarksAsync(CancellationToken ct);
    /// <summary>CARD-2896 S2. In one transaction: removes <paramref name="removals"/>, then inserts or replaces <paramref name="marks"/>.</summary>
    Task WriteTaskRetentionMarksAsync(IReadOnlyCollection<TaskRetentionMark> marks, IReadOnlyCollection<Guid> removals, CancellationToken ct);
    Task<List<RetentionInboundCandidate>> ReadInboundPageAsync(long cursor, int pageSize, CancellationToken ct);
    Task<SessionQueuedMessage?> FindQueueOwnerAsync(Guid ownerId, CancellationToken ct);
    Task<List<TranscriptEntry>> ReadPromptPageAsync(Guid sessionId, long sequence, int pageSize, CancellationToken ct);
    Task<int> ClearInboundEnvelopeAsync(Guid id, Guid ownerId, CancellationToken ct);
    Task<List<Guid>> ReadSessionCandidatesAsync(DateTime cutoff, HashSet<Guid> protectedIds, CancellationToken ct);
    Task<int> DeleteEligibleSessionAsync(Guid sessionId, DateTime cutoff, HashSet<Guid> protectedIds, CancellationToken ct);
    Task<List<Guid>> ReadTranscriptCandidatesAsync(DateTime cutoff, HashSet<Guid> protectedIds, CancellationToken ct);
    Task<int> DeleteEligibleTranscriptAsync(Guid sessionId, DateTime cutoff, CancellationToken ct);
    Task<List<Guid>> ReadQueueSessionCandidatesAsync(DateTime cutoff, CancellationToken ct);
    Task<int> DeleteEligibleQueueRowsAsync(Guid sessionId, DateTime cutoff, CancellationToken ct);
    Task<int> DeleteResolvedModalEpisodesAsync(DateTime cutoff, CancellationToken ct);
    IDisposable UseCommandTimeout(TimeSpan timeout);
    Task<int> RetainConfirmedPublicationIdentitiesAsync(CancellationToken ct);
    Task<int> DeleteTerminalCompactionRecoveriesAsync(DateTime cutoff, CheckCompactionRecoveryState[] unresolved, CancellationToken ct);
    Task<int> DeleteUsageSamplesAsync(DateTime cutoff, int size, CancellationToken ct);
    Task<int> DeleteQuotaObservationsAsync(DateTime cutoff, int size, CancellationToken ct);
    Task<int> DeleteResidueCandidatesAsync(DateTime cutoff, int size, CancellationToken ct);
    Task<List<string>> ReadPersistentSessionIdsAsync(CancellationToken ct);
    /// <summary>
    /// GitHub #394. Up to <paramref name="limit"/> ended sessions (Stopped or Failed), leaving out <paramref name="skip"/>, that
    /// have reported copies, were never checked, or got rows above the sequence they were last found clean through. Reported
    /// sessions come first, then by id.
    /// </summary>
    Task<List<DuplicateQueueCandidate>> ReadDuplicateQueueCandidatesAsync(IReadOnlyCollection<Guid> skip, int limit, CancellationToken ct);
    /// <summary>GitHub #394. The session's highest transcript sequence; null without rows.</summary>
    Task<long?> ReadLastSequenceAsync(Guid sessionId, CancellationToken ct);
    /// <summary>
    /// GitHub #394. The queue rows without a uuid of <paramref name="sessionId"/> that copy an earlier row of the session in every
    /// stored content column, leaving out the session's last row and the rows a runtime action refers to; at most
    /// <paramref name="limit"/> ids, the total counted in full.
    /// </summary>
    Task<DuplicateQueueRows> ReadDuplicateQueueRowsAsync(Guid sessionId, int limit, CancellationToken ct);
    /// <summary>
    /// GitHub #394. Deletes those of <paramref name="copies"/> that are still removable copies of their first copy, which must
    /// still exist with the same content, while the session has ended and is no agent's persistent session.
    /// </summary>
    Task<int> DeleteDuplicateQueueRowsAsync(Guid sessionId, IReadOnlyCollection<DuplicateQueueCopy> copies, CancellationToken ct);
    /// <summary>GitHub #394. Records that <paramref name="rows"/> copies were found and only reported; an earlier report time stays.</summary>
    Task ReportDuplicateQueueRowsAsync(Guid sessionId, int rows, DateTime now, CancellationToken ct);
    /// <summary>
    /// GitHub #394. Records that a search found no copies up to <paramref name="cleanThroughSequence"/> and clears a report. Not
    /// stored while a runtime action names a queue row without a uuid of the session (such a copy is only held for now), or once
    /// the session is gone; the session is then searched again next sweep.
    /// </summary>
    Task MarkDuplicateQueueRowsCleanAsync(Guid sessionId, long cleanThroughSequence, DateTime now, CancellationToken ct);
    Task<List<Guid>> ReadOutboundSourceTaskIdsAsync(CancellationToken ct);
    IAsyncEnumerable<ChannelOutboundDelivery> StreamProtectedDeliveries();
}
